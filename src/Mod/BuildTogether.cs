using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using FS.Build;
using Steamworks;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BuildTogether;

[BepInPlugin("dwtb.buildtogether", "Build Together", "0.2.0")]
[BepInProcess("Dumb Ways to Build.exe")]
public sealed class Mod : BasePlugin
{
    public override void Load()
    {
        Logbook.Out = Log;
        AddComponent<Driver>();
        Log.LogInfo("Build Together ready, press F8 in the main menu");
    }

    private static bool installed;
    internal static void EnableNetworking()
    {
        if (installed) return;
        int build = SteamApps.GetAppBuildId();
        if (build != 27396498)
            throw new IOException($"Unsupported Steam build {build}. Expected 27396498.");
        var patches = new Harmony("dwtb.buildtogether");
        try
        {
            patches.PatchAll(typeof(Mod).Assembly);
            installed = true;
            Logbook.Msg($"Private mode initialized on Steam build {build}");
        }
        catch
        {
            patches.UnpatchSelf();
            throw;
        }
    }
}

internal static class Logbook
{
    internal static ManualLogSource Out;
    internal static void Msg(string message) => Out.LogInfo(message);
    internal static void Warning(string message) => Out.LogWarning(message);
    internal static void Error(Exception e) => Out.LogError(e);
}

public sealed class Driver : MonoBehaviour
{
    public Driver(IntPtr pointer) : base(pointer) { }
    private Menu menu;
#if LAB
    private GameTest test;
#endif
    public void Start()
    {
        menu = new Menu();
#if LAB
        if (Environment.GetEnvironmentVariable("DWTB_PANEL_TEST") == "1")
        {
            AudioListener.volume = 0;
            Application.runInBackground = true;
            menu.Preview();
            return;
        }
        var lab = Environment.GetEnvironmentVariable("DWTB_LAB");
        if (!string.IsNullOrEmpty(lab))
        {
            test = new GameTest(lab, int.Parse(Environment.GetEnvironmentVariable("DWTB_SLOT") ?? "0"));
            menu.Preview();
        }
#endif
    }
    public void Update()
    {
#if LAB
        test?.Update();
#endif
        menu?.Update();
    }
    public void OnGUI()
    {
        if (menu == null) return;
        int depth = GUI.depth;
        try { menu.Draw(); }
        finally { GUI.depth = depth; }
    }
    public void OnApplicationQuit()
    {
#if LAB
        test?.Dispose();
#endif
        menu?.Dispose();
    }
}

internal sealed class Menu : IDisposable
{
    private const int PageSize = 6;
    private readonly record struct Friend(CSteamID Id, string Name, bool Online);
    private readonly List<Friend> friends = new();
    private MainMenuScreen screen;
    private float nextScan;
    private bool open, refresh;
    private int page;
    private string message = "";
    private PeerSession session;
    private Action click;
#if LAB
    private bool preview;
    internal void Preview() => preview = open = refresh = true;
#endif

    public void Update()
    {
        try
        {
            var now = Time.realtimeSinceStartup;
            if (session == null && now >= nextScan)
            {
                nextScan = now + 0.5f;
                screen = Object.FindObjectOfType<MainMenuScreen>();
            }
            var action = click;
            click = null;
            action?.Invoke();
            if (session != null)
            {
                session.Update(now);
                if (session.Playing) open = false;
                return;
            }
            if (open && refresh && screen && screen.isActiveAndEnabled) Refresh();
        }
        catch (Exception e)
        {
            Logbook.Warning(e.ToString());
            Stop(e.Message);
        }
    }

    private void Stop(string reason)
    {
        var previous = session;
        session = null;
        message = reason;
        open = true;
        previous?.Dispose();
    }

