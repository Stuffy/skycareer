using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.Loading;
using SkyCareer.Domain.World;
using SkyCareer.Missions.Generation;

namespace SkyCareer.Missions.Tests;

public class GeneratorSearchTests
{
    private static readonly GameContent Content = ContentLoader.Load(FindContentRoot());
    private static readonly Airport Origin = Field("ORIG", new GeoPosition(50, 8), 0, 0);

    private static string FindContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyCareer.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "content");
    }

    /// <summary>Airport at a distance/bearing from (lat, lon); good enough for test geometry.</summary>
    private static Airport Field(string ident, GeoPosition from, double distanceNm, double bearingDeg, double runwayM = 3000,
        bool paved = true, bool lighted = true, bool? ils = null, AirportSize size = AirportSize.Medium)
    {
        double b = bearingDeg * Math.PI / 180;
        double lat = from.Latitude + distanceNm / 60 * Math.Cos(b);
        double lon = from.Longitude + distanceNm / 60 * Math.Sin(b) / Math.Cos(from.Latitude * Math.PI / 180);
        return new Airport(ident, ident, new GeoPosition(lat, lon), size, runwayM,
            paved ? [RunwaySurface.Paved] : [RunwaySurface.Grass, RunwaySurface.Gravel, RunwaySurface.Dirt])
        {
            LongestPavedRunwayM = paved ? runwayM : 0, HasLightedRunway = lighted, HasIls = ils
        };
    }

    /// <summary>Airports every 50 nm from 50 to 3000 nm, on several bearings.</summary>
    private static List<Airport> Grid()
    {
        var list = new List<Airport>();
        for (int d = 50; d <= 3000; d += 50)
            for (int b = 0; b < 360; b += 72)
                list.Add(Field($"A{d}_{b}", Origin.Position, d, b + d % 7));
        return list;
    }

    private static readonly MissionType WideType = new()
    {
        Id = "wide", Name = "Wide", Distance = new DistanceRule(20, 3000), Pay = new PayRule { Base = 100, PerNm = 1 }
    };

    private static AircraftProfile Jet() => new()
    {
        Id = "test_jet", Name = "Test Jet", IcaoType = "C750", SimMatch = ["Test Jet"],
        OperatingEmptyKg = 10038, MaxZeroFuelKg = 12000, MaxTakeoffKg = 16375, MaxLandingKg = 14000, MaxFuelKg = 5865,
        PassengerSeats = 9, MaxCargoKg = 300, CrewCount = 2, CruiseKtas = 500, FuelBurnKgPerHour = 1100, TaxiFuelKg = 70, MinRunwayM = 1600,
        Tags = ["pax", "jet", "multi_engine"]
    };

    private static List<double> Distances(AircraftProfile aircraft, MissionType type, int n, MissionSearch? search = null, List<Airport>? airports = null)
    {
        var gen = new StandardMissionGenerator();
        var rng = new Random(11);
        var result = new List<double>();
        for (int i = 0; i < n; i++)
        {
            var offer = gen.TryGenerate(new GenerationContext(type, aircraft, Origin, airports ?? Grid(), DateTimeOffset.UnixEpoch, rng)
            {
                Search = search ?? MissionSearch.Any
            });
            if (offer is not null) result.Add(offer.DistanceNm);
        }
        return result;
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);

    [Fact]
    public void Long_range_aircraft_get_longer_flights()
    {
        var a320 = Content.Aircraft.Single(a => a.Id == "a20n");
        var c172 = Content.Aircraft.Single(a => a.Id == "c172");

        var longHaul = Distances(a320, WideType, 300);
        var shortHaul = Distances(c172, WideType, 300);

        Assert.InRange(Median(longHaul), 700, 2000);
        Assert.InRange(Median(shortHaul), 150, 450);
        // Short trips stay possible for the airliner thanks to the minimum weight.
        Assert.Contains(longHaul, d => d < 500);
        Assert.All(shortHaul, d => Assert.True(d <= RequirementEvaluator.EstimatedRangeNm(c172) * 0.9));
    }

    [Fact]
    public void Preferred_distance_is_a_share_of_the_range_inside_the_window()
    {
        Assert.Equal(3000 * StandardMissionGenerator.PreferredRangeShare, StandardMissionGenerator.PreferredDistance(3000, 100, 2500), 3);
        Assert.Equal(800, StandardMissionGenerator.PreferredDistance(3000, 100, 800));
        Assert.Equal(300, StandardMissionGenerator.PreferredDistance(200, 300, 900));
        Assert.True(StandardMissionGenerator.DistanceWeight(1500, 1500) > StandardMissionGenerator.DistanceWeight(300, 1500));
        // Far rings hold more airports; the compensation shrinks their per-airport weight.
        Assert.True(StandardMissionGenerator.DensityCompensation(2000, 1000) < StandardMissionGenerator.DensityCompensation(500, 1000));
    }

    [Fact]
    public void Full_destinations_are_skipped_and_unserved_ones_preferred()
    {
        var airports = Grid().Where(a => a.Position.DistanceNmTo(Origin.Position) <= 400).ToList();
        var full = airports.Take(airports.Count / 2).Select(a => a.Ident).ToHashSet();
        var served = airports.Skip(airports.Count / 2).Take(5).Select(a => a.Ident).ToHashSet();
        var gen = new StandardMissionGenerator();
        var picks = Enumerable.Range(0, 400)
            .Select(i => gen.TryGenerate(new GenerationContext(WideType, Jet(), Origin, airports, DateTimeOffset.UnixEpoch, new Random(i))
            {
                DestinationFull = a => full.Contains(a.Ident),
                Unserved = a => !served.Contains(a.Ident) && !full.Contains(a.Ident)
            }))
            .OfType<MissionOffer>().Select(o => o.Destination.Ident).ToList();

        Assert.NotEmpty(picks);
        Assert.DoesNotContain(picks, full.Contains);
        // Five served destinations among the open ones would get their share by chance; unserved ones are weighted ×2.
        int open = airports.Count - full.Count;
        double servedShare = picks.Count(served.Contains) / (double)picks.Count;
        Assert.True(servedShare < 5.0 / open, $"served share {servedShare:P0}");
    }

    [Fact]
    public void Pay_per_hour_and_msfs_airfields_steer_the_search()
    {
        // The grid's made-up idents count as known to the sim, except one strip without an ICAO code.
        var airports = Grid().Select(a => a with { InSim = true }).ToList();
        airports[3] = airports[3] with { Ident = "XX-0001", InSim = null };
        var gen = new StandardMissionGenerator();
        var plain = Enumerable.Range(0, 200)
            .Select(i => gen.TryGenerate(new GenerationContext(WideType, Jet(), Origin, airports, DateTimeOffset.UnixEpoch, new Random(i))))
            .OfType<MissionOffer>().ToList();
        decimal median = plain.Select(o => o.Payout.Amount / (decimal)StandardMissionGenerator.BlockHours(Jet(), o.DistanceNm)).Order().ElementAt(plain.Count / 2);

        var search = new MissionSearch { PayPerHourMin = median, KnownToSimOnly = true };
        var filtered = Enumerable.Range(0, 200)
            .Select(i => gen.TryGenerate(new GenerationContext(WideType, Jet(), Origin, airports, DateTimeOffset.UnixEpoch, new Random(i)) { Search = search }))
            .OfType<MissionOffer>().ToList();
        Assert.NotEmpty(filtered);
        Assert.All(filtered, o => Assert.True(o.Payout.Amount / (decimal)StandardMissionGenerator.BlockHours(Jet(), o.DistanceNm) >= median));
        Assert.DoesNotContain(filtered, o => o.Destination.Ident == "XX-0001");
        Assert.True(search.AcceptsPayPerHour(2000, 1) == (2000 >= median));
    }

    [Fact]
    public void The_fingerprint_of_older_searches_stays_the_same()
    {
        // Stored market streams are keyed by this text; it must not change for searches without the newer criteria.
        var search = new MissionSearch { MissionTypeIds = new HashSet<string> { "charter" }, DistanceMinNm = 100, ScheduledServiceOnly = true };
        Assert.Equal("charter;;100//////;False/False/False/True", search.Fingerprint);
        Assert.Equal(";;//////;False/False/False/False", MissionSearch.Any.Fingerprint);
        Assert.EndsWith(";pph=500;msfs", (search with { PayPerHourMin = 500, KnownToSimOnly = true }).Fingerprint);
    }

    [Fact]
    public void Search_window_and_destination_criteria_are_respected()
    {
        var airports = Grid();
        // Some airports have short runways.
        for (int i = 0; i < airports.Count; i++)
            airports[i] = airports[i] with { LongestRunwayM = i % 3 == 0 ? 1200 : 3000, LongestPavedRunwayM = i % 3 == 0 ? 1200 : 3000 };

        var search = new MissionSearch { DistanceMinNm = 500, DistanceMaxNm = 800, MinRunwayM = 2500, RequirePaved = true };
        var gen = new StandardMissionGenerator();
        var rng = new Random(5);
        int offers = 0;
        for (int i = 0; i < 100; i++)
        {
            var o = gen.TryGenerate(new GenerationContext(WideType, Jet(), Origin, airports, DateTimeOffset.UnixEpoch, rng) { Search = search });
            if (o is null) continue;
            offers++;
            Assert.InRange(o.DistanceNm, 500, 800);
            Assert.True(o.Destination.LongestPavedRunwayM >= 2500);
        }
        Assert.True(offers > 50);
    }

    [Fact]
    public void Passenger_and_payout_criteria_are_respected()
    {
        var charter = Content.MissionTypes.Single(t => t.Id == "charter");
        var search = new MissionSearch { PaxMin = 6, PaxMax = 8, PayoutMin = 5000 };
        var gen = new StandardMissionGenerator();
        var rng = new Random(3);
        int offers = 0;
        for (int i = 0; i < 100; i++)
        {
            var o = gen.TryGenerate(new GenerationContext(charter, Jet(), Origin, Grid(), DateTimeOffset.UnixEpoch, rng) { Search = search });
            if (o is null) continue;
            offers++;
            Assert.InRange(o.Passengers.Seated, 6, 8);
            Assert.True(o.Payout.Amount >= 5000);
        }
        Assert.True(offers > 30);

        // Impossible combination: no offer instead of a wrong one.
        var impossible = new MissionSearch { PaxMin = 20 };
        Assert.Null(gen.TryGenerate(new GenerationContext(charter, Jet(), Origin, Grid(), DateTimeOffset.UnixEpoch, rng) { Search = impossible }));
    }

    [Fact]
    public void Charter_is_available_for_business_jets_and_turboprops_but_not_helicopters()
    {
        var charter = Content.MissionTypes.Single(t => t.Id == "charter");
        Assert.True(RequirementEvaluator.Evaluate(charter, Jet()).Eligible);
        Assert.True(RequirementEvaluator.Evaluate(charter, Content.Aircraft.Single(a => a.Id == "kingair350")).Eligible);
        Assert.False(RequirementEvaluator.Evaluate(charter, Content.Aircraft.Single(a => a.Id == "h145")).Eligible);
        Assert.False(RequirementEvaluator.Evaluate(charter, Content.Aircraft.Single(a => a.Id == "c172")).Eligible);
    }

    [Fact]
    public void List_filter_matches_contracts_against_destination_data()
    {
        var contract = new MissionContract
        {
            MissionTypeId = "charter", Origin = "ORIG", Destination = "DEST", DistanceNm = 600, Adults = 5, Children = 1, Payout = 9000
        };
        var dest = Field("DEST", Origin.Position, 600, 90, ils: null);

        Assert.True(new MissionSearch { MissionTypeIds = new HashSet<string> { "charter" }, DistanceMaxNm = 700, PaxMin = 6 }.Matches(contract, dest));
        Assert.False(new MissionSearch { PaxMin = 7 }.Matches(contract, dest));
        Assert.False(new MissionSearch { RequirePaved = true }.Matches(contract, null));
        Assert.False(new MissionSearch { Sizes = new HashSet<AirportSize> { AirportSize.Large } }.Matches(contract, dest));
    }

    private static List<MissionOffer> Offers(MissionType type, AircraftProfile aircraft, int n, int seed = 5)
    {
        var gen = new StandardMissionGenerator();
        var rng = new Random(seed);
        return Enumerable.Range(0, n)
            .Select(_ => gen.TryGenerate(new GenerationContext(type, aircraft, Origin, Grid(), DateTimeOffset.UnixEpoch, rng)))
            .OfType<MissionOffer>().ToList();
    }

    [Fact]
    public void Scheduled_flights_lean_towards_a_full_cabin_with_some_spread()
    {
        var a320 = Content.Aircraft.Single(a => a.Id == "a20n");
        var offers = Offers(Content.MissionTypes.Single(t => t.Id == "scheduled_pax"), a320, 200);
        var occupancy = offers.Select(o => o.Passengers.Seated / (double)a320.PassengerSeats).ToList();

        Assert.True(offers.Count > 100);
        Assert.InRange(occupancy.Average(), 0.75, 0.92);
        Assert.Contains(occupancy, x => x >= 0.99);
        Assert.Contains(occupancy, x => x < 0.8);
        Assert.All(offers, o => Assert.True(o.PlannedLoad.IsWithinLimits));
    }

    [Fact]
    public void Without_a_load_factor_passengers_stay_evenly_spread()
    {
        var type = WideType with { Passengers = new PaxRule(1, 9) };
        var seated = Offers(type, Jet(), 300).Select(o => o.Passengers.Seated).ToList();
        Assert.InRange(seated.Average(), 4, 6);
        Assert.Contains(1, seated);
    }

    [Fact]
    public void Pay_follows_the_passengers_and_cabin_occupancy()
    {
        var scheduled = Content.MissionTypes.Single(t => t.Id == "scheduled_pax");
        var a320 = Content.Aircraft.Single(a => a.Id == "a20n");
        var half = StandardMissionGenerator.Payout(scheduled, a320, 600, new PassengerCount(87), Mass.Zero);
        var full = StandardMissionGenerator.Payout(scheduled, a320, 600, new PassengerCount(174), Mass.Zero);
        Assert.True(full.Amount > half.Amount * 1.25m, $"full {full.Amount} vs half {half.Amount}");

        // Without passengers in the rule the occupancy share has no effect.
        var noPax = WideType with { Pay = new PayRule { Base = 100, HourlyRateFactor = 1, OccupancyShare = 0.5m } };
        Assert.Equal(StandardMissionGenerator.Payout(noPax with { Pay = noPax.Pay with { OccupancyShare = 0 } }, a320, 600, new PassengerCount(0), Mass.Zero),
            StandardMissionGenerator.Payout(noPax, a320, 600, new PassengerCount(0), Mass.Zero));
    }

    [Fact]
    public void Reputation_raises_the_pay_up_to_half()
    {
        Assert.Equal(1m, StandardMissionGenerator.ReputationFactor(0));
        Assert.Equal(1.05m, StandardMissionGenerator.ReputationFactor(10));
        Assert.Equal(1.5m, StandardMissionGenerator.ReputationFactor(100));
        Assert.Equal(1.5m, StandardMissionGenerator.ReputationFactor(150));

        // The same draw pays 50 % more at reputation 100 (rounded to whole euros).
        var gen = new StandardMissionGenerator();
        MissionOffer Draw(int reputation) =>
            gen.TryGenerate(new GenerationContext(WideType, Jet(), Origin, Grid(), DateTimeOffset.UnixEpoch, new Random(7)) { Reputation = reputation })!;
        var plain = Draw(0);
        var famous = Draw(100);
        Assert.Equal(plain.Destination.Ident, famous.Destination.Ident);
        Assert.InRange(famous.Payout.Amount, plain.Payout.Amount * 1.5m - 1, plain.Payout.Amount * 1.5m + 1);
    }

    [Fact]
    public void Career_pace_multiplies_the_pay_and_the_starting_capital()
    {
        Assert.Equal(1m, CareerPaces.PayFactor(CareerPace.Realistic));
        Assert.Equal(10m, CareerPaces.PayFactor(CareerPace.Arcade));
        Assert.Equal(350_000m, CareerPaces.StartingCash(CareerPace.Realistic));
        Assert.Equal(1_750_000m, CareerPaces.StartingCash(CareerPace.Rapid));

        // The same draw pays five times as much at pace ×5; the pay filter sees the multiplied pay.
        var gen = new StandardMissionGenerator();
        MissionOffer? Draw(decimal factor, MissionSearch? search = null) =>
            gen.TryGenerate(new GenerationContext(WideType, Jet(), Origin, Grid(), DateTimeOffset.UnixEpoch, new Random(7)) { PayFactor = factor, Search = search ?? MissionSearch.Any });
        var plain = Draw(1)!;
        var rapid = Draw(5)!;
        Assert.Equal(plain.Destination.Ident, rapid.Destination.Ident);
        Assert.InRange(rapid.Payout.Amount, plain.Payout.Amount * 5 - 1, plain.Payout.Amount * 5 + 1);
        Assert.NotNull(Draw(5, new MissionSearch { PayoutMin = plain.Payout.Amount * 2 }));
    }

    [Fact]
    public void Return_legs_fly_back_after_the_outbound()
    {
        var scheduled = Content.MissionTypes.Single(t => t.Id == "scheduled_pax");
        var a320 = Content.Aircraft.Single(a => a.Id == "a20n");
        var offers = Offers(scheduled, a320, 100);
        var packages = offers.Where(o => o.Return is not null).ToList();

        Assert.InRange(packages.Count / (double)offers.Count, 0.4, 0.8);
        Assert.All(packages, o =>
        {
            var back = o.Return!;
            Assert.Equal(o.Destination.Ident, back.Origin.Ident);
            Assert.Equal(o.Origin.Ident, back.Destination.Ident);
            Assert.True(back.Deadline > o.Deadline);
            Assert.Equal(o.ExpiresAt, back.ExpiresAt);
            Assert.True(back.PlannedLoad.IsWithinLimits);
            Assert.Null(back.Return);
        });
        Assert.DoesNotContain(Offers(Content.MissionTypes.Single(t => t.Id == "cargo_feeder"), Content.Aircraft.Single(a => a.Id == "c208b"), 50),
            o => o.Return is not null);
    }
}
