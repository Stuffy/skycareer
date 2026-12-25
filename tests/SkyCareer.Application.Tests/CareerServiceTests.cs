using SkyCareer.Domain.Loading;
using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.World;
using SkyCareer.Integrations.Gsx;
using SkyCareer.Missions;
using SkyCareer.Missions.Departure;
using SkyCareer.Missions.Generation;
using SkyCareer.Missions.Routes;
using SkyCareer.Missions.Settlement;
using SkyCareer.Sim;
using SkyCareer.Sim.Tracking;

namespace SkyCareer.Application.Tests;

public sealed class CareerServiceTests : IAsyncLifetime
{
    private const string AirportsCsv = """
        "id","ident","type","name","latitude_deg","longitude_deg","elevation_ft","continent","iso_country","iso_region","municipality","scheduled_service"
        1,"EDDF","large_airport","Frankfurt am Main Airport",50.033333,8.570556,364,"EU","DE","DE-HE","Frankfurt","yes"
        2,"EDDM","large_airport","Munich Airport",48.353802,11.7861,1487,"EU","DE","DE-BY","Munich","yes"
        3,"EDDS","large_airport","Stuttgart Airport",48.689899,9.22196,1276,"EU","DE","DE-BW","Stuttgart","yes"
        4,"EDDN","large_airport","Nuremberg Airport",49.498699,11.078056,1046,"EU","DE","DE-BY","Nuremberg","yes"
        5,"EDFE","small_airport","Frankfurt-Egelsbach Airport",49.960833,8.643611,384,"EU","DE","DE-HE","Egelsbach","no"
        6,"EDGZ","small_airport","Weinheim/Bergstraße Airport",49.567501,8.610833,318,"EU","DE","DE-BW","Weinheim","no"
        7,"EDXX","closed","Old Field",50.1,8.6,300,"EU","DE","DE-HE","Nowhere","no"
        8,"EDNR","small_airport","No Runway Field",50.2,8.7,300,"EU","DE","DE-HE","Nowhere","no"
        9,"ETAR","medium_airport","Ramstein Air Base",49.436901,7.60028,776,"EU","DE","DE-RP","Ramstein","no"
        10,"EDDB","large_airport","Berlin Brandenburg Airport",52.351389,13.493889,157,"EU","DE","DE-BR","Berlin","yes"
        """;

    private const string RunwaysCsv = """
        "id","airport_ref","airport_ident","length_ft","width_ft","surface","lighted","closed","le_ident"
        1,1,"EDDF",13123,148,"ASP",1,0,"07C"
        2,2,"EDDM",13123,197,"CON",1,0,"08L"
        3,3,"EDDS",10974,148,"ASP",1,0,"07"
        4,4,"EDDN",8858,148,"ASP",1,0,"10"
        5,5,"EDFE",4593,59,"ASPH-G",1,0,"09"
        6,6,"EDGZ",2526,66,"GRS",0,0,"07"
        7,7,"EDXX",3000,60,"TURF",0,1,"18"
        8,9,"ETAR",10476,148,"ASP",1,0,"08"
        9,10,"EDDB",11811,148,"ASP",1,0,"07R"
        """;

