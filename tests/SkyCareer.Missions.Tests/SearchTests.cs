using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.World;
using SkyCareer.Missions.Generation;
using SkyCareer.Missions.Settlement;

namespace SkyCareer.Missions.Tests;

public class SearchTests
{
    private static readonly GameContent Content = ContentLoader.Load(FindContentRoot());
    private static readonly Airport Palermo = Field("LICJ", "Palermo", 38.1760, 13.0910, AirportSize.Large);
    private static readonly Airport Egelsbach = Field("EDFE", "Egelsbach", 49.9608, 8.6436, AirportSize.Small);
    private static readonly Airport Frankfurt = Field("EDDF", "Frankfurt", 50.0333, 8.5706, AirportSize.Large);

    private static string FindContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyCareer.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "content");
    }

    private static Airport Field(string ident, string name, double lat, double lon, AirportSize size) =>
        new(ident, name, new GeoPosition(lat, lon), size, 1400, [RunwaySurface.Paved]);

    private static MissionType Type(string id) => Content.MissionTypes.Single(t => t.Id == id);
    private static AircraftProfile Plane(string id) => Content.Aircraft.Single(a => a.Id == id);

    private static MissionOffer? Offer(string type, string aircraft, Airport origin, int seed, MissionSearch? search = null) =>
        new SearchMissionGenerator().TryGenerate(new GenerationContext(Type(type), Plane(aircraft), origin, [Palermo, Egelsbach, Frankfurt],
            DateTimeOffset.UnixEpoch, new Random(seed)) { SearchTargets = Content.SearchTargets, Search = search ?? MissionSearch.Any });

    private static List<MissionOffer> Offers(string type, string aircraft, Airport origin, int seeds = 80) =>
        Enumerable.Range(0, seeds).Select(i => Offer(type, aircraft, origin, i)).OfType<MissionOffer>().ToList();

    [Theory]
    [InlineData("sar_land", "c172", true)]
    [InlineData("sar_land", "h145", true)]
    [InlineData("sar_land", "kingair350", true)]
    [InlineData("sar_sea", "h145", true)]
    [InlineData("sar_sea", "c208b", true)]
    [InlineData("sar_sea", "cj4", false)]
    [InlineData("sar_land", "a20n", false)]
    [InlineData("sar_land", "a400m", false)]
    public void Propeller_aircraft_and_helicopters_fly_searches(string type, string aircraft, bool eligible) =>
        Assert.Equal(eligible, RequirementEvaluator.Evaluate(Type(type), Plane(aircraft)).Eligible);

    [Fact]
    public void Searches_are_offered_on_the_market()
    {
        Assert.All(["sar_land", "sar_sea"], id => Assert.Contains(RequirementEvaluator.AvailableFor(Content.MissionTypes, Plane("h145")), t => t.Id == id));
    }

    private static SettlementResult Settle(SearchProgress? search, int people = 2, bool crashed = false, bool home = true, bool late = false)
    {
        var area = new SearchArea("stranded_car", Egelsbach.Position.Toward(90, 20), 5, Egelsbach.Position.Toward(90, 22), 0.8, people, RescueMethod.Landing);
        var contract = new MissionContract
        {
            MissionTypeId = "sar_land", Origin = "EDFE", Destination = "EDFE", DistanceNm = 90, Payout = 4000m, Search = area.Serialize(),
            Deadline = new DateTime(2026, 12, 17, late ? 10 : 18, 0, 0, DateTimeKind.Utc)
        };
        var heli = Plane("h145");
        return FlightSettlement.Settle(new SettlementInput(Type("sar_land"), contract, heli,
            new FleetAircraft { ProfileId = heli.Id, Registration = "D-HSAR", Location = "EDFE", Ownership = Ownership.Owned },
            Egelsbach, Egelsbach, home ? null : Frankfurt,
            new FlightResult
            {
                BlockTime = TimeSpan.FromMinutes(70), AirTime = TimeSpan.FromMinutes(65), TouchdownFpm = -100, Parked = !crashed, Crashed = crashed,
                FinalPosition = home ? Egelsbach.Position : Frankfurt.Position, Search = search
            },
            new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc), new EconomyTables()));
    }

    private static decimal Earned(SettlementResult s) => s.Lines.Where(l => l.Category is LedgerCategory.MissionRevenue or LedgerCategory.Bonus or LedgerCategory.Penalty).Sum(l => l.Amount);

    [Fact]
    public void Pay_and_reputation_follow_the_result_of_the_search()
    {
        var nothing = Settle(new SearchProgress());
        var reached = Settle(new SearchProgress(true));
        var half = Settle(new SearchProgress(true, 0.5));
        var found = Settle(new SearchProgress(true, 0.3, true));
        var rescued = Settle(new SearchProgress(true, 0.3, true, true));
        Assert.Equal(new decimal[] { 0, 800, 1600, 4000, 5200 }, new[] { nothing, reached, half, found, rescued }.Select(Earned));
        Assert.Equal(1200m, Assert.Single(rescued.Lines, l => l.Category == LedgerCategory.Bonus).Amount);
        Assert.DoesNotContain(nothing.Lines, l => l.Amount == 0);

        Assert.Equal(FlightSettlement.NotSearchedReputation, nothing.ReputationChange);
        Assert.Equal(reached.ReputationChange + 2, found.ReputationChange);
        Assert.Equal(reached.ReputationChange + 4, rescued.ReputationChange);
        // An unsuccessful search reveals where they were.
        Assert.Contains(half.Notes, n => n.StartsWith("Target not found: 50"));
        Assert.Equal(4000m, Earned(Settle(null)));
    }

    [Fact]
    public void Deductions_follow_what_the_search_earned_and_the_flight_still_has_to_come_home()
    {
        Assert.Equal(1200m, Earned(Settle(new SearchProgress(true, 0.5), late: true)));      // 1,600 less a quarter
        Assert.Equal(0m, Earned(Settle(new SearchProgress(true, 1, true), home: false)));
        Assert.Equal(-800m, Earned(Settle(new SearchProgress(true, 1, true), crashed: true)));
    }

    [Theory]
    [InlineData("sar_land", "h145")]
    [InlineData("sar_land", "c172")]
    [InlineData("sar_sea", "h145")]
    [InlineData("sar_sea", "kingair350")]
    public void The_target_hides_inside_a_circle_the_aircraft_can_search(string typeId, string aircraftId)
    {
        var origin = typeId == "sar_sea" ? Palermo : Egelsbach;
        bool land = typeId == "sar_land";
        var aircraft = Plane(aircraftId);
        var type = Type(typeId);
        var offers = Offers(typeId, aircraftId, origin);
        Assert.True(offers.Count > 60, $"only {offers.Count} offers");
        Assert.All(offers, o =>
        {
            var area = o.SearchArea!;
            var target = Content.SearchTargets.Single(t => t.Id == area.TargetId);
            Assert.Equal((origin.Ident, origin.Ident), (o.Origin.Ident, o.Destination.Ident));
            Assert.Equal(land ? SearchSurface.Land : SearchSurface.Sea, target.Surface);
            Assert.InRange(area.RadiusNm, target.MinRadiusNm, target.MaxRadiusNm);
            Assert.True(area.Center.DistanceNmTo(area.Target) <= area.RadiusNm + 0.001);
            // Big vessels keep their own, larger distance from the coast.
            Assert.True(LandMask.Default.IsAll(land, area.Target, Math.Max(type.Search!.CoastMarginNm, target.CoastMarginNm ?? 0)));

            double outNm = origin.Position.DistanceNmTo(area.Center);
            Assert.InRange(outNm, Math.Max(type.Distance.MinNm, area.RadiusNm) - 0.001, type.Distance.MaxNm + 0.001);
            Assert.True(area.TrackNm <= type.Search.SpeedKt * type.Search.MaxSearchHours + 0.001);
            Assert.Equal(2 * outNm + area.TrackNm, o.DistanceNm, 6);
            Assert.True(o.DistanceNm <= RequirementEvaluator.EstimatedRangeNm(aircraft) * SearchMissionGenerator.MaxRangeShare + 0.001);
            Assert.True(area.Target.DistanceNmTo(Frankfurt.Position) >= SearchMissionGenerator.LargeAirportMarginNm || !land);
            Assert.True(o.PlannedLoad.IsWithinLimits);
            Assert.True(o.Payout.Amount > 0);
            if (target.People is { } p) Assert.InRange(area.People, p.Min, p.Max); else Assert.Equal(0, area.People);
        });
        Assert.True(offers.Select(o => o.SearchArea!.TargetId).Distinct().Count() >= 4);
        // Spread over the whole circle: half of the area lies beyond 0.71 of the radius.
        double outer = offers.Count(o => o.SearchArea!.Center.DistanceNmTo(o.SearchArea.Target) > o.SearchArea.RadiusNm * 0.707) / (double)offers.Count;
        Assert.InRange(outer, 0.25, 0.75);
    }

    [Fact]
    public void A_search_plans_fuel_for_the_search_pattern_and_the_time_on_scene()
    {
        var type = Type("sar_sea");
        var heli = Plane("h145");
        var offers = Offers("sar_sea", "h145", Palermo);
        Assert.All(offers, o =>
        {
            // The same plan the load sheet is rebuilt with later, with the time on scene on top, and it fits the tanks.
            Assert.Equal(MissionFuel.Plan(type, heli, o.DistanceNm, o.SearchArea!.TrackNm).Block.Kg, o.PlannedLoad.Fuel.Block.Kg, 3);
            Assert.True(o.PlannedLoad.Fuel.Extra.Kg >= MissionFuel.OnSceneMinutes * heli.FuelBurnKgPerHour / 60 - 0.001);
            Assert.True(o.PlannedLoad.Fuel.Block.Kg <= heli.MaxFuelKg * SearchMissionGenerator.MaxTankShare + 0.01);
        });
    }

    [Fact]
    public void There_is_no_sea_search_far_inland() => Assert.Empty(Offers("sar_sea", "h145", Egelsbach));

    [Fact]
    public void Only_aircraft_that_can_stop_there_and_have_the_seats_rescue_people()
    {
        Assert.Contains(Offers("sar_land", "h145", Egelsbach), o => o.SearchArea!.RescuePossible);
        Assert.Contains(Offers("sar_sea", "h145", Palermo), o => o.SearchArea!.RescuePossible);
        Assert.DoesNotContain(Offers("sar_sea", "h145", Palermo), o => o.SearchArea!.RescuePossible && o.SearchArea.People == 0);
        Assert.DoesNotContain(Offers("sar_sea", "h125", Palermo), o => o.SearchArea!.RescuePossible);        // no hoist
        Assert.DoesNotContain(Offers("sar_land", "kingair350", Egelsbach), o => o.SearchArea!.RescuePossible);
        int seats = Plane("r66").PassengerSeats;
        Assert.All(Offers("sar_land", "r66", Egelsbach).Where(o => o.SearchArea!.RescuePossible), o => Assert.InRange(o.SearchArea!.People, 1, seats));
    }

    [Fact]
    public void The_same_draw_gives_the_same_search_and_the_job_search_is_honoured()
    {
        Assert.Equal(Offer("sar_sea", "h145", Palermo, 5)!.SearchArea, Offer("sar_sea", "h145", Palermo, 5)!.SearchArea);
        var near = Enumerable.Range(0, 80).Select(i => Offer("sar_land", "c208b", Egelsbach, i, new MissionSearch { DistanceMaxNm = 150 })).OfType<MissionOffer>().ToList();
        Assert.NotEmpty(near);
        Assert.All(near, o => Assert.True(o.DistanceNm <= 150));
        Assert.Null(Offer("sar_land", "c208b", Egelsbach, 1, new MissionSearch { Sizes = new HashSet<AirportSize> { AirportSize.Large } }));
    }

    [Fact]
    public void The_target_catalogue_is_complete()
    {
        Assert.True(Content.SearchTargets.Count >= 9);
        Assert.All(Content.SearchTargets, t =>
        {
            Assert.Null(t.Problem);
            Assert.True(t.Texts.TryGetValue("de", out var de) && de.Name is { Length: > 0 } && de.Briefing is { Length: > 0 }, $"{t.Id}: German texts missing");
            // People stand on the water instead of swimming.
            if (t.Surface == SearchSurface.Sea) Assert.DoesNotContain(t.Objects, o => o.PerPerson);
        });
        Assert.NotNull((Content.SearchTargets[0] with { SightingNm = 0 }).Problem);
        Assert.NotNull((Content.SearchTargets[0] with { Objects = [] }).Problem);
    }
}
