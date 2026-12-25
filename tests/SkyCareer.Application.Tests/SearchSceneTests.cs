using SkyCareer.Domain;
using SkyCareer.Domain.World;
using SkyCareer.Missions;
using SkyCareer.Sim;

namespace SkyCareer.Application.Tests;

public class SearchSceneTests
{
    private static readonly GeoPosition Center = new(50.4, 8.6), Spot = new(50.42, 8.62);
    private static readonly SearchArea Area = new("hikers", Center, 4, Spot, 0.15, 3, RescueMethod.Landing);

    private static readonly SearchTarget Hikers = new()
    {
        Id = "hikers", Name = "Hikers", SightingNm = 0.15, MinRadiusNm = 2, MaxRadiusNm = 4, People = new CountRange(1, 4),
        Objects = [new SearchObject { Titles = ["CarA", "CarB"] }, new SearchObject { Titles = ["Man", "Woman"], PerPerson = true, DistanceM = 12 }]
    };

    private static readonly SearchTarget Boat = Hikers with { Id = "boat", Surface = SearchSurface.Sea, People = null, Objects = [new SearchObject { Titles = ["Boat01"] }] };

    /// <summary>A world with lakes: objects keep their place unless a test moves them.</summary>
    internal sealed class FakeSim : ISimObjectSpawner
    {
        private readonly Dictionary<uint, SpawnedObject> _objects = [];
        private uint _next = 100;
        public HashSet<string> Unknown { get; } = [];
        public Func<GeoPosition, bool> Water { get; set; } = _ => false;
        public Dictionary<uint, SimObjectState> Override { get; } = [];
        public List<uint> Frozen { get; } = [];
        public List<string> Tried { get; } = [];
        public IReadOnlyList<SpawnedObject> Spawned => [.. _objects.Values];
        public IEnumerable<string> Titles => _objects.Values.Select(o => o.Title);
        public void Drop(uint id) => _objects.Remove(id);

        public Task<IReadOnlyList<SimObjectTitle>> ListObjectsAsync(SimObjectKind kind, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<SpawnedObject> SpawnAsync(string title, SimObjectPlacement placement, string livery = "", CancellationToken ct = default)
        {
            Tried.Add(title);
            if (Unknown.Contains(title)) throw new InvalidOperationException("CREATE_OBJECT_FAILED");
            var o = new SpawnedObject(_next++, title, placement);
            _objects[o.Id] = o;
            return Task.FromResult(o);
        }

        public Task<SimObjectState> ReadObjectAsync(uint id, CancellationToken ct = default)
        {
            if (!_objects.TryGetValue(id, out var o)) throw new InvalidOperationException("UNRECOGNIZED_ID");
            return Task.FromResult(Override.GetValueOrDefault(id)
                ?? new SimObjectState(o.Placement.Position, 600) { GroundAltitudeFt = 600, SurfaceType = Water(o.Placement.Position) ? SearchScene.WaterSurface : 1 });
        }

        public Task FreezeAsync(uint id, CancellationToken ct = default) { Frozen.Add(id); return Task.CompletedTask; }

        public Task RemoveAsync(uint id, CancellationToken ct = default)
        {
            if (!_objects.Remove(id)) throw new InvalidOperationException("UNRECOGNIZED_ID");
            return Task.CompletedTask;
        }
    }

    private static readonly GeoPosition FarAway = Spot.Toward(180, 2);

    private static SearchScene Scene(FakeSim sim, SearchTarget? target = null, SearchArea? area = null, int seed = 7) => new(sim, target ?? Hikers, area ?? Area, seed, TimeSpan.Zero);