    // GeoNames columns: id, name, ascii, alternates, lat, lon, class, code, country, cc2, admin1-4, population, …
    // GeoNames is tab-separated; written with '|' here for readability.
    private static readonly string CitiesTsv = """
        2925533|Frankfurt am Main|Frankfurt am Main||50.11552|8.68417|P|PPLA2|DE||05|064|06412|06412000|763380||100|Europe/Berlin|2024-01-01
        2867714|München|Munich||48.13743|11.57549|P|PPLA|DE||02|091|09162|09162000|1260391||524|Europe/Berlin|2024-01-01
        2950159|Berlin|Berlin||52.52437|13.41053|P|PPLC|DE||16|00|11000|11000000|3426354||74|Europe/Berlin|2024-01-01
        2878270|Leer|Leer||53.2|7.4|A|ADM4|DE||||||30000|||Europe/Berlin|2024-01-01
        """.Replace('|', '\t');

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"skycareer-test-{Guid.NewGuid():N}.db");
    private CareerService _svc = null!;
    private TestDbFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new TestDbFactory(SkyCareerDb.Options(_dbPath));
        await using (var db = _factory.CreateDbContext()) await db.Database.MigrateAsync();

        var content = ContentLoader.Load(FindContentRoot());
        _svc = new CareerService(_factory, new ContentStore(content), new MissionGeneratorRegistry([new StandardMissionGenerator(), new SightseeingMissionGenerator(), new SearchMissionGenerator()]));
        await _svc.ImportAirportsAsync(new StringReader(AirportsCsv), new StringReader(RunwaysCsv), GeoNamesCities.Read(new StringReader(CitiesTsv)));
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        return Task.CompletedTask;
    }

    private static string FindContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyCareer.sln"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "content");
    }

    private Task<Career> NewCareer(CareerPace pace = CareerPace.Realistic) =>
        _svc.CreateCareerAsync("Test", "Test Air", "EDDF", pace, null, new DateTime(2026, 10, 15, 8, 0, 0, DateTimeKind.Utc));

    [Fact]
    public async Task Importer_keeps_usable_airports_and_maps_surfaces()
    {
        Assert.Equal(8, await _svc.AirportCountAsync());
        Assert.True((await _svc.FindAirportAsync("ETAR"))!.IsMilitary);
        Assert.False((await _svc.FindAirportAsync("EDDF"))!.IsMilitary);
        var egelsbach = await _svc.FindAirportAsync("edfe");
        Assert.NotNull(egelsbach);
        Assert.Equal(Domain.Aircraft.RunwaySurface.Paved, Assert.Single(egelsbach.Surfaces));
        Assert.Equal(1400, egelsbach.LongestRunwayM, 0);
        Assert.Equal(Domain.Aircraft.RunwaySurface.Grass, Assert.Single((await _svc.FindAirportAsync("EDGZ"))!.Surfaces));
        Assert.Null(await _svc.FindAirportAsync("EDXX"));
        Assert.Null(await _svc.FindAirportAsync("EDNR"));

        var eddf = (await _svc.FindAirportAsync("EDDF"))!;
        Assert.True(eddf.ScheduledService);
        Assert.True(eddf.HasLightedRunway);
        Assert.Equal(4000, eddf.LongestPavedRunwayM, 0);
        Assert.Null(eddf.HasIls);
        var weinheim = (await _svc.FindAirportAsync("EDGZ"))!;
        Assert.False(weinheim.HasLightedRunway);
        Assert.False(weinheim.ScheduledService);
        Assert.Equal(0, weinheim.LongestPavedRunwayM);
        Assert.False(await _svc.AirportDataOutdatedAsync());
    }

    [Theory]
    [InlineData("Ramstein Air Base", "", false, true)]
    [InlineData("Celle Army Airfield", "", false, true)]
    [InlineData("RAF Lakenheath", "", false, true)]
    [InlineData("Some Field", "Fliegerhorst Lechfeld", false, true)]
    [InlineData("Baghdad International Airport / New Al Muthana Air Base", "", true, false)]
    [InlineData("Frankfurt am Main Airport", "", true, false)]
    [InlineData("Nassau Lynden Pindling International Airport", "", false, false)]
    [InlineData("Graftonbury Field", "", false, false)]
    public void Military_fields_are_detected_by_name(string name, string keywords, bool scheduled, bool expected) =>
        Assert.Equal(expected, OurAirportsImporter.IsMilitaryField(name, keywords, scheduled));

    [Fact]
    public async Task Importer_matches_airports_to_the_cities_they_serve()
    {
        var eddf = (await _svc.FindAirportAsync("EDDF"))!;
        Assert.Equal("Frankfurt am Main", eddf.City);
        Assert.Equal(763380, eddf.CityPopulation);
        Assert.False(eddf.IsCapital);

        // MUC is 28 km out of town and still counts fully; Stuttgart has no city in the list.
        Assert.Equal("München", (await _svc.FindAirportAsync("EDDM"))!.City);
        var edds = (await _svc.FindAirportAsync("EDDS"))!;
        Assert.Equal("", edds.City);
        Assert.Equal(0, edds.CityPopulation);

        // Weinheim is ~63 km from Frankfurt: the population fades with distance.
        var weinheim = (await _svc.FindAirportAsync("EDGZ"))!;
        Assert.InRange(weinheim.CityPopulation, 1, 763380 / 2);
    }

    [Fact]
    public async Task Capital_flag_and_outdated_data_without_cities()
    {
        var cities = GeoNamesCities.Read(new StringReader(CitiesTsv));
        Assert.Equal(3, cities.Count); // the admin area (class A) is skipped
        var ber = cities.Find(52.3667, 13.5033)!.Value; // BER is about 18 km from the centre
        Assert.True(ber.IsCapital);
        Assert.Equal("Berlin", ber.City);
        Assert.Null(cities.Find(0, 0));

        await _svc.ImportAirportsAsync(new StringReader(AirportsCsv), new StringReader(RunwaysCsv));
        Assert.True(await _svc.AirportDataOutdatedAsync());
    }

    [Fact]
    public async Task Search_criteria_limit_new_offers_and_the_market_is_capped()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);

        var search = new MissionSearch { MissionTypeIds = new HashSet<string> { "charter" }, DistanceMinNm = 100, ScheduledServiceOnly = true };
        var r = await _svc.SearchMarketAsync(search, rng: new Random(8));

        Assert.True(r.Created > 0);
        var offers = await OffersAsync();
        Assert.All(offers, o =>
        {
            Assert.Equal("charter", o.MissionTypeId);
            Assert.True(o.DistanceNm >= 100);
            Assert.Contains(o.Destination, new[] { "EDDM", "EDDS", "EDDN", "EDDB" });
        });

        for (int i = 0; i < 6; i++) await _svc.SearchMarketAsync(MissionSearch.Any with { }, rng: new Random(20 + i));
        Assert.True((await OffersAsync()).Count <= CareerService.MaxOffersPerAircraft);
    }

    [Fact]
    public async Task Scheduled_search_shares_the_hubs_but_caps_the_offers_per_destination()
    {
        await NewCareer(CareerPace.Relaxed);
        await _svc.AcquireAircraftAsync("a20n", Ownership.Rented);

        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "scheduled_pax" } }, rng: new Random(6));

        // Airline jobs need 150 nm+ and a large/medium airport; in the test data only EDDM and EDDB qualify, so the
        // offers share these hubs – at most 10 of the type each, then the search stops finding room.
        var offers = await OffersAsync();
        var airports = await _svc.GetAirportsAsync(offers.Select(o => o.Destination));
        Assert.All(offers, o => Assert.Equal(AirportSize.Large, airports[o.Destination].Size));
        Assert.Equal(2 * CareerService.MaxOffersPerDestination, offers.Count);
        Assert.All(offers.GroupBy(o => o.Destination), g => Assert.Equal(CareerService.MaxOffersPerDestination, g.Count()));

        // Another search adds nothing more there.
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "scheduled_pax" } }, rng: new Random(7));
        Assert.Equal(2 * CareerService.MaxOffersPerDestination, (await OffersAsync()).Count);
    }

    [Fact]
    public async Task Offers_use_the_career_passenger_and_bag_weight()
    {
        await NewCareer(CareerPace.Relaxed);
        var career = await _svc.GetCareerAsync();
        Assert.Equal(79.38, career.PassengerWeightKg);   // SimBrief's 175 lb
        Assert.Equal(22.68, career.BagWeightKg);         // and 50 lb per bag
        await _svc.AcquireAircraftAsync("a20n", Ownership.Rented);
        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateLoadWeightsAsync(10, 20));
        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateLoadWeightsAsync(80, 60));
        await _svc.UpdateLoadWeightsAsync(90, 20);

        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "scheduled_pax" } }, rng: new Random(3));

        var withPax = (await OffersAsync()).Where(o => o.Adults > 0).ToList();
        Assert.NotEmpty(withPax);
        // Like SimBrief: children weigh as adults; infants keep their lap mass.
        Assert.All(withPax, o =>
            Assert.Equal(90, (o.PassengerMassKg - o.Infants * PassengerMassTable.Default.InfantKg) / (o.Adults + o.Children), 1));
        // Standard: one bag of the set weight per seated passenger, as SimBrief adds them.
        Assert.All(withPax, o => Assert.Equal(20, o.BaggageKg / (o.Adults + o.Children), 1));

        // Detailed SimBrief load: bags vary per passenger around the set average (sent to SimBrief as freight).
        await _svc.UpdateSimBriefDetailedLoadAsync(true);
        await _svc.DebugClearMarketAsync();
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "scheduled_pax" } }, rng: new Random(3));
        var varied = (await OffersAsync()).Where(o => o.Adults > 0).ToList();
        var perBag = varied.Select(o => o.BaggageKg / (o.Adults + o.Children)).ToList();
        Assert.InRange(perBag.Average(), 18, 22);
        Assert.True(perBag.Distinct().Count() > perBag.Count / 2);
    }

    [Fact]
    public async Task Charter_search_keeps_the_capital_share()
    {
        await NewCareer(CareerPace.Relaxed);
        await _svc.AcquireAircraftAsync("a20n", Ownership.Rented);

        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "charter" } }, rng: new Random(8));

        var offers = await OffersAsync();
        Assert.NotEmpty(offers);
        Assert.True((await _svc.FindAirportAsync("EDDB"))!.IsCapital);
        double share = _svc.MissionType("charter").Destinations.MinCapitalShare;
        Assert.True(share > 0);
        Assert.True(offers.Count(o => o.Destination == "EDDB") >= Math.Floor(share * offers.Count),
            $"{offers.Count(o => o.Destination == "EDDB")} of {offers.Count} to Berlin");
    }

    [Fact]
    public async Task Ferry_flight_books_costs_and_moves_the_aircraft()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(1));
        Assert.NotEmpty(await OffersAsync());
        decimal cashBefore = (await _svc.GetCareerAsync()).Cash;

        var estimate = await _svc.EstimateRelocationAsync(plane.Id, "eddm");
        Assert.InRange(estimate.DistanceNm, 150, 175);
        Assert.Contains(estimate.Costs, c => c.Category == LedgerCategory.Rent);
        Assert.Contains(estimate.Costs, c => c.Category == LedgerCategory.Fuel);

        var done = await _svc.RelocateAircraftAsync(plane.Id, "eddm", ferryFlight: true);
        var career = await _svc.GetCareerAsync();
        Assert.Equal(cashBefore - done!.Total, career.Cash);
        var moved = (await _svc.GetFleetAsync()).Single();
        Assert.Equal("EDDM", moved.Location);
        Assert.False(moved.IsAvailable(career.GameTime));
        Assert.Equal("Ferry flight to EDDM", moved.UnavailableReason);
        Assert.Equal(1, moved.Cycles);
        Assert.Empty(await OffersAsync());
    }

    [Fact]
    public async Task Debug_cash_and_reputation_changes_keep_the_ledger_consistent()
    {
        await NewCareer();
        await _svc.SetCashAsync(1_000_000m);
        await _svc.SetCashAsync(250_000m);

        var career = await _svc.GetCareerAsync();
        Assert.Equal(250_000m, career.Cash);
        var ledger = await _svc.GetLedgerAsync();
        Assert.Equal(career.Cash, ledger.Sum(l => l.Amount));
        Assert.Equal(2, ledger.Count(l => l.Category == LedgerCategory.Adjustment));

        await _svc.SetReputationAsync(80);
        Assert.Equal(80, (await _svc.GetCareerAsync()).Reputation);
        await Assert.ThrowsAsync<CareerException>(() => _svc.SetReputationAsync(101));
    }

    [Fact]
    public async Task Debug_aircraft_tools_and_instant_completion()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        string home = plane.Location;
        // A paid ferry flight leaves the aircraft unavailable for its block time.
        await _svc.RelocateAircraftAsync(plane.Id, "EDDM", ferryFlight: true);
        Assert.False((await _svc.GetFleetAsync()).Single().IsAvailable((await _svc.GetCareerAsync()).GameTime));

        await _svc.DebugSetAircraftAsync(plane.Id, condition: 40, clearDowntime: true, location: home);
        var career = await _svc.GetCareerAsync();
        var moved = (await _svc.GetFleetAsync()).Single();
        Assert.True(moved.IsAvailable(career.GameTime));
        Assert.Equal(40, moved.Condition);
        Assert.Equal(home, moved.Location);
        await Assert.ThrowsAsync<CareerException>(() => _svc.DebugSetAircraftAsync(plane.Id, location: "XXXX"));

        // Instant completion settles a perfect flight and moves the aircraft.
        await _svc.RefreshMarketAsync(new Random(3));
        var offer = (await OffersAsync()).First();
        await _svc.AcceptAsync(offer.Id);
        var result = await _svc.DebugCompleteContractAsync(offer.Id);
        Assert.Equal(FlightOutcome.Completed, result.Outcome);
        Assert.Equal(offer.Destination, (await _svc.GetFleetAsync()).Single().Location);
        Assert.Single(await _svc.GetContractsAsync(ContractStatus.Completed));
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Category == LedgerCategory.MissionRevenue);
    }

    [Fact]
    public async Task Hubs_are_opened_made_main_and_closed()
    {
        var career = await NewCareer(CareerPace.Arcade);
        var main = Assert.Single(await _svc.GetHubsAsync());
        Assert.Equal(("EDDF", true), (main.Hub.Ident, main.Hub.IsMain));

        decimal cash = career.Cash;
        await _svc.OpenHubAsync("eddm");
        Assert.Equal(cash - HubEconomics.OpeningCost(AirportSize.Large), (await _svc.GetCareerAsync()).Cash);
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Category == LedgerCategory.Station && l.Description.Contains("EDDM"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.OpenHubAsync("EDDM"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.OpenHubAsync("ZZZZ"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.CloseHubAsync("EDDF"));   // the main hub

        var atMunich = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        var atFrankfurt = await _svc.AcquireAircraftAsync("c172", Ownership.Leased);
        await _svc.AssignAircraftHubAsync(atMunich.Id, "EDDM");
        await Assert.ThrowsAsync<CareerException>(() => _svc.AssignAircraftHubAsync(atMunich.Id, "EDDS"));
        var hubs = await _svc.GetHubsAsync();
        Assert.Equal(atMunich.Id, Assert.Single(hubs.Single(h => h.Hub.Ident == "EDDM").Aircraft).Id);

        // A new main hub: aircraft based at the old one stay there.
        await _svc.SetMainHubAsync("EDDM");
        career = await _svc.GetCareerAsync();
        Assert.Equal("EDDM", career.HomeBase);
        var fleet = await _svc.GetFleetAsync();
        Assert.Equal("EDDM", CareerService.HubOf(career, fleet.Single(f => f.Id == atMunich.Id)));
        Assert.Equal("EDDF", CareerService.HubOf(career, fleet.Single(f => f.Id == atFrankfurt.Id)));

        // Closing a hub bases its aircraft at the main hub.
        await _svc.CloseHubAsync("EDDF");
        fleet = await _svc.GetFleetAsync();
        Assert.All(fleet, f => Assert.Equal("EDDM", CareerService.HubOf(career, f)));
        Assert.Equal("EDDM", Assert.Single(await _svc.GetHubsAsync()).Hub.Ident);
    }

    [Fact]
    public async Task Closing_the_main_hub_hands_over_to_the_chosen_hub()
    {
        await NewCareer(CareerPace.Arcade);
        await _svc.OpenHubAsync("EDDM");
        var atMain = await _svc.AcquireAircraftAsync("c172", Ownership.Leased);
        var atMunich = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        await _svc.AssignAircraftHubAsync(atMunich.Id, "EDDM");

        await Assert.ThrowsAsync<CareerException>(() => _svc.CloseHubAsync("EDDF", "EDDF"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.CloseHubAsync("EDDF", "EDDS"));   // not a hub
        Assert.Equal(2, (await _svc.GetHubsAsync()).Count);

        await _svc.CloseHubAsync("EDDF", "EDDM");
        Assert.Equal("EDDM", (await _svc.GetCareerAsync()).HomeBase);
        var hub = Assert.Single(await _svc.GetHubsAsync());
        Assert.Equal(("EDDM", true), (hub.Hub.Ident, hub.Hub.IsMain));
        Assert.Equal(new[] { atMain.Id, atMunich.Id }.Order(), hub.Aircraft.Select(a => a.Id).Order());
        Assert.All(await _svc.GetFleetAsync(), f => Assert.Null(f.HubIdent));

        await Assert.ThrowsAsync<CareerException>(() => _svc.CloseHubAsync("EDDM"));   // the last one
    }

    [Fact]
    public async Task Flights_pay_the_station_fee_and_get_hub_rates_at_hubs()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        await _svc.SearchMarketAsync(CargoSearch);
        var job = (await OffersAsync()).First(o => o.PackageId is null);
        await _svc.AcceptAsync(job.Id);
        var s = await _svc.DebugCompleteContractAsync(job.Id);

        // EDDF is a large airport: 100 €/BH, a Caravan (MTOW below 5.7 t) pays 30 %.
        var fee = Assert.Single(s.Lines, l => l.Category == LedgerCategory.Station);
        Assert.Equal(-Math.Round(30m * (decimal)s.BlockHours, 2), fee.Amount);
        var eddf = (await _svc.FindAirportAsync("EDDF"))!;
        var arrival = (await _svc.FindAirportAsync(job.Destination))!;
        var economy = new EconomyTables();
        decimal handling = Math.Round(CostModel.Handling(economy, eddf, job.TotalPassengers, job.CargoKg + job.BaggageKg) * HubEconomics.HandlingFactor, 2)
                           + CostModel.Handling(economy, arrival, job.TotalPassengers, job.CargoKg + job.BaggageKg);
        Assert.Equal(-handling, s.Lines.Single(l => l.Category == LedgerCategory.Handling).Amount);
        Assert.Contains(s.Lines, l => l.Category == LedgerCategory.Fuel);
    }

    [Fact]
    public async Task The_own_hangar_repairs_cheaper_and_faster()
    {
        var career = await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        await using (var db = _factory.CreateDbContext())
        {
            var a = await db.Fleet.SingleAsync();
            a.ComponentWear = new AircraftWear(new Dictionary<int, double> { [37] = 0.6, [40] = 0.8 }).Serialize();
            await db.SaveChangesAsync();
        }
        plane = (await _svc.GetFleetAsync()).Single();
        var profile = _svc.Profile(plane.ProfileId);
        decimal cash = (await _svc.GetCareerAsync()).Cash;
        var engineCost = FleetEconomics.ComponentRepairCost(profile, plane.Components, [40]);

        await _svc.RepairComponentsAsync(plane.Id, [40]);
        plane = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(cash - Math.Round(engineCost * HubEconomics.MaintenanceCostFactor, 0), (await _svc.GetCareerAsync()).Cash);
        Assert.Equal(career.GameTime + TimeSpan.FromHours(12), plane.UnavailableUntil);   // engine: 24 h elsewhere
    }

    [Fact]
    public async Task The_network_map_offers_hubs_and_route_destinations_by_the_quoting_rules()
    {
        await NewCareer(CareerPace.Arcade);
        var germanyFar = new MapView(47, 5, 55.5, 15.5, 4);
        var germanyNear = germanyFar with { Zoom = CareerService.MapZoomSmall };

        // Zoomed out only large airports, never an existing hub; zoomed in the smaller ones too, each with its opening cost.
        var far = await _svc.GetHubCandidatesAsync(germanyFar);
        Assert.NotEmpty(far);
        Assert.All(far, a => Assert.Equal(AirportSize.Large, a.Size));
        Assert.DoesNotContain(far, a => a.Ident == "EDDF");
        var near = await _svc.GetHubCandidatesAsync(germanyNear);
        Assert.True(near.Count > far.Count);
        Assert.Contains(near, a => a.Size != AirportSize.Large);
        Assert.All(near, a => Assert.Equal(HubEconomics.OpeningCost(a.Size), a.Cost));
        Assert.Empty(await _svc.GetHubCandidatesAsync(new MapView(-10, 100, -5, 110, 8)));
        await _svc.OpenHubAsync("EDDM");
        Assert.DoesNotContain(await _svc.GetHubCandidatesAsync(germanyNear), a => a.Ident == "EDDM");

        // Route destinations: what QuoteRouteAsync accepts, flyable when the quote names an aircraft of the fleet.
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        Assert.Empty(await _svc.GetRouteCandidatesAsync("EDDS", germanyNear));   // not a hub
        var destinations = await _svc.GetRouteCandidatesAsync("EDDF", germanyNear);
        Assert.Contains(destinations, a => a.Ident == "EDDM");
        Assert.DoesNotContain(destinations, a => a.Ident == "EDDF");
        foreach (var d in destinations.Take(8))
        {
            var quote = await _svc.QuoteRouteAsync("EDDF", d.Ident);
            Assert.Equal((quote.Cost, quote.Aircraft.Count > 0), (d.Cost, d.Flyable));
            Assert.Equal(quote.DistanceNm, d.DistanceNm!.Value, 6);
        }
        await _svc.OpenRouteAsync("EDDF", "EDDM", "scheduled_regional");
        Assert.DoesNotContain(await _svc.GetRouteCandidatesAsync("EDDF", germanyNear), a => a.Ident == "EDDM");
    }

    [Theory]
    [InlineData(10, 0, 20, true)]
    [InlineData(-150, 170, -160, false)]
    [InlineData(175, 170, 190, true)]          // a view across the antimeridian, as Leaflet reports it
    [InlineData(-175, 170, 190, true)]
    [InlineData(-175, -370, -10, true)]        // wider than the world
    public void Map_longitudes_wrap_around_the_world(double lon, double west, double east, bool inside) =>
        Assert.Equal(inside, CareerService.InLongitudes(lon, west, east));

    [Fact]
    public async Task Routes_put_scheduled_round_trips_on_the_market_and_build_demand()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await Assert.ThrowsAsync<CareerException>(() => _svc.QuoteRouteAsync("EDDF", "EDDF"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.QuoteRouteAsync("EDDM", "EDDF"));   // not a hub

        var quote = await _svc.QuoteRouteAsync("EDDF", "eddm");
        Assert.Equal("EDDM", quote.Destination.Ident);
        Assert.Equal(HubEconomics.RouteOpeningCost(quote.Hub, quote.Destination), quote.Cost);
        Assert.Contains(quote.Types, t => t.Id == "scheduled_regional");
        Assert.Equal(plane.Id, Assert.Single(quote.Aircraft).Id);
        decimal cash = (await _svc.GetCareerAsync()).Cash;
        var route = await _svc.OpenRouteAsync("EDDF", "EDDM", "scheduled_regional");
        Assert.Equal(cash - quote.Cost, (await _svc.GetCareerAsync()).Cash);
        await Assert.ThrowsAsync<CareerException>(() => _svc.OpenRouteAsync("EDDF", "EDDM", "scheduled_regional"));
        Assert.Equal(1, (await _svc.GetHubsAsync()).Single().Routes);

        // One round trip per route and aircraft, kept on top of the market and not made twice.
        await _svc.SearchMarketAsync(MissionSearch.Any);
        var legs = (await _svc.GetContractsAsync(ContractStatus.Offered)).Where(o => o.RouteId == route.Id).OrderBy(o => o.PackageLeg).ToList();
        Assert.Equal(2, legs.Count);
        Assert.Equal(("EDDF", "EDDM", "EDDM", "EDDF"), (legs[0].Origin, legs[0].Destination, legs[1].Origin, legs[1].Destination));
        Assert.Equal(legs[0].FlightNumber + 1, legs[1].FlightNumber);
        Assert.All(legs, l => Assert.Equal("scheduled_regional", l.MissionTypeId));
        await _svc.SearchMarketAsync(MissionSearch.Any);
        Assert.Equal(2, (await _svc.GetContractsAsync(ContractStatus.Offered)).Count(o => o.RouteId == route.Id));

        // Flying it builds demand and lands in the route's figures.
        await _svc.AcceptAsync(legs[0].Id);
        await _svc.DebugCompleteContractAsync(legs[0].Id);
        var overview = Assert.Single(await _svc.GetRoutesAsync());
        Assert.Equal(1, overview.Route.Flights);
        Assert.Equal(RouteDemand.Start + 0.08, overview.Demand, 6);
        Assert.True(overview.Revenue > 0);
        Assert.Equal(route.Id, Assert.Single(await _svc.GetFlightsAsync()).RouteId);

        // Closing the route removes its offers but not the accepted return leg.
        await _svc.CloseRouteAsync(route.Id);
        Assert.Empty(await _svc.GetRoutesAsync());
        Assert.Contains(await _svc.GetContractsAsync(ContractStatus.Accepted), c => c.Id == legs[1].Id);
    }

    private async Task<(MissionContract Outbound, MissionContract Return)> CharterPackageAsync(int seed = 6)
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("kingair350", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "charter", "air_taxi" } }, rng: new Random(seed));
        var all = await _svc.GetContractsAsync(ContractStatus.Offered);
        var outbound = all.First(o => o.PackageLeg == 1 && o.Kind == PackageKind.Return);
        return (outbound, all.Single(o => o.PackageId == outbound.PackageId && o.IsFollowUpLeg));
    }

    [Fact]
    public async Task Scheduled_flights_keep_one_flight_number_per_route_and_return_legs_take_the_next()
    {
        await NewCareer(CareerPace.Relaxed);
        await _svc.AcquireAircraftAsync("a20n", Ownership.Rented);
        var scheduled = new MissionSearch { MissionTypeIds = new HashSet<string> { "scheduled_pax" } };
        await _svc.SearchMarketAsync(scheduled);
        await _svc.SearchMarketAsync(scheduled);
        var offers = await _svc.GetContractsAsync(ContractStatus.Offered);

        Assert.All(offers, o => Assert.NotNull(o.FlightNumber));
        var outbound = offers.Where(o => !o.IsFollowUpLeg).ToList();
        Assert.All(outbound, o => Assert.Equal(1, o.FlightNumber!.Value % 2));
        Assert.All(outbound.GroupBy(o => (o.Origin, o.Destination)), route => Assert.Single(route.Select(o => o.FlightNumber).Distinct()));
        Assert.Contains(outbound.GroupBy(o => (o.Origin, o.Destination)), route => route.Count() > 1);
        foreach (var back in offers.Where(o => o.IsFollowUpLeg))
            Assert.Equal(offers.Single(o => o.PackageId == back.PackageId && !o.IsFollowUpLeg).FlightNumber + 1, back.FlightNumber);

        // Other jobs draw a number from 1000–9999; it ends up in the logbook.
        await _svc.SearchMarketAsync(CargoSearch with { MissionTypeIds = new HashSet<string> { "charter" } });
        var charter = (await _svc.GetContractsAsync(ContractStatus.Offered)).Where(o => o.MissionTypeId == "charter" && !o.IsFollowUpLeg).ToList();
        Assert.NotEmpty(charter);
        Assert.All(charter, o => Assert.InRange(o.FlightNumber!.Value, 1000, 9999));
        await _svc.AcceptAsync(charter[0].Id);
        await _svc.DebugCompleteContractAsync(charter[0].Id);
        Assert.Equal(charter[0].FlightNumber, (await _svc.GetFlightsAsync()).Single().FlightNumber);
    }

    [Fact]
    public async Task Airline_profile_is_edited_and_codes_default_to_the_name()
    {
        var career = await NewCareer();
        Assert.Equal("TAS", CareerService.AirlineIcaoOf(career));   // "Test Air"
        Assert.Equal("TEST", CareerService.AirlineTelephonyOf(career));

        // A new home base must be a hub: it becomes the main hub.
        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateAirlineAsync("Sky Career Air", null, null, "Jane", "EDDM"));
        await using (var db = _factory.CreateDbContext())
        {
            db.Hubs.Add(new Hub { CareerId = career.Id, Ident = "EDDM" });
            await db.SaveChangesAsync();
        }
        await _svc.UpdateAirlineAsync("Sky Career Air", " sca ", "", "Jane", "eddm");
        career = await _svc.GetCareerAsync();
        Assert.Equal(("Sky Career Air", "SCA", null, "Jane", "EDDM"), (career.AirlineName, career.AirlineIcao, career.AirlineTelephony, career.Name, career.HomeBase));
        Assert.Equal("SKY CAREER", CareerService.AirlineTelephonyOf(career));
        Assert.Equal("SCA1234", CareerService.CallsignOf(career, new MissionContract { MissionTypeId = "x", Origin = "A", Destination = "B", FlightNumber = 1234 }));

        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateAirlineAsync("Sky Career Air", "SC1", null, "Jane", "EDDM"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateAirlineAsync("Sky Career Air", null, "SKY-CAREER", "Jane", "EDDM"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateAirlineAsync("Sky Career Air", null, null, "Jane", "ZZZZ"));
        await Assert.ThrowsAsync<CareerException>(() => _svc.UpdateAirlineAsync(" ", null, null, "Jane", "EDDM"));

        // Key figures after a flight.
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(CargoSearch);
        var job = (await OffersAsync()).First();
        await _svc.AcceptAsync(job.Id);
        await _svc.DebugCompleteContractAsync(job.Id);
        var o = await _svc.GetAirlineOverviewAsync();
        Assert.Equal((0, 0, 1, 1), (o.Owned, o.Leased, o.Rented, o.Flights));
        Assert.True(o.Revenue > 0 && o.BlockHours > 0);
        Assert.NotNull(o.OnTimeShare);
        Assert.Equal(StandardMissionGenerator.ReputationFactor(o.Reputation) - 1, o.PayBonus);
    }

    [Fact]
    public async Task Return_flights_are_accepted_and_paid_as_a_package()
    {
        var (outbound, back) = await CharterPackageAsync();
        Assert.Equal(outbound.Destination, back.Origin);
        Assert.Equal(outbound.Origin, back.Destination);

        // The return leg can't be taken alone, but stays on the market with its outbound.
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcceptAsync(back.Id));
        await _svc.RefreshMarketAsync(new Random(7));
        Assert.Contains(await _svc.GetContractsAsync(ContractStatus.Offered), o => o.Id == back.Id);

        await _svc.AcceptAsync(outbound.Id);
        Assert.Equal(2, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Count);
        var first = await _svc.DebugCompleteContractAsync(outbound.Id);
        Assert.DoesNotContain(first.Lines, l => l.Description == "Return flight bonus");
        Assert.Equal(back.Origin, (await _svc.GetFleetAsync()).Single().Location);
        Assert.Equal(back.Id, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().Id);

        var second = await _svc.DebugCompleteContractAsync(back.Id);
        var bonus = Assert.Single(second.Lines, l => l.Description == "Return flight bonus");
        var rule = _svc.MissionType(back.MissionTypeId).ReturnFlight!;
        Assert.Equal(Math.Round(rule.Bonus * (outbound.Payout + back.Payout), 0), bonus.Amount);
        Assert.Equal(outbound.Origin, (await _svc.GetFleetAsync()).Single().Location);
    }

    [Fact]
    public async Task A_multi_stop_run_is_flown_leg_by_leg_and_the_last_leg_pays_the_bonus()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "milk_run" } }, rng: new Random(4));
        var offered = await _svc.GetContractsAsync(ContractStatus.Offered);
        var first = offered.First(o => o.PackageLeg == 1 && o.Kind == PackageKind.MultiStop);
        var legs = offered.Where(o => o.PackageId == first.PackageId).OrderBy(o => o.PackageLeg).ToList();
        Assert.InRange(legs.Count, 3, 4);
        Assert.All(legs, l => Assert.Equal(legs.Count, l.LegCount));
        Assert.Equal(legs.Select((_, i) => first.FlightNumber + i), legs.Select(l => l.FlightNumber));

        // Only the first leg can be taken, the rest come with it; the market keeps the package while it can start.
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcceptAsync(legs[1].Id));
        await _svc.AcceptAsync(first.Id);
        Assert.Equal(legs.Count, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Count);

        for (int i = 0; i < legs.Count; i++)
        {
            var s = await _svc.DebugCompleteContractAsync(legs[i].Id);
            Assert.Equal(legs[i].Destination, (await _svc.GetFleetAsync()).Single().Location);
            var bonus = s.Lines.Where(l => l.Description.StartsWith("Package bonus")).ToList();
            if (i < legs.Count - 1) Assert.Empty(bonus);
            else Assert.Equal(Math.Round(0.25m * legs.Sum(l => l.Payout), 0), Assert.Single(bonus).Amount);
        }
        Assert.Equal(first.Origin, (await _svc.GetFleetAsync()).Single().Location);
    }

    private async Task AddAirportAsync(string ident, double lat, double lon, AirportSize size = AirportSize.Medium)
    {
        await using var db = _factory.CreateDbContext();
        db.Airports.Add(new AirportRow { Ident = ident, Name = ident, Latitude = lat, Longitude = lon, Size = size, LongestRunwayM = 2500, LongestPavedRunwayM = 2500, Surfaces = "Paved", Country = "FR" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_delivered_aircraft_costs_the_ferry_and_is_unavailable_meanwhile()
    {
        await NewCareer();
        await AddAirportAsync("EDMA", 48.4253, 10.9317);   // Augsburg, delivery airport of the H145
        decimal cash = (await _svc.GetCareerAsync()).Cash;
        var quote = await _svc.QuoteDeliveryAsync("h145");
        Assert.True(quote.Needed);
        Assert.Empty(quote.Stops);

        var heli = await _svc.AcquireAircraftAsync("h145", Ownership.Leased, delivery: DeliveryMode.Delivered);
        Assert.Equal("EDDF", heli.Location);
        Assert.False(heli.IsAvailable((await _svc.GetCareerAsync()).GameTime));
        var ledger = await _svc.GetLedgerAsync();
        Assert.Contains(ledger, l => l.Description.StartsWith("Delivery flight") && l.Amount == -Math.Round(quote.Delivery!.Total, 0));
        Assert.Empty(await _svc.GetContractsAsync(ContractStatus.Accepted));
        // Rentals and profiles without a known delivery airport are ready at the home base at once.
        Assert.True((await _svc.AcquireAircraftAsync("c208b", Ownership.Rented)).IsAvailable((await _svc.GetCareerAsync()).GameTime));
        Assert.True(cash > (await _svc.GetCareerAsync()).Cash);
    }

    [Fact]
    public async Task A_new_aircraft_comes_from_the_delivery_centre_nearest_to_the_home_base()
    {
        await NewCareer(CareerPace.Arcade);
        await AddAirportAsync("KIDP", 39.8255, -86.2961);   // the Skyhawk's factory in Indiana
        await AddAirportAsync("EDDL", 51.2895, 6.7668, AirportSize.Large);
        await AddAirportAsync("WSSL", 1.4156, 103.8667);
        Assert.Contains("EDDL", _svc.Profile("c172").DeliveryCentres);

        var quote = await _svc.QuoteDeliveryAsync("c172");
        Assert.Equal("EDDL", quote.From!.Ident);
        Assert.Empty(quote.Stops);
        // A used aircraft still comes from its seller.
        Assert.Equal("KIDP", (await _svc.QuoteDeliveryAsync("c172", "KIDP")).From!.Ident);
        // A centre that is the home base: ready there at once.
        await _svc.OpenHubAsync("EDDL");
        await _svc.SetMainHubAsync("EDDL");
        Assert.False((await _svc.QuoteDeliveryAsync("c172")).Needed);
    }

    [Fact]
    public async Task A_new_aircraft_goes_to_the_chosen_hub()
    {
        await NewCareer(CareerPace.Arcade);
        await _svc.OpenHubAsync("EDDM");
        await AddAirportAsync("EDMA", 48.4253, 10.9317);   // Augsburg, delivery airport of the H145
        var toMain = await _svc.QuoteDeliveryAsync("h145");
        var toMunich = await _svc.QuoteDeliveryAsync("h145", hubIdent: "eddm");
        Assert.Equal(("EDDF", "EDDM"), (toMain.Hub.Ident, toMunich.Hub.Ident));
        Assert.True(toMunich.Delivery!.Total < toMain.Delivery!.Total);

        var delivered = await _svc.AcquireAircraftAsync("h145", Ownership.Leased, hubIdent: "EDDM");
        Assert.Equal(("EDDM", "EDDM"), (delivered.Location, delivered.HubIdent));
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Description.StartsWith("Delivery flight") && l.Amount == -Math.Round(toMunich.Delivery.Total, 0));

        var pickedUp = await _svc.AcquireAircraftAsync("h145", Ownership.Leased, delivery: DeliveryMode.PickUp, hubIdent: "EDDM");
        Assert.Equal(("EDMA", "EDDM"), (pickedUp.Location, pickedUp.HubIdent));
        Assert.Equal("EDDM", (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single(c => c.AircraftId == pickedUp.Id).Destination);

        var rented = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented, hubIdent: "EDDM");
        Assert.Equal(("EDDM", "EDDM"), (rented.Location, rented.HubIdent));
        // The main hub is stored as null, like everywhere else.
        Assert.Null((await _svc.AcquireAircraftAsync("c208b", Ownership.Rented, hubIdent: "EDDF")).HubIdent);

        int fleet = (await _svc.GetFleetAsync()).Count;
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcquireAircraftAsync("c208b", Ownership.Rented, hubIdent: "EDDS"));   // not a hub
        Assert.Equal(fleet, (await _svc.GetFleetAsync()).Count);

        var listing = (await _svc.GetUsedMarketAsync()).Where(l => l.SellerIdent != "EDDM").MinBy(l => l.Price)!;
        var used = await _svc.BuyUsedAircraftAsync(listing.Key, hubIdent: "EDDM");
        Assert.Equal(("EDDM", "EDDM"), (used.Location, used.HubIdent));
        Assert.False(used.IsAvailable((await _svc.GetCareerAsync()).GameTime));
    }

    [Fact]
    public async Task A_picked_up_aircraft_waits_at_the_factory_with_its_delivery_jobs()
    {
        await NewCareer();
        // A made-up factory 600 nm from Frankfurt with a medium airport halfway: beyond the Skyhawk's leg range, one fuel stop.
        await AddAirportAsync("KIDP", 42.0, 0.0);
        await AddAirportAsync("XMID", 46.0, 4.3);
        var quote = await _svc.QuoteDeliveryAsync("c172");
        Assert.Equal("XMID", Assert.Single(quote.Stops).Ident);

        var plane = await _svc.AcquireAircraftAsync("c172", Ownership.Leased, delivery: DeliveryMode.PickUp);
        Assert.Equal("KIDP", plane.Location);
        Assert.DoesNotContain(await _svc.GetLedgerAsync(), l => l.Description.StartsWith("Delivery flight"));
        var legs = (await _svc.GetContractsAsync(ContractStatus.Accepted)).OrderBy(c => c.PackageLeg).ToList();
        Assert.Equal(["KIDP→XMID", "XMID→EDDF"], legs.Select(l => $"{l.Origin}→{l.Destination}"));
        Assert.All(legs, l => Assert.Equal((CareerService.DeliveryMissionType, PackageKind.Delivery, 0m), (l.MissionTypeId, l.Kind, l.Payout)));

        foreach (var leg in legs) await _svc.DebugCompleteContractAsync(leg.Id);
        Assert.Equal("EDDF", (await _svc.GetFleetAsync()).Single().Location);
        // Delivery jobs never show up on the market.
        await _svc.RefreshMarketAsync(new Random(1));
        Assert.DoesNotContain(await _svc.GetContractsAsync(ContractStatus.Offered), o => o.MissionTypeId == CareerService.DeliveryMissionType);
    }

    [Fact]
    public async Task Clients_get_jobs_and_their_standing_follows_the_flights()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "cargo_feeder" } }, rng: new Random(5));
        var offers = (await _svc.GetContractsAsync(ContractStatus.Offered)).Where(o => !o.IsFollowUpLeg).ToList();
        // Kestrel Mining and Swiftline Express both hand out cargo feeder jobs; about 60 % of the offers have a client.
        Assert.InRange(offers.Count(o => o.ClientId is not null) / (double)offers.Count, 0.35, 0.85);
        Assert.All(offers.Where(o => o.ClientId is not null), o => Assert.Contains(o.ClientId, new[] { "kestrel_mining", "swiftline_express" }));

        var job = offers.First(o => o.ClientId is not null && o.PackageId is null);
        await _svc.AcceptAsync(job.Id);
        var s = await _svc.DebugCompleteContractAsync(job.Id);
        Assert.StartsWith(_svc.Client(job.ClientId)!.Name + ": standing +", s.ClientNote);
        var standing = (await _svc.GetClientsAsync()).Single(c => c.Client.Id == job.ClientId).Standing;
        Assert.Equal(ClientStandings.Start + ClientStandings.Change(s.Outcome, s.Score.Total), standing.Standing);
        Assert.Equal(1, standing.FlightsFlown);
    }

    [Fact]
    public async Task A_series_pays_its_bonus_when_completed_and_costs_standing_when_missed()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await Assert.ThrowsAsync<CareerException>(() => _svc.StartSeriesAsync("swiftline_express"));   // bronze
        await using (var db = _factory.CreateDbContext())
        {
            db.ClientStandings.Add(new ClientStanding { CareerId = (await _svc.GetCareerAsync()).Id, ClientId = "swiftline_express", Standing = 50 });
            await db.SaveChangesAsync();
        }
        Assert.True((await _svc.GetClientsAsync()).Single(c => c.Client.Id == "swiftline_express").CanStartSeries);
        await _svc.StartSeriesAsync("swiftline_express");
        await Assert.ThrowsAsync<CareerException>(() => _svc.StartSeriesAsync("swiftline_express"));

        decimal payouts = 0;
        SettlementResult? last = null;
        for (int flight = 0; flight < ClientStandings.SeriesTarget(50); flight++)
        {
            await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "cargo_feeder", "milk_run" } }, rng: new Random(20 + flight));
            var job = (await _svc.GetContractsAsync(ContractStatus.Offered)).First(o => o.ClientId == "swiftline_express" && o.PackageId is null);
            await _svc.AcceptAsync(job.Id);
            last = await _svc.DebugCompleteContractAsync(job.Id);
            payouts += job.Payout;
        }
        var bonus = Assert.Single(last!.Lines, l => l.Description.StartsWith("Series bonus"));
        Assert.Equal(Math.Round(payouts * ClientStandings.SeriesBonus, 0), bonus.Amount);
        Assert.False((await _svc.GetClientsAsync()).Single(c => c.Client.Id == "swiftline_express").Standing.HasSeries);

        // A second series left to expire costs standing.
        int before = (await _svc.GetClientsAsync()).Single(c => c.Client.Id == "swiftline_express").Standing.Standing;
        await _svc.StartSeriesAsync("swiftline_express");
        await _svc.WaitAsync(TimeSpan.FromDays(ClientStandings.SeriesDays + 1));
        var after = (await _svc.GetClientsAsync()).Single(c => c.Client.Id == "swiftline_express").Standing;
        Assert.False(after.HasSeries);
        Assert.Equal(before - ClientStandings.SeriesStanding, after.Standing);
    }

    [Fact]
    public async Task A_story_chain_unlocks_with_standing_and_is_flown_step_by_step()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(MissionSearch.Any);
        Assert.DoesNotContain(await _svc.GetContractsAsync(ContractStatus.Offered), o => o.ChainId is not null);   // standing 10 < 30

        await using (var db = _factory.CreateDbContext())
        {
            db.ClientStandings.Add(new ClientStanding { CareerId = (await _svc.GetCareerAsync()).Id, ClientId = "kestrel_mining", Standing = 30 });
            await db.SaveChangesAsync();
        }
        var chain = _svc.Client("kestrel_mining")!.Chains.Single();
        for (int step = 0; step < 2; step++)
        {
            // Step 2 needs a grass strip 30–150 nm away: from Stuttgart that is Weinheim (the test data has few strips).
            if (step == 1 && (await _svc.GetFleetAsync()).Single() is { Location: not "EDDS" } plane)
                await _svc.RelocateAircraftAsync(plane.Id, "EDDS", ferryFlight: false);
            await _svc.SearchMarketAsync(MissionSearch.Any);
            var story = Assert.Single(await _svc.GetContractsAsync(ContractStatus.Offered), o => o.ChainId == chain.Id);
            Assert.Equal(step, story.ChainStep);
            Assert.Equal("kestrel_mining", story.ClientId);
            Assert.Equal(chain.Steps[step].MissionType, story.MissionTypeId);
            Assert.True(story.ExpiresAt > (await _svc.GetCareerAsync()).GameTime.AddDays(20));
            // A second search doesn't add the same step again.
            await _svc.SearchMarketAsync(MissionSearch.Any);
            Assert.Single(await _svc.GetContractsAsync(ContractStatus.Offered), o => o.ChainId == chain.Id);

            await _svc.AcceptAsync(story.Id);
            var s = await _svc.DebugCompleteContractAsync(story.Id);
            Assert.Equal(Math.Round(story.Payout * chain.Steps[step].Bonus, 0), Assert.Single(s.Lines, l => l.Description.StartsWith("Story bonus")).Amount);
            Assert.Contains($"step {step + 1} of {chain.Steps.Count}", s.ClientNote);
        }
        var overview = (await _svc.GetClientsAsync()).Single(c => c.Client.Id == "kestrel_mining");
        Assert.Equal(2, overview.Standing.ChainStep);
        Assert.Equal(chain.Steps[2].Title, overview.NextStep!.Title);
    }

    [Fact]
    public async Task Cancelling_a_middle_leg_cancels_only_the_legs_after_it()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "milk_run" } }, rng: new Random(4));
        var offered = await _svc.GetContractsAsync(ContractStatus.Offered);
        var first = offered.First(o => o.PackageLeg == 1 && o.Kind == PackageKind.MultiStop);
        var legs = offered.Where(o => o.PackageId == first.PackageId).OrderBy(o => o.PackageLeg).ToList();
        await _svc.AcceptAsync(first.Id);
        await _svc.DebugCompleteContractAsync(legs[0].Id);

        await _svc.CancelAsync(legs[1].Id);
        Assert.Empty(await _svc.GetContractsAsync(ContractStatus.Accepted));
        Assert.Equal(legs.Count - 1, (await _svc.GetContractsAsync(ContractStatus.Cancelled)).Count);
        Assert.Single(await _svc.GetContractsAsync(ContractStatus.Completed));
    }

    [Fact]
    public async Task Cancelling_the_outbound_cancels_the_package_and_a_diversion_loses_the_bonus()
    {
        var (outbound, back) = await CharterPackageAsync();
        await _svc.AcceptAsync(outbound.Id);
        decimal cash = (await _svc.GetCareerAsync()).Cash;
        await _svc.CancelAsync(outbound.Id);
        Assert.Empty(await _svc.GetContractsAsync(ContractStatus.Accepted));
        Assert.Equal(2, (await _svc.GetContractsAsync(ContractStatus.Cancelled)).Count);
        Assert.Equal(cash - Math.Round(outbound.Payout * 0.1m, 0) - Math.Round(back.Payout * 0.1m, 0), (await _svc.GetCareerAsync()).Cash);

        // Second package: the outbound ends back at its origin (diversion), so the return leg pays no bonus.
        (outbound, back) = await CharterPackageAsync(8);
        await _svc.AcceptAsync(outbound.Id);
        await _svc.StartFlightAsync(outbound.Id);
        var origin = (await _svc.FindAirportAsync(outbound.Origin))!;
        var diverted = await _svc.CompleteFlightAsync(outbound.Id, new FlightResult
        {
            AirTime = TimeSpan.FromMinutes(40), BlockTime = TimeSpan.FromMinutes(50), FuelUsedKg = 200, FinalPosition = origin.Position
        });
        Assert.Equal(FlightOutcome.Diverted, diverted.Outcome);
        Assert.Equal(back.Id, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().Id);
        var second = await _svc.DebugCompleteContractAsync(back.Id);
        Assert.DoesNotContain(second.Lines, l => l.Description == "Return flight bonus");
    }

    [Fact]
    public async Task Debug_market_reset_only_removes_offers()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(4));
        var all = await _svc.GetContractsAsync(ContractStatus.Offered);
        var single = all.First(o => o.PackageId is null);
        await _svc.AcceptAsync(single.Id);
        var deadline = single.Deadline;
        await _svc.DebugExtendDeadlineAsync(single.Id, TimeSpan.FromHours(24));

        int removed = await _svc.DebugClearMarketAsync();

        Assert.Equal(all.Count - 1, removed);
        Assert.Empty(await OffersAsync());
        var accepted = Assert.Single(await _svc.GetContractsAsync(ContractStatus.Accepted));
        Assert.Equal(deadline.AddHours(24), accepted.Deadline);
    }

    [Fact]
    public async Task Free_relocation_and_its_limits()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        decimal cash = (await _svc.GetCareerAsync()).Cash;

        Assert.Null(await _svc.RelocateAircraftAsync(plane.Id, "EDDS", ferryFlight: false));
        Assert.Equal("EDDS", (await _svc.GetFleetAsync()).Single().Location);
        Assert.Equal(cash, (await _svc.GetCareerAsync()).Cash);

        await Assert.ThrowsAsync<CareerException>(() => _svc.RelocateAircraftAsync(plane.Id, "EDDS", false));   // already there
        await Assert.ThrowsAsync<CareerException>(() => _svc.RelocateAircraftAsync(plane.Id, "ETAR", false));   // military field
        await Assert.ThrowsAsync<CareerException>(() => _svc.RelocateAircraftAsync(plane.Id, "XXXX", false));   // unknown

        await _svc.RefreshMarketAsync(new Random(2));
        var offer = (await OffersAsync()).First();
        await _svc.AcceptAsync(offer.Id);
        await Assert.ThrowsAsync<CareerException>(() => _svc.RelocateAircraftAsync(plane.Id, "EDDF", false)); // accepted job waits
    }

    [Fact]
    public async Task Red_departure_checks_cost_ten_percent_each()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(3));
        var job = (await OffersAsync()).OrderByDescending(o => o.Payout).First();
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);

        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromMinutes(20), AirTime = TimeSpan.FromMinutes(10), FuelUsedKg = 30, TouchdownFpm = -150,
            FinalPosition = dest.Position, Parked = true, DepartureIssues = ["Payload (sim 900 kg, planned 700 kg)", "Fuel (too little)"]
        });

        var penalties = s.Lines.Where(l => l.Description.StartsWith("Departure deviation")).ToList();
        Assert.Equal(2, penalties.Count);
        Assert.All(penalties, l => Assert.Equal(-Math.Round(job.Payout * 0.1m, 0), l.Amount));
        Assert.Contains(s.Notes, n => n.Contains("Payload"));
    }

    [Fact]
    public async Task Forced_phases_drive_the_flight_automation()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");

        host.Force(FlightPhase.Climb);
        await automation.TickAsync();
        Assert.Equal(ContractStatus.InProgress, (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single().Status);

        // Parked without having moved: settled, but not at the destination.
        host.Force(FlightPhase.Arrived);
        await automation.TickAsync();
        var s = automation.LastSettlement;
        Assert.NotNull(s);
        Assert.Equal(FlightOutcome.Diverted, s!.Outcome);
        Assert.Contains(s.Notes, n => n.Contains("set manually"));
        Assert.False(host.HasSession);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Flight_is_resumed_after_an_app_restart_mid_flight(bool withJournal)
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        var dest = (await _svc.FindAirportAsync(job.Destination))!;

        // Taxi with far too much payload (red at liftoff → penalty), take off and cruise half way.
        var taxi = Segment(parked with { AnyEngineRunning = true, PayloadKg = parked.PayloadKg + 400, TotalWeightKg = parked.TotalWeightKg + 400 },
            30, t => t with { ParkingBrake = false, GroundSpeedKt = 12 }).ToList();
        foreach (var t in taxi) host.Feed(t);
        await automation.TickAsync();
        var roll = Segment(taxi[^1], 10, t => t with { GroundSpeedKt = 70 }).ToList();
        var climb = Segment(roll[^1], 10, t => t with { OnGround = false, GroundSpeedKt = 100, VerticalSpeedFpm = 800, AltitudeAglFt = 500 }).ToList();
        foreach (var t in roll.Concat(climb)) host.Feed(t);
        await automation.TickAsync();
        Assert.Equal(ContractStatus.InProgress, (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single().Status);
        var takeoff = host.Summarize()!.TakeoffTime;

        double nm = climb[^1].Position.DistanceNmTo(dest.Position);
        int seconds = (int)Math.Ceiling(nm / 300.0 * 3600);
        var cruise = Segment(climb[^1], seconds, t => t with { GroundSpeedKt = 300, VerticalSpeedFpm = 0, AltitudeAglFt = 5000 }, dest.Position).ToList();
        int half = cruise.Count / 2;
        foreach (var t in cruise.Take(half)) host.Feed(t);

        // "Restart": new host and automation; the journal survives only in the first case.
        // The sim only reports wear after the restart (as if the job had been armed by an older app version).
        var restarted = new FakeHost { Journal = withJournal ? [.. host.Journal] : [], Wear = AircraftWear.FromSim(new Dictionary<int, double> { [37] = 0.95 }) };
        var automation2 = new FlightAutomation(_svc, restarted);
        Guid? resumed = null;
        automation2.Resumed += id => resumed = id;
        restarted.Feed(cruise[half]);
        await automation2.TickAsync();
        Assert.Equal(job.Id, restarted.ContractId);
        Assert.Equal(job.Id, resumed);
        await automation2.TickAsync();   // in flight: the missing start wear is read now
        Assert.Contains(restarted.Log, l => l.Contains("resumed after restart"));

        var landing = Segment(cruise[^1], 1, t => t with { OnGround = true, AltitudeAglFt = 0, VerticalSpeedFpm = 0, TouchdownVsFpm = -150, GForce = 1.2, GroundSpeedKt = 60 })
            .Concat(Segment(cruise[^1] with { OnGround = true, AltitudeAglFt = 0 }, 20, t => t with { GForce = 1, GroundSpeedKt = 10, TouchdownVsFpm = 0 }))
            .ToList();
        var park = Segment(landing[^1], 10, t => t with { GroundSpeedKt = 0, ParkingBrake = true, AnyEngineRunning = false }).ToList();
        foreach (var t in cruise.Skip(half + 1).Concat(landing).Concat(park)) restarted.Feed(t);
        if (withJournal) Assert.Equal(takeoff, restarted.Summarize()!.TakeoffTime);
        Assert.Empty(restarted.Summarize()!.Violations);
        await automation2.TickAsync();

        var s = automation2.LastSettlement;
        Assert.NotNull(s);
        Assert.Contains(s!.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        // Departure issues come from the job, not from the (new) host.
        Assert.Contains(s.Lines, l => l.Category == LedgerCategory.Penalty && l.Description.Contains("Payload"));
        Assert.Equal(!withJournal, s.Notes.Any(n => n.Contains("Tracking was interrupted")));
        Assert.Contains(s.Notes, n => n.Contains("only recorded from the app restart"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_search_is_flown_found_and_rescued_across_an_app_restart(bool withJournal)
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("h145", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "sar_land" } }, rng: new Random(4));
        var offer = (await OffersAsync()).First(o => o.SearchArea is { RescuePossible: true });
        Assert.Equal(offer.Origin, offer.Destination);
        await _svc.AcceptAsync(offer.Id);
        var job = (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single();
        var target = job.SearchArea!.Target;

        var home = (await _svc.FindAirportAsync(job.Origin))!.Position;
        var sheet = _svc.BuildLoadSheet(job, _svc.Profile("h145"));
        var parked = new Telemetry
        {
            Timestamp = DateTimeOffset.UtcNow, Latitude = home.Latitude, Longitude = home.Longitude, OnGround = true, ParkingBrake = true,
            AircraftTitle = "Airbus H145", PayloadKg = sheet.SimPayload.Kg, FuelKg = sheet.Fuel.Block.Kg,
            TotalWeightKg = 1919 + sheet.SimPayload.Kg + sheet.Fuel.Block.Kg
        };
        var host = new FakeHost();
        var automation = new FlightAutomation(_svc, host);
        host.Feed(parked);
        await automation.TickAsync();
        Assert.Equal(job.Id, host.ContractId);

        static int Seconds(GeoPosition a, GeoPosition b) => (int)Math.Ceiling(a.DistanceNmTo(b) / 120 * 3600);
        var climb = Segment(parked with { Timestamp = parked.Timestamp.AddSeconds(5) }, 60, t => t with { OnGround = false, ParkingBrake = false, AnyEngineRunning = true, VerticalSpeedFpm = 500, AltitudeFt = 100, AltitudeAglFt = 100 }).ToList();
        foreach (var t in Segment(parked, 5, t => t).Concat(climb)) host.Feed(t);
        await automation.TickAsync();
        Assert.Equal(ContractStatus.InProgress, (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single().Status);
        await automation.TickAsync();

        var announced = new List<SearchProgress>();
        automation.SearchAdvanced += (_, p) => announced.Add(p);
        var outbound = Segment(climb[^1], Seconds(home, target), t => t with { GroundSpeedKt = 120, VerticalSpeedFpm = 0, AltitudeFt = 500, AltitudeAglFt = 500 }, target).ToList();
        foreach (var t in outbound) host.Feed(t);
        await automation.TickAsync();
        Assert.True(Assert.Single(announced).Found);
        Assert.Contains(host.Log, l => l.StartsWith("Target sighted"));
        var stored = (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single();
        Assert.True(SearchProgress.Parse(stored.SearchState) is { Found: true, Rescued: false });

        // The helicopter stands next to them with its engines off, and the app is restarted.
        var field = Segment(outbound[^1], 50, t => t with { OnGround = true, GroundSpeedKt = 0, AltitudeFt = 0, AltitudeAglFt = 0, TouchdownVsFpm = -80, AnyEngineRunning = false, ParkingBrake = true }).ToList();
        foreach (var t in field) host.Feed(t);
        await automation.TickAsync();
        Assert.Null(automation.LastSettlement);   // not the end of the flight
        var restarted = new FakeHost { Journal = withJournal ? [.. host.Journal] : [] };
        var automation2 = new FlightAutomation(_svc, restarted);
        var waiting = Segment(field[^1], 90, t => t).ToList();
        restarted.Feed(waiting[0]);
        await automation2.TickAsync();
        Assert.Equal(job.Id, restarted.ContractId);
        Assert.True(restarted.Search is { Found: true });
        foreach (var t in waiting.Skip(1)) restarted.Feed(t);
        await automation2.TickAsync();
        Assert.True(restarted.Search is { Rescued: true });
        Assert.Null(automation2.LastSettlement);

        var back = Segment(waiting[^1], Seconds(target, home), t => t with { OnGround = false, AnyEngineRunning = true, ParkingBrake = false, GroundSpeedKt = 120, AltitudeFt = 500, AltitudeAglFt = 500, PayloadKg = t.PayloadKg + 80 * job.SearchArea!.People, TouchdownVsFpm = 0 }, home).ToList();
        var landed = Segment(back[^1], 60, t => t with { OnGround = true, GroundSpeedKt = 0, AltitudeFt = 0, AltitudeAglFt = 0, TouchdownVsFpm = -90, AnyEngineRunning = false, ParkingBrake = true });
        foreach (var t in back.Concat(landed)) restarted.Feed(t);
        Assert.Empty(restarted.Summarize()!.Violations);
        await automation2.TickAsync();

        var s = automation2.LastSettlement!;
        Assert.Equal(FlightOutcome.Completed, s.Outcome);
        Assert.Equal(job.Payout, s.Lines.Single(l => l.Category == LedgerCategory.MissionRevenue).Amount);
        Assert.Contains(s.Lines, l => l.Description.StartsWith("Rescue bonus") && l.Amount == Math.Round(job.Payout * 1.3m, 0) - job.Payout);
        Assert.Equal(job.Origin, (await _svc.GetFleetAsync()).Single().Location);
    }

    private sealed class SceneHost(Guid job, SearchArea area) : ISearchSceneHost
    {
        public FlightSession Session { get; } = Searching(area);
        public ISimObjectSpawner? Spawner { get; set; }
        public Telemetry? Latest { get; private set; }
        public Guid? ContractId { get; set; } = job;
        public (SearchArea, SearchProgress, double)? SearchStatus => Session.Search is { } s ? (s.Area, s.Progress, s.RescueShare) : null;
        public bool MoveSearchTarget(GeoPosition position) => Session.Search!.MoveTarget(position);
        private static FlightSession Searching(SearchArea area)
        {
            var s = new FlightSession();
            s.SetSearch(area);
            return s;
        }
        private DateTimeOffset _time = DateTimeOffset.UnixEpoch;
        public void At(GeoPosition p, bool onGround = false, int seconds = 1)
        {
            for (int i = 0; i < seconds; i++)
                Session.Process(Latest = new Telemetry { Timestamp = _time = _time.AddSeconds(1), Latitude = p.Latitude, Longitude = p.Longitude, OnGround = onGround, AltitudeAglFt = onGround ? 0 : 500 });
        }
    }

    [Fact]
    public async Task The_target_appears_when_the_aircraft_gets_near_and_is_gone_after_the_flight()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("h145", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "sar_land" } }, rng: new Random(4));
        var job = (await OffersAsync()).First(o => o.SearchArea is { RescuePossible: true });
        await _svc.AcceptAsync(job.Id);
        var area = job.SearchArea!;
        var target = area.Target;

        var sim = new SearchSceneTests.FakeSim { Water = p => p.DistanceNmTo(target) < 0.1 };
        var host = new SceneHost(job.Id, area) { Spawner = sim };
        var scenes = new SearchSceneService(_svc, host, TimeSpan.Zero);
        host.At(target.Toward(0, 10));
        await scenes.TickAsync();
        Assert.Empty(sim.Spawned);

        // Near: it stands on dry land now, and tracker and job know the new place.
        host.At(target.Toward(0, 3.5));
        await scenes.TickAsync();
        Assert.Equal(1 + area.People, sim.Spawned.Count);
        var moved = host.Session.Search!.Area.Target;
        Assert.InRange(moved.DistanceNmTo(target), 0.15, 0.25);
        await using (var db = _factory.CreateDbContext())
            Assert.InRange((await db.Contracts.SingleAsync(c => c.Id == job.Id)).SearchArea!.Target.DistanceNmTo(moved), 0, 0.001);
        Assert.False(scenes.TargetMissing);

        // The connection is lost and comes back: the objects are gone with it and are created again.
        host.Spawner = null;
        await scenes.TickAsync();
        var sim2 = new SearchSceneTests.FakeSim();
        host.Spawner = sim2;
        await scenes.TickAsync();
        Assert.Equal(1 + area.People, sim2.Spawned.Count);

        // Once aboard the people no longer stand there.
        host.At(moved.Toward(0, 0.02));
        host.At(moved.Toward(0, 0.02), onGround: true, seconds: 90);
        Assert.True(host.Session.Search.Rescued);
        await scenes.TickAsync();
        Assert.Single(sim2.Spawned);

        host.ContractId = null;
        await scenes.TickAsync();
        Assert.Empty(sim2.Spawned);
    }

    /// <summary>
    /// Offers that can be accepted (a package's return leg comes with its outbound), single jobs from A to B first so flows that
    /// take the first offer don't depend on whether a package, round trip or search was drawn.
    /// </summary>
    private async Task<List<MissionContract>> OffersAsync() =>
        (await _svc.GetContractsAsync(ContractStatus.Offered)).Where(o => !o.IsFollowUpLeg).OrderBy(o => o.PackageId is not null || o.Origin == o.Destination).ToList();

    /// <summary>Stands in for the app's flight monitor: feeds telemetry into a real <see cref="FlightSession"/>.</summary>
    private sealed class FakeHost : IFlightSessionHost
    {
        private FlightSession? _session;
        public bool Connected => true;
        public Telemetry? Latest { get; private set; }
        public FlightPhase? Phase => _session?.Phases.Phase;
        public Guid? ContractId { get; private set; }
        public bool HasSession => _session is not null;
        public IReadOnlyList<string> DepartureIssues { get; set; } = [];
        public List<string> Log { get; } = [];
        /// <summary>Stands in for the on-disk flight journal; survives a simulated app restart when passed to a new host.</summary>
        public List<Telemetry> Journal { get; init; } = [];
        public void BeginFlight(Guid? contractId = null) { _session = new FlightSession(); ContractId = contractId; Live = true; Journal.Clear(); }
        public void SetWaypoints(IReadOnlyList<TourWaypoint> waypoints) => _session?.SetWaypoints(waypoints);
        public void SetSearch(SearchArea search) => _session?.SetSearch(search);
        public SearchProgress? Search => _session?.Search?.Progress;
        public void EndFlight() { _session = null; ContractId = null; Live = true; Journal.Clear(); }
        public FlightSummary? Summarize() => _session?.Summarize();
        public Task<string?> SaveTrackAsync(string name) => Task.FromResult<string?>(null);
        /// <summary>What the "sim" reports as wear; tests change it between arming and parking.</summary>
        public AircraftWear? Wear { get; set; }
        public Task<AircraftWear?> ReadWearAsync() => Task.FromResult(Wear);
        void IFlightSessionHost.Log(string message) => Log.Add(message);

        public bool ResumeFlight(Guid contractId, DateTimeOffset startedAt, double? fuelAtBlockOffKg = null, bool live = true,
            SearchArea? search = null, SearchProgress? searchSoFar = null)
        {
            if (Journal.Count == 0 && (Latest is null || !live)) return false;
            var session = new FlightSession();
            if (search is not null) session.SetSearch(search, Journal.Count == 0 ? searchSoFar : null);
            foreach (var t in Journal) session.Process(t);
            if (Journal.Count == 0) session.Resume(Latest!, startedAt, fuelAtBlockOffKg);
            else session.ContinueAfterRestart(startedAt);
            _session = session;
            ContractId = contractId;
            Live = live;
            return true;
        }

        /// <summary>False while a job is settled from its journal alone: fed telemetry is then ignored.</summary>
        public bool Live { get; private set; } = true;

        public JournalEnd? ReadJournalEnd(Guid contractId, SearchArea? search = null)
        {
            if (Journal.Count == 0) return null;
            var session = new FlightSession();
            if (search is not null) session.SetSearch(search);
            foreach (var t in Journal) session.Process(t);
            return new JournalEnd(Journal[^1], session.Phases.Phase);
        }

        public void Force(FlightPhase phase) => _session!.ForcePhase(phase, Latest!, freeze: true);

        public void Feed(Telemetry t)
        {
            Latest = t;
            if (_session is null || !Live) return;
            _session.Process(t);
            if (ContractId is not null) Journal.Add(t);
        }
    }

    /// <summary>1 Hz telemetry: hold a state, optionally moving in a straight line to a target position.</summary>
    private static IEnumerable<Telemetry> Segment(Telemetry from, int seconds, Func<Telemetry, Telemetry> change, GeoPosition? to = null)
    {
        var s = change(from);
        var start = s.Position;
        for (int i = 1; i <= seconds; i++)
        {
            var pos = to is { } target
                ? new GeoPosition(start.Latitude + (target.Latitude - start.Latitude) * i / seconds, start.Longitude + (target.Longitude - start.Longitude) * i / seconds)
                : s.Position;
            s = s with { Timestamp = s.Timestamp.AddSeconds(1), Latitude = pos.Latitude, Longitude = pos.Longitude };
            yield return s;
        }
    }

    private async Task<(FlightAutomation Automation, FakeHost Host, MissionContract Job, Telemetry Parked)> ArmedCaravanJobAsync(string title, AircraftWear? wear = null, Ownership ownership = Ownership.Rented,
        string profileId = "c208b", string missionTypeId = "cargo_feeder")
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync(profileId, ownership);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { missionTypeId } }, rng: new Random(4));
        var job = (await OffersAsync()).Where(o => o.PackageId is null).OrderBy(o => o.DistanceNm).First();
        await _svc.AcceptAsync(job.Id);
        job = (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single();

        var profile = _svc.Profile(profileId);
        var sheet = _svc.BuildLoadSheet(job, profile);
        var eddf = (await _svc.FindAirportAsync("EDDF"))!;
        var parked = new Telemetry
        {
            Timestamp = new DateTimeOffset(2026, 10, 27, 8, 0, 0, TimeSpan.Zero), Latitude = eddf.Position.Latitude, Longitude = eddf.Position.Longitude,
            OnGround = true, ParkingBrake = true, AircraftTitle = title, PayloadKg = sheet.SimPayload.Kg, FuelKg = sheet.Fuel.Block.Kg,
            TotalWeightKg = profile.OperatingEmptyKg + sheet.SimPayload.Kg + sheet.Fuel.Block.Kg
        };
        var host = new FakeHost { Wear = wear };
        var automation = new FlightAutomation(_svc, host);
        host.Feed(parked);
        await automation.TickAsync();
        return (automation, host, job, parked);
    }

    /// <summary>Taxis, takes off, flies straight to the destination at a pace the teleport check accepts, lands and parks.</summary>
    private async Task FlyCaravanJobAsync(FlightAutomation automation, FakeHost host, MissionContract job, Telemetry parked, bool checkPhases = false,
        Action? beforeLanding = null)
    {
        async Task Fly(IEnumerable<Telemetry> samples)
        {
            foreach (var t in samples) host.Feed(t);
            await automation.TickAsync();
        }

        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        var t0 = parked with { AnyEngineRunning = true };
        var taxi = Segment(t0, 30, t => t with { ParkingBrake = false, GroundSpeedKt = 12 }).ToList();
        await Fly(taxi);
        if (checkPhases)
        {
            Assert.Equal(FlightPhase.TaxiOut, host.Phase);
            Assert.Equal(ContractStatus.Accepted, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().Status);   // still editable
        }

        var roll = Segment(taxi[^1], 10, t => t with { GroundSpeedKt = 70 }).ToList();
        await Fly(roll);
        var liftoff = Segment(roll[^1], 10, t => t with { OnGround = false, GroundSpeedKt = 100, VerticalSpeedFpm = 800, AltitudeAglFt = 500 }).ToList();
        await Fly(liftoff);
        if (checkPhases) Assert.Equal(ContractStatus.InProgress, (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single().Status);

        double nm = liftoff[^1].Position.DistanceNmTo(dest.Position);
        int seconds = (int)Math.Ceiling(nm / 300.0 * 3600);
        var cruise = Segment(liftoff[^1], seconds, t => t with { GroundSpeedKt = 300, VerticalSpeedFpm = 0, AltitudeAglFt = 5000 }, dest.Position).ToList();
        await Fly(cruise);
        beforeLanding?.Invoke();
        var landing = Segment(cruise[^1], 1, t => t with { OnGround = true, AltitudeAglFt = 0, VerticalSpeedFpm = 0, TouchdownVsFpm = -150, GForce = 1.2, GroundSpeedKt = 60 })
            .Concat(Segment(cruise[^1] with { OnGround = true, AltitudeAglFt = 0 }, 20, t => t with { GForce = 1, GroundSpeedKt = 10, TouchdownVsFpm = 0 }))
            .ToList();
        var park = Segment(landing[^1], 10, t => t with { GroundSpeedKt = 0, ParkingBrake = true, AnyEngineRunning = false }).ToList();
        await Fly(landing.Concat(park));
    }

    [Fact]
    public async Task A_medical_emergency_diverts_the_flight_and_is_settled_at_the_alternate()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        async Task Fly(IEnumerable<Telemetry> samples)
        {
            foreach (var t in samples) host.Feed(t);
            await automation.TickAsync();
        }
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        var taxi = Segment(parked with { AnyEngineRunning = true }, 30, t => t with { ParkingBrake = false, GroundSpeedKt = 12 }).ToList();
        await Fly(taxi);
        var roll = Segment(taxi[^1], 10, t => t with { GroundSpeedKt = 70 }).ToList();
        await Fly(roll);
        var liftoff = Segment(roll[^1], 10, t => t with { OnGround = false, GroundSpeedKt = 100, VerticalSpeedFpm = 800, AltitudeAglFt = 500 }).ToList();
        await Fly(liftoff);
        // Cruise 40 % of the way, so the origin is nearer than the destination.
        var start = liftoff[^1].Position;
        var partWay = new GeoPosition(start.Latitude + (dest.Position.Latitude - start.Latitude) * 0.4, start.Longitude + (dest.Position.Longitude - start.Longitude) * 0.4);
        int seconds = (int)Math.Ceiling(start.DistanceNmTo(partWay) / 300.0 * 3600);
        var cruise = Segment(liftoff[^1], seconds, t => t with { GroundSpeedKt = 300, VerticalSpeedFpm = 0, AltitudeAglFt = 5000 }, partWay).ToList();
        await Fly(cruise);
        Assert.Null(automation.PendingEvent);

        automation.TriggerEventNow(InFlightEventKind.MedicalEmergency);
        await automation.TickAsync();
        var pending = automation.PendingEvent;
        Assert.NotNull(pending);
        Assert.Equal(InFlightEventKind.MedicalEmergency, pending!.Kind);
        Assert.NotEqual(dest.Ident, pending.Alternate!.Ident);

        automation.DecideEvent(true);
        await automation.TickAsync();
        Assert.Null(automation.PendingEvent);
        var diverted = (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single();
        Assert.Equal((pending.Alternate.Ident, true, "MedicalEmergency"), (diverted.RevisedDestination, diverted.EventAccepted, diverted.EventKind));
        Assert.Equal(job.Payout, diverted.Payout);

        // Land at the alternate: the job counts as flown there, with the reputation for the diversion.
        int reputation = (await _svc.GetCareerAsync()).Reputation;
        var toAlternate = Segment(cruise[^1], (int)Math.Ceiling(partWay.DistanceNmTo(pending.Alternate.Position) / 300.0 * 3600) + 1,
            t => t with { GroundSpeedKt = 300 }, pending.Alternate.Position).ToList();
        await Fly(toAlternate);
        var landing = Segment(toAlternate[^1], 1, t => t with { OnGround = true, AltitudeAglFt = 0, VerticalSpeedFpm = 0, TouchdownVsFpm = -150, GForce = 1.2, GroundSpeedKt = 60 })
            .Concat(Segment(toAlternate[^1] with { OnGround = true, AltitudeAglFt = 0 }, 20, t => t with { GForce = 1, GroundSpeedKt = 10, TouchdownVsFpm = 0 })).ToList();
        await Fly(landing.Concat(Segment(landing[^1], 10, t => t with { GroundSpeedKt = 0, ParkingBrake = true, AnyEngineRunning = false })));

        var s = automation.LastSettlement!;
        Assert.Contains(s.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.Equal(pending.Alternate.Ident, s.FinalLocation);
        Assert.Contains(s.Notes, n => n.Contains("medical emergency"));
        var flight = (await _svc.GetFlightsAsync()).Single();
        Assert.Equal(job.Destination, flight.Destination);
        Assert.Equal(pending.Alternate.Ident, flight.ArrivedAt);
    }

    [Fact]
    public async Task Decisions_on_events_are_judged_by_the_settlement()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("kingair350", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "charter" } }, rng: new Random(3));
        var jobs = (await _svc.GetContractsAsync(ContractStatus.Offered)).Where(o => o.PackageId is null).Take(2).ToList();

        // Declined medical emergency: −3 reputation on top of the flight's own.
        await _svc.AcceptAsync(jobs[0].Id);
        await _svc.StartFlightAsync(jobs[0].Id);
        await _svc.RecordEventAsync(jobs[0].Id, InFlightEventKind.MedicalEmergency, accepted: false);
        var dest = (await _svc.FindAirportAsync(jobs[0].Destination))!;
        var ignored = await _svc.CompleteFlightAsync(jobs[0].Id, new FlightResult
        {
            BlockTime = TimeSpan.FromMinutes(40), AirTime = TimeSpan.FromMinutes(30), FuelUsedKg = 150, TouchdownFpm = -120, FinalPosition = dest.Position, Parked = true
        });
        Assert.Contains(ignored.Notes, n => n.Contains("medical help"));
        Assert.True(ignored.ReputationChange <= 3 - 3);

        // Accepted change of destination: the job is settled at the new airport and pays the new amount.
        var next = (await _svc.GetContractsAsync(ContractStatus.Offered)).FirstOrDefault(o => o.PackageId is null && o.Origin == jobs[0].Destination);
        if (next is null) return; // no single job from there in this market draw
        await _svc.AcceptAsync(next.Id);
        await _svc.StartFlightAsync(next.Id);
        var other = (await _svc.GetAirportsAsync(["EDDN", "EDDS", "EDDM"])).Values.First(a => a.Ident != next.Destination && a.Ident != next.Origin);
        await _svc.RecordEventAsync(next.Id, InFlightEventKind.DestinationChange, accepted: true, other.Ident, newPayout: 4321, extraHours: 1);
        var changed = await _svc.CompleteFlightAsync(next.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromMinutes(40), AirTime = TimeSpan.FromMinutes(30), FuelUsedKg = 150, TouchdownFpm = -120, FinalPosition = other.Position, Parked = true
        });
        Assert.Contains(changed.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.Equal(4321m, Assert.Single(changed.Lines, l => l.Category == LedgerCategory.MissionRevenue).Amount);
    }

    [Fact]
    public async Task Sim_wear_during_the_flight_wears_the_components_and_shows_in_the_departure_check()
    {
        var atStart = AircraftWear.FromSim(new Dictionary<int, double> { [35] = 0.98, [36] = 0.99, [37] = 0.95, [46] = 0.97, [39] = 0 });
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX", atStart, Ownership.Leased);
        Assert.Equal(atStart.Serialize(), (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().SimWearAtStart);

        // The tires lose 30 points during the flight, the rest stays; the sim's own repair of the brakes doesn't count.
        await FlyCaravanJobAsync(automation, host, job, parked, beforeLanding: () =>
            host.Wear = AircraftWear.FromSim(new Dictionary<int, double> { [35] = 0.98, [36] = 1.0, [37] = 0.65, [46] = 0.97 }));

        var s = automation.LastSettlement!;
        Assert.Contains(s.Notes, n => n.StartsWith("MSFS wear: Tires −30 %"));
        // The sim's wear goes to the components only, the overall condition follows the model alone.
        Assert.Equal(FleetEconomics.ConditionLoss(s.AirHours, -150, 1.2), s.ConditionLoss, 3);

        // SkyCareer's own state starts as new, so the tires are at 70 %: exactly the warning level is still fine.
        var plane = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(0.70, plane.Components.Level(37), 3);
        Assert.Equal(1.0, plane.Components.Level(36), 3);
        Assert.Equal(70, plane.EffectiveCondition, 1);

        // More tire wear pushes them below the warning level: the departure check warns, but nothing blocks.
        await using (var db = _factory.CreateDbContext())
        {
            var a = await db.Fleet.SingleAsync();
            a.ComponentWear = a.Components.Wear(new AircraftWear(new Dictionary<int, double> { [37] = 0.05 })).Serialize();
            await db.SaveChangesAsync();
        }
        await _svc.RefreshMarketAsync(new Random(7));
        var next = (await OffersAsync()).First();
        await _svc.AcceptAsync(next.Id);
        automation.Invalidate();
        await automation.TickAsync();
        var technical = automation.Readiness[next.Id][DepartureCheck.Technical]!;
        Assert.Equal(Light.Yellow, technical.Light);
        Assert.Contains("Tires 65", technical.Detail);
        Assert.DoesNotContain(automation.Readiness[next.Id].Penalised, i => i.Key == DepartureCheck.Technical);
    }

    [Fact]
    public async Task Single_components_are_repaired_with_their_own_cost_and_workshop_time()
    {
        var career = await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        await using (var db = _factory.CreateDbContext())
        {
            var a = await db.Fleet.SingleAsync();
            a.Location = "EDDM";   // away from the hub, where the own hangar would be cheaper
            a.ComponentWear = new AircraftWear(new Dictionary<int, double> { [37] = 0.6, [38] = 0.9, [40] = 0.8, [35] = 0.95 }).Serialize();
            await db.SaveChangesAsync();
        }
        var profile = _svc.Profile(plane.ProfileId);
        plane = (await _svc.GetFleetAsync()).Single();
        decimal cash = (await _svc.GetCareerAsync()).Cash;
        var tireCost = FleetEconomics.ComponentRepairCost(profile, plane.Components, [37]);

        await _svc.RepairComponentsAsync(plane.Id, [37]);
        plane = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(1, plane.Components.Level(37));
        Assert.Equal(0.9, plane.Components.Level(38), 6);
        Assert.Equal(0.8, plane.Components.Level(40), 6);
        Assert.Equal(cash - tireCost, (await _svc.GetCareerAsync()).Cash);
        Assert.Equal(career.GameTime + TimeSpan.FromHours(2), plane.UnavailableUntil);
        Assert.Equal("Repair Tires", plane.UnavailableReason);
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Category == LedgerCategory.Repair && l.Amount == -tireCost && l.Description.Contains("Tires 60%"));

        // Tire pressure and the engine together: the engine's day in the workshop wins.
        await _svc.RepairComponentsAsync(plane.Id, [38, 40]);
        plane = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(career.GameTime + TimeSpan.FromHours(24), plane.UnavailableUntil);
        Assert.Equal(0.95, plane.Components.WorstLevel, 6);
        await Assert.ThrowsAsync<CareerException>(() => _svc.RepairComponentsAsync(plane.Id, [37]));   // already new

        // Rentals are the lessor's job.
        var rented = await _svc.AcquireAircraftAsync("c172", Ownership.Rented);
        await Assert.ThrowsAsync<CareerException>(() => _svc.RepairComponentsAsync(rented.Id, [37]));
        await Assert.ThrowsAsync<CareerException>(() => _svc.RepairAsync(rented.Id));
    }

    [Fact]
    public async Task Aircraft_details_only_hold_that_aircrafts_flights_ledger_and_jobs()
    {
        await NewCareer();
        var first = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        var second = await _svc.AcquireAircraftAsync("c172", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(3));
        var offers = await OffersAsync();
        var flown = offers.First(o => o.AircraftId == first.Id && o.PackageId is null);
        await _svc.AcceptAsync(flown.Id);
        await _svc.DebugCompleteContractAsync(flown.Id);
        var open = (await OffersAsync()).First(o => o.AircraftId == second.Id && o.PackageId is null);
        await _svc.AcceptAsync(open.Id);

        var d1 = await _svc.GetAircraftDetailsAsync(first.Id);
        Assert.Equal(first.Id, d1.Aircraft.Id);
        Assert.Single(d1.Flights);
        Assert.NotEmpty(d1.Ledger);
        Assert.All(d1.Ledger, l => Assert.Equal(first.Id, l.AircraftId));
        Assert.Empty(d1.OpenJobs);

        var d2 = await _svc.GetAircraftDetailsAsync(second.Id);
        Assert.Empty(d2.Flights);
        Assert.Equal(open.Id, Assert.Single(d2.OpenJobs).Id);
        await Assert.ThrowsAsync<CareerException>(() => _svc.GetAircraftDetailsAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Repair_restores_the_components()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        await using (var db = _factory.CreateDbContext())
        {
            var a = await db.Fleet.SingleAsync();
            a.Location = "EDDM";
            a.ComponentWear = new AircraftWear(new Dictionary<int, double> { [37] = 0.9, [35] = 0.95 }).Serialize();
            await db.SaveChangesAsync();
        }
        plane = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(90, plane.EffectiveCondition, 3);
        // Only the components are worn: one of four tire components (0.2 % of the new price) at 90 %, one of two gear components (1 %) at 95 %.
        var price = _svc.Profile(plane.ProfileId).Economics.PurchasePriceNew;
        var cost = FleetEconomics.RepairCost(_svc.Profile(plane.ProfileId), plane);
        Assert.Equal(Math.Round(price * 0.0005m * 0.1m + price * 0.005m * 0.05m, 0), cost);

        await _svc.RepairAsync(plane.Id);
        plane = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(1.0, plane.Components.WorstLevel, 3);
        Assert.Equal(100, plane.EffectiveCondition, 3);
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Category == LedgerCategory.Repair && l.Amount == -cost && l.Description.Contains("Tires 90"));
    }

    [Fact]
    public async Task Flight_is_armed_on_the_ground_started_at_liftoff_and_settled_after_parking()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        Assert.Equal(job.Id, host.ContractId);
        // Only the optional SimBrief OFP is missing.
        Assert.Equal(Light.Yellow, automation.Readiness[job.Id].Overall);
        Assert.Equal(DepartureCheck.Ofp, Assert.Single(automation.Readiness[job.Id].Items, i => i.Light != Light.Green).Key);

        await FlyCaravanJobAsync(automation, host, job, parked, checkPhases: true);

        Assert.Equal(FlightPhase.Arrived, host.Phase is null ? FlightPhase.Arrived : host.Phase);
        Assert.NotNull(automation.LastSettlement);
        Assert.Contains(automation.LastSettlement!.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.False(host.HasSession);
        Assert.Single(await _svc.GetContractsAsync(ContractStatus.Completed));
        Assert.Equal(job.Destination, (await _svc.GetFleetAsync()).Single().Location);
    }

    [Fact]
    public async Task Gsx_services_at_liftoff_are_stored_but_earn_nothing_on_a_cargo_flight()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        Assert.Equal(0, job.TotalPassengers);
        automation.PreDepartureServices = id => id == job.Id ? [GroundService.Catering, GroundService.Cleaning] : [];

        await FlyCaravanJobAsync(automation, host, job, parked);

        var done = Assert.Single(await _svc.GetContractsAsync(ContractStatus.Completed));
        Assert.Equal([GroundService.Catering, GroundService.Cleaning], done.GroundServiceList);
        Assert.DoesNotContain(automation.LastSettlement!.Notes, n => n.Contains("GSX services"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    public async Task Gsx_services_before_departure_raise_the_reputation_of_a_passenger_flight(int services, int bonus)
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "charter" } }, rng: new Random(8));
        var job = (await OffersAsync()).Where(o => o.TotalPassengers > 0).OrderBy(o => o.DistanceNm).First();
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id, groundServices: Enum.GetValues<GroundService>().Take(services).ToList());

        var stored = (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single();
        Assert.Equal(services, stored.GroundServiceList.Count);
        Assert.Equal(bonus, FlightSettlement.GroundServiceBonus(stored));

        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromHours(job.DistanceNm / 175 + 0.3), AirTime = TimeSpan.FromHours(job.DistanceNm / 175),
            DistanceFlownNm = job.DistanceNm, FuelUsedKg = job.DistanceNm, TouchdownFpm = -150, MaxGForce = 1.2,
            FinalPosition = dest.Position, Parked = true
        });

        var baseRep = s.Outcome == FlightOutcome.Late ? -1 : 1 + (s.Score.Total >= 85 ? 1 : 0) + (s.Score.Total >= 95 ? 1 : 0);
        Assert.Equal(baseRep + bonus, s.ReputationChange);
        if (bonus > 0) Assert.Contains(s.Notes, n => n.Contains($"(+{bonus} reputation)"));
        else Assert.DoesNotContain(s.Notes, n => n.Contains("GSX services"));
    }

    [Fact]
    public async Task Liftoff_in_the_wrong_aircraft_does_not_start_the_job()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Airbus A320neo", AircraftWear.FromSim(new Dictionary<int, double> { [37] = 0.95 }));
        Assert.Equal(job.Id, host.ContractId);   // armed anyway, so the light can show what is wrong
        Assert.Equal(Light.Red, automation.Readiness[job.Id][DepartureCheck.Type]!.Light);
        // The A320's wear is not the Caravan's start value.
        Assert.Null((await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().SimWearAtStart);

        var samples = Segment(parked with { AnyEngineRunning = true }, 20, t => t with { ParkingBrake = false, GroundSpeedKt = 12 }).ToList();
        samples.AddRange(Segment(samples[^1], 10, t => t with { GroundSpeedKt = 70 }));
        samples.AddRange(Segment(samples[^1], 10, t => t with { OnGround = false, GroundSpeedKt = 100, VerticalSpeedFpm = 800, AltitudeAglFt = 500 }));
        foreach (var t in samples) host.Feed(t);
        await automation.TickAsync();

        Assert.False(host.HasSession);
        Assert.Contains("Aircraft type", automation.NotStarted[job.Id]);
        Assert.Single(await _svc.GetContractsAsync(ContractStatus.Accepted));
    }

    /// <summary>A Caravan job (armed in the Caravan) and a King Air job, both aircraft and jobs at EDDF.</summary>
    private async Task<(FlightAutomation Automation, FakeHost Host, MissionContract Caravan, MissionContract KingAir, Telemetry Parked)> TwoAircraftAsync()
    {
        var (automation, host, caravanJob, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        var kingAir = await _svc.AcquireAircraftAsync("kingair350", Ownership.Rented);
        await _svc.SearchMarketAsync(new MissionSearch { MissionTypeIds = new HashSet<string> { "charter", "air_taxi" } }, kingAir.Id, new Random(6));
        var offer = (await OffersAsync()).First(o => o.AircraftId == kingAir.Id && o.Origin == caravanJob.Origin);
        await _svc.AcceptAsync(offer.Id);
        automation.Invalidate();
        return (automation, host, caravanJob, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single(c => c.Id == offer.Id), parked);
    }

    [Fact]
    public async Task A_vertical_takeoff_starts_the_job_without_a_takeoff_roll()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        foreach (var t in Segment(parked, 20, t => t with { AnyEngineRunning = true })) host.Feed(t);
        await automation.TickAsync();
        var hover = Segment(host.Latest!, 20, t => t with { OnGround = false, AltitudeFt = 6, AltitudeAglFt = 6 }).ToList();
        foreach (var t in hover) host.Feed(t);
        await automation.TickAsync();
        Assert.Equal(ContractStatus.Accepted, (await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().Status);   // hover check only

        foreach (var t in Segment(hover[^1], 10, t => t with { AltitudeFt = 200, AltitudeAglFt = 200, VerticalSpeedFpm = 500 })) host.Feed(t);
        await automation.TickAsync();
        var started = Assert.Single(await _svc.GetContractsAsync(ContractStatus.InProgress));
        Assert.Equal(job.Id, started.Id);
        Assert.Null(started.DepartureIssues);
        Assert.Equal(parked.FuelKg, started.FuelAtBlockOffKg);
    }

    [Fact]
    public async Task With_two_aircraft_the_job_of_the_loaded_type_is_armed()
    {
        var (automation, host, caravan, kingAir, parked) = await TwoAircraftAsync();
        await automation.TickAsync();
        Assert.Equal(caravan.Id, host.ContractId);

        // Loading the King Air at the stand switches to its job, whichever deadline comes first.
        host.Feed(parked with { Timestamp = parked.Timestamp.AddSeconds(1), AircraftTitle = "Beechcraft King Air 350i" });
        await automation.TickAsync();
        Assert.Equal(kingAir.Id, host.ContractId);
        Assert.Contains(host.Log, l => l.Contains("Aircraft changed in the sim"));

        // A job picked by hand stays armed, even in the other type.
        Assert.True(automation.Choose(caravan.Id));
        await automation.TickAsync();
        Assert.Equal(caravan.Id, host.ContractId);
    }

    [Fact]
    public async Task A_flight_left_unsettled_is_settled_from_its_journal_when_another_aircraft_is_loaded()
    {
        var (automation, host, caravan, kingAir, parked) = await TwoAircraftAsync();
        await automation.TickAsync();
        // GSX deboarding never ends and the app is closed while the settlement waits for it.
        automation.GroundServices = _ => GroundServiceState.InProgress;
        await FlyCaravanJobAsync(automation, host, caravan, parked);
        Assert.Equal(FlightPhase.Arrived, host.Phase);
        Assert.Null(automation.LastSettlement);

        // Restart with the King Air loaded at EDDF: the Caravan's flight is settled from the journal, without penalties.
        var restarted = new FakeHost { Journal = [.. host.Journal], Wear = AircraftWear.FromSim(new Dictionary<int, double> { [37] = 0.5 }) };
        var automation2 = new FlightAutomation(_svc, restarted) { GroundServices = _ => GroundServiceState.NotStarted };
        Guid? resumed = null;
        automation2.Resumed += id => resumed = id;
        restarted.Feed(parked with { Timestamp = DateTimeOffset.UtcNow, AircraftTitle = "Beechcraft King Air 350i", AnyEngineRunning = true });
        await automation2.TickAsync();
        Assert.Equal(caravan.Id, restarted.ContractId);
        Assert.Null(resumed);   // GSX isn't pointed at it
        await automation2.TickAsync();

        var s = automation2.LastSettlement;
        Assert.NotNull(s);
        Assert.Equal(caravan.Id, automation2.LastSettledContract!.Id);
        Assert.Contains(s!.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.DoesNotContain(s.Lines, l => l.Category == LedgerCategory.Penalty);
        Assert.Contains(s.Notes, n => n.Contains("from the recorded flight data"));

        // Then the King Air's job is armed.
        await automation2.TickAsync();
        Assert.Equal(kingAir.Id, restarted.ContractId);
    }

    [Fact]
    public async Task A_flight_in_progress_without_its_aircraft_does_not_block_other_jobs()
    {
        var (automation, host, caravan, kingAir, parked) = await TwoAircraftAsync();
        await automation.TickAsync();
        var roll = Segment(parked with { AnyEngineRunning = true }, 20, t => t with { ParkingBrake = false, GroundSpeedKt = 40 }).ToList();
        roll.AddRange(Segment(roll[^1], 10, t => t with { OnGround = false, GroundSpeedKt = 100, VerticalSpeedFpm = 800, AltitudeAglFt = 500 }));
        foreach (var t in roll) host.Feed(t);
        await automation.TickAsync();
        Assert.Equal(ContractStatus.InProgress, (await _svc.GetContractsAsync(ContractStatus.InProgress)).Single().Status);

        // Restart without journal, the King Air on the ground at EDDF: the Caravan's flight waits, the King Air job is armed.
        var restarted = new FakeHost();
        var automation2 = new FlightAutomation(_svc, restarted);
        restarted.Feed(parked with { Timestamp = DateTimeOffset.UtcNow, AircraftTitle = "Beechcraft King Air 350i" });
        await automation2.TickAsync();
        Assert.Equal(kingAir.Id, restarted.ContractId);
        Assert.Single(await _svc.GetContractsAsync(ContractStatus.InProgress));
    }

    [Fact]
    public async Task Armed_job_is_dropped_when_the_aircraft_appears_elsewhere()
    {
        var (automation, host, _, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        Assert.True(host.HasSession);
        var munich = (await _svc.FindAirportAsync("EDDM"))!;
        host.Feed(parked with { Timestamp = parked.Timestamp.AddSeconds(1), Latitude = munich.Position.Latitude, Longitude = munich.Position.Longitude });
        await automation.TickAsync();
        Assert.False(host.HasSession);
    }

    [Fact]
    public async Task Airfields_are_checked_once_whether_the_sim_knows_them()
    {
        var lookup = new FakeIlsLookup(new() { ["EDDM"] = true });
        var svc = new CareerService(_factory, new ContentStore(ContentLoader.Load(FindContentRoot())),
            new MissionGeneratorRegistry([new StandardMissionGenerator(), new SightseeingMissionGenerator(), new SearchMissionGenerator()]), lookup);

        Assert.Equal(2, await svc.CheckAirportsInSimAsync(["EDDM", "edgz", "XXXX"]));
        var airports = await svc.GetAirportsAsync(["EDDM", "EDGZ", "EDDS"]);
        Assert.True(airports["EDDM"].InSim);
        Assert.False(airports["EDGZ"].InSim);
        Assert.False(airports["EDGZ"].KnownToSim);
        Assert.Null(airports["EDDS"].InSim);
        Assert.True(airports["EDDS"].KnownToSim);   // not asked: an ICAO code is expected in the sim
        Assert.Equal(0, await svc.CheckAirportsInSimAsync(["EDDM", "EDGZ"]));
        Assert.Equal(["EDDM", "EDGZ"], lookup.Asked);
    }

    [Fact]
    public async Task Passenger_comfort_and_comments_are_kept_in_the_logbook()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(3));
        var job = (await OffersAsync()).First(o => o.TotalPassengers > 0 && o.PackageId is null);
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);

        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromMinutes(30), AirTime = TimeSpan.FromMinutes(20), FuelUsedKg = 60, TouchdownFpm = -100,
            FinalPosition = dest.Position, Parked = true,
            Comfort = new ComfortStats { AirborneSeconds = 1200, SustainedBankDeg = 15, SustainedSinkFpm = 700 }
        });

        Assert.Equal(100, s.Comfort!.Score);
        var flight = (await _svc.GetFlightsAsync()).Single();
        Assert.Equal(100, flight.Comfort);
        Assert.Equal(s.PassengerComments, flight.PassengerComments!.Split('\n'));
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Description.StartsWith("Passenger tip"));
    }

    [Fact]
    public async Task A_strip_without_icao_code_is_reached_by_position()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(3));
        var job = (await OffersAsync()).First(o => o.PackageId is null);
        await _svc.AcceptAsync(job.Id);
        var strip = new GeoPosition(49.8, 8.2);
        await using (var db = _factory.CreateDbContext())
        {
            db.Airports.Add(new AirportRow
            {
                Ident = "DE-0815", Name = "Farm Strip", Latitude = strip.Latitude, Longitude = strip.Longitude, Size = AirportSize.Small,
                LongestRunwayM = 600, Surfaces = "Grass", Country = "DE", ElevationFt = 400
            });
            var c = await db.Contracts.FindAsync(job.Id);
            c!.Destination = "DE-0815";
            await db.SaveChangesAsync();
        }
        await _svc.StartFlightAsync(job.Id);

        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromMinutes(30), AirTime = TimeSpan.FromMinutes(20), FuelUsedKg = 60, TouchdownFpm = -150,
            // Parked off the OurAirports reference point, but within the arrival radius.
            FinalPosition = new GeoPosition(strip.Latitude + 0.02, strip.Longitude), Parked = true
        });

        Assert.Contains(s.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.Equal("DE-0815", s.FinalLocation);
        Assert.Equal("DE-0815", (await _svc.GetFleetAsync()).Single().Location);
    }

    private sealed class FakeIlsLookup(Dictionary<string, bool> known) : IAirportIlsLookup
    {
        public bool Available { get; init; } = true;
        public List<string> Asked { get; } = [];

        public Task<IReadOnlyDictionary<string, AirportIlsInfo?>> CheckAsync(IReadOnlyList<string> idents, CancellationToken ct = default)
        {
            Asked.AddRange(idents);
            IReadOnlyDictionary<string, AirportIlsInfo?> result = idents.ToDictionary(i => i,
                i => known.TryGetValue(i, out var ils) ? new AirportIlsInfo(ils, ils ? "25:IXX/07:IYY" : "") : (AirportIlsInfo?)null);
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task New_career_gets_starting_capital()
    {
        var career = await NewCareer();
        Assert.Equal(350_000m, career.Cash);
        Assert.Single(await _svc.GetLedgerAsync());
        await Assert.ThrowsAsync<CareerException>(() => _svc.CreateCareerAsync("X", "Y", "ZZZZ", CareerPace.Realistic, null));
    }

    [Fact]
    public async Task Buying_requires_enough_cash_and_leasing_takes_a_deposit()
    {
        await NewCareer();
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcquireAircraftAsync("a20n", Ownership.Owned));

        var leased = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        var career = await _svc.GetCareerAsync();
        // Two monthly rates of 28,000 € as deposit; the rate itself is charged per block hour.
        Assert.Equal(350_000m - 56_000m, career.Cash);
        Assert.Equal(56_000m, leased.LeaseDeposit);
        Assert.Equal("D-SCAA", leased.Registration);
        Assert.Equal("EDDF", leased.Location);

        // Early return: 3 rates fee, deposit back.
        Assert.Equal(56_000m - 84_000m, await _svc.DisposeAircraftAsync(leased.Id));
        Assert.Equal(350_000m - 84_000m, (await _svc.GetCareerAsync()).Cash);
    }

    [Fact]
    public async Task Full_flight_cycle_pays_out_and_moves_the_aircraft()
    {
        await NewCareer();
        var aircraft = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        Assert.True(await _svc.RefreshMarketAsync(new Random(3)) > 0);

        var offers = await OffersAsync();
        Assert.All(offers, o => Assert.Equal("EDDF", o.Origin));
        var job = offers.OrderByDescending(o => o.Payout).First();
        var dest = (await _svc.FindAirportAsync(job.Destination))!;

        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);
        var before = await _svc.GetCareerAsync();

        var result = new FlightResult
        {
            BlockTime = TimeSpan.FromHours(job.DistanceNm / 175 + 0.3),
            AirTime = TimeSpan.FromHours(job.DistanceNm / 175),
            DistanceFlownNm = job.DistanceNm,
            FuelUsedKg = 175 * job.DistanceNm / 175,
            TouchdownFpm = -150,
            MaxGForce = 1.2,
            FinalPosition = dest.Position,
            Parked = true
        };
        var s = await _svc.CompleteFlightAsync(job.Id, result);

        Assert.Contains(s.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.True(s.Revenue >= job.Payout * 0.75m);
        Assert.Contains(s.Lines, l => l.Category == LedgerCategory.Rent);
        Assert.DoesNotContain(s.Lines, l => l.Category == LedgerCategory.Maintenance);

        var after = await _svc.GetCareerAsync();
        Assert.Equal(before.Cash + s.Profit, after.Cash);
        Assert.True(after.GameTime > before.GameTime);

        var moved = (await _svc.GetFleetAsync()).Single(f => f.Id == aircraft.Id);
        Assert.Equal(job.Destination, moved.Location);
        Assert.Equal(1, moved.Cycles);
        Assert.Single(await _svc.GetFlightsAsync());
        Assert.Empty(await _svc.GetContractsAsync(ContractStatus.InProgress));
    }

    [Fact]
    public async Task Landing_elsewhere_is_a_diversion_without_pay()
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(5));
        var job = (await OffersAsync()).First(o => o.Destination != "EDFE");
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);

        var egelsbach = (await _svc.FindAirportAsync("EDFE"))!;
        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromMinutes(40), AirTime = TimeSpan.FromMinutes(25), FuelUsedKg = 80,
            FinalPosition = egelsbach.Position, TouchdownFpm = -200
        });

        Assert.Equal(FlightOutcome.Diverted, s.Outcome);
        Assert.Equal("EDFE", s.FinalLocation);
        Assert.DoesNotContain(s.Lines, l => l.Category == LedgerCategory.MissionRevenue);
        Assert.Equal("EDFE", (await _svc.GetFleetAsync()).Single().Location);
    }

    [Theory]
    [InlineData(new[] { ViolationType.PayloadChanged }, 0.10)]
    [InlineData(new[] { ViolationType.InflightRefuel, ViolationType.InflightRefuel }, 0.15)]
    [InlineData(new[] { ViolationType.Slew, ViolationType.Teleport, ViolationType.InflightRefuel, ViolationType.PayloadChanged }, 0.20)]
    [InlineData(new[] { ViolationType.SimRate }, 0)]
    public async Task Violations_cost_a_capped_share_of_the_payout_but_never_void_the_job(ViolationType[] violations, double share)
    {
        await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(9));
        var job = (await OffersAsync()).First();
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        int reputation = (await _svc.GetCareerAsync()).Reputation;

        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            AirTime = TimeSpan.FromMinutes(30), BlockTime = TimeSpan.FromMinutes(45), FuelUsedKg = 90,
            FinalPosition = dest.Position, Violations = violations.Select(v => new RuleViolation(v, "test")).ToList()
        });

        Assert.Contains(s.Outcome, new[] { FlightOutcome.Completed, FlightOutcome.Late });
        Assert.Contains(s.Lines, l => l.Category == LedgerCategory.MissionRevenue && l.Amount == job.Payout);
        var penalties = s.Lines.Where(l => l.Description.StartsWith("Rule violation")).Sum(l => -l.Amount);
        Assert.InRange(penalties, job.Payout * (decimal)share - 2, job.Payout * (decimal)share + 2);
        Assert.True(s.Score.Total > 0);
        if (share > 0)
        {
            Assert.Contains(s.Notes, n => n.StartsWith("Rule violation:"));
            // Violations cost reputation once, not again through the score.
            Assert.Equal(0, s.Score.SafetyPenalty);
            if (s.Outcome == FlightOutcome.Completed)
            {
                int kinds = violations.Where(v => v != ViolationType.SimRate).Distinct().Count();
                int clean = 1 + (s.Score.Total >= 85 ? 1 : 0) + (s.Score.Total >= 95 ? 1 : 0);
                Assert.Equal(clean - Math.Min(3, kinds), s.ReputationChange);
            }
        }
        Assert.DoesNotContain(s.Notes, n => n.Contains("annulliert"));
        if (violations.Contains(ViolationType.SimRate))
        {
            Assert.Contains(s.Notes, n => n.StartsWith("Time acceleration"));
            Assert.Equal(0, s.Score.SafetyPenalty);
            Assert.True(s.ReputationChange >= 0);
        }
        Assert.NotEqual(ContractStatus.Failed, (await _svc.GetContractsAsync(ContractStatus.Completed, ContractStatus.Failed)).Single().Status);
        Assert.True((await _svc.GetCareerAsync()).Reputation >= reputation - 3);
    }

    [Fact]
    public async Task With_gsx_the_settlement_waits_for_deboarding()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("King Air 350", profileId: "kingair350", missionTypeId: "air_taxi");
        var gsx = GroundServiceState.NotStarted;
        automation.GroundServices = _ => gsx;
        await FlyCaravanJobAsync(automation, host, job, parked);

        Assert.Equal(FlightPhase.Arrived, host.Phase);
        Assert.Null(automation.LastSettlement);
        Assert.Contains("GSX deboarding", automation.Waiting);

        async Task After(int seconds)
        {
            host.Feed(host.Latest! with { Timestamp = host.Latest!.Timestamp.AddSeconds(seconds) });
            await automation.TickAsync();
        }

        gsx = GroundServiceState.InProgress;
        await After(300);
        Assert.Null(automation.LastSettlement);
        gsx = GroundServiceState.Completed;
        await After(1);
        Assert.Null(automation.LastSettlement);   // time for the last GSX receipts
        Assert.Contains("5 min", automation.Waiting);
        await After(240);
        Assert.Null(automation.LastSettlement);
        await After(70);
        Assert.NotNull(automation.LastSettlement);
        Assert.Null(automation.Waiting);
    }

    [Fact]
    public async Task Without_gsx_deboarding_the_settlement_follows_after_a_timeout_or_on_request()
    {
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("King Air 350", profileId: "kingair350", missionTypeId: "air_taxi");
        automation.GroundServices = _ => GroundServiceState.NotStarted;
        await FlyCaravanJobAsync(automation, host, job, parked);
        Assert.Null(automation.LastSettlement);

        automation.SettleNow(job.Id);
        await automation.TickAsync();
        Assert.NotNull(automation.LastSettlement);

        // Second flight: nobody starts GSX deboarding, the timeout settles it.
        var (automation2, host2, job2, parked2) = await ArmedCaravanJobAsync("King Air 350", profileId: "kingair350", missionTypeId: "air_taxi");
        automation2.GroundServices = _ => GroundServiceState.NotStarted;
        await FlyCaravanJobAsync(automation2, host2, job2, parked2);
        Assert.Null(automation2.LastSettlement);
        host2.Feed(host2.Latest! with { Timestamp = host2.Latest!.Timestamp + FlightAutomation.DeboardingStartTimeout });
        await automation2.TickAsync();
        Assert.NotNull(automation2.LastSettlement);
    }

    [Fact]
    public async Task A_light_aircraft_only_waits_for_a_gsx_deboarding_that_is_running()
    {
        // Below 5.7 t nobody expects GSX deboarding: settled once parked.
        var (automation, host, job, parked) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        automation.GroundServices = _ => GroundServiceState.NotStarted;
        await FlyCaravanJobAsync(automation, host, job, parked);
        Assert.NotNull(automation.LastSettlement);

        // Started by the pilot anyway: then it is waited for.
        var (automation2, host2, job2, parked2) = await ArmedCaravanJobAsync("Cessna 208B Grand Caravan EX");
        automation2.GroundServices = _ => GroundServiceState.InProgress;
        await FlyCaravanJobAsync(automation2, host2, job2, parked2);
        Assert.Null(automation2.LastSettlement);
        Assert.Contains("GSX deboarding", automation2.Waiting);
    }


    [Fact]
    public async Task Lease_and_insurance_are_charged_per_block_hour_not_monthly()
    {
        await NewCareer();
        var leased = await _svc.AcquireAircraftAsync("c208b", Ownership.Leased);
        var cash = (await _svc.GetCareerAsync()).Cash;
        await _svc.WaitAsync(TimeSpan.FromDays(50));
        Assert.Equal(cash, (await _svc.GetCareerAsync()).Cash);

        await _svc.RefreshMarketAsync(new Random(3));
        var job = (await OffersAsync()).First();
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);
        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromHours(2), AirTime = TimeSpan.FromHours(1.7), DistanceFlownNm = job.DistanceNm,
            FuelUsedKg = 300, TouchdownFpm = -150, MaxGForce = 1.2, FinalPosition = dest.Position, Parked = true
        });

        // C208: 80 block hours a month → 28,000 € / 80 = 350 €/BH lease, 2,200 € / 80 = 27.50 €/BH insurance.
        Assert.Equal(-700m, s.Lines.Single(l => l.Category == LedgerCategory.Lease).Amount);
        Assert.Equal(-55m, s.Lines.Single(l => l.Category == LedgerCategory.Insurance).Amount);
        Assert.Contains(s.Lines, l => l.Category == LedgerCategory.Maintenance);
        Assert.DoesNotContain(s.Lines, l => l.Category == LedgerCategory.Rent);
        var ledger = await _svc.GetLedgerAsync();
        Assert.Equal(ledger.Sum(l => l.Amount), (await _svc.GetCareerAsync()).Cash);
        Assert.Equal(leased.Id, (await _svc.GetFleetAsync()).Single().Id);
    }

    [Fact]
    public async Task A_financed_aircraft_is_repaid_per_flight_and_paid_off_on_sale()
    {
        await NewCareer(CareerPace.Rapid); // 1.75 M € starting capital
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Owned, finance: new FinanceTerms(0.2m, 10));
        Assert.Equal(2_320_000m, plane.LoanBalance);
        Assert.Equal(1_750_000m - 580_000m, (await _svc.GetCareerAsync()).Cash);
        Assert.Equal(2_320_000m, (await _svc.GetCreditAsync()).Debt);

        await _svc.RefreshMarketAsync(new Random(3));
        var job = (await OffersAsync()).First();
        var dest = (await _svc.FindAirportAsync(job.Destination))!;
        await _svc.AcceptAsync(job.Id);
        await _svc.StartFlightAsync(job.Id);
        var s = await _svc.CompleteFlightAsync(job.Id, new FlightResult
        {
            BlockTime = TimeSpan.FromHours(2), AirTime = TimeSpan.FromHours(1.7), DistanceFlownNm = job.DistanceNm,
            FuelUsedKg = 300, TouchdownFpm = -150, MaxGForce = 1.2, FinalPosition = dest.Position, Parked = true
        });

        // C208: 9,600 BH term → 241.67 €/BH principal; 2.32 M € × 6 % / 960 BH = 145 €/BH interest.
        Assert.Equal(-290m, s.Lines.Single(l => l.Category == LedgerCategory.Interest).Amount);
        Assert.DoesNotContain(s.Lines, l => l.Category == LedgerCategory.LoanRepayment);
        var ledger = await _svc.GetLedgerAsync();
        Assert.Equal(-483.34m, ledger.Single(l => l.Category == LedgerCategory.LoanRepayment).Amount);
        var flown = (await _svc.GetFleetAsync()).Single();
        Assert.Equal(2_320_000m - 483.34m, flown.LoanBalance);
        Assert.Equal(ledger.Sum(l => l.Amount), (await _svc.GetCareerAsync()).Cash);

        var cash = (await _svc.GetCareerAsync()).Cash;
        var proceeds = await _svc.DisposeAircraftAsync(flown.Id);
        Assert.True(proceeds > 0);
        Assert.Equal(cash + proceeds, (await _svc.GetCareerAsync()).Cash);
        Assert.Equal(0m, (await _svc.GetCreditAsync()).Debt);
    }

    [Fact]
    public async Task Financing_needs_the_down_payment_and_stays_within_the_credit_limit()
    {
        await NewCareer(); // 350,000 €, reputation 10: the bank lends 1.4 × equity
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcquireAircraftAsync("c208b", Ownership.Owned, finance: Financing.Default));

        var first = await _svc.AcquireAircraftAsync("c172", Ownership.Owned, finance: new FinanceTerms(0.2m, 5));
        Assert.Equal(360_000m, first.LoanBalance);
        var credit = await _svc.GetCreditAsync();
        Assert.Equal(490_000m, credit.CreditLimit);
        Assert.Equal(130_000m, credit.Available);
        var refused = await Assert.ThrowsAsync<CareerException>(() => _svc.AcquireAircraftAsync("c172", Ownership.Owned, finance: Financing.Default));
        Assert.Contains("credit limit", refused.Message);

        // Paying the loan off early frees the credit again.
        Assert.Equal(100_000m, await _svc.RepayLoanAsync(first.Id, 100_000m));
        Assert.Equal(260_000m, (await _svc.GetFleetAsync()).Single().LoanBalance);
    }

    [Fact]
    public async Task Used_aircraft_are_bought_at_the_seller_and_leave_the_market()
    {
        await NewCareer(CareerPace.Arcade); // 3.5 M €
        var listings = await _svc.GetUsedMarketAsync();
        Assert.NotEmpty(listings);
        Assert.Equal(listings, await _svc.GetUsedMarketAsync());
        var listing = listings.Where(l => l.Price <= 3_500_000m).OrderByDescending(l => l.SellerIdent != "EDDF").First();

        var plane = await _svc.BuyUsedAircraftAsync(listing.Key, delivery: DeliveryMode.PickUp);
        Assert.Equal(listing.BuiltAt, plane.BuiltAt);
        Assert.Equal(listing.AirframeHours, plane.AirframeHours);
        Assert.Equal(listing.Condition, plane.Condition);
        Assert.Equal(listing.SellerIdent, plane.Location);
        Assert.Equal(3_500_000m - listing.Price, (await _svc.GetCareerAsync()).Cash);
        if (listing.SellerIdent != "EDDF")
            Assert.Contains(await _svc.GetContractsAsync(ContractStatus.Accepted), c => c.AircraftId == plane.Id && c.MissionTypeId == CareerService.DeliveryMissionType);

        Assert.DoesNotContain(await _svc.GetUsedMarketAsync(), l => l.Key == listing.Key);
        await Assert.ThrowsAsync<CareerException>(() => _svc.BuyUsedAircraftAsync(listing.Key));
    }

    [Fact]
    public async Task Selling_returns_dealer_value_and_cancel_costs_ten_percent()
    {
        await NewCareer(CareerPace.Relaxed); // a new C172 (450,000 €) exceeds the realistic starting capital
        var plane = await _svc.AcquireAircraftAsync("c172", Ownership.Owned);
        await _svc.RefreshMarketAsync(new Random(1));
        var job = (await OffersAsync()).First();
        await _svc.AcceptAsync(job.Id);
        await Assert.ThrowsAsync<CareerException>(() => _svc.DisposeAircraftAsync(plane.Id));

        var cashBefore = (await _svc.GetCareerAsync()).Cash;
        await _svc.CancelAsync(job.Id);
        Assert.Equal(cashBefore - Math.Round(job.Payout * 0.1m, 0), (await _svc.GetCareerAsync()).Cash);

        var proceeds = await _svc.DisposeAircraftAsync(plane.Id);
        Assert.Equal(Math.Round(450_000m * 0.9m, 0), proceeds);
        Assert.Empty(await _svc.GetFleetAsync());
    }

    [Fact]
    public async Task Deleting_a_career_removes_its_data_and_selection()
    {
        var career = await NewCareer();
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(2));

        await _svc.DeleteCareerAsync(career.Id);

        Assert.Null(_svc.ActiveCareerId);
        Assert.Empty(await _svc.ListCareersAsync());
        await using var db = _factory.CreateDbContext();
        Assert.Empty(db.Fleet);
        Assert.Empty(db.Contracts);
        Assert.Empty(db.Ledger);
        Assert.Equal(8, db.Airports.Count());
    }

    private sealed class TestDbFactory(DbContextOptions<SkyCareerDb> options) : IDbContextFactory<SkyCareerDb>
    {
        public SkyCareerDb CreateDbContext() => new(options);
    }

    [Fact]
    public async Task Fuel_stays_in_the_aircraft_and_only_uplift_is_paid()
    {
        var career = await NewCareer();
        Assert.True(career.PersistFuel);
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        Assert.Null(plane.FuelKg);

        // First flight: nothing known about the tanks, so the burn is paid as before.
        await _svc.RefreshMarketAsync(new Random(3));
        var first = (await OffersAsync()).First();
        await _svc.AcceptAsync(first.Id);
        await _svc.MarkFuelRestoredAsync(first.Id);
        Assert.NotNull((await _svc.GetContractsAsync(ContractStatus.Accepted)).Single().FuelRestoredAtUtc);
        var r1 = await _svc.DebugCompleteContractAsync(first.Id);
        Assert.Contains(r1.Lines, l => l.Category == LedgerCategory.Fuel && l.Description.StartsWith("Fuel ") && !l.Description.StartsWith("Fuel uplift"));
        double left = (await _svc.GetFleetAsync()).Single().FuelKg!.Value;
        Assert.True(left > 0);

        // Second flight: only what's added on top of the remaining fuel is paid.
        await _svc.RefreshMarketAsync(new Random(4));
        var second = (await OffersAsync()).First();
        await _svc.AcceptAsync(second.Id);
        var block = _svc.BuildLoadSheet(second, _svc.Profile(plane.ProfileId)).Fuel.Block.Kg;
        var r2 = await _svc.DebugCompleteContractAsync(second.Id);
        Assert.True(block > left, "test needs a flight that requires uplift");
        var fuelLine = Assert.Single(r2.Lines, l => l.Category == LedgerCategory.Fuel);
        Assert.StartsWith($"Fuel uplift {block - left:N0} kg", fuelLine.Description);

        // Switched off: back to paying the burn.
        await _svc.UpdatePersistFuelAsync(false);
        await _svc.RefreshMarketAsync(new Random(5));
        var third = (await OffersAsync()).First();
        await _svc.AcceptAsync(third.Id);
        var r3 = await _svc.DebugCompleteContractAsync(third.Id);
        Assert.Contains(r3.Lines, l => l.Category == LedgerCategory.Fuel && l.Description.StartsWith("Fuel ") && !l.Description.StartsWith("Fuel uplift"));
    }

    /// <summary>A career with the given market seed and one Caravan "D-ESED" at EDDF.</summary>
    private async Task<Career> SeededCareerAsync(int seed)
    {
        var career = await _svc.CreateCareerAsync("Test", "Test Air", "EDDF", CareerPace.Realistic, null,
            new DateTime(2026, 10, 15, 8, 0, 0, DateTimeKind.Utc), marketSeed: seed);
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented, "D-ESED");
        return career;
    }

    private static readonly MissionSearch CargoSearch = new() { MissionTypeIds = new HashSet<string> { "cargo_feeder" } };

    /// <summary>What a player sees of an offer (ids and stream keys aside).</summary>
    private async Task<List<string>> SearchAsync(MissionSearch search)
    {
        var before = (await _svc.GetContractsAsync(ContractStatus.Offered)).Select(o => o.Id).ToHashSet();
        await _svc.SearchMarketAsync(search);
        return (await _svc.GetContractsAsync(ContractStatus.Offered)).Where(o => !before.Contains(o.Id))
            .OrderBy(o => o.MarketIndex).ThenBy(o => o.PackageLeg)
            .Select(o => $"{o.MissionTypeId} {o.Origin}-{o.Destination} {o.Adults}/{o.Children}/{o.Infants} {o.CargoKg:F0} {o.Payout:F0} {o.Deadline:O}")
            .ToList();
    }

    [Fact]
    public async Task Offers_are_reproducible_from_the_career_seed_and_continue_with_each_search()
    {
        var first = await SeededCareerAsync(42);
        var a1 = await SearchAsync(CargoSearch);
        Assert.True(a1.Count >= 20, $"only {a1.Count} offers");
        var a2 = await SearchAsync(CargoSearch);

        // Another career with the same seed, aircraft and game date gets the same jobs, search by search.
        var second = await SeededCareerAsync(42);
        Assert.Equal(a1, await SearchAsync(CargoSearch));
        Assert.Equal(a2, await SearchAsync(CargoSearch));
        // The second search continued the stream instead of repeating the first.
        Assert.NotEqual(a1, a2);

        // Another seed, other criteria or another game day draw from other streams.
        await SeededCareerAsync(43);
        Assert.NotEqual(a1, await SearchAsync(CargoSearch));
        _svc.SelectCareer(first.Id);
        Assert.NotEqual(a1, await SearchAsync(CargoSearch with { DistanceMaxNm = 300 }));
        _svc.SelectCareer(second.Id);
        await _svc.WaitAsync(TimeSpan.FromDays(1));
        Assert.NotEqual(a1, await SearchAsync(CargoSearch));
    }

    [Fact]
    public async Task A_better_reputation_pays_more_for_the_same_jobs()
    {
        await SeededCareerAsync(7);
        var low = await _svc.SearchMarketAsync(CargoSearch) is { Created: > 0 } ? await PayoutsAsync() : [];
        await SeededCareerAsync(7);
        await _svc.SetReputationAsync(100);
        await _svc.SearchMarketAsync(CargoSearch);
        var high = await PayoutsAsync();

        // Same seed, same jobs: only the pay differs, by 1.5 / 1.05 (reputation 100 vs the start value 10).
        Assert.Equal(low.Count, high.Count);
        Assert.All(low.Zip(high), p => Assert.InRange(p.Second, p.First * 1.5m / 1.05m - 2, p.First * 1.5m / 1.05m + 2));

        async Task<List<decimal>> PayoutsAsync() =>
            (await _svc.GetContractsAsync(ContractStatus.Offered)).OrderBy(o => o.MarketIndex).ThenBy(o => o.PackageLeg).Select(o => o.Payout).ToList();
    }

    [Fact]
    public async Task Market_seed_of_older_careers_comes_from_the_career_id_and_the_filter_is_stored()
    {
        var career = await NewCareer();
        await using (var db = _factory.CreateDbContext())
        {
            var row = await db.Careers.SingleAsync(c => c.Id == career.Id);
            row.MarketSeed = 0;   // as migrated from 0.2.x
            await db.SaveChangesAsync();
        }
        int derived = CareerService.MarketSeedOf(await _svc.GetCareerAsync());
        Assert.NotEqual(0, derived);
        await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.SearchMarketAsync(CargoSearch);
        Assert.Equal(derived, (await _svc.GetCareerAsync()).MarketSeed);

        await _svc.SaveMarketFilterAsync("{\"PaxMin\":4}");
        Assert.Equal("{\"PaxMin\":4}", (await _svc.GetCareerAsync()).MarketFilterJson);
    }

    [Fact]
    public async Task Offers_from_the_old_airport_are_dropped_once_the_aircraft_moved()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(3));
        var offers = await OffersAsync();
        var job = offers.First();
        var other = offers.First(o => o.Id != job.Id);
        await _svc.AcceptAsync(job.Id);
        await _svc.DebugCompleteContractAsync(job.Id);

        Assert.DoesNotContain(await OffersAsync(), o => o.Origin != job.Destination);
        await _svc.RefreshMarketAsync(new Random(4));
        var fresh = await OffersAsync();
        Assert.NotEmpty(fresh);
        Assert.All(fresh, o => Assert.Equal(job.Destination, o.Origin));
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcceptAsync(other.Id));

        // A save from an older version still holds offers from the old airport: the next search drops them.
        await using (var db = _factory.CreateDbContext())
        {
            var stale = await db.Contracts.FirstAsync(c => c.Status == ContractStatus.Offered);
            db.Contracts.Add(new MissionContract
            {
                CareerId = stale.CareerId, AircraftId = plane.Id, MissionTypeId = stale.MissionTypeId, Origin = job.Origin,
                Destination = stale.Destination, Status = ContractStatus.Offered, ExpiresAt = stale.ExpiresAt, Deadline = stale.Deadline,
                OfferedAt = stale.OfferedAt
            });
            await db.SaveChangesAsync();
        }
        var staleOffer = (await OffersAsync()).Single(o => o.Origin == job.Origin);
        await Assert.ThrowsAsync<CareerException>(() => _svc.AcceptAsync(staleOffer.Id));
        await _svc.RefreshMarketAsync(new Random(5));
        // Return legs of packages from the new location fly back to the old one.
        Assert.DoesNotContain(await _svc.GetContractsAsync(ContractStatus.Offered), o => o.Origin == job.Origin && !o.IsFollowUpLeg);
    }

    [Fact]
    public async Task Gsx_receipts_replace_the_model_ground_costs()
    {
        await NewCareer();
        var plane = await _svc.AcquireAircraftAsync("c208b", Ownership.Rented);
        await _svc.RefreshMarketAsync(new Random(3));
        var job = (await OffersAsync()).First();
        await _svc.AcceptAsync(job.Id);

        static GsxReceipt Receipt(string id, GsxReceiptKind kind, string icao, DateTime created, decimal eur) =>
            new(id, kind, icao, null, "Op", kind.ToString(), created, eur, ["line"], null);

        // Off: nothing is booked.
        var now = DateTime.UtcNow;
        Assert.Empty(await _svc.BookGsxReceiptsAsync([Receipt("r0", GsxReceiptKind.Fuel, job.Origin, now.AddMinutes(1), 10)], job.Id, null));

        await _svc.UpdateGsxCostsAsync(true);
        decimal cash = (await _svc.GetCareerAsync()).Cash;
        var booked = await _svc.BookGsxReceiptsAsync(
        [
            Receipt("old", GsxReceiptKind.Handling, job.Origin, now.AddDays(-1), 50),      // before switching on
            Receipt("fuel", GsxReceiptKind.Fuel, job.Origin, now.AddMinutes(1), 100),      // active job's origin
            Receipt("cat", GsxReceiptKind.Catering, job.Origin, now.AddMinutes(2), 20),
            Receipt("elsewhere", GsxReceiptKind.Handling, "LOWW", now.AddMinutes(3), 30)  // no job or aircraft there
        ], job.Id, null);
        Assert.Equal(["fuel", "cat"], booked.Select(r => r.ReceiptId));
        Assert.All(booked, r => Assert.Equal(job.Id, r.ContractId));
        // The origin is the main hub: the fuel bill gets the hub discount (−10 %), catering none.
        Assert.Equal(cash - 90 - 20, (await _svc.GetCareerAsync()).Cash);
        Assert.Contains(await _svc.GetLedgerAsync(), l => l.Category == LedgerCategory.Fuel && l.Amount == -90 && l.Description.Contains("hub discount"));
        Assert.Equal(100, booked.Single(r => r.ReceiptId == "fuel").AmountEur);   // the receipt keeps GSX's amount
        // Booked once only.
        Assert.Empty(await _svc.BookGsxReceiptsAsync([Receipt("fuel", GsxReceiptKind.Fuel, job.Origin, now.AddMinutes(1), 100)], job.Id, null));

        var result = await _svc.DebugCompleteContractAsync(job.Id);
        Assert.DoesNotContain(result.Lines, l => l.Category is LedgerCategory.Fuel or LedgerCategory.Handling or LedgerCategory.Catering);
        Assert.Contains(result.Notes, n => n.Contains("GSX"));
        var flight = Assert.Single(await _svc.GetFlightsAsync());
        Assert.Equal(result.Costs + 110, flight.Costs);
        var ledger = await _svc.GetLedgerAsync();
        Assert.All(ledger.Where(l => l.Description.StartsWith("GSX")), l => Assert.Equal(flight.Id, l.FlightId));

        // Deboarding at the destination after parking goes to that flight.
        var deboard = Assert.Single(await _svc.BookGsxReceiptsAsync([Receipt("deb", GsxReceiptKind.Bus, job.Destination, now.AddHours(2), 15)], null, null));
        Assert.Equal(job.Id, deboard.ContractId);
        Assert.Equal(LedgerCategory.Handling, deboard.Category);
        Assert.Equal(result.Costs + 125, (await _svc.GetFlightsAsync()).Single().Costs);   // not a hub: no discount
        Assert.Equal(3, (await _svc.GetGsxReceiptsAsync()).Count);
        Assert.Equal(plane.Id, deboard.AircraftId);

        // The next job from there is armed: a late deboarding receipt of the last flight still goes to that flight.
        await _svc.RefreshMarketAsync(new Random(5));
        var next = (await OffersAsync()).First(c => c.Origin == job.Destination);
        await _svc.AcceptAsync(next.Id);
        await _svc.MarkArmedAsync(next.Id);
        await _svc.MarkArmedAsync(next.Id);   // kept from the first time
        DateTime armed;
        await using (var db = _factory.CreateDbContext())
        {
            var c = await db.Contracts.SingleAsync(c => c.Id == next.Id);
            armed = c.ArmedAtUtc!.Value;
        }
        var late = await _svc.BookGsxReceiptsAsync(
        [
            Receipt("late", GsxReceiptKind.Bus, job.Destination, armed.AddTicks(-1), 5),
            Receipt("nextfuel", GsxReceiptKind.Fuel, job.Destination, armed.AddMinutes(1), 7)
        ], next.Id, null);
        Assert.Equal(job.Id, late.Single(r => r.ReceiptId == "late").ContractId);
        Assert.Equal(next.Id, late.Single(r => r.ReceiptId == "nextfuel").ContractId);
    }
}
