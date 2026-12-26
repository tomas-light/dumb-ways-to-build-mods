using HarmonyLib;
using Fusion;
using Fusion.Sockets;
using FS.Build;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BuildTogether;

internal static class LocalGame
{
    internal static NetworkRunner Runner;
    internal static int Slot;
    internal static Endpoint? Target;
    internal static Il2CppSystem.Threading.Tasks.TaskCompletionSource<StartGameResult> Pending;

    internal static void Begin(MainMenuScreen menu, int slot, Endpoint target)
    {
        if (Target != null || Runner) throw new InvalidOperationException("Room already active");
        Slot = slot;
        Target = target;
        menu.SinglePlayer();
    }

    internal static void End()
    {
        var task = Pending;
        Pending = null;
        Target = null;
        var runner = Runner;
        try
        {
            task?.TrySetResult(new StartGameResult(ShutdownReason.Error, "Private room stopped", null));
            if (runner && !runner.IsShutdown) runner.Shutdown(true, ShutdownReason.Error, false);
        }
        finally { Runner = null; Slot = 0; }
    }

    internal static void Update()
    {
        if (Pending == null || !Runner || !Runner.OnGameStartedInvoked || Runner.IsSceneManagerBusy ||
            UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "Lobby") return;
        var task = Pending;
        Pending = null;
        Logbook.Msg("Local runner started");
        task.TrySetResult(new StartGameResult(ShutdownReason.Ok, null, null));
    }
    internal static void InitializeLocal(NetworkRunner r, StartGameArgs args)
    {
        var config = (args.Config ?? NetworkProjectConfig.Global).Copy();
        config.Simulation.Topology = Topologies.Shared;
        config.Simulation.PlayerCount = 2;
        config.Simulation.TickRateSelection = TickRate.Shared;
        r.GameMode = GameMode.Shared;
        r._alreadyInitialized = true;
        r.SessionInfo = new SessionInfo(r) { Name = "LOCAL", Region = "local", MaxPlayers = 2, _isValid = true, _isOpen = true };
        r.SessionInfo.Properties = new((args.SessionProperties ?? new()).Cast<Il2CppSystem.Collections.Generic.IDictionary<string, SessionProperty>>());
        r.SessionInfo.PlayerCount = 2;
        r._onGameStartAction = args.OnGameStarted;
        var init = new NetworkRunnerInitializeArgs
        {
            SimulationMode = new Il2CppSystem.Nullable<SimulationModes>(SimulationModes.Client),
            Address = new Il2CppSystem.Nullable<NetAddress>(NetAddress.LocalhostIPv4(0)),
            Config = config,
            PlayerCount = new Il2CppSystem.Nullable<int>(2)
        };
        r._initializeOperation = new();
        r._spawnedSimBehaviourQueue = new();
        r._callbacks ??= new();
        r._config = NetworkRunner.SetupNetworkProjectConfig(init);
        r._spawnQueue = new();
        UnityEngine.Object.DontDestroyOnLoad(r.gameObject);
        r._objectProvider = args.ObjectProvider ?? (r.gameObject.GetComponent<NetworkObjectProviderDefault>() ?? r.gameObject.AddComponent<NetworkObjectProviderDefault>()).Cast<INetworkObjectProvider>();
        r._simulation = new Simulation.Client(new SimulationArgs
        {
            Mode = SimulationModes.Client,
            Config = r._config,
            Callbacks = r.Cast<Simulation.ICallbacks>(),
            Socket = new NetSocketNative().Cast<INetSocket>(),
            Address = NetAddress.LocalhostIPv4(0)
        });
        r._simulation.Runner = r;
        r._behaviourUpdater = new SimulationBehaviourUpdater(r._config);
        r._behaviourUpdater.BuildTypeOrder(args.CustomCallbackInterfaces);
        r._simulationShutdown = 0;
        r._sceneManager = args.SceneManager ?? (r.gameObject.GetComponent<NetworkSceneManagerDefault>() ?? r.gameObject.AddComponent<NetworkSceneManagerDefault>()).Cast<INetworkSceneManager>();
        var lobby = new NetworkSceneInfo();
        lobby.AddSceneRef(SceneRef.FromIndex(FSStateMachine.LOBBY_SCENE_INDEX), NetworkLoadSceneParametersFlags.Single | NetworkLoadSceneParametersFlags.ActiveOnLoad);
        r._sceneInfoSnapshot = r._sceneInfoInitial = lobby;
        r._updater = args.Updater ?? new NetworkRunnerUpdaterDefault().Cast<INetworkRunnerUpdater>();
        r._objectInitializer = args.ObjectInitializer ?? new NetworkObjectInitializerUnity().Cast<INetworkObjectInitializer>();
        r._objectProvider.Initialize(r);
        r._sceneManager.Initialize(r);
        foreach (var behaviour in r.gameObject.GetComponentsInChildren<SimulationBehaviour>())
            if (behaviour.enabled) r.AddSimulationBehaviour(behaviour);
        NetworkRunner.AddInstance(r);
        r.ProvideInput = true;
        r._updater.Initialize(r);
        r.SetInitializationDone(init);
        r.Connect(NetAddress.LocalhostIPv4(Target.Value.Port), null, Target.Value.Id);
    }
}