    [Fact]
    public async Task People_stand_around_the_vehicle_which_is_held_in_place()
    {
        var sim = new FakeSim();
        await Scene(sim).PlaceAsync(mayMove: true);
        var car = Assert.Single(sim.Spawned, o => o.Title.StartsWith("Car"));
        Assert.Equal(car.Id, Assert.Single(sim.Frozen));
        var people = sim.Spawned.Where(o => o != car).ToList();
        Assert.Equal(3, people.Count);
        Assert.All(people, p => Assert.InRange(p.Placement.Position.DistanceNmTo(Spot) * 1852, 11, 17));
        Assert.All(people, p => Assert.All(people.Where(q => q != p), q => Assert.True(p.Placement.Position.DistanceNmTo(q.Placement.Position) * 1852 > 2)));

        // The same job looks the same after an app restart.
        var again = new FakeSim();
        await Scene(again).PlaceAsync(mayMove: false);
        Assert.Equal(sim.Spawned.Select(o => (o.Title, o.Placement)), again.Spawned.Select(o => (o.Title, o.Placement)));
    }

    [Fact]
    public async Task A_target_in_a_lake_moves_to_dry_land_and_a_boat_on_an_islet_to_the_water()
    {
        var sim = new FakeSim { Water = p => p.DistanceNmTo(Spot) < 0.3 };
        var scene = Scene(sim);
        await scene.PlaceAsync(mayMove: true);
        Assert.InRange(scene.Area.Target.DistanceNmTo(Spot), 0.45, 0.55);
        Assert.Equal(4, sim.Spawned.Count);
        Assert.All(sim.Spawned, o => Assert.False(sim.Water(o.Placement.Position)));

        var sea = new FakeSim { Water = p => p.DistanceNmTo(Spot) > 0.1 };
        var boat = Scene(sea, Boat, Area with { People = 0 });
        await boat.PlaceAsync(mayMove: true);
        Assert.InRange(boat.Area.Target.DistanceNmTo(Spot), 0.15, 0.25);
        Assert.Single(sea.Spawned);

        // Nothing suitable around: it stays where the job has it.
        var lake = new FakeSim { Water = _ => true };
        var stuck = Scene(lake);
        await stuck.PlaceAsync(mayMove: true);
        Assert.Equal(Spot, stuck.Area.Target);
        Assert.Equal(4, lake.Spawned.Count);
    }

    [Fact]
    public async Task Alternative_titles_stand_in_and_a_simulator_without_any_shows_nothing()
    {
        var sim = new FakeSim { Unknown = { "CarA", "Man" } };
        await Scene(sim).PlaceAsync(mayMove: true);
        Assert.Equal(["CarB", "Woman", "Woman", "Woman"], sim.Titles.Order());

        var none = new FakeSim { Unknown = { "CarA", "CarB", "Man", "Woman" } };
        var scene = Scene(none);
        await scene.PlaceAsync(mayMove: true);
        Assert.False(scene.Visible);
        // It isn't asked for them forever.
        for (int i = 0; i < 50; i++) await scene.CheckAsync(FarAway);
        int tried = none.Tried.Count;
        await scene.CheckAsync(FarAway);
        Assert.Equal(tried, none.Tried.Count);
    }

    [Fact]
    public async Task Objects_that_vanished_rolled_away_or_float_are_placed_anew_but_never_next_to_the_aircraft()
    {
        var sim = new FakeSim();
        var scene = Scene(sim);
        await scene.PlaceAsync(mayMove: true);
        var before = sim.Spawned.ToList();
        await scene.CheckAsync(FarAway);
        Assert.Equal(before, sim.Spawned);

        sim.Drop(before[1].Id);
        sim.Override[before[0].Id] = new SimObjectState(before[0].Placement.Position.Toward(90, 0.02), 600) { GroundAltitudeFt = 600 };
        sim.Override[before[2].Id] = new SimObjectState(before[2].Placement.Position, 640) { GroundAltitudeFt = 600 };
        await scene.CheckAsync(Spot);   // the helicopter stands there
        Assert.Equal(3, sim.Spawned.Count);
        await scene.CheckAsync(FarAway);
        Assert.Equal(before.Select(o => o.Placement).OrderBy(p => p.HeadingTrueDeg), sim.Spawned.Select(o => o.Placement).OrderBy(p => p.HeadingTrueDeg));
        Assert.Equal(before[3].Id, Assert.Single(sim.Spawned, o => before.Any(b => b.Id == o.Id)).Id);
    }
}
