using FS.Build;
using FS.Build.SceneSelect;
using Fusion;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace BuildTogether;

// Only invoked by the isolated two-process test. The control files carry assertions,
// never Fusion packets or the position to which the guest moves the test object.
internal sealed class GameTest
{
    private readonly string folder;
    private readonly int slot;
    // Steam routes messages to self inside one process. Exercise either live role there.
    private readonly bool steamAtGuest = Environment.GetEnvironmentVariable("DWTB_GUEST_PEER") == "1";
    private PeerSession session;
    private SteamLink other;
    private SharedRoom room;
    private float levelSince;
    private int phase;
    private float next;
    private Vector3 original;
    private uint itemId;
    private float nextRequest;

    public GameTest(string folder, int slot)
    {
        this.folder = folder;
        this.slot = slot;
        if (slot is not (1 or 2)) throw new ArgumentException("Invalid local slot");
    }

    private string FileName(string name) => Path.Combine(folder, name);
    private void Mark(string name, string value)
    {
        var path = FileName(name);
        File.WriteAllText(path + ".tmp", value);
        File.Move(path + ".tmp", path);
    }

    public void Dispose()
    {
        session?.Dispose();
        other?.Dispose();
        room?.Dispose();
    }

    public void Update()
    {
        if (File.Exists(FileName("stop"))) { Application.Quit(); return; }
        if (phase < 0) return;
        try
        {
            var now = Time.realtimeSinceStartup;
            session?.Update(now);
            room?.Tick();
            other?.Pump(now);
            if (session == null) LocalGame.Update();
            if (now < next) return;
            next = now + (phase is 3 or 4 ? 0.04f : 0.15f);
            if (phase == 0)
            {
                Application.runInBackground = true;
                Application.targetFrameRate = 60;
                AudioListener.volume = 0;
                next = now + 3;
                phase++;
                return;
            }
            if (phase == 1) { Start(); return; }
            var runner = LocalGame.Runner;
            if (!runner || runner.Simulation == null || !runner.IsConnectedToServer || runner.IsSceneManagerBusy) return;
            var active = SceneManager.GetActiveScene().name;
            if (runner.LocalPlayer.AsIndex != slot || runner.IsSharedModeMasterClient != (slot == 1))
                throw new InvalidOperationException("Incorrect player mapping");
            if (!runner.Simulation.PlayerValid(PlayerRef.FromIndex(3 - slot))) return;
            var players = Object.FindObjectsOfType<PlayerMovementController>();
            if (players.Length != 2 || players.Any(p => !p || !p.NetworkObject || !p.NetworkObject.IsValid) ||
                players.Select(p => p.NetworkObject.StateAuthority.AsIndex).Distinct().Count() != 2) return;
            if (phase == 4 && slot == 2 && File.Exists(FileName("observed"))) phase++;
            if (active == "Lobby" && runner.Tick.Raw > 150) TestLobby(runner);
            if (phase == 5 && active.StartsWith("LVL_") && runner.GetAllNetworkObjects().Count > 100)
            {
                var pickups = Object.FindObjectsOfType<Pickupable>();
                if (pickups.Length == 0) return;
                if (levelSince == 0) levelSince = now;
                if (now - levelSince < 10) return;
                Logbook.Msg($"Level {active}, players={players.Length}, pickups={pickups.Length}, tick={runner.Tick.Raw}");
                if (session != null)
                {
                    Logbook.Msg($"Steam guest packets, slot {slot}: received={session.Received} other={other.PacketsReceived}");
                    if (!session.Playing || session.Received < 20 || other.PacketsReceived < 20) throw new IOException("No Steam traffic");
                }
                Mark($"{slot}.ok", active);
                phase++;
            }
        }
        catch (Exception e)
        {
            Logbook.Error(e);
            phase = -1;
            Mark($"{slot}.error", e.ToString());
        }
    }

    private void Start()
    {
        if (session != null)
        {
            if (!session.Ready || !other.Ready) return;
            if (slot == 1) Mark("proxy", other.GuestTarget.Encode());
            phase++;
            return;
        }
        var menu = Object.FindObjectOfType<MainMenuScreen>();
        if (!menu || !menu.isActiveAndEnabled) return;
        Mod.EnableNetworking();
        if (steamAtGuest && slot == 1)
        {
            room ??= new SharedRoom();
            room.Tick();
            Mark("server", room.GetSlot(2).Encode());
            phase++;
            LocalGame.Begin(menu, 1, room.GetSlot(1));
            return;
        }
        if (slot == 1 || steamAtGuest)
        {
            if (steamAtGuest && !File.Exists(FileName("server"))) return;
            new Menu().Refresh();
            var user = SteamUser.GetSteamID().m_SteamID;
            session = new PeerSession(user, slot == 1, Time.realtimeSinceStartup);
            other = new SteamLink(user, steamAtGuest ? Endpoint.Parse(File.ReadAllText(FileName("server"))) : null);
            return;
        }
        if (!File.Exists(FileName("proxy"))) return;
        var target = Endpoint.Parse(File.ReadAllText(FileName("proxy")));
        phase++;
        LocalGame.Begin(menu, slot, target);
    }

    private void TestLobby(NetworkRunner runner)
    {
        if (phase > 4) return;
        if (phase == 2)
        {
            if (slot == 1)
            {
                var beam = Object.FindObjectsOfType<Pickupable>()
                    .Where(p => p.name.Contains("WoodBeamA") && p.NetworkObject.HasStateAuthority && !p.IsPinned)
                    .OrderByDescending(p => p.transform.position.y).First();
                itemId = beam.NetworkObject.Id.Raw;
                original = beam.transform.position;
                Logbook.Msg($"Test item {itemId} {beam.name} flags={beam.NetworkObject.Flags} at {original}");
                Mark("item", itemId.ToString());
                if (!beam.NetworkObject.Flags.HasFlag(NetworkObjectFlags.AllowStateAuthorityOverride)) beam.NetworkObject.ReleaseStateAuthority();
            }
            else
            {
                if (!File.Exists(FileName("item"))) return;
                itemId = uint.Parse(File.ReadAllText(FileName("item")));
            }
            phase++;
        }
        var obj = runner.FindObject(new NetworkId(itemId));
        if (!obj || !obj.IsValid) return;
        if (slot == 2 && !obj.HasStateAuthority)
        {
            if (Time.realtimeSinceStartup >= nextRequest)
            {
                obj.RequestStateAuthority();
                nextRequest = Time.realtimeSinceStartup + 0.2f;
            }
            return;
        }
        if (phase == 3)
        {
            if (obj.StateAuthority.AsIndex != 2) return;
            Logbook.Msg($"Slot {slot} confirms guest authority on {itemId}");
            if (slot == 1) Mark("authority", itemId.ToString());
            if (slot == 2)
            {
                original = obj.transform.position;
                Logbook.Msg($"Guest lifting beam at {original}");
            }
            phase++;
        }
        if (phase == 4)
        {
            if (slot == 1)
            {
                var delta = obj.transform.position.y - original.y;
                if (delta < 1.0f) return;
                Logbook.Msg($"Host saw guest move {itemId}, delta Y={delta:F2}");
                Mark("observed", itemId.ToString());
                Object.FindObjectOfType<JobSelectInteractable>().BeginLoadSceneHost();
            }
            else
            {
                if (!File.Exists(FileName("authority"))) return;
                var item = obj.GetComponent<Pickupable>();
                item.ApplyWorldPoseTeleport(original + new Vector3(0, 1.75f, 0), item.GetRigidBody.rotation);
                return;
            }
            phase++;
        }
    }
}
