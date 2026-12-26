using FS.Build;
using Fusion;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BuildTogether;

internal sealed class PeerSession : IDisposable
{
    private readonly ulong friend;
    private readonly SharedRoom room;
    private readonly int slot;
    private readonly bool previousBackground = Application.runInBackground;
    private float deadline;
    private float nextStats;
    private SteamLink link;
    private bool joining, disposed;
    public bool Playing { get; private set; }
    public string Network { get; private set; } = "Steam";
    public string Status { get; private set; } = "Starting local room...";
    internal int Received => link?.PacketsReceived ?? 0;
    internal bool Ready => link?.Ready == true;

    public PeerSession(ulong friend, bool host, float now)
    {
        Mod.EnableNetworking();
        this.friend = friend;
        slot = host ? 1 : 2;
        deadline = now + 90;
        if (host) room = new SharedRoom();
        Application.runInBackground = true;
        Logbook.Msg($"Private Steam room, slot {slot}");
    }

    public void Update(float now)
    {
        if (!Playing && now > deadline) throw new TimeoutException(joining ?
            "Lobby timeout. Restart both copies." : "Timeout. Check that your friend chose the other role.");
        room?.Tick();
        link ??= new SteamLink(friend, room?.GetSlot(2));
        link.Pump(now);
        if (now >= nextStats)
        {
            nextStats = now + 2;
            try { Network = link.Describe(); }
            catch (Exception e)
            {
                nextStats = float.PositiveInfinity;
                Logbook.Warning($"Steam diagnostics unavailable: {e.Message}");
            }
        }
        if (!link.Ready)
        {
            Status = $"Waiting for friend...  {Mathf.CeilToInt(deadline - now)} s   /   {Network}";
            return;
        }
        if (!joining)
        {
            var menu = Object.FindObjectOfType<MainMenuScreen>();
            if (!menu || !menu.isActiveAndEnabled) throw new IOException("Return to the main menu.");
            Logbook.Msg("Steam peer confirmed");
            joining = true;
            deadline = now + 90;
            Status = "Loading private lobby...";
            LocalGame.Begin(menu, slot, room?.GetSlot(1) ?? link.GuestTarget);
        }
        LocalGame.Update();
        var r = LocalGame.Runner;
        if (r is null) return;
        if (!r || r.IsShutdown) throw new IOException("Private room closed.");
        if (!Playing && LocalGame.Pending == null && r.IsConnectedToServer &&
            r.Simulation.PlayerValid(PlayerRef.FromIndex(3 - slot)))
        {
            Logbook.Msg($"Both players connected. Steam: {Network}");
            Playing = true;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Application.runInBackground = previousBackground;
        Logbook.Msg($"Steam room closed. {Network}, received {Received} packets");
        try { if (joining) LocalGame.End(); }
        catch (Exception e) { Logbook.Warning(e.Message); }
        try { link?.Dispose(); }
        catch (Exception e) { Logbook.Warning(e.Message); }
        finally { room?.Dispose(); }
    }
}
