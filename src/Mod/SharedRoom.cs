using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Fusion;
using Fusion.Sockets;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BuildTogether;

// One in-process, loopback-only simulation. The real game remains a Shared
// client on both PCs. The inactive runner supplies Fusion's native callbacks
// without registering a second player, loading scenes or running game logic.
internal sealed unsafe class SharedRoom : IDisposable
{
    internal static SharedRoom Active { get; private set; }
    private readonly GameObject carrier;
    private readonly NetworkRunner runner;
    internal readonly Simulation.Server Server;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Endpoint[] tickets = new Endpoint[2];
    private double last;
    private bool disposed;
    private static PlayerRef Master => PlayerRef.FromIndex(1);

    internal SharedRoom()
    {
        if (Active != null) throw new InvalidOperationException("Local room already running");
        // Interop omits trailing reserved fields. We only access the named
        // header fields and ask Fusion for the data pointer, never stride by it.
        if (sizeof(SimulationMessage) != 28 || sizeof(PlayerRef) != 4 ||
            System.Runtime.InteropServices.Marshal.OffsetOf<NetworkObjectHeader>(nameof(NetworkObjectHeader.StateAuthority)).ToInt32() != 32)
            throw new InvalidDataException("Unsupported Fusion layout");
        carrier = new GameObject("BuildTogether.Room");
        carrier.SetActive(false);
        Object.DontDestroyOnLoad(carrier);
        Active = this;
        try
        {
            runner = carrier.AddComponent<NetworkRunner>();
            runner._callbacks = new();
            runner.OnGameStartedInvoked = true;
            var config = NetworkProjectConfig.Global.Copy();
            config.Simulation.Topology = Topologies.Shared;
            config.Simulation.PlayerCount = 2;
            config.Simulation.TickRateSelection = TickRate.Shared;
            ushort port;
            using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                port = (ushort)((IPEndPoint)socket.Client.LocalEndPoint).Port;
            var address = NetAddress.LocalhostIPv4(port);
            Server = new Simulation.Server(new SimulationArgs
            {
                Mode = SimulationModes.Server, Config = config,
                Callbacks = runner.Cast<Simulation.ICallbacks>(),
                Socket = new NetSocketNative().Cast<INetSocket>(), Address = address
            });
            Server.Runner = runner;
            runner._simulation = Server;
            if (!Server.LocalAddress.Equals(address))
                throw new IOException($"Invalid Fusion bind: {Server.LocalAddress}");
            // Shared's snapshot reader also tracks its local view on a server.
            // Keep that bookkeeping out of the two real client connections.
            Server._playersConnections.Add(PlayerRef.None, new SimulationConnection(Server));
            for (int i = 0; i < tickets.Length; i++)
            {
                var id = RandomNumberGenerator.GetBytes(8);
                tickets[i] = new Endpoint(port, id);
                Server.RegisterUniqueIdPlayerMapping(i + 1, id, PlayerRef.FromIndex(i + 1));
            }
            last = clock.Elapsed.TotalSeconds;
            Logbook.Msg("Fusion Shared room started inside game on loopback");
        }
        catch { Dispose(); throw; }
    }

    internal Endpoint GetSlot(int slot) => tickets[slot - 1];
    internal static bool Owns(NetworkRunner instance) => Active?.runner?.Pointer == instance.Pointer;
    internal static bool Owns(Simulation instance) => Active?.Server?.Pointer == instance.Pointer;

    internal void Tick()
    {
        var now = clock.Elapsed.TotalSeconds;
        double dt = Math.Min(0.25, now - last);
        last = now;
        if (dt <= 0) return;
        Server.Update(dt);
        if (!Server.HasRuntimeConfig) return;
        if (Server.TryGetMeta(NetworkId.RuntimeConfig, out var runtime))
        {
            var config = (SimulationRuntimeConfig*)NetworkObjectHeader.GetDataPointer((NetworkObjectHeader*)runtime._ptr);
            config->MasterClient = Master;
        }
        AssignMaster(NetworkId.SceneInfo);
        AssignMaster(NetworkId.PhysicsInfo);
    }

    private void AssignMaster(NetworkId id)
    {
        if (Server.TryGetMeta(id, out var meta))
        {
            var header = (NetworkObjectHeader*)meta._ptr;
            if (header->StateAuthority.IsNone) header->StateAuthority = PlayerRef.MasterClient;
        }
    }

    internal void Joined(PlayerRef player)
    {
        Logbook.Msg($"Room joined by {player}");
        var conn = Server.GetSimulationConnectionForPlayer(player);
        if (conn == null) return;
        foreach (var meta in Server._metaLookup.Values)
            if (!meta.IsStruct) conn.GetObjectData(meta.Id, true, false);
    }

    internal void Created(PlayerRef player, NetworkObjectMeta obj)
    {
        if (obj.IsStruct) return;
        var other = player == Master ? PlayerRef.FromIndex(2) : Master;
        Server.GetSimulationConnectionForPlayer(other)?.GetObjectData(obj.Id, true, false);
    }

    internal void Relay(SimulationMessage* message)
    {
        var source = message->Source;
        var other = source == Master ? PlayerRef.FromIndex(2) : Master;
        if (!Server.PlayerValid(other) || !Server.PlayerValid(source)) return;
        bool targeted = (message->Flags & 16) != 0;
        if (targeted && message->Target != other) return;
        Server.ForwardMessage(message, other, targeted);
    }

