using SkyCareer.Application.Logging;
using SkyCareer.Domain;
using SkyCareer.Domain.World;
using SkyCareer.Missions;
using SkyCareer.Sim;

namespace SkyCareer.Application;

/// <summary>
/// The visible side of a search target: puts its objects into the simulator, keeps them where they belong and removes them
/// again. The same seed gives the same scene, so it looks the same after an app restart. Never needed for the job itself:
/// what the simulator refuses is logged and left out.
/// </summary>
public sealed class SearchScene
{
    /// <summary>SimConnect SURFACE TYPE of water.</summary>
    public const int WaterSurface = 2;
    /// <summary>Where else to try when the target would stand in a lake (or lie on an islet): rings around the original place.</summary>
    private static readonly double[] RingsNm = [0.2, 0.5];
    private const int RingSpots = 6;
    /// <summary>How far an object may be off before it is placed anew. Vehicles roll away; terrain loaded later changes the height.</summary>
    public const double MaxDriftM = 15, MaxDriftAtSeaM = 100, MaxHeightErrorFt = 10;
    /// <summary>Nothing is placed anew this close to the aircraft.</summary>
    private const double AircraftMarginNm = 0.05;
    /// <summary>Attempts per object, so one the simulator keeps dropping doesn't flicker forever.</summary>
    private const int MaxSpawns = 8;
    private const double MetersPerNm = 1852;

    private sealed record Item(IReadOnlyList<string> Titles, bool Person, double BearingDeg, double DistanceM, double HeadingDeg)
    {
        public uint? Id { get; set; }
        public SimObjectPlacement At { get; set; } = new(default);
        public int Spawns { get; set; }
    }

    private readonly ISimObjectSpawner _spawner;
    private readonly bool _sea;
    private readonly TimeSpan _settle;
    private readonly List<Item> _items;

    /// <param name="settle">How long a new object gets to settle on the surface before it is checked.</param>
    /// <param name="withPeople">False once the people were picked up.</param>
    public SearchScene(ISimObjectSpawner spawner, SearchTarget target, SearchArea area, int seed, TimeSpan? settle = null, bool withPeople = true)
    {
        _spawner = spawner;
        Area = area;
        _sea = target.Surface == SearchSurface.Sea;
        _settle = settle ?? TimeSpan.FromSeconds(1.5);
        _items = Plan(target, area.People, seed).Where(i => withPeople || !i.Person).ToList();
        Arrange();
    }

    /// <summary>The search area; its target moves when the original place doesn't suit.</summary>
    public SearchArea Area { get; private set; }
    /// <summary>Whether at least one of the objects is in the world.</summary>
    public bool Visible => _items.Any(i => i.Id is not null);

    private static IEnumerable<Item> Plan(SearchTarget target, int people, int seed)
    {
        double Angle(params object?[] parts) => (uint)StableHash.Of([seed, .. parts]) % 360;
        double side = Angle("side");
        for (int o = 0; o < target.Objects.Count; o++)
        {
            var def = target.Objects[o];
            for (int n = 0; n < (def.PerPerson ? people : 1); n++)
            {
                int first = (int)((uint)StableHash.Of(seed, "title", o, n) % (uint)def.Titles.Count);
                // People stand together on one side, a few meters apart and not in a perfect row.
                double bearing = Navigation.Normalize(side + (def.PerPerson ? n * 22 + Angle("spread", o, n) % 9 : 0));
                yield return new Item([.. def.Titles.Skip(first), .. def.Titles.Take(first)], def.PerPerson, bearing,
                    def.DistanceM + (def.PerPerson ? Angle("step", o, n) % 4 : 0), Angle("heading", o, n));
            }
        }
    }

    private void Arrange()
    {
        foreach (var i in _items)
            i.At = new SimObjectPlacement(Area.Target.Toward(i.BearingDeg, i.DistanceM / MetersPerNm), i.HeadingDeg);
    }

    /// <summary>
    /// Creates the objects. With <paramref name="mayMove"/> the first one tests the surface: the land map misses small lakes
    /// and islets, so the whole scene moves to the nearest suitable spot inside the circle. <paramref name="stop"/> aborts in between.
    /// </summary>
    public async Task PlaceAsync(bool mayMove, Func<bool>? stop = null, CancellationToken ct = default)
    {
        var lead = _items[0];
        var original = Area.Target;
        bool suits = !mayMove;
        foreach (var spot in mayMove ? Spots(original) : [])
        {
            if (stop?.Invoke() == true) break;
            Area = Area with { Target = spot };
            Arrange();
            if (!await SpawnAsync(lead, ct).ConfigureAwait(false)) break;
            var state = await SettledAsync(lead, ct).ConfigureAwait(false);
            // Not every object reports its surface; without an answer the land map has to do.
            suits = state?.SurfaceType is not { } surface || surface == WaterSurface == _sea;
            if (suits) break;
            AppLog.Info("Search", $"Target place {Navigation.Decimal(spot)} has surface {state!.SurfaceType}, trying another one");
            await RemoveAsync(lead, ct).ConfigureAwait(false);
            lead.Spawns = 0;
        }
        if (!suits && lead.Id is null)
        {
            Area = Area with { Target = original };
            Arrange();
        }
        foreach (var item in _items)
        {
            if (stop?.Invoke() == true) return;
            if (item.Id is null) await SpawnAsync(item, ct).ConfigureAwait(false);
        }
        AppLog.Info("Search", $"Target '{Area.TargetId}' placed at {Navigation.Decimal(Area.Target)}: {_items.Count(i => i.Id is not null)} of {_items.Count} objects"
            + (Area.Target == original ? "" : $", moved {original.DistanceNmTo(Area.Target):0.0} nm to a suitable surface"));
    }

