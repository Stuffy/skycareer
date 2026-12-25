using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Loading;
using SkyCareer.Domain.World;
using SkyCareer.Integrations.SimBrief;
using SkyCareer.Missions.Generation;

namespace SkyCareer.Missions.Tests;

public class MissionTests
{
    private static readonly GameContent Content = ContentLoader.Load(FindContentRoot());

    private static string FindContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyCareer.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("SkyCareer.sln not found"), "content");
    }

    private static AircraftProfile Aircraft(string id) => Content.Aircraft.Single(a => a.Id == id);
    private static MissionType Mission(string id) => Content.MissionTypes.Single(m => m.Id == id);

    [Fact]
    public void Shipped_content_loads_without_errors()
    {
        Assert.Empty(Content.Errors);
        Assert.True(Content.Aircraft.Count >= 32);
        Assert.True(Content.MissionTypes.Count >= 6);
    }

    [Fact]
    public void Shipped_profiles_are_valid_and_recognise_only_their_own_aircraft()
    {
        Assert.Equal(Content.Aircraft.Count, Content.Aircraft.Select(a => a.Id).Distinct().Count());
        foreach (var profile in Content.Aircraft)
        {
            var issues = AircraftProfileValidator.Validate(profile).Where(i => i.Level == IssueLevel.Error).ToList();
            Assert.True(issues.Count == 0, $"{profile.Id}: {string.Join("; ", issues.Select(i => i.Message))}");
            Assert.True(profile.MatchesSimTitle(profile.Name), $"{profile.Id} doesn't recognise its own name");
            var others = Content.Aircraft.Where(o => o.Id != profile.Id && o.MatchesSimTitle(profile.Name)).Select(o => o.Id).ToList();
            Assert.True(others.Count == 0, $"{profile.Name} is also claimed by {string.Join(", ", others)}");
        }
    }

    [Theory]
    [InlineData("a20n", "scheduled_pax", true)]
    [InlineData("c172", "scheduled_pax", false)]
    [InlineData("h145", "scheduled_pax", false)]
    [InlineData("c208b", "bush_supply", true)]
    [InlineData("a20n", "bush_supply", false)]
    [InlineData("h145", "air_ambulance", true)]
    [InlineData("c172", "air_ambulance", false)]
    [InlineData("c208b", "cargo_feeder", true)]
    [InlineData("kingair350", "vip_charter", true)]
    [InlineData("c172", "vip_charter", false)]
    public void Mission_types_are_restricted_by_aircraft(string aircraft, string mission, bool eligible)
    {
        var result = RequirementEvaluator.Evaluate(Mission(mission), Aircraft(aircraft));
        Assert.Equal(eligible, result.Eligible);
        if (!eligible) Assert.NotEmpty(result.Reasons);
    }

    [Fact]
    public void Generated_offers_always_fit_aircraft_limits()
    {
        var airports = new List<Airport>
        {
            new("EDDF", "Frankfurt", new GeoPosition(50.0333, 8.5706), AirportSize.Large, 4000, [RunwaySurface.Paved]),
            new("EDDM", "München", new GeoPosition(48.3538, 11.7861), AirportSize.Large, 4000, [RunwaySurface.Paved]),
            new("EDDH", "Hamburg", new GeoPosition(53.6304, 9.9882), AirportSize.Large, 3666, [RunwaySurface.Paved]),
            new("LEPA", "Palma", new GeoPosition(39.5517, 2.7388), AirportSize.Large, 3270, [RunwaySurface.Paved]),
            new("EDFE", "Egelsbach", new GeoPosition(49.9608, 8.6436), AirportSize.Small, 1400, [RunwaySurface.Paved]),
            new("EDGZ", "Weinheim", new GeoPosition(49.5675, 8.6108), AirportSize.Small, 770, [RunwaySurface.Grass])
        };
        var generator = new StandardMissionGenerator();
        var rng = new Random(7);
        int offers = 0;

        foreach (var aircraft in Content.Aircraft)
        foreach (var type in RequirementEvaluator.AvailableFor(Content.MissionTypes, aircraft))
        foreach (var origin in airports)
        {
            var offer = generator.TryGenerate(new GenerationContext(type, aircraft, origin, airports, DateTimeOffset.UnixEpoch, rng));
            if (offer is null) continue;
            offers++;
            Assert.True(offer.PlannedLoad.IsWithinLimits, $"{aircraft.Id}/{type.Id}: {string.Join(",", offer.PlannedLoad.Violations)}");
            Assert.True(offer.Passengers.Seated <= aircraft.PassengerSeats);
            // A multi-stop run goes by its leg length, which may be shorter than the type's trips.
            var run = offer.PackageKind == PackageKind.MultiStop ? type.MultiStop : null;
            Assert.InRange(offer.DistanceNm, run?.MinLegNm ?? type.Distance.MinNm, run?.MaxLegNm ?? type.Distance.MaxNm);
            Assert.True(offer.Destination.LongestRunwayM >= aircraft.MinRunwayM);
            Assert.True(offer.Payout.Amount > 0);
        }

        Assert.True(offers > 10);
    }

    [Fact]
    public void SimBrief_dispatch_link_contains_mission_data()
    {
        var uri = SimBriefClient.BuildDispatchUri(new DispatchRequest("EDDF", "EDDM", "A20N", 150, 2500));
        Assert.Contains("orig=EDDF", uri.Query);
        Assert.Contains("dest=EDDM", uri.Query);
        Assert.Contains("pax=150", uri.Query);
        Assert.Contains("cargo=2.5", uri.Query);
        Assert.DoesNotContain("manualzfw", uri.Query);

        // The load sheet's ZFW in thousands, with a decimal point whatever the culture.
        var withZfw = SimBriefClient.BuildDispatchUri(new DispatchRequest("EDDF", "EDDM", "A20N", 150, 2500, ZeroFuelWeightKg: 60879));
        Assert.Contains("manualzfw=60.879", withZfw.Query);

        // The airline's ICAO code, flight number and ATC callsign.
        var named = SimBriefClient.BuildDispatchUri(new DispatchRequest("EDDF", "EDDM", "A20N", 150, 2500, Airline: "SCA", FlightNumber: "1234", Callsign: "SCA1234"));
        Assert.Contains("airline=SCA", named.Query);
        Assert.Contains("fltnum=1234", named.Query);
        Assert.Contains("callsign=SCA1234", named.Query);
    }

    [Fact]
    public void With_a_manual_zfw_only_passengers_bags_and_the_zfw_are_checked()
    {
        // Values of a real OFP made with pax=150, cargo=2.5 and manualzfw=60.879 (2026-11-01): SimBrief kept passengers
        // and bags and planned the ZFW exactly; the freight (891 kg) balanced its heavier OEW and bag weight.
        var ofp = new SimBriefOfp("EDDF", "EDDM", null, "A20N", "DCT", 150, 4633, 60879, 4000, 1500, 35000, DateTimeOffset.UnixEpoch, "",
            FreightKg: 891, BagCount: 150, PlannedBagCount: 150, PlannedPassengers: 150, PayloadKg: 16540, MaxZeroFuelWeightKg: 64300,
            OperatingEmptyKg: 44339, PassengerWeightKg: 79.379, BagWeightKg: 24.948);
        var expected = new OfpExpectation("EDDF", "EDDM", "A20N", 150, 2800, 17809, 60879, 64300,
            PassengerWeightKg: 79.38, BagWeightKg: 22.68, ManualZfw: true);
        Assert.Empty(OfpValidator.Validate(ofp, expected));

        // Without the manual ZFW the same OFP would be full of deviations.
        Assert.NotEmpty(OfpValidator.Validate(ofp, expected with { ManualZfw = false }));
        // An OFP generated without it (older link): ZFW off.
        Assert.Contains(OfpValidator.Validate(ofp with { ZeroFuelWeightKg = 59600 }, expected), p => p.StartsWith("ZFW"));
        Assert.Contains(OfpValidator.Validate(ofp with { Passengers = 140 }, expected), p => p.Contains("140"));
    }

    [Fact]
    public void SimBrief_ofp_is_parsed_and_validated()
    {
        const string json = """
            {
              "fetch": { "status": "Success" },
              "params": { "units": "kgs", "time_generated": "1761465600", "static_id": "SC-1" },
              "origin": { "icao_code": "EDDF" },
              "destination": { "icao_code": "EDDM" },
              "alternate": { "icao_code": "EDDN" },
              "aircraft": { "icaocode": "A20N" },
              "general": { "route": "SULUS UZ650 ...", "initial_altitude": "35000" },
              "weights": { "pax_count": "150", "bag_count": "150", "freight_added": "1000", "cargo": "2500", "payload": "15100", "est_zfw": "59800" },
              "fuel": { "plan_ramp": "6200", "enroute_burn": "3100" }
            }
            """;
        var ofp = SimBriefClient.Parse(json);

        Assert.Equal("EDDF", ofp.Origin);
        Assert.Equal(6200, ofp.BlockFuelKg);
        // SimBrief's "cargo" is bags plus freight; the mission's cargo is the freight alone.
        Assert.Equal(1000, ofp.FreightKg);
        Assert.Equal(1500, ofp.BaggageKg);
        var expected = new OfpExpectation("EDDF", "EDDM", "A20N", 150, 1000, 15100, 59800);
        Assert.Empty(OfpValidator.Validate(ofp, expected));
        Assert.Single(OfpValidator.Validate(ofp, expected with { Passengers = 140 }));
    }

    [Fact]
    public void SimBrief_ofp_with_airframe_bags_and_weight_limits_is_reported()
    {
        // Shape of a real Citation X OFP: the airframe still has a bag weight, and its MZFW (11 068 kg) cut 3 of 9 bags.
        const string json = """
            {
              "fetch": { "status": "Success" },
              "params": { "units": "kgs", "time_generated": "1793107876" },
              "origin": { "icao_code": "EGGW" },
              "destination": { "icao_code": "EDDB" },
              "aircraft": { "icaocode": "C750" },
              "general": { "route": "MATCH Q295 BRAIN", "initial_altitude": "45000" },
              "weights": { "oew": "10197", "pax_count": "9", "bag_count": "9", "pax_count_actual": "9", "bag_count_actual": "6",
                           "pax_weight": "79.379", "bag_weight": "22.68", "freight_added": "0", "cargo": "157", "payload": "871",
                           "est_zfw": "11068", "max_zfw": "11068" },
              "fuel": { "plan_ramp": "2503", "enroute_burn": "1900" }
            }
            """;
        var ofp = SimBriefClient.Parse(json);
        Assert.Equal(6, ofp.BagCount);
        Assert.Equal(9, ofp.PlannedBagCount);

        var problems = OfpValidator.Validate(ofp, new OfpExpectation("EGGW", "EDDB", "C750", 9, 0, 1000, 11300, 16375));
        Assert.Contains(problems, p => p.Contains("3 of 9 bags"));
        // Detailed load: SimBrief must not add bags at all.
        var detailed = OfpValidator.Validate(ofp, new OfpExpectation("EGGW", "EDDB", "C750", 9, 0, 1000, 11300, 16375, BagsAsFreight: true));
        Assert.Contains(detailed, p => p.Contains("bag weight of 50 lbs") && p.Contains("set it to 0"));
        Assert.DoesNotContain(detailed, p => p.Contains("bags due to the weight limit"));
        Assert.Contains(problems, p => p.StartsWith("Payload"));
        Assert.Contains(problems, p => p.StartsWith("ZFW"));
        Assert.Contains(problems, p => p.StartsWith("MZFW in the aircraft profile"));
        Assert.DoesNotContain(problems, p => p.StartsWith("Freight"));
    }

    [Fact]
    public void Dispatch_link_sends_airframe_and_freight_only()
    {
        var uri = SimBriefClient.BuildDispatchUri(new DispatchRequest("EGGW", "EDDB", "C750", 9, 120, Airframe: "123456_1700000000000")).ToString();
        Assert.Contains("type=123456_1700000000000", uri);
        Assert.Contains("cargo=0.12", uri);
        Assert.DoesNotContain("acdata", uri);   // the dispatch page ignores custom masses

        // No freight: SimBrief adds the bags itself, so cargo is left out instead of sending 0.
        Assert.DoesNotContain("cargo=", SimBriefClient.BuildDispatchUri(new DispatchRequest("EGGW", "EDDB", "C750", 9, 0)).ToString());
    }

    [Fact]
    public void Ofp_with_other_passenger_weight_or_airframe_bags_is_reported()
    {
        var ofp = SimBriefClient.Parse("""
            {
              "fetch": { "status": "Success" }, "params": { "units": "kgs", "time_generated": "1793107876" },
              "origin": { "icao_code": "EGGW" }, "destination": { "icao_code": "EDDB" }, "aircraft": { "icaocode": "C750" },
              "general": { "route": "DCT", "initial_altitude": "45000" },
              "weights": { "pax_count": "9", "bag_count": "9", "pax_weight": "79.379", "bag_weight": "24.948", "cargo": "225", "freight_added": "0" },
              "fuel": { "plan_ramp": "2500", "enroute_burn": "1900" }
            }
            """);
        var problems = OfpValidator.Validate(ofp, new OfpExpectation("EGGW", "EDDB", "C750", 9, 0, PassengerWeightKg: 79.38, BagWeightKg: 22.68));
        Assert.DoesNotContain(problems, p => p.Contains("per passenger"));
        Assert.Contains(problems, p => p.Contains("55 lbs per bag") && p.Contains("50 lbs"));
        Assert.Contains(OfpValidator.Validate(ofp, new OfpExpectation("EGGW", "EDDB", "C750", 9, 0, PassengerWeightKg: 79.38, BagsAsFreight: true)),
            p => p.Contains("bag weight of 55 lbs"));
        Assert.Contains(OfpValidator.Validate(ofp, new OfpExpectation("EGGW", "EDDB", "C750", 9, 0, PassengerWeightKg: 90)),
            p => p.Contains("per passenger"));
    }

    [Fact]
    public void SimBrief_payload_sends_cabin_crew_as_cargo_and_never_the_pilots()
    {
        var jet = Aircraft("a20n");
        var pax = new PassengerCount(10, 0, 1);
        var fuel = FuelPlanner.Plan(jet, 300, FlightRules.Ifr, 100);
        var sheet = LoadSheetBuilder.FromMasses(jet, pax, Mass.FromKg(10 * 79.38 + 10), Mass.FromKg(237), Mass.FromKg(300), fuel);
        double cabinCrew = jet.CabinCrewCount * jet.CabinCrewMassKg;
        Assert.True(jet.Pilots >= 2);
        Assert.True(jet.CabinCrewCount > 0);

        // Standard: seated passengers, freight plus cabin crew as cargo; SimBrief adds its own bags.
        var standard = SimBriefPayload.For(sheet, 79.38, detailed: false);
        Assert.Equal(10, standard.Passengers);
        Assert.Equal(Math.Round(300 + cabinCrew), standard.CargoKg);
        Assert.Equal(sheet.Payload.Kg + cabinCrew, standard.ExpectedPayloadKg, 3);

        // Detailed: bags, freight, the infant and the cabin crew as cargo; the passenger count holds no crew.
        var load = SimBriefPayload.For(sheet, 79.38);
        Assert.Equal(10, load.Passengers);
        Assert.Equal(Math.Round(237 + 300 + 10 + cabinCrew), load.CargoKg);
        // SimBrief's ZFW (airframe OEW = sim empty weight + pilots) equals ours.
        Assert.Equal(sheet.ZeroFuelWeight.Kg, jet.OperatingEmptyKg + jet.Pilots * jet.CrewMassKg + load.Passengers * 79.38 + load.CargoKg, 0.6);
        Assert.Equal(sheet.SimPayload.Kg - jet.Pilots * jet.CrewMassKg, load.ExpectedPayloadKg, 3);

        var crewInEmpty = SimBriefPayload.For(LoadSheetBuilder.FromMasses(jet with { CrewIncludedInEmptyWeight = true }, pax,
            Mass.FromKg(10 * 79.38 + 10), Mass.FromKg(237), Mass.FromKg(300), fuel), 79.38);
        Assert.Equal(10, crewInEmpty.Passengers);
        Assert.Equal(547, crewInEmpty.CargoKg);
        Assert.Equal(300, SimBriefPayload.For(LoadSheetBuilder.FromMasses(jet with { CrewIncludedInEmptyWeight = true }, pax,
            Mass.FromKg(10 * 79.38 + 10), Mass.FromKg(237), Mass.FromKg(300), fuel), 79.38, detailed: false).CargoKg);
    }

    [Fact]
    public void Offers_vary_bags_per_passenger_around_the_average()
    {
        var table = PassengerMassTable.ForCareer(79.38, 22.68);
        var rng = new Random(7);
        var pax = new PassengerCount(100);
        var bags = Enumerable.Range(0, 50).Select(_ => table.BaggageMass(pax, BaggageProfile.European, PassengerMassMode.Randomized, rng).Kg).ToList();
        Assert.True(bags.Distinct().Count() > 40);
        Assert.InRange(bags.Average(), 100 * 22.68 * 0.95, 100 * 22.68 * 1.05);
        Assert.Equal(100 * 79.38, table.PassengerMass(pax, PassengerMassMode.Standard, rng).Kg, 6);
        Assert.Equal(0, table.BaggageMass(pax, BaggageProfile.HandOnly, PassengerMassMode.Randomized, rng).Kg);
    }

    [Fact]
    public void Draft_weights_estimate_mzfw_and_mlw_below_mtow()
    {
        Assert.InRange(AircraftProfileEstimator.EstimateMaxZeroFuelKg(10038, 16375, 9), 11000, 11200);   // real 11 068
        Assert.Equal(1111, AircraftProfileEstimator.EstimateMaxZeroFuelKg(767, 1111, 3));                // C172: no MZFW
        Assert.Equal(14738, AircraftProfileEstimator.EstimateMaxLandingKg(16375));
    }
}