    // Inspect the ordered portion of each inbound queue immediately before
    // Fusion consumes it. The native player's internal handler is a stub.
    internal void HandleControl(int tick)
    {
        for (int i = 1; i <= 2; i++)
        {
            var source = PlayerRef.FromIndex(i);
            var conn = Server.GetSimulationConnectionForPlayer(source);
            if (conn == null) continue;
            ulong previous = conn.MessagesInSequence;
            var list = conn.MessagesIn;
            var node = (SimulationMessageEnvelope*)list.Head;
            for (int n = 0; n < list.Count && node != null; n++, node = (SimulationMessageEnvelope*)node->Next)
            {
                var msg = (SimulationMessage*)node->Message;
                if (msg == null || (msg->Tick > tick && (msg->Flags & 128) == 0)) break;
                if ((msg->Flags & 8) == 0 && node->Sequence != ++previous) break;
                if ((msg->Flags & 64) == 0 || msg->Source != source || msg->Capacity < 64) continue;
                int* data = (int*)(msg + 1);
                var id = *(NetworkId*)(data + 1);
                switch ((SimulationMessageInternalTypes)data[0])
                {
                    case SimulationMessageInternalTypes.SetPlayerObject:
                        if (Server.TryGetMeta(id, out var obj) && obj.StateAuthority == source)
                            Server.SetPlayerObjectId(source, id);
                        break;
                    case SimulationMessageInternalTypes.SharedModeRequestStateAuthority when msg->Capacity >= 96:
                        Request(source, id, data[2] != 0);
                        break;
                    case SimulationMessageInternalTypes.SharedModeSetAlwaysInterested when msg->Capacity >= 128:
                        if (data[3] is < 1 or > 2 || !Server.TryGetMeta(id, out var meta) || meta.IsStruct) break;
                        var client = Server.GetSimulationConnectionForPlayer(PlayerRef.FromIndex(data[3]));
                        if (data[2] != 0) client?.AddAlwaysInterested(meta);
                        else client?.RemoveAlwaysInterested(meta);
                        break;
                }
            }
        }
    }

    private void Request(PlayerRef source, NetworkId id, bool acquire)
    {
        if (!Server.TryGetMeta(id, out var meta) || meta.IsStruct) return;
        var header = (NetworkObjectHeader*)meta._ptr;
        var owner = header->StateAuthority;
        if (acquire)
        {
            if (owner == source || owner == PlayerRef.MasterClient) return;
            if (!owner.IsNone && Server.PlayerValid(owner) &&
                (header->Flags & NetworkObjectHeaderFlags.AllowStateAuthorityOverride) == 0) return;
            header->StateAuthority = source;
        }
        else if (owner == source) header->StateAuthority = PlayerRef.None;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            Server?.ShutdownNativeSocket();
            Server?.Dispose();
        }
        finally
        {
            if (runner) runner._simulation = null;
            if (carrier) Object.Destroy(carrier);
            Active = null;
        }
    }
}

[HarmonyPatch]
internal static class RoomCallbacks
{
    private const string PrefixName = "Fusion_Simulation_ICallbacks_";
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var name in new[] { "OnBeforeCopyPreviousState", "OnBeforeSimulation", "OnBeforeAllTicks",
            "OnAfterAllTicks", "OnBeforeTick", "OnAfterTick", "OnTick", "OnServerStart", "PlayerLeft",
            "ObjectStateAuthorityChanged", "ObjectInputAuthorityChanged", "ObjectIsSimulatedChanged",
            "RemoteObjectCreated", "UpdateRemotePrefabs", "ObjectEnterAOI", "ObjectExitAOI" })
            yield return AccessTools.Method(typeof(NetworkRunner), PrefixName + name);
    }
    private static bool Prefix(NetworkRunner __instance) => !SharedRoom.Owns(__instance);
}

[HarmonyPatch(typeof(NetworkRunner))]
internal static class RoomHandlers
{
    private const string Callback = "Fusion_Simulation_ICallbacks_";

    [HarmonyPrefix, HarmonyPatch(Callback + "get_CanReceivePlayerJoinLeaveCallbacks")]
    private static bool CanJoin(NetworkRunner __instance, ref bool __result)
    {
        if (!SharedRoom.Owns(__instance)) return true;
        __result = true;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(Callback + "RemoteObjectDestroyed")]
    private static bool Destroyed(NetworkRunner __instance, ref bool __result)
    {
        if (!SharedRoom.Owns(__instance)) return true;
        __result = false;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(Callback + "PlayerJoined")]
    private static bool Joined(NetworkRunner __instance, PlayerRef __0)
    {
        if (!SharedRoom.Owns(__instance)) return true;
        SharedRoom.Active.Joined(__0);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(Callback + "ObjectChanged")]
    private static bool Changed(NetworkRunner __instance, PlayerRef __0, NetworkObjectMeta __1, Simulation.ObjectChangeType __2)
    {
        if (!SharedRoom.Owns(__instance)) return true;
        if (__2 == Simulation.ObjectChangeType.Created) SharedRoom.Active.Created(__0, __1);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(Callback + "OnMessage")]
    private static unsafe bool OnMessage(NetworkRunner __instance, SimulationMessage* __0, ref SimulationMessageResult __result)
    {
        if (!SharedRoom.Owns(__instance)) return true;
        SharedRoom.Active.Relay(__0);
        __result = SimulationMessageResult.Handled;
        return false;
    }
}

[HarmonyPatch(typeof(Simulation), nameof(Simulation.DeliverMessages))]
internal static class ControlMessages
{
    private static void Prefix(Simulation __instance, int __0)
    {
        if (SharedRoom.Owns(__instance)) SharedRoom.Active.HandleControl(__0);
    }
}