    internal void Refresh()
    {
        refresh = false;
        page = 0;
        friends.Clear();
        if (!SteamUser.BLoggedOn()) throw new IOException("Sign in to Steam and refresh.");
        var build = SteamApps.GetAppBuildId();
        if (build != 27396498) throw new IOException($"Unsupported game build {build}.");
        const EFriendFlags flags = EFriendFlags.k_EFriendFlagImmediate;
        int count = SteamFriends.GetFriendCount(flags);
        for (int i = 0; i < count; i++)
        {
            var id = SteamFriends.GetFriendByIndex(i, flags);
            var name = SteamFriends.GetFriendPersonaName(id) ?? "";
            var online = SteamFriends.GetFriendPersonaState(id) != EPersonaState.k_EPersonaStateOffline;
            name = name.Replace('<', '(').Replace('>', ')').Replace('\n', ' ').Replace('\r', ' ');
            friends.Add(new Friend(id, name.Length > 23 ? name[..22] + "…" : name, online));
        }
        friends.Sort((a, b) => a.Online != b.Online ? b.Online.CompareTo(a.Online) :
            StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        message = friends.Count == 0 ? "No friends found. Check Steam and refresh." : "";
    }

    private void Select(Friend peer, bool host)
    {
#if LAB
        if (Environment.GetEnvironmentVariable("DWTB_LAB") != null || Environment.GetEnvironmentVariable("DWTB_PANEL_TEST") == "1") return;
#endif
        if (!screen || !screen.isActiveAndEnabled) return;
        if (SteamFriends.GetFriendRelationship(peer.Id) != EFriendRelationship.k_EFriendRelationshipFriend)
            throw new IOException("Friend unavailable. Refresh the list.");
        session = new PeerSession(peer.Id.m_SteamID, host, Time.realtimeSinceStartup);
        message = (host ? "Host" : "Join") + "  /  " + peer.Name;
    }

    public void Draw()
    {
        if (session == null && (!screen || !screen.isActiveAndEnabled)) return;
        var key = Event.current;
        if (key == null) return;
        bool toggle = key.type == EventType.KeyDown && key.keyCode == KeyCode.F8;
        if (toggle) key.Use();
        float x = Mathf.Max(4, Screen.width - 432);
        GUI.depth = -10000;
        if (session?.Playing == true)
        {
            if (toggle) showStats = !showStats;
            if (showStats) GUI.Box(new Rect(x + 115, 14, 300, 36), "Build Together   /   " + session.Network);
            return;
        }
        if (session == null && (GUI.Button(new Rect(x + 223, 14, 192, 32), "Build Together   [F8]") || toggle))
        {
            open = !open;
            refresh = open;
        }
        if (!open) return;
        if (session != null)
        {
            GUI.Box(new Rect(x, 52, 416, 130), "Build Together   /   Steam P2P");
            GUI.Label(new Rect(x + 16, 78, 392, 25), message);
            GUI.Label(new Rect(x + 16, 100, 392, 25), session.Status);
            if (GUI.Button(new Rect(x + 16, 132, 384, 32), "Cancel")) click = () => Stop("Cancelled");
            return;
        }
        GUI.Box(new Rect(x, 52, 416, 365), "Build Together   /   Steam friends");
        GUI.Label(new Rect(x + 16, 82, 390, 25), "Pick each other. One hosts, the other joins.");
        for (int i = 0; i < PageSize && page * PageSize + i < friends.Count; i++)
        {
            var peer = friends[page * PageSize + i];
            float y = 112 + i * 35;
            GUI.Label(new Rect(x + 16, y + 4, 235, 25), (peer.Online ? "+  " : "-  ") + peer.Name);
            if (GUI.Button(new Rect(x + 252, y, 70, 30), "Host")) click = () => Select(peer, true);
            if (GUI.Button(new Rect(x + 330, y, 70, 30), "Join")) click = () => Select(peer, false);
        }
        int pages = Math.Max(1, (friends.Count + PageSize - 1) / PageSize);
        if (GUI.Button(new Rect(x + 16, 330, 48, 30), "<")) page = (page + pages - 1) % pages;
        GUI.Label(new Rect(x + 77, 335, 90, 25), $"{page + 1} / {pages}");
        if (GUI.Button(new Rect(x + 156, 330, 48, 30), ">")) page = (page + 1) % pages;
        if (GUI.Button(new Rect(x + 252, 330, 148, 30), "Refresh")) refresh = true;
        GUI.Label(new Rect(x + 16, 368, 389, 44), message);
#if LAB
        if (preview && !refresh)
        {
            Logbook.Msg("Steam friends panel rendered");
            preview = false;
            if (Environment.GetEnvironmentVariable("DWTB_PANEL_TEST") == "1") Application.Quit();
        }
#endif
    }

    private bool showStats;
    public void Dispose() => session?.Dispose();
}
