using SkyCareer.Application.Logging;
using SkyCareer.Domain;
using SkyCareer.Domain.World;
using SkyCareer.Sim;

namespace SkyCareer.Application;

/// <summary>What <see cref="SearchSceneService"/> needs from the app's flight monitor.</summary>
public interface ISearchSceneHost
{
    /// <summary>Null without a live connection (replay, simulator closed).</summary>
    ISimObjectSpawner? Spawner { get; }
    Telemetry? Latest { get; }
    Guid? ContractId { get; }
    (SearchArea Area, SearchProgress Progress, double RescueShare)? SearchStatus { get; }
    /// <summary>Moves the target of the current search; false when it was sighted already.</summary>
    bool MoveSearchTarget(GeoPosition position);
}

/// <summary>
/// Shows the target of the tracked search-and-rescue job in the simulator: creates it when the aircraft gets near, looks
/// after it and removes it when the flight ends. Nothing of this reaches the pilot's event log, which would give away that
/// the target is close.
/// </summary>
public sealed class SearchSceneService(CareerService career, ISearchSceneHost host, TimeSpan? settle = null)
{
    /// <summary>Distance at which the target is created: early enough to never pop up in sight, late enough for detailed terrain.</summary>
    public static double SpawnNm(SearchArea area) => Math.Max(4, 2 * area.SightingNm);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);

    private SearchScene? _scene;
    private Guid? _job;
    private ISimObjectSpawner? _spawner;
    private DateTimeOffset _lastCheck;
    private bool _peopleRemoved;

    /// <summary>The simulator couldn't show anything of the current target; the search counts by position all the same.</summary>
    public bool TargetMissing { get; private set; }

    /// <summary>Call about once a second, never twice at a time.</summary>
    public async Task TickAsync()
    {
        try
        {
            if (_job is not null && (host.ContractId != _job || host.SearchStatus is null || !ReferenceEquals(host.Spawner, _spawner))) await ClearAsync().ConfigureAwait(false);
            if (host is not { ContractId: { } job, SearchStatus: { } search, Spawner: { } spawner, Latest: { } now }) return;

            bool near = now.Position.DistanceNmTo(search.Area.Target) <= SpawnNm(search.Area);
            if (_job is null)
            {
                // On the ground only after an app restart next to the target.
                if (near && (!now.OnGround || search.Progress.Found)) await CreateAsync(job, search.Area, search.Progress, spawner).ConfigureAwait(false);
                return;
            }
            if (_scene is null) return;
            if (search.Progress.Rescued && !_peopleRemoved)
            {
                _peopleRemoved = true;
                await _scene.RemovePeopleAsync().ConfigureAwait(false);
            }
            if (near && now.Timestamp - _lastCheck >= CheckInterval)
            {
                _lastCheck = now.Timestamp;
                await _scene.CheckAsync(now.Position).ConfigureAwait(false);
                TargetMissing = !_scene.Visible;
            }
        }
        catch (Exception ex)
        {
            // The job goes on without a visible target.
            AppLog.Warn("Search", $"Could not update the search target in MSFS: {ex.Message}", ex);
        }
    }

    private async Task CreateAsync(Guid job, SearchArea area, SearchProgress progress, ISimObjectSpawner spawner)
    {
        (_job, _spawner, _peopleRemoved, _lastCheck) = (job, spawner, progress.Rescued, host.Latest!.Timestamp);
        if (career.Content.SearchTargets.FirstOrDefault(t => t.Id == area.TargetId) is not { } target)
        {
            AppLog.Warn("Search", $"Search target '{area.TargetId}' is no longer in the content; nothing to show");
            TargetMissing = true;
            return;
        }
        SearchScene Scene() => new(spawner, target, area, StableHash.Of(job), settle, withPeople: !progress.Rescued);
        bool Gone() => host.ContractId != job || !ReferenceEquals(host.Spawner, spawner);

        _scene = Scene();
        await _scene.PlaceAsync(mayMove: !progress.Found, Gone).ConfigureAwait(false);
        if (_scene.Area.Target != area.Target && !Gone())
        {
            if (host.MoveSearchTarget(_scene.Area.Target))
            {
                try { await career.MoveSearchTargetAsync(job, _scene.Area.Target).ConfigureAwait(false); }
                catch (CareerException ex) { AppLog.Warn("Search", $"Moved target not stored: {ex.Message}"); }
            }
            else
            {
                // Sighted at its first place in the meantime: that is where it has to be.
                await _scene.ClearAsync().ConfigureAwait(false);
                _scene = Scene();
                await _scene.PlaceAsync(mayMove: false, Gone).ConfigureAwait(false);
            }
        }
        TargetMissing = !_scene.Visible;
    }

    private async Task ClearAsync()
    {
        var scene = _scene;
        (_scene, _job, _spawner, TargetMissing) = (null, null, null, false);
        if (scene is null) return;
        await scene.ClearAsync().ConfigureAwait(false);
        AppLog.Info("Search", "Search target removed from MSFS");
    }
}