[HarmonyPatch(typeof(NetworkRunner))]
internal static class LocalRunner
{
    private static bool Ours(NetworkRunner instance) => LocalGame.Runner?.Pointer == instance.Pointer;

    [HarmonyPrefix, HarmonyPatch(nameof(NetworkRunner.LoadScene), new[] { typeof(SceneRef), typeof(LoadSceneParameters), typeof(bool) })]
    private static bool Load(NetworkRunner __instance, SceneRef __0, LoadSceneParameters __1, bool __2, ref NetworkSceneAsyncOp __result)
    {
        if (!Ours(__instance) || LocalGame.Slot != 1 || __instance.IsShutdown) return true;
        Logbook.Msg($"Loading scene {__0.AsIndex}");
        if (!__instance.TryGetSceneInfo(out var info, false)) return true;
        int index = info.AddSceneRef(__0, __1.loadSceneMode, __1.localPhysicsMode, __2);
        if (index != 0) return true;
        __instance._sceneInfoSnapshot = info;
        __instance.ConsumeInitialSceneInfo(true);
        __instance._sceneInfoChangeSource = NetworkSceneInfoChangeSource.None;
        __result = __instance.ValidateSceneOp(__instance.SceneManager.LoadScene(__0, info._sceneMeta0));
        return false;
    }

    [HarmonyPrefix, HarmonyPatch("get_IsSceneAuthority")]
    private static bool SceneAuthority(NetworkRunner __instance, ref bool __result) => Master(__instance, ref __result);

    [HarmonyPrefix, HarmonyPatch("Fusion_Simulation_ICallbacks_get_IsSharedModeMasterClient")]
    private static bool SimulationMaster(NetworkRunner __instance, ref bool __result) => Master(__instance, ref __result);

    [HarmonyPrefix, HarmonyPatch(nameof(NetworkRunner.RegisterSceneObjects))]
    private static bool SceneObjects(NetworkRunner __instance, SceneRef __0,
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<NetworkObject> __1, NetworkSceneLoadId __2, ref int __result)
    {
        if (!Ours(__instance) || LocalGame.Slot != 1) return true;
        var objects = __1.Where(obj => !obj.IsValid).ToArray();
        Logbook.Msg($"Registering {objects.Length} scene objects");
        for (int i = 0; i < objects.Length; i++)
            objects[i].NetworkTypeId = NetworkObjectTypeId.FromSceneRefAndObjectIndex(__0, i, __2);
        __instance.Attach(objects, new Il2CppSystem.Nullable<PlayerRef>(), true, new Il2CppSystem.Nullable<bool>());
        __result = objects.Length;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch("Fusion_Simulation_ICallbacks_OnClientStart")]
    private static bool Started(NetworkRunner __instance)
    {
        if (!Ours(__instance)) return true;
        Logbook.Msg($"Starting local scene with {__instance._sceneInfoInitial.SceneCount} scenes");
        __instance.ConsumeInitialSceneInfo(LocalGame.Slot == 1);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(nameof(NetworkRunner.StartGame))]
    private static bool Start(NetworkRunner __instance, StartGameArgs __0, ref Il2CppSystem.Threading.Tasks.Task<StartGameResult> __result)
    {
        if (LocalGame.Target == null || __0.GameMode != GameMode.Single) return true;
        Logbook.Msg($"Local runner starting in lobby {FSStateMachine.LOBBY_SCENE_INDEX}");
        LocalGame.Runner = __instance;
        LocalGame.Pending = new();
        __result = LocalGame.Pending.Task;
        try { LocalGame.InitializeLocal(__instance, __0); }
        catch (Exception e)
        {
            Logbook.Error(e);
            LocalGame.Pending.TrySetResult(new StartGameResult(ShutdownReason.Error, e.Message, null));
            LocalGame.Pending = null;
        }
        LocalGame.Target = null;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch("Fusion_Simulation_ICallbacks_get_LocalPlayerRef")]
    private static bool Player(NetworkRunner __instance, ref PlayerRef __result)
    {
        if (!Ours(__instance)) return true;
        __result = PlayerRef.FromIndex(LocalGame.Slot);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch("get_IsSharedModeMasterClient")]
    private static bool Master(NetworkRunner __instance, ref bool __result)
    {
        if (!Ours(__instance)) return true;
        __result = LocalGame.Slot == 1;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(nameof(NetworkRunner.GetMasterClient))]
    private static bool MasterPlayer(NetworkRunner __instance, ref PlayerRef __result)
    {
        if (!Ours(__instance)) return true;
        __result = PlayerRef.FromIndex(1);
        return false;
    }
}
