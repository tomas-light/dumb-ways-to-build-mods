using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Steamworks;
using System.Runtime.InteropServices;

namespace BuildTogether;

// Steam authenticates the peer. Both users explicitly select the other before sending.
sealed class SteamChannel : IDisposable
{
    private readonly int incomingChannel;
    private readonly int outgoingChannel;
    private readonly ulong user;
    private SteamNetworkingIdentity remote;
    private readonly Il2CppStructArray<IntPtr> incoming = new(32);

    internal SteamChannel(ulong user, bool host)
    {
        this.user = user;
        incomingChannel = host ? 441232 : 441233;
        outgoingChannel = host ? 441233 : 441232;
        remote.SetSteamID64(user);
    }

    internal void Send(byte[] data, int length, bool reliable)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var result = SteamNetworkingMessages.SendMessageToUser(ref remote, pin.AddrOfPinnedObject(),
                (uint)length, (reliable ? Constants.k_nSteamNetworkingSend_Reliable : Constants.k_nSteamNetworkingSend_UnreliableNoNagle)
                    | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession, outgoingChannel);
            if (result != EResult.k_EResultOK) throw new IOException($"Steam channel {outgoingChannel}, packet {data[4]}: {result}");
        }
        finally { pin.Free(); }
    }

    internal void Read(Action<IntPtr, int> handle)
    {
        var count = SteamNetworkingMessages.ReceiveMessagesOnChannel(incomingChannel, incoming, incoming.Length);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var msg = SteamNetworkingMessage_t.FromIntPtr(incoming[i]);
                if (msg.m_identityPeer.GetSteamID64() == user && msg.m_cbSize is > 0 and <= 4096)
                    handle(msg.m_pData, msg.m_cbSize);
            }
        }
        finally
        {
            for (int i = 0; i < count; i++) SteamNetworkingMessage_t.Release(incoming[i]);
        }
    }

    // The generated IL2CPP out wrappers cannot marshal these two structs with
    // inline arrays. Use the game's Steam flat API and its Windows x64 ABI.
    // steamnetworkingtypes.h: identity (136), userdata (8), handle (4),
    // address and padding (20), two POPs (8), state + reason (8), text (256).
    [StructLayout(LayoutKind.Explicit, Size = 1024)]
    private struct ConnectionInfo
    {
        [FieldOffset(176)] public ESteamNetworkingConnectionState State;
        [FieldOffset(440)] public int Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 512)]
    private struct RealTimeStatus
    {
        [FieldOffset(4)] public int Ping;
    }

    [DllImport("steam_api64", EntryPoint = "SteamAPI_ISteamNetworkingMessages_GetSessionConnectionInfo",
        CallingConvention = CallingConvention.Cdecl)]
    private static extern ESteamNetworkingConnectionState Query(IntPtr api, ref SteamNetworkingIdentity identity,
        out ConnectionInfo connection, out RealTimeStatus status);

    internal string Describe()
    {
        var api = CSteamAPIContext.GetSteamNetworkingMessages();
        if (api == IntPtr.Zero || Marshal.SizeOf<SteamNetworkingIdentity>() != 136) return "Steam";
        var state = Query(api, ref remote, out var info, out var status);
        // Steam's session state for messages sent to oneself can be ClosedByPeer
        // while both queues keep working. It says nothing about a remote route.
        if (user == SteamUser.GetSteamID().m_SteamID) return $"Steam self-test ({state})";
        if (state != ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
            return state.ToString().Replace("k_ESteamNetworkingConnectionState_", "");
        if (info.State != state) return "Steam";
        var route = (info.Flags & Constants.k_nSteamNetworkConnectionInfoFlags_LoopbackBuffers) != 0 ? "Loopback" :
            (info.Flags & Constants.k_nSteamNetworkConnectionInfoFlags_Relayed) != 0 ? "Steam relay" : "Direct";
        return status.Ping < 0 ? route : $"{route}   /   {status.Ping} ms";
    }

    public void Dispose()
    {
        SteamNetworkingMessages.CloseChannelWithUser(ref remote, incomingChannel);
        SteamNetworkingMessages.CloseChannelWithUser(ref remote, outgoingChannel);
    }
}
