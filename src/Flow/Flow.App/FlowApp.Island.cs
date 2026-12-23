using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// 섬을 띄울 모니터 › 모든 모니터: the main island stays where it is; a copy on every other monitor
// (not on one with a full-screen game). They show the same thing and move together.
internal sealed partial class FlowApp
{
    readonly List<IslandSurface> _islandCopies = [];
    int _islandCopyFailures;

    /// <param name="main">The main island's monitor while the persistent island is shown, else null (no copies).</param>
    void ArrangeIslandCopies(Screen? main)
    {
        _islandCopies.RemoveAll(c => c.IsClosed);
        // A low-memory PC or a broken browser engine: only the main island.
        var targets = main != null && S.IslandAll && !_budget.Constrained && _islandCopyFailures < 3
            ? Screens.All().Where(s => s.Id != main.Id && !Reserved(s)).ToList()
            : [];
        // Keep each copy on the monitor it is already on, so nothing jumps between monitors.
        var free = _islandCopies.Where(c => c.Display is not { } d || !targets.Any(t => t.Id == d.Id) || !c.IsShown).ToList();
        foreach (var target in targets)
        {
            var copy = _islandCopies.FirstOrDefault(c => c.IsShown && c.Display?.Id == target.Id && !free.Contains(c));
            if (copy == null)
            {
                copy = free.FirstOrDefault();
                if (copy != null) free.Remove(copy);
                else
                {
                    try { copy = new IslandSurface(this) { Copy = true }; _islandCopies.Add(copy); }
                    catch (Exception ex) { _islandCopyFailures++; Log.Write($"island copy failed: {ex.Message}"); break; }
                }
            }
            copy.SetPersistent(true, target);
        }
        foreach (var spare in free)
        {
            if (spare.Persistent) spare.SetPersistent(false, spare.Display ?? main ?? Screens.Roles().Work);
            if (spare.IsShown) spare.HideNow();
        }
    }

    /// <summary>A flyout on the main island shows on the copies too.</summary>
    void FlashCopies(object message)
    {
        foreach (var copy in _islandCopies)
            if (copy is { IsShown: true, Persistent: true, Display: { } on } && !Reserved(on)) copy.Flash(message, on);
    }

    /// <summary>An island was dragged: the others take the same spot; settings show the monitor it is on now.</summary>
    public void IslandMoved(IslandSurface moved)
    {
        foreach (var island in _islandCopies.Append(_island))
            if (island != null && island != moved) island.Replace();
        if (_settings is { IsShown: true } settings) PushSettings(settings, withPearStatus: false);
    }

    void ReleaseIslandCopies(Func<WebSurface, bool> idle)
    {
        for (var i = _islandCopies.Count - 1; i >= 0; i--)
            if (idle(_islandCopies[i])) { _islandCopies[i].Close(); _islandCopies.RemoveAt(i); }
    }
}