    private IEnumerable<GeoPosition> Spots(GeoPosition original)
    {
        yield return original;
        foreach (double ring in RingsNm)
            for (int i = 0; i < RingSpots; i++)
            {
                var spot = original.Toward(i * 360.0 / RingSpots, ring);
                if (spot.DistanceNmTo(Area.Center) <= Area.RadiusNm) yield return spot;
            }
    }

    /// <summary>Replaces objects that the simulator dropped, that rolled away or that float above (or sit below) terrain loaded later.</summary>
    public async Task CheckAsync(GeoPosition aircraft, CancellationToken ct = default)
    {
        var known = _spawner.Spawned.Select(o => o.Id).ToHashSet();
        foreach (var item in _items)
        {
            if (item.Id is { } id)
            {
                if (known.Contains(id) && await FaultAsync(item, id, ct).ConfigureAwait(false) is null) continue;
                if (aircraft.DistanceNmTo(item.At.Position) < AircraftMarginNm) continue;
                await RemoveAsync(item, ct).ConfigureAwait(false);
            }
            if (item.Spawns < MaxSpawns && aircraft.DistanceNmTo(item.At.Position) >= AircraftMarginNm) await SpawnAsync(item, ct).ConfigureAwait(false);
        }
    }

    /// <summary>What is wrong with an object; null when it is fine or couldn't be read in time.</summary>
    private async Task<string?> FaultAsync(Item item, uint id, CancellationToken ct)
    {
        string? fault = null;
        try
        {
            var s = await _spawner.ReadObjectAsync(id, ct).ConfigureAwait(false);
            double moved = s.Position.DistanceNmTo(item.At.Position) * MetersPerNm;
            if (moved > (_sea ? MaxDriftAtSeaM : MaxDriftM)) fault = $"moved {moved:0} m";
            else if (!_sea && s.GroundAltitudeFt is { } ground && Math.Abs(s.AltitudeFt - ground) > MaxHeightErrorFt) fault = $"{s.AltitudeFt - ground:0} ft off the ground";
        }
        catch (InvalidOperationException ex)
        {
            fault = ex.Message;
        }
        catch (TimeoutException) { }
        if (fault is not null) AppLog.Info("Search", $"Object {id} ({item.Titles[0]}): {fault}");
        return fault;
    }

    /// <summary>The people are aboard: only the vehicle stays behind.</summary>
    public async Task RemovePeopleAsync(CancellationToken ct = default)
    {
        foreach (var item in _items.Where(i => i.Person)) await RemoveAsync(item, ct).ConfigureAwait(false);
        _items.RemoveAll(i => i.Person);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        foreach (var item in _items) await RemoveAsync(item, ct).ConfigureAwait(false);
    }

    /// <summary>Tries the alternative titles in turn; false when the simulator accepts none of them.</summary>
    private async Task<bool> SpawnAsync(Item item, CancellationToken ct)
    {
        item.Spawns++;
        foreach (var title in item.Titles)
        {
            try
            {
                item.Id = (await _spawner.SpawnAsync(title, item.At, ct: ct).ConfigureAwait(false)).Id;
                AppLog.Info("Search", $"Created '{title}' as object {item.Id}");
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                AppLog.Warn("Search", $"MSFS didn't create '{title}': {ex.Message}");
                continue;
            }
            // Vehicles don't hold their position by themselves.
            if (!_sea && !item.Person)
                try { await _spawner.FreezeAsync(item.Id.Value, ct).ConfigureAwait(false); }
                catch (InvalidOperationException ex) { AppLog.Warn("Search", $"'{title}' can't be held in place: {ex.Message}"); }
            return true;
        }
        return false;
    }

    private async Task<SimObjectState?> SettledAsync(Item item, CancellationToken ct)
    {
        await Task.Delay(_settle, ct).ConfigureAwait(false);
        try { return await _spawner.ReadObjectAsync(item.Id!.Value, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { return null; }
    }

    private async Task RemoveAsync(Item item, CancellationToken ct)
    {
        if (item.Id is not { } id) return;
        item.Id = null;
        // After a lost connection the simulator has removed it already, and the number may belong to something else.
        if (_spawner.Spawned.All(o => o.Id != id)) return;
        try { await _spawner.RemoveAsync(id, ct).ConfigureAwait(false); }
        catch (InvalidOperationException ex) { AppLog.Info("Search", $"Object {id} was gone already: {ex.Message}"); }
    }
}
