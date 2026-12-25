using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.Loading;
using SkyCareer.Domain.World;
using SkyCareer.Integrations.Gsx;
using SkyCareer.Missions;
using SkyCareer.Missions.Generation;
using SkyCareer.Missions.Settlement;
using SkyCareer.Localization;

namespace SkyCareer.Application;

public sealed class CareerException(string message) : Exception(message);

/// <summary>
/// All career use cases: fleet, mission market, flights, money and game time. Every method uses its own short-lived
/// DbContext so the UI can call it from any component. <see cref="Changed"/> tells the UI to refresh.
/// </summary>
public sealed partial class CareerService(IDbContextFactory<SkyCareerDb> dbFactory, ContentStore store, MissionGeneratorRegistry generators,
    IAirportIlsLookup? ilsLookup = null)
{
    /// <summary>Always the latest content, so profiles created in the editor are usable right away.</summary>
    private GameContent content => store.Current;

    /// <summary>Offers kept on the market per aircraft location.</summary>
    public const int OffersPerLocation = 45;
    /// <summary>New offers per aircraft for a search with criteria.</summary>
    public const int OffersPerSearch = 60;
    /// <summary>Open offers of one mission type to one destination per aircraft; a search spreads further jobs elsewhere.</summary>
    public const int MaxOffersPerDestination = 10;
    /// <summary>Open offers kept per aircraft; older ones are dropped.</summary>
    public const int MaxOffersPerAircraft = 240;
    /// <summary>Ground time added after each flight before the next can depart.</summary>
    public static readonly TimeSpan Turnaround = TimeSpan.FromMinutes(30);
    public const int LeaseTermMonths = 36;
    /// <summary>Share of the payout charged for cancelling an accepted job.</summary>
    public const decimal CancellationPenalty = 0.1m;

    public Guid? ActiveCareerId { get; private set; }
    public event Action? Changed;

    public GameContent Content => content;

    /// <summary>Lets pages refresh after aircraft profiles were added or changed.</summary>
    public void NotifyContentChanged() => Changed?.Invoke();

    public AircraftProfile Profile(string id) =>
        content.Aircraft.FirstOrDefault(a => a.Id == id) ?? throw new CareerException($"Unknown aircraft profile '{id}'.");

    /// <summary>Display name of a profile; falls back to the id for profiles that were removed from the content.</summary>
    public string ProfileName(string id) => content.Aircraft.FirstOrDefault(a => a.Id == id)?.Name ?? id;

    public MissionType MissionType(string id) =>
        content.MissionTypes.FirstOrDefault(m => m.Id == id) ?? throw new CareerException($"Unknown mission type '{id}'.");

    // ---------- Career ----------

    public async Task<Career?> LoadLatestCareerAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = (await db.Careers.ToListAsync()).OrderByDescending(c => c.CreatedAtUtc).FirstOrDefault();
        ActiveCareerId = career?.Id;
        return career;
    }

    public async Task<List<Career>> ListCareersAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return (await db.Careers.ToListAsync()).OrderByDescending(c => c.CreatedAtUtc).ToList();
    }

    public void SelectCareer(Guid id)
    {
        ActiveCareerId = id;
        Changed?.Invoke();
    }

    /// <summary>Leaves the current career, e.g. to return to the career selection screen.</summary>
    public void ClearSelection()
    {
        ActiveCareerId = null;
        Changed?.Invoke();
    }

    /// <summary>Deletes a career with its fleet, jobs, flights and ledger (cascade).</summary>
    public async Task DeleteCareerAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Careers.Where(c => c.Id == id).ExecuteDeleteAsync();
        if (ActiveCareerId == id) ActiveCareerId = null;
        Changed?.Invoke();
    }

    public async Task<Career> GetCareerAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await RequireCareer(db);
    }

    /// <param name="marketSeed">Seed of the job market (same seed and date = same jobs); null or ≤ 0 = random.</param>
    public async Task<Career> CreateCareerAsync(string name, string airline, string homeBase, CareerPace pace, string? simBriefUser,
        DateTime? startTime = null, int? marketSeed = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var home = await db.Airports.FindAsync(homeBase.Trim().ToUpperInvariant())
                   ?? throw new CareerException(L.F("Airport {0} not found. Has the airport data been imported?", homeBase));

        var now = startTime ?? DateTime.UtcNow;
        var start = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        var career = new Career
        {
            Name = name.Trim(),
            AirlineName = airline.Trim(),
            HomeBase = home.Ident,
            Pace = pace,
            SimBriefUser = string.IsNullOrWhiteSpace(simBriefUser) ? null : simBriefUser.Trim(),
            MarketSeed = marketSeed is > 0 and var seed ? seed : Random.Shared.Next(1, int.MaxValue),
            GameTime = start,
            FixedCostsBookedThrough = new DateTime(start.Year, start.Month, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        db.Careers.Add(career);
        db.Hubs.Add(new Hub { CareerId = career.Id, Ident = home.Ident, OpenedAt = start, IsMain = true });
        Book(db, career, LedgerCategory.StartingCapital, CareerPaces.StartingCash(pace), L.T("Starting capital"));
        await db.SaveChangesAsync();
        ActiveCareerId = career.Id;
        Changed?.Invoke();
        return career;
    }

    // ---------- Airline ----------

    /// <summary>The airline's ICAO designator: the one set by the player or derived from the name.</summary>
    public static string AirlineIcaoOf(Career career) =>
        AirlineCodes.IsValidIcao(career.AirlineIcao) ? career.AirlineIcao! : AirlineCodes.IcaoFromName(career.AirlineName);

    /// <summary>The airline's radiotelephony callsign: the one set by the player or derived from the name.</summary>
    public static string AirlineTelephonyOf(Career career) =>
        AirlineCodes.IsValidTelephony(career.AirlineTelephony) ? career.AirlineTelephony! : AirlineCodes.TelephonyFromName(career.AirlineName);

    /// <summary>A job's flight number; jobs from before flight numbers get a stable one from their id.</summary>
    public static int FlightNumberOf(MissionContract contract) =>
        contract.FlightNumber is { } n && AirlineCodes.IsValidFlightNumber(n) ? n : 1000 + StableHash.Of(contract.Id) % 9000;

    /// <summary>ATC callsign of a job, e.g. "SCA1234".</summary>
    public static string CallsignOf(Career career, MissionContract contract) => AirlineCodes.Callsign(AirlineIcaoOf(career), FlightNumberOf(contract));

    /// <summary>
    /// Changes the airline profile. Empty ICAO or telephony = derived from the name. A new home base must be one of the
    /// career's hubs: it becomes the main hub (<see cref="SetMainHubAsync(string)"/>); null keeps the current one.
    /// </summary>
    public async Task UpdateAirlineAsync(string airlineName, string? icao, string? telephony, string pilotName, string? homeBase = null)
    {
        if (string.IsNullOrWhiteSpace(airlineName)) throw new CareerException(L.T("Please enter an airline name."));
        if (string.IsNullOrWhiteSpace(pilotName)) throw new CareerException(L.T("Please enter a pilot name."));
        icao = string.IsNullOrWhiteSpace(icao) ? null : icao.Trim().ToUpperInvariant();
        if (icao is not null && !AirlineCodes.IsValidIcao(icao))
            throw new CareerException(L.T("The ICAO code needs exactly three letters (A–Z)."));
        telephony = string.IsNullOrWhiteSpace(telephony) ? null : string.Join(' ', telephony.Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (telephony is not null && !AirlineCodes.IsValidTelephony(telephony))
            throw new CareerException(L.T("The radio callsign needs 2–30 letters (A–Z) and spaces."));

        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        if (!string.IsNullOrWhiteSpace(homeBase) && !homeBase.Trim().Equals(career.HomeBase, StringComparison.OrdinalIgnoreCase))
            await SetMainHubAsync(db, career, homeBase);
        career.AirlineName = airlineName.Trim();
        career.AirlineIcao = icao;
        career.AirlineTelephony = telephony;
        career.Name = pilotName.Trim();
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>Changes the career pace. Only offers generated from now on pay at the new rate.</summary>
    public async Task SetPaceAsync(CareerPace pace)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        if (career.Pace == pace) return;
        career.Pace = pace;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>Key figures of the airline for its page.</summary>
    public async Task<AirlineOverview> GetAirlineOverviewAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var fleet = await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync();
        var flights = await db.Flights.Where(f => f.CareerId == career.Id).ToListAsync();
        int onTime = flights.Count(f => f.Outcome == FlightOutcome.Completed);
        int late = flights.Count(f => f.Outcome == FlightOutcome.Late);
        var credit = await CreditOfAsync(db, career);
        return new AirlineOverview(
            fleet.Count(f => f.Ownership == Ownership.Owned), fleet.Count(f => f.Ownership == Ownership.Leased),
            fleet.Count(f => f.Ownership == Ownership.Rented),
            flights.Count, flights.Sum(f => f.BlockHours), flights.Sum(f => f.DistanceNm),
            onTime + late == 0 ? null : onTime / (double)(onTime + late),
            flights.Count == 0 ? null : flights.Average(f => f.Score),
            flights.Sum(f => f.Revenue), flights.Sum(f => f.Costs),
            career.Reputation, StandardMissionGenerator.ReputationFactor(career.Reputation) - 1, career.Cash, credit.Debt, credit.CreditLimit);
    }

    /// <summary>The career's market seed; careers from before seeds derive it from their id (stored at the first search).</summary>
    public static int MarketSeedOf(Career career) => career.MarketSeed != 0 ? career.MarketSeed : Math.Max(1, StableHash.Of(career.Id));

    /// <summary>Stores the market page's filter with the career (no <see cref="Changed"/>: nothing else depends on it).</summary>
    public async Task SaveMarketFilterAsync(string? json)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        if (career.MarketFilterJson == json) return;
        career.MarketFilterJson = json;
        await db.SaveChangesAsync();
    }

    public async Task UpdateSimBriefUserAsync(string? user)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.SimBriefUser = string.IsNullOrWhiteSpace(user) ? null : user.Trim();
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    public async Task UpdateGsxSyncAsync(bool enabled)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.GsxSyncEnabled = enabled;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    public async Task UpdateSimBriefDetailedLoadAsync(bool enabled)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.SimBriefDetailedLoad = enabled;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    public async Task UpdatePersistFuelAsync(bool enabled)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.PersistFuel = enabled;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>Notes that the aircraft's stored fuel was set in the sim for this job, so re-arming doesn't undo later uplift.</summary>
    public async Task MarkFuelRestoredAsync(Guid contractId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await RequireContract(db, contractId);
        c.FuelRestoredAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    /// <summary>Notes when the job was first armed at its origin (kept across re-arming and app restarts).</summary>
    public async Task MarkArmedAsync(Guid contractId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await RequireContract(db, contractId);
        if (c.ArmedAtUtc is not null) return;
        c.ArmedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    /// <summary>Stores the sim's wear components at the start of a job (once); the settlement uses the change until parking.</summary>
    public async Task RecordSimWearAsync(Guid contractId, AircraftWear wear)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await RequireContract(db, contractId);
        if (c.SimWearAtStart is not null || wear.IsEmpty) return;
        c.SimWearAtStart = wear.Serialize();
        await db.SaveChangesAsync();
    }

    /// <summary>Keeps how far a search has come, in case the app restarts and the flight recording is lost.</summary>
    public async Task RecordSearchAsync(Guid contractId, SearchProgress progress)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await RequireContract(db, contractId);
        if (c.Status != ContractStatus.InProgress) return;
        c.SearchState = progress.Serialize();
        await db.SaveChangesAsync();
    }

    /// <summary>Stores a new place for a search's target (the sim showed water where the land map has land, or the other way round).</summary>
    public async Task MoveSearchTargetAsync(Guid contractId, GeoPosition target)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await RequireContract(db, contractId);
        if (c.SearchArea is not { } area) return;
        c.Search = (area with { Target = target }).Serialize();
        await db.SaveChangesAsync();
    }

    /// <summary>Switches booking of GSX receipts on or off; receipts written before switching on are never booked.</summary>
    public async Task UpdateGsxCostsAsync(bool enabled)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        if (career.GsxCostsEnabled == enabled) return;
        career.GsxCostsEnabled = enabled;
        if (enabled) career.GsxCostsSinceUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    public const double MinPassengerWeightKg = 40, MaxPassengerWeightKg = 150, MaxBagWeightKg = 50;

    /// <summary>Sets passenger and bag mass for new offers (should equal the SimBrief airframe); accepted jobs keep their masses.</summary>
    public async Task UpdateLoadWeightsAsync(double passengerKg, double bagKg)
    {
        if (double.IsNaN(passengerKg) || passengerKg < MinPassengerWeightKg || passengerKg > MaxPassengerWeightKg)
            throw new CareerException(L.F("The passenger weight must be between {0:N0} and {1:N0} kg.", MinPassengerWeightKg, MaxPassengerWeightKg));
        if (double.IsNaN(bagKg) || bagKg < 0 || bagKg > MaxBagWeightKg)
            throw new CareerException(L.F("The bag weight must be between 0 and {0:N0} kg.", MaxBagWeightKg));
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.PassengerWeightKg = Math.Round(passengerKg, 2);
        career.BagWeightKg = Math.Round(bagKg, 2);
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    // ---------- Fleet ----------

    /// <summary>True if any career has an aircraft of this type – such profiles must not be deleted.</summary>
    public async Task<bool> IsProfileInUseAsync(string profileId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Fleet.AnyAsync(f => f.ProfileId == profileId);
    }

    /// <summary>Fleet size per career, for the career selection screen.</summary>
    public async Task<Dictionary<Guid, int>> FleetCountsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Fleet.GroupBy(f => f.CareerId).ToDictionaryAsync(g => g.Key, g => g.Count());
    }

    public async Task<List<FleetAircraft>> GetFleetAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        return (await db.Fleet.Where(f => f.CareerId == id).ToListAsync()).OrderBy(f => f.Registration).ToList();
    }

    /// <param name="delivery">How a bought or leased aircraft reaches its hub when its profile has a delivery airport.</param>
    /// <param name="hubIdent">The hub the aircraft goes to and is based at; null = the main hub.</param>
    public async Task<FleetAircraft> AcquireAircraftAsync(string profileId, Ownership ownership, string? registration = null,
        DeliveryMode delivery = DeliveryMode.Delivered, FinanceTerms? finance = null, string? hubIdent = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var profile = Profile(profileId);
        var e = profile.Economics;
        var hub = hubIdent is null ? null : await RequireHubAsync(db, career, hubIdent);

        var aircraft = new FleetAircraft
        {
            CareerId = career.Id,
            ProfileId = profile.Id,
            Registration = string.IsNullOrWhiteSpace(registration) ? await NextRegistrationAsync(db, career) : registration.Trim().ToUpperInvariant(),
            Ownership = ownership,
            Location = hub?.Ident ?? career.HomeBase,
            HubIdent = hub is { IsMain: false } ? hub.Ident : null,
            AcquiredAt = career.GameTime
        };

        switch (ownership)
        {
            case Ownership.Owned:
                await PayForAircraftAsync(db, career, aircraft, profile, e.PurchasePriceNew, finance, L.F("Purchase {0} {1}", profile.Name, aircraft.Registration));
                break;
            case Ownership.Leased:
                // The rate is charged per block hour with each flight; the deposit is refunded when the aircraft goes back.
                decimal deposit = FleetEconomics.LeaseDeposit(profile);
                if (career.Cash < deposit) throw new CareerException(L.F("Not enough money for the lease deposit ({0}).", L.Eur(deposit)));
                aircraft.MonthlyRate = e.LeasePerMonth;
                aircraft.LeaseDeposit = deposit;
                aircraft.LeaseEndsAt = career.GameTime.AddMonths(LeaseTermMonths);
                Book(db, career, LedgerCategory.LeaseDeposit, -deposit, L.F("Lease deposit {0}", aircraft.Registration), aircraft.Id);
                break;
            case Ownership.Rented:
                aircraft.RentPerBlockHour = e.RentPerBlockHour;
                break;
        }

        db.Fleet.Add(aircraft);
        await ArrangeDeliveryAsync(db, career, aircraft, profile, delivery);
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return aircraft;
    }

    /// <summary>
    /// Sells an owned aircraft (paying off its loan), ends a lease early (3 monthly rates fee, deposit back) or returns a
    /// rental. Returns the net amount.
    /// </summary>
    public async Task<decimal> DisposeAircraftAsync(Guid aircraftId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var aircraft = await RequireAircraft(db, aircraftId);
        if (await db.Contracts.AnyAsync(c => c.AircraftId == aircraftId && (c.Status == ContractStatus.Accepted || c.Status == ContractStatus.InProgress)))
            throw new CareerException(L.T("The aircraft still has an accepted job."));

        var profile = Profile(aircraft.ProfileId);
        decimal amount = aircraft.Ownership switch
        {
            Ownership.Owned => FleetEconomics.SaleValue(profile, aircraft, career.GameTime),
            Ownership.Leased => -aircraft.MonthlyRate * 3,
            _ => 0
        };
        if (aircraft.LoanBalance > 0 && career.Cash + amount < aircraft.LoanBalance)
            throw new CareerException(L.F("The sale ({0}) and the cash don't cover the loan of {1}.", L.Eur(amount), L.Eur(aircraft.LoanBalance)));
        if (amount != 0)
            Book(db, career, aircraft.Ownership == Ownership.Owned ? LedgerCategory.AircraftSale : LedgerCategory.Lease, amount,
                aircraft.Ownership == Ownership.Owned ? L.F("Sale {0}", aircraft.Registration) : L.F("Early lease return {0}", aircraft.Registration), aircraft.Id);
        if (aircraft.LoanBalance > 0)
        {
            Book(db, career, LedgerCategory.LoanRepayment, -aircraft.LoanBalance, L.F("Loan payoff on sale {0}", aircraft.Registration), aircraft.Id);
            amount -= aircraft.LoanBalance;
        }
        if (aircraft.LeaseDeposit > 0)
        {
            Book(db, career, LedgerCategory.LeaseDeposit, aircraft.LeaseDeposit, L.F("Lease deposit refund {0}", aircraft.Registration), aircraft.Id);
            amount += aircraft.LeaseDeposit;
        }

        await db.Contracts.Where(c => c.AircraftId == aircraftId && c.Status == ContractStatus.Offered).ExecuteDeleteAsync();
        db.Fleet.Remove(aircraft);
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return amount;
    }

    public async Task RepairAsync(Guid aircraftId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var aircraft = await RequireAircraft(db, aircraftId);
        await RequireRepairableAsync(db, aircraft);
        var profile = Profile(aircraft.ProfileId);
        bool atHub = (await HubIdentsAsync(db, career)).Contains(aircraft.Location);
        var cost = HubEconomics.MaintenanceCost(FleetEconomics.RepairCost(profile, aircraft), atHub);
        if (cost <= 0) return;
        if (career.Cash < cost) throw new CareerException(L.F("Not enough money for the repair ({0}).", L.Eur(cost)));

        var worn = aircraft.Components.Groups().Where(g => g.Level < 0.995).Select(g => $"{g.Group} {g.Level:P0}").ToList();
        Book(db, career, LedgerCategory.Repair, -cost,
            L.F("Repair {0} ({1:N0}% → 100%{2})", aircraft.Registration, aircraft.Condition, worn.Count > 0 ? "; " + string.Join(", ", worn) : ""), aircraft.Id);
        aircraft.Condition = 100;
        RestoreComponents(aircraft, 1);
        SetDowntime(aircraft, career.GameTime + HubEconomics.MaintenanceDowntime(TimeSpan.FromDays(1), atHub), L.T("Repair"));
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Repairs single wear components (e.g. only the tires): each costs its share of the new price times its wear; the
    /// aircraft is in the workshop for the longest downtime of the groups involved. The overall condition is unchanged.
    /// </summary>
    public async Task RepairComponentsAsync(Guid aircraftId, IReadOnlyCollection<int> componentIds)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var aircraft = await RequireAircraft(db, aircraftId);
        await RequireRepairableAsync(db, aircraft);
        var wear = aircraft.Components;
        var worn = componentIds.Distinct().Where(id => wear.Levels.TryGetValue(id, out var l) && l < 1)
            .Select(id => (Component: WearComponents.All[id], Level: wear.Levels[id])).ToList();
        if (worn.Count == 0) throw new CareerException(L.T("These components are not worn."));
        bool atHub = (await HubIdentsAsync(db, career)).Contains(aircraft.Location);
        var cost = HubEconomics.MaintenanceCost(FleetEconomics.ComponentRepairCost(Profile(aircraft.ProfileId), wear, worn.Select(w => w.Component.Id)), atHub);
        if (career.Cash < cost) throw new CareerException(L.F("Not enough money for the repair ({0}).", L.Eur(cost)));

        string what = worn.Count == 1 ? worn[0].Component.Name
            : worn.Select(w => w.Component.GroupKey).Distinct().Count() == 1 ? L.F("{0} ({1} components)", worn[0].Component.Group, worn.Count)
            : L.F("{0} components", worn.Count);
        Book(db, career, LedgerCategory.Repair, -cost,
            L.F("Repair {0}: {1} → 100%", aircraft.Registration, string.Join(", ", worn.Select(w => $"{w.Component.Name} {w.Level:P0}"))), aircraft.Id);
        aircraft.ComponentWear = wear.RepairComponents(worn.Select(w => w.Component.Id)).Serialize();
        var downtime = HubEconomics.MaintenanceDowntime(worn.Select(w => WearComponents.RepairDowntime(w.Component.GroupKey)).Max(), atHub);
        SetDowntime(aircraft, career.GameTime + downtime, L.F("Repair {0}", what));
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>Rentals are maintained by the lessor, and nothing is repaired while the aircraft is flying a job.</summary>
    private async Task RequireRepairableAsync(SkyCareerDb db, FleetAircraft aircraft)
    {
        if (aircraft.Ownership == Ownership.Rented) throw new CareerException(L.T("Rental aircraft are maintained by the lessor."));
        if (await db.Contracts.AnyAsync(c => c.AircraftId == aircraft.Id && c.Status == ContractStatus.InProgress))
            throw new CareerException(L.F("{0} is currently in flight.", aircraft.Registration));
    }

    /// <summary>Workshop time never shortens a downtime that is already longer.</summary>
    private static void SetDowntime(FleetAircraft aircraft, DateTime until, string reason)
    {
        if (aircraft.UnavailableUntil is { } busy && busy >= until) return;
        aircraft.UnavailableUntil = until;
        aircraft.UnavailableReason = reason;
    }

    /// <summary>Costs of ferrying an aircraft to another airport; throws if the move isn't possible.</summary>
    public async Task<FerryEstimate> EstimateRelocationAsync(Guid aircraftId, string destination)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var (aircraft, profile, from, to) = await CheckRelocationAsync(db, career, aircraftId, destination);
        return CostModel.Ferry(new EconomyTables(), profile, aircraft, from, to, career.GameTime, await HubTermsAsync(db, career, aircraft, profile));
    }

    /// <summary>
    /// Moves an aircraft to another airport. With <paramref name="ferryFlight"/> a hired crew flies it there: the costs
    /// are booked, hours and wear added and the aircraft is unavailable for the block time. Without, it is just moved
    /// (e.g. the player already flew it there in the sim outside a mission). Open offers from the old location go.
    /// </summary>
    public async Task<FerryEstimate?> RelocateAircraftAsync(Guid aircraftId, string destination, bool ferryFlight)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var (aircraft, profile, from, to) = await CheckRelocationAsync(db, career, aircraftId, destination);

        FerryEstimate? ferry = null;
        if (ferryFlight)
        {
            var hubs = await HubTermsAsync(db, career, aircraft, profile);
            ferry = CostModel.Ferry(new EconomyTables(), profile, aircraft, from, to, career.GameTime, hubs);
            if (career.Cash < ferry.Total) throw new CareerException(L.F("Not enough money for the ferry flight ({0}).", L.Eur(ferry.Total)));
            foreach (var line in ferry.Costs) Book(db, career, line.Category, -line.Amount, line.Description, aircraft.Id);
            RepayLoanForHours(db, career, aircraft, profile, ferry.BlockHours);
            aircraft.AirframeHours += ferry.AirHours;
            aircraft.HoursSinceCheck += ferry.AirHours;
            aircraft.Cycles++;
            aircraft.Condition = Math.Max(0, aircraft.Condition - FleetEconomics.ConditionLoss(ferry.AirHours, 0, 1));
            aircraft.UnavailableUntil = career.GameTime + TimeSpan.FromHours(ferry.BlockHours);
            aircraft.UnavailableReason = L.F("Ferry flight to {0}", to.Ident);
            PerformDueCheck(db, career, aircraft, profile, hubs.IsHub(to));
        }
        aircraft.Location = to.Ident;
        await DropOffersAwayFromAsync(db, aircraft);
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return ferry;
    }

    private async Task<(FleetAircraft, AircraftProfile, Airport, Airport)> CheckRelocationAsync(SkyCareerDb db, Career career,
        Guid aircraftId, string destination)
    {
        var aircraft = await RequireAircraft(db, aircraftId);
        var profile = Profile(aircraft.ProfileId);
        string ident = destination.Trim().ToUpperInvariant();
        if (ident.Length == 0) throw new CareerException(L.T("Please enter a destination airport."));
        if (string.Equals(ident, aircraft.Location, StringComparison.OrdinalIgnoreCase))
            throw new CareerException(L.F("{0} is already at {1}.", aircraft.Registration, ident));
        if (!aircraft.IsAvailable(career.GameTime))
            throw new CareerException(L.F("{0} is unavailable until {1:g} ({2}).", aircraft.Registration, aircraft.UnavailableUntil, aircraft.UnavailableReason ?? L.T("Maintenance")));
        if (await db.Contracts.AnyAsync(c => c.AircraftId == aircraft.Id && (c.Status == ContractStatus.Accepted || c.Status == ContractStatus.InProgress)))
            throw new CareerException(L.F("{0} has accepted jobs from {1}. Fly or cancel them first.", aircraft.Registration, aircraft.Location));

        var from = await RequireAirport(db, aircraft.Location);
        var to = await LoadAirportAsync(db, ident) ?? throw new CareerException(L.F("Airport {0} is unknown.", ident));
        if (to.LongestRunwayM < profile.MinRunwayM || !to.Surfaces.Any(profile.Surfaces.Contains))
            throw new CareerException(L.F("{0} cannot land at {1} (runway too short or unsuitable).", profile.Name, to.Ident));
        if (to.IsMilitary && !profile.IsMilitary)
            throw new CareerException(L.F("{0} is a military airfield.", to.Ident));
        double range = RequirementEvaluator.EstimatedRangeNm(profile);
        if (from.Position.DistanceNmTo(to.Position) > range * 0.9)
            throw new CareerException(L.F("{0} is out of range ({1:N0} nm). Please ferry it in legs.", to.Ident, range * 0.9));
        return (aircraft, profile, from, to);
    }

    // ---------- Market & contracts ----------

    public async Task<List<MissionContract>> GetContractsAsync(params ContractStatus[] statuses)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        return await db.Contracts.Where(c => c.CareerId == id && statuses.Contains(c.Status)).ToListAsync();
    }

    /// <summary>Expires old offers and tops up the market for every available aircraft at its current location.</summary>
    public async Task<int> RefreshMarketAsync(Random? rng = null) => (await SearchMarketAsync(MissionSearch.Any, null, rng)).Created;

    /// <summary>
    /// Generates offers matching <paramref name="search"/> for one aircraft (or all available ones). Without
    /// criteria it only tops the market up to <see cref="OffersPerLocation"/>; with criteria it adds up to
    /// <see cref="OffersPerSearch"/> matching offers per aircraft. If ILS is required, unknown candidate airports are
    /// checked in the simulator first and the result is cached.
    /// Without <paramref name="rng"/> (tests pass one) generation is reproducible: every aircraft and search draws from a
    /// stream keyed by the career's <see cref="Career.MarketSeed"/>, the game date, the aircraft's location and
    /// registration and the search criteria, each attempt with its own seed; a repeated search continues the stream after
    /// the highest <see cref="MissionContract.MarketIndex"/> stored, so restarts or copies of a career get the same jobs.
    /// </summary>
    public async Task<MarketSearchResult> SearchMarketAsync(MissionSearch search, Guid? aircraftId = null, Random? rng = null,
        CancellationToken ct = default)
    {
        bool plainRefresh = search == MissionSearch.Any;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var career = await RequireCareer(db);
        if (rng is null && career.MarketSeed == 0) career.MarketSeed = MarketSeedOf(career);
        ExpireOffers(db, career);
        await db.SaveChangesAsync(ct);

        var fleet = await db.Fleet.Where(f => f.CareerId == career.Id && (aircraftId == null || f.Id == aircraftId)).ToListAsync(ct);
        // Offers made before the aircraft moved (saves from older versions) can never start; drop them.
        foreach (var aircraft in fleet) await DropOffersAwayFromAsync(db, aircraft, ct);
        var offers = await db.Contracts.Where(c => c.CareerId == career.Id && c.Status == ContractStatus.Offered).ToListAsync(ct);
        var ilsCache = await LoadIlsCacheAsync(db, ct);
        int created = 0;
        var masses = PassengerMassTable.ForCareer(career.PassengerWeightKg, career.BagWeightKg);
        int demandSeed = MarketSeedOf(career);
        var clientStandings = await db.ClientStandings.Where(s => s.CareerId == career.Id).ToDictionaryAsync(s => s.ClientId, s => s.Standing, ct);

        foreach (var aircraft in fleet.Where(f => f.IsAvailable(career.GameTime)))
        {
            int existing = offers.Count(o => o.AircraftId == aircraft.Id && o.Origin == aircraft.Location);
            int wanted = plainRefresh ? OffersPerLocation - existing : OffersPerSearch;
            if (wanted <= 0) continue;

            var profile = Profile(aircraft.ProfileId);
            var types = RequirementEvaluator.AvailableFor(content.MissionTypes, profile)
                .Where(t => t.MinReputation <= career.Reputation && t.Weight > 0 && search.AcceptsType(t)).ToList();
            if (types.Count == 0) continue;

            var origin = (await db.Airports.FindAsync([aircraft.Location], ct))?.ToDomain();
            if (origin is null) continue;
            double range = RequirementEvaluator.EstimatedRangeNm(profile);
            double radius = Math.Min(Math.Min(types.Max(t => t.Distance.MaxNm), search.DistanceMaxNm ?? double.MaxValue), range);
            double minRunway = Math.Max(profile.MinRunwayM, search.MinRunwayM ?? 0);
            var airports = await AirportsWithinAsync(db, origin.Position, radius, minRunway, ilsCache, ct);


            int added = 0;
            var recent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Open offers per destination and type from here, so no destination collects dozens of jobs.
            var perDestination = offers
                .Where(o => o.AircraftId == aircraft.Id && o.Origin == aircraft.Location && o.Status == ContractStatus.Offered && !o.IsFollowUpLeg
                            && o.ChainId == null && o.RouteId == null)
                .GroupBy(o => (Destination: o.Destination.ToUpperInvariant(), o.MissionTypeId))
                .ToDictionary(g => g.Key, g => g.Count());
            var served = perDestination.Keys.Select(k => k.Destination).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var perType = new Dictionary<string, (int Offers, int Large, int Capital)>();
            string homeHub = HubOf(career, aircraft);
            string? stream = rng is null ? MarketStream(career, aircraft, search) : null;
            int first = stream is null ? 0
                : (await db.Contracts.Where(c => c.CareerId == career.Id && c.MarketStream == stream).MaxAsync(c => c.MarketIndex, ct) ?? -1) + 1;
            for (int attempt = 0; attempt < wanted * 6 && added < wanted; attempt++)
            {
                int index = first + attempt;
                var draw = rng ?? new Random(StableHash.Of(stream, index));
                var type = PickWeighted(types, draw);
                var (typeOffers, typeLarge, typeCapital) = perType.GetValueOrDefault(type.Id);
                // Keep the type's minimum shares of capitals and large airports: when the next offer would drop below
                // one, ask for such a destination first and fall back to any destination if none is in reach.
                var rule = type.Destinations;
                bool needCapital = rule.MinCapitalShare > 0 && typeCapital < Math.Ceiling(rule.MinCapitalShare * (typeOffers + 1));
                bool needLarge = rule.MinLargeShare > 0 && typeLarge < Math.Ceiling(rule.MinLargeShare * (typeOffers + 1));
                var ctxBase = new GenerationContext(type, profile, origin, airports, career.GameTime, draw)
                {
                    SearchTargets = content.SearchTargets,
                    Search = search, RecentDestinations = recent, Masses = masses, VaryBaggage = career.SimBriefDetailedLoad,
                    Reputation = career.Reputation, PayFactor = CareerPaces.PayFactor(career.Pace), Demand = a => DemandEvents.At(demandSeed, career.GameTime, a),
                    DestinationFull = a => perDestination.GetValueOrDefault((a.Ident.ToUpperInvariant(), type.Id)) >= MaxOffersPerDestination,
                    Unserved = a => !served.Contains(a.Ident),
                    HomeHub = homeHub.Equals(aircraft.Location, StringComparison.OrdinalIgnoreCase) ? null : homeHub
                };
                var generator = generators.Get(type);
                var offer = (needCapital ? generator.TryGenerate(ctxBase with { RequireCapital = true }) : null)
                            ?? (needLarge ? generator.TryGenerate(ctxBase with { RequireLarge = true }) : null)
                            ?? generator.TryGenerate(ctxBase);
                if (offer is null) continue;

                var contract = ToContract(offer, career, aircraft);
                (contract.MarketStream, contract.MarketIndex) = (stream, stream is null ? null : index);
                contract.FlightNumber = NewFlightNumber(career, type, offer, draw);
                db.Contracts.Add(contract);
                offers.Add(contract);
                var followUps = offer.FollowUps.Count > 0 ? AddFollowUps(db, contract, offer, career, aircraft) : [];
                offers.AddRange(followUps);
                AssignClient(offer, [contract, .. followUps], clientStandings, draw);
                recent.Add(offer.Destination.Ident);
                served.Add(offer.Destination.Ident);
                var destinationKey = (offer.Destination.Ident.ToUpperInvariant(), type.Id);
                perDestination[destinationKey] = perDestination.GetValueOrDefault(destinationKey) + 1;
                perType[type.Id] = (typeOffers + 1, typeLarge + (offer.Destination.Size == AirportSize.Large ? 1 : 0),
                    typeCapital + (DestinationRule.ServesCapital(offer.Destination) ? 1 : 0));
                added++;
            }
            created += added;

            // Keep the market manageable: drop the oldest untouched offers beyond the cap (a package counts once, story and route jobs stay).
            foreach (var old in offers.Where(o => o.AircraftId == aircraft.Id && o.Status == ContractStatus.Offered && !o.IsFollowUpLeg && o.ChainId == null && o.RouteId == null)
                         .OrderByDescending(o => o.OfferedAt).Skip(MaxOffersPerAircraft).ToList())
            {
                foreach (var leg in offers.Where(o => o == old || old.PackageId != null && o.PackageId == old.PackageId).ToList())
                {
                    db.Contracts.Remove(leg);
                    offers.Remove(leg);
                }
            }
        }

        if (rng is null) created += await EnsureStoryOffersAsync(db, career, fleet, offers, ilsCache, ct);
        if (rng is null) created += await EnsureRouteOffersAsync(db, career, fleet, offers, ct);
        await db.SaveChangesAsync(ct);
        if (created > 0) Changed?.Invoke();
        return new MarketSearchResult(created);
    }

    public async Task AcceptAsync(Guid contractId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var c = await RequireContract(db, contractId);
        if (c.Status != ContractStatus.Offered) throw new CareerException(L.T("The offer is no longer available."));
        if (c.IsFollowUpLeg) throw new CareerException(L.T("The later legs of a package are accepted together with its first leg."));
        if (c.ExpiresAt < career.GameTime) throw new CareerException(L.T("The offer has expired."));
        var aircraft = await RequireAircraft(db, c.AircraftId);
        if (!string.Equals(aircraft.Location, c.Origin, StringComparison.OrdinalIgnoreCase))
            throw new CareerException(L.F("{0} is no longer at {1}.", aircraft.Registration, c.Origin));
        if (await db.Contracts.AnyAsync(x => x.AircraftId == c.AircraftId && (x.Status == ContractStatus.Accepted || x.Status == ContractStatus.InProgress)))
            throw new CareerException(L.T("This aircraft already has an accepted job."));
        c.Status = ContractStatus.Accepted;
        if (c.PackageId is { } package)
            foreach (var leg in await db.Contracts.Where(x => x.PackageId == package && x.Id != c.Id && x.Status == ContractStatus.Offered).ToListAsync())
                leg.Status = ContractStatus.Accepted;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Cancelling an accepted job costs 10 % of the payout and some reputation. Cancelling a leg of a package cancels its
    /// later legs too (they start where it ends); earlier legs already flown stay, the package bonus is lost.
    /// </summary>
    public async Task CancelAsync(Guid contractId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var c = await RequireContract(db, contractId);
        if (c.Status is not (ContractStatus.Accepted or ContractStatus.InProgress)) throw new CareerException(L.T("Only accepted jobs can be cancelled."));
        var legs = new List<MissionContract> { c };
        if (c is { PackageId: { } package, PackageLeg: { } position })
            legs.AddRange(await db.Contracts.Where(x => x.PackageId == package && x.PackageLeg > position && x.Status == ContractStatus.Accepted).ToListAsync());
        foreach (var leg in legs)
        {
            leg.Status = ContractStatus.Cancelled;
            Book(db, career, LedgerCategory.Penalty, -Math.Round(leg.Payout * CancellationPenalty, 0), L.F("Cancellation {0}→{1}", leg.Origin, leg.Destination), leg.AircraftId);
        }
        career.Reputation = Math.Max(0, career.Reputation - 1);
        if (Client(c.ClientId) is { } client)
        {
            var standing = await StandingAsync(db, career, client.Id);
            standing.Standing = Math.Clamp(standing.Standing + ClientStandings.CancellationStanding, 0, 100);
        }
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    public async Task SetOfpAsync(Guid contractId, double blockFuelKg, double tripFuelKg, string route)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await RequireContract(db, contractId);
        c.OfpBlockFuelKg = blockFuelKg;
        c.OfpTripFuelKg = tripFuelKg;
        c.OfpRoute = route;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Marks the job as flying (at liftoff) and stores the red departure checks and the GSX services completed before
    /// departure for the settlement.
    /// </summary>
    public async Task StartFlightAsync(Guid contractId, IReadOnlyList<string>? departureIssues = null, double? fuelAtBlockOffKg = null,
        IReadOnlyList<GroundService>? groundServices = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var c = await RequireContract(db, contractId);
        if (c.Status != ContractStatus.Accepted) throw new CareerException(L.T("The job must be accepted first."));
        var aircraft = await RequireAircraft(db, c.AircraftId);
        if (aircraft.Location != c.Origin) throw new CareerException(L.F("{0} is at {1}, not at {2}.", aircraft.Registration, aircraft.Location, c.Origin));
        if (!aircraft.IsAvailable(career.GameTime)) throw new CareerException(L.F("{0} is unavailable until {1:g} ({2}).", aircraft.Registration, aircraft.UnavailableUntil, aircraft.UnavailableReason ?? L.T("Maintenance")));
        c.Status = ContractStatus.InProgress;
        c.FlightStartedAtUtc = DateTime.UtcNow;
        c.FuelAtBlockOffKg = fuelAtBlockOffKg;
        c.DepartureIssues = departureIssues is { Count: > 0 } ? string.Join('\n', departureIssues) : null;
        c.GroundServices = GroundServiceCodec.Serialize(groundServices);
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>The planned load sheet, rebuilt from the masses frozen into the contract (and the OFP fuel if imported).</summary>
    public LoadSheet BuildLoadSheet(MissionContract c, AircraftProfile profile)
    {
        var type = MissionType(c.MissionTypeId);
        FuelPlan fuel = c.OfpBlockFuelKg is { } block
            ? new FuelPlan(Mass.FromKg(profile.TaxiFuelKg), Mass.FromKg(c.OfpTripFuelKg ?? 0), Mass.Zero, Mass.Zero,
                Mass.FromKg(Math.Max(0, block - profile.TaxiFuelKg - (c.OfpTripFuelKg ?? 0))), Mass.Zero)
            : MissionFuel.Plan(type, profile, c.DistanceNm, c.SearchArea?.TrackNm);
        var pax = new PassengerCount(c.Adults, c.Children, c.Infants);
        return LoadSheetBuilder.FromMasses(profile, pax, Mass.FromKg(c.PassengerMassKg), Mass.FromKg(c.BaggageKg), Mass.FromKg(c.CargoKg), fuel);
    }

    // ---------- Flight completion ----------

    public async Task<SettlementResult> CompleteFlightAsync(Guid contractId, FlightResult result, string? trackFile = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var c = await RequireContract(db, contractId);
        if (c.Status != ContractStatus.InProgress) throw new CareerException(L.T("No flight is in progress for this job."));
        var aircraft = await RequireAircraft(db, c.AircraftId);
        var profile = Profile(aircraft.ProfileId);
        var type = MissionType(c.MissionTypeId);
        var origin = await RequireAirport(db, c.Origin);
        // After a diversion or a change of plans the flight is settled against the airport it was sent to.
        var destination = await RequireAirport(db, c.EffectiveDestination);
        var nearest = await NearestAirportAsync(db, result.FinalPosition);
        var departure = career.GameTime;

        // With fuel kept between flights, the flight pays for what was added on the ground since the last one.
        double? uplift = career.PersistFuel && aircraft.FuelKg is { } before && result.FuelAtBlockOffKg is { } loaded
            ? Math.Max(0, loaded - before)
            : null;
        var hubTerms = await HubTermsAsync(db, career, aircraft, profile);
        var s = FlightSettlement.Settle(new SettlementInput(type, c, profile, aircraft, origin, destination, nearest, result,
            departure, new EconomyTables(), ExternalGroundCosts: career.GsxCostsEnabled, FuelUpliftKg: uplift,
            PackageBonus: await PackageBonusAsync(db, c, type), PackageKind: c.Kind)
        {
            StoryBonus = StoryStepOf(c) is { } story ? (story.Bonus, story.DisplayTitle) : null,
            Hubs = hubTerms
        });
        var (clientNote, clientLines) = await SettleClientAsync(db, career, c, s);
        if (clientNote is not null) s = s with { ClientNote = clientNote, Lines = [.. s.Lines, .. clientLines] };

        var flight = new FlightRecord
        {
            CareerId = career.Id,
            AircraftId = aircraft.Id,
            ContractId = c.Id,
            MissionTypeId = type.Id,
            Origin = c.Origin,
            Destination = c.Destination,
            ArrivedAt = s.FinalLocation,
            DepartedGameTime = departure,
            ArrivedGameTime = s.ArrivalGameTime,
            BlockHours = s.BlockHours,
            AirHours = s.AirHours,
            DistanceNm = result.DistanceFlownNm,
            FuelUsedKg = result.FuelUsedKg,
            TouchdownFpm = result.TouchdownFpm,
            MaxGForce = result.MaxGForce,
            Score = s.Score.Total,
            Comfort = s.Comfort?.Score,
            PassengerComments = s.PassengerComments.Count > 0 ? string.Join("\n", s.PassengerComments) : null,
            Revenue = s.Revenue,
            Costs = s.Costs,
            FlightNumber = FlightNumberOf(c),
            RouteId = c.RouteId,
            Outcome = s.Outcome,
            Notes = string.Join("\n", s.Notes),
            TrackFile = trackFile
        };
        db.Flights.Add(flight);

        career.GameTime = s.ArrivalGameTime;
        foreach (var line in s.Lines) Book(db, career, line.Category, line.Amount, line.Description, aircraft.Id, flight.Id);
        RepayLoanForHours(db, career, aircraft, profile, s.BlockHours, flight.Id);
        await AttachGsxReceiptsAsync(db, c.Id, flight);
        career.Reputation = Math.Clamp(career.Reputation + s.ReputationChange, 0, 100);
        await RecordRouteFlightAsync(db, c, s.Outcome, s.ArrivalGameTime);

        aircraft.Location = s.FinalLocation;
        if (result.FinalFuelKg > 0) aircraft.FuelKg = Math.Round(result.FinalFuelKg, 1);
        await DropOffersAwayFromAsync(db, aircraft);
        aircraft.AirframeHours += s.AirHours;
        aircraft.HoursSinceCheck += s.AirHours;
        if (s.AirHours > 0) aircraft.Cycles++;
        aircraft.Condition = Math.Max(0, aircraft.Condition - s.ConditionLoss);
        // Rentals are maintained by the lessor (like their checks), so only own and leased aircraft keep component wear.
        if (result.SimWearDelta is { IsEmpty: false } wear && aircraft.Ownership != Ownership.Rented)
            aircraft.ComponentWear = aircraft.Components.Wear(wear).Serialize();
        PerformDueCheck(db, career, aircraft, profile, hubTerms.Idents.Contains(aircraft.Location));

        c.Status = s.Outcome is FlightOutcome.Completed or FlightOutcome.Late ? ContractStatus.Completed : ContractStatus.Failed;

        career.GameTime += Turnaround;
        EndExpiredLeases(db, career, await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync());
        ExpireOffers(db, career);
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return s;
    }

    /// <summary>Lets game time pass without flying (e.g. waiting for maintenance or new offers).</summary>
    public async Task WaitAsync(TimeSpan duration)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.GameTime += duration;
        var fleet = await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync();
        EndExpiredLeases(db, career, fleet);
        ExpireOffers(db, career);
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    // ---------- Finance & logbook ----------

    public async Task<List<LedgerEntry>> GetLedgerAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        return (await db.Ledger.Where(l => l.CareerId == id).ToListAsync()).OrderByDescending(l => l.GameTime).ToList();
    }

    /// <summary>Everything the aircraft detail page shows: the aircraft, its flights, ledger entries and open jobs.</summary>
    public async Task<AircraftDetails> GetAircraftDetailsAsync(Guid aircraftId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        var aircraft = await RequireAircraft(db, aircraftId);
        var flights = (await db.Flights.Where(f => f.CareerId == id && f.AircraftId == aircraftId).ToListAsync())
            .OrderByDescending(f => f.ArrivedGameTime).ToList();
        var ledger = (await db.Ledger.Where(l => l.CareerId == id && l.AircraftId == aircraftId).ToListAsync())
            .OrderByDescending(l => l.GameTime).ToList();
        var jobs = (await db.Contracts.Where(c => c.CareerId == id && c.AircraftId == aircraftId
                && (c.Status == ContractStatus.Accepted || c.Status == ContractStatus.InProgress)).ToListAsync())
            .OrderBy(c => c.Deadline).ToList();
        return new AircraftDetails(aircraft, flights, ledger, jobs);
    }

    public async Task<List<FlightRecord>> GetFlightsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        return (await db.Flights.Where(f => f.CareerId == id).ToListAsync()).OrderByDescending(f => f.ArrivedGameTime).ToList();
    }

    public async Task<List<GsxReceiptRecord>> GetGsxReceiptsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        return (await db.GsxReceipts.Where(r => r.CareerId == id).ToListAsync()).OrderByDescending(r => r.CreatedUtc).ToList();
    }

    // ---------- GSX receipts ----------

    /// <summary>
    /// Books new GSX receipts as costs (only while <see cref="Career.GsxCostsEnabled"/>). Each receipt goes to the active job
    /// when it was written at that job's origin or destination, else to the last flight that arrived at its airport (deboarding),
    /// else to an aircraft parked there. Receipts that match nothing stay unbooked and are offered again on the next scan.
    /// The HTML invoice is copied to <paramref name="storeDirectory"/> so it survives GSX tidying up.
    /// </summary>
    public async Task<List<GsxReceiptRecord>> BookGsxReceiptsAsync(IReadOnlyList<GsxReceipt> receipts, Guid? activeContractId, string? storeDirectory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        if (!career.GsxCostsEnabled || receipts.Count == 0) return [];

        var known = (await db.GsxReceipts.Where(r => r.CareerId == career.Id).Select(r => r.ReceiptId).ToListAsync()).ToHashSet();
        var fresh = receipts.Where(r => !known.Contains(r.ReceiptId) && r.CreatedUtc > (career.GsxCostsSinceUtc ?? DateTime.MaxValue)).ToList();
        if (fresh.Count == 0) return [];

        var active = activeContractId is { } aid ? await db.Contracts.FirstOrDefaultAsync(c => c.Id == aid && c.CareerId == career.Id) : null;
        var fleet = await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync();
        var flights = await db.Flights.Where(f => f.CareerId == career.Id).ToListAsync();
        var hubs = await HubIdentsAsync(db, career);

        var booked = new List<GsxReceiptRecord>();
        foreach (var r in fresh)
        {
            Guid? contractId = null, aircraftId = null;
            FlightRecord? flight = null;
            // At the origin, receipts from before the job was armed are the previous flight's deboarding.
            bool forActive = active is not null &&
                             (Same(active.EffectiveDestination, r.Icao) && active.Status == ContractStatus.InProgress ||
                              Same(active.Origin, r.Icao) && (active.ArmedAtUtc is not { } armed || r.CreatedUtc >= armed));
            if (forActive)
            {
                contractId = active!.Id;
                aircraftId = active.AircraftId;
                flight = flights.FirstOrDefault(f => f.ContractId == active.Id);
            }
            else if (flights.Where(f => Same(f.ArrivedAt, r.Icao) && fleet.Any(a => a.Id == f.AircraftId && Same(a.Location, r.Icao)))
                         .MaxBy(f => f.ArrivedGameTime) is { } arrived)
            {
                flight = arrived;
                contractId = arrived.ContractId;
                aircraftId = arrived.AircraftId;
            }
            else if (fleet.Where(a => Same(a.Location, r.Icao)).OrderByDescending(a => Same(a.Registration, r.Tail)).FirstOrDefault() is { } parked)
            {
                aircraftId = parked.Id;
            }
            else
            {
                continue;
            }

            var category = r.Kind switch
            {
                GsxReceiptKind.Fuel => LedgerCategory.Fuel,
                GsxReceiptKind.Catering => LedgerCategory.Catering,
                _ => LedgerCategory.Handling
            };
            string description = $"GSX {r.Title} {r.Icao}" + (r.Operator.Length > 0 ? $" ({r.Operator})" : "");
            // At an own hub the airline's contract rates apply to GSX's bill as well: the discount is credited on it.
            decimal cost = r.AmountEur;
            if (hubs.Contains(r.Icao.Trim()) && HubRebate(category, r.AmountEur) is > 0 and var rebate)
            {
                cost -= rebate;
                description += " · " + L.F("hub discount −{0}", L.Eur(rebate));
            }
            var entry = BookAt(db, career, career.GameTime, category, -cost, description, aircraftId, flight?.Id);
            if (flight is not null) flight.Costs += cost;
            var record = new GsxReceiptRecord
            {
                CareerId = career.Id, ReceiptId = r.ReceiptId, Category = category, Icao = r.Icao, Operator = r.Operator, Title = r.Title,
                AmountEur = r.AmountEur, CreatedUtc = r.CreatedUtc, Lines = string.Join('\n', r.Lines), AircraftId = aircraftId,
                ContractId = contractId, LedgerEntryId = entry.Id, StoredHtml = StoreReceiptHtml(r, storeDirectory)
            };
            db.GsxReceipts.Add(record);
            booked.Add(record);
        }
        if (booked.Count == 0) return [];
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return booked;
    }

    /// <summary>
    /// The hub discount on a GSX receipt booked at a hub, as in the model's costs: fuel −10 %, handling (incl. buses
    /// and pushback) −30 %, catering none.
    /// </summary>
    private static decimal HubRebate(LedgerCategory category, decimal amount) => category switch
    {
        LedgerCategory.Fuel => Math.Round(amount * (1 - HubEconomics.FuelFactor), 2),
        LedgerCategory.Handling => Math.Round(amount * (1 - HubEconomics.HandlingFactor), 2),
        _ => 0
    };

    /// <summary>Links receipts booked for a job before it was settled (origin services) to its flight record.</summary>
    private static async Task AttachGsxReceiptsAsync(SkyCareerDb db, Guid contractId, FlightRecord flight)
    {
        var entryIds = await db.GsxReceipts.Where(r => r.ContractId == contractId).Select(r => r.LedgerEntryId).ToListAsync();
        if (entryIds.Count == 0) return;
        foreach (var entry in await db.Ledger.Where(l => entryIds.Contains(l.Id) && l.FlightId == null).ToListAsync())
        {
            entry.FlightId = flight.Id;
            flight.Costs -= entry.Amount;
        }
    }

    private static string? StoreReceiptHtml(GsxReceipt r, string? directory)
    {
        if (r.HtmlPath is null || directory is null) return r.HtmlPath;
        try
        {
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, string.Concat(r.ReceiptId.Split(Path.GetInvalidFileNameChars())) + ".html");
            File.Copy(r.HtmlPath, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return r.HtmlPath;
        }
    }

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ---------- Airports ----------

    public async Task<int> AirportCountAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Airports.CountAsync();
    }

    public async Task<Airport?> FindAirportAsync(string ident)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await LoadAirportAsync(db, ident.Trim().ToUpperInvariant());
    }

    /// <summary>Airports by ident, including ILS status where the simulator has been asked before.</summary>
    public async Task<Dictionary<string, Airport>> GetAirportsAsync(IEnumerable<string> idents)
    {
        var keys = idents.Select(i => i.ToUpperInvariant()).Distinct().ToList();
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Airports.Where(a => keys.Contains(a.Ident)).ToListAsync();
        var ils = await db.AirportFacilities.Where(f => keys.Contains(f.Ident)).ToDictionaryAsync(f => f.Ident, f => f.HasIls);
        return rows.ToDictionary(r => r.Ident, r => FromRow(r, ils), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Asks the simulator whether it knows the given airports (OurAirports strips like "BR-2197" often aren't in its
    /// database) and stores the answer with the ILS data. Only airports not asked before; returns how many were checked.
    /// </summary>
    public async Task<int> CheckAirportsInSimAsync(IEnumerable<string> idents, CancellationToken ct = default)
    {
        if (ilsLookup is not { Available: true }) return 0;
        var keys = idents.Select(i => i.ToUpperInvariant()).Distinct().ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var known = await db.AirportFacilities.Where(f => keys.Contains(f.Ident)).Select(f => f.Ident).ToListAsync(ct);
        var existing = await db.Airports.Where(a => keys.Contains(a.Ident)).Select(a => a.Ident).ToListAsync(ct);
        var unknown = existing.Except(known, StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count == 0) return 0;
        var results = await ilsLookup.CheckAsync(unknown, ct);
        foreach (var (ident, info) in results)
            db.AirportFacilities.Add(new AirportFacilityCacheRow
            {
                Ident = ident.ToUpperInvariant(), HasIls = info?.HasIls, IlsRunways = info?.IlsRunways ?? "", CheckedAtUtc = DateTime.UtcNow
            });
        await db.SaveChangesAsync(ct);
        if (results.Count > 0) Changed?.Invoke();
        return results.Count;
    }

    /// <summary>
    /// This game week's demand events in the regions within <paramref name="radiusNm"/> of the fleet's locations, each
    /// with the region's most important airport to name it by; the most important regions first (for the market page's
    /// banner and map). Passenger events in regions without a medium or large airport are left out.
    /// </summary>
    public async Task<IReadOnlyList<(Airport Airport, DemandEvent Event)>> GetDemandEventsAsync(double radiusNm = 600, int max = 8)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        int seed = MarketSeedOf(career);
        var regions = new Dictionary<(int, int), (Airport Airport, DemandEvent Event)>();
        var locations = await db.Fleet.Where(f => f.CareerId == career.Id).Select(f => f.Location).Distinct().ToListAsync();
        foreach (var location in locations)
        {
            if (await db.Airports.FindAsync(location) is not { } row) continue;
            foreach (var airport in await AirportsWithinAsync(db, new GeoPosition(row.Latitude, row.Longitude), radiusNm, 0))
            {
                if (DemandEvents.At(seed, career.GameTime, airport) is not { Region: { } region } e) continue;
                if (e.ForPassengers && airport.Size is not (AirportSize.Medium or AirportSize.Large)) continue;
                var key = (region.Row, region.Column);
                if (!regions.TryGetValue(key, out var best) || Importance(airport) > Importance(best.Airport)) regions[key] = (airport, e);
            }
        }
        return regions.Values.OrderByDescending(x => Importance(x.Airport)).ThenBy(x => x.Airport.Ident).Take(max).ToList();

        static double Importance(Airport a) => DestinationRule.CityImportance(a) + (int)a.Size * 0.01;
    }

    /// <summary>
    /// The nearest airport the sim knows (asked before, or with an ICAO-like ident), for flight plans to strips MSFS
    /// doesn't know: MSFS only loads plans that end at an airport. Airports confirmed by the sim win over equally near ones.
    /// </summary>
    public async Task<Airport?> NearestSimAirportAsync(GeoPosition position, double maxNm = 100)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var cache = await LoadIlsCacheAsync(db, default);
        var near = await AirportsWithinAsync(db, position, maxNm, 0, cache);
        return near
            .Select(a => (Airport: a, Distance: a.Position.DistanceNmTo(position)))
            .Where(x => x.Airport.KnownToSim && x.Airport.Size is AirportSize.Small or AirportSize.Medium or AirportSize.Large
                        && x.Distance is > 0.5 && x.Distance <= maxNm)
            .OrderBy(x => x.Distance - (x.Airport.InSim == true ? 2 : 0))
            .Select(x => x.Airport)
            .FirstOrDefault();
    }

    /// <summary>An airport with what the sim told about it: a cache row means it was asked, a null ILS there that it didn't know the airport.</summary>
    private static Airport FromRow(AirportRow row, IReadOnlyDictionary<string, bool?>? simCache) =>
        simCache is not null && simCache.TryGetValue(row.Ident, out var ils) ? row.ToDomain(ils, inSim: ils is not null) : row.ToDomain();

    /// <summary>True if the airport data predates the lighting/scheduled-service/paved-length columns, the city matching or the military flag.</summary>
    public async Task<bool> AirportDataOutdatedAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Airports.AnyAsync()
               && (!await db.Airports.AnyAsync(a => a.HasLightedRunway || a.LongestPavedRunwayM > 0)
                   || !await db.Airports.AnyAsync(a => a.CityPopulation > 0)
                   || !await db.Airports.AnyAsync(a => a.IsMilitary));
    }

    public async Task<int> ImportAirportsAsync(TextReader airportsCsv, TextReader runwaysCsv, GeoNamesCities? cities = null,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        int n = await OurAirportsImporter.ImportAsync(db, airportsCsv, runwaysCsv, cities, ct);
        Changed?.Invoke();
        return n;
    }

    // ---------- Debug tools (only reachable with the app's debug mode on) ----------

    /// <summary>Sets the balance by booking the difference as an adjustment, so ledger and cash stay consistent.</summary>
    public async Task SetCashAsync(decimal amount)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        decimal delta = Math.Round(amount, 2) - career.Cash;
        if (delta == 0) return;
        Book(db, career, LedgerCategory.Adjustment, delta, L.T("Adjustment (debug)"));
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    public async Task SetReputationAsync(int value)
    {
        if (value is < 0 or > 100) throw new CareerException(L.T("Reputation must be between 0 and 100."));
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        career.Reputation = value;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Changes an aircraft without costs: condition (0–100), ends maintenance/ferry downtime, or puts it at another known
    /// airport regardless of range and runway. Offers from the old location go, like after a relocation.
    /// </summary>
    public async Task DebugSetAircraftAsync(Guid aircraftId, double? condition = null, bool clearDowntime = false, string? location = null)
    {
        if (condition is < 0 or > 100) throw new CareerException(L.T("Condition must be between 0 and 100 %."));
        await using var db = await dbFactory.CreateDbContextAsync();
        await RequireCareer(db);
        var aircraft = await RequireAircraft(db, aircraftId);
        if (condition is { } c) aircraft.Condition = c;
        if (condition >= 100) RestoreComponents(aircraft, 1);
        if (clearDowntime)
        {
            aircraft.UnavailableUntil = null;
            aircraft.UnavailableReason = null;
        }
        if (!string.IsNullOrWhiteSpace(location))
        {
            string ident = location.Trim().ToUpperInvariant();
            if (await LoadAirportAsync(db, ident) is null) throw new CareerException(L.F("Airport {0} is unknown.", ident));
            if (!string.Equals(ident, aircraft.Location, StringComparison.OrdinalIgnoreCase))
            {
                aircraft.Location = ident;
                await DropOffersAwayFromAsync(db, aircraft);
            }
        }
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>Settles an accepted or running job as a perfect, on-time flight without flying it.</summary>
    public async Task<SettlementResult> DebugCompleteContractAsync(Guid contractId)
    {
        double blockHours, loadedFuel, burntFuel;
        GeoPosition destination;
        bool search;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await RequireCareer(db);
            var c = await RequireContract(db, contractId);
            if (c.Status is not (ContractStatus.Accepted or ContractStatus.InProgress))
                throw new CareerException(L.T("Only accepted or active jobs can be completed."));
            var aircraft = await RequireAircraft(db, c.AircraftId);
            var profile = Profile(aircraft.ProfileId);
            blockHours = c.DistanceNm / Math.Max(1, profile.CruiseKtas) + 0.5;
            destination = (await RequireAirport(db, c.Destination)).Position;
            search = c.IsSearch;
            // Tanks filled up to the planned block fuel (or kept if fuller); trip and taxi fuel burnt.
            var fuel = BuildLoadSheet(c, profile).Fuel;
            loadedFuel = Math.Max(aircraft.FuelKg ?? 0, fuel.Block.Kg);
            burntFuel = Math.Min(loadedFuel, fuel.Trip.Kg + fuel.Taxi.Kg);
            // Skips the start checks (location, downtime) on purpose.
            c.Status = ContractStatus.InProgress;
            await db.SaveChangesAsync();
        }

        var result = new FlightResult
        {
            BlockTime = TimeSpan.FromHours(blockHours),
            AirTime = TimeSpan.FromHours(Math.Max(0.1, blockHours - 0.3)),
            TouchdownFpm = -150,
            MaxGForce = 1.2,
            FuelUsedKg = burntFuel,
            FuelAtBlockOffKg = loadedFuel,
            FinalFuelKg = loadedFuel - burntFuel,
            FinalPosition = destination,
            Parked = true,
            Search = search ? new SearchProgress(Reached: true, Coverage: 0.5, Found: true) : null,
            Notes = [L.T("Completed with the debug tools.")]
        };
        return await CompleteFlightAsync(contractId, result);
    }

    public async Task DebugExtendDeadlineAsync(Guid contractId, TimeSpan by)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await RequireCareer(db);
        var c = await RequireContract(db, contractId);
        c.Deadline += by;
        if (c.Status == ContractStatus.Offered) c.ExpiresAt += by;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>Removes all open offers of the career (accepted and running jobs stay).</summary>
    public async Task<int> DebugClearMarketAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var id = RequireCareerId();
        int removed = await db.Contracts.Where(c => c.CareerId == id && c.Status == ContractStatus.Offered).ExecuteDeleteAsync();
        Changed?.Invoke();
        return removed;
    }

    // ---------- Internals ----------

    /// <summary>
    /// Hands back leased aircraft whose term has ended and refunds their deposit. Lease rate and insurance are charged
    /// per block hour with each flight (<see cref="FleetEconomics.FixedCostLines"/>), not monthly.
    /// </summary>
    private void EndExpiredLeases(SkyCareerDb db, Career career, List<FleetAircraft> fleet)
    {
        var busy = db.Contracts.Where(c => c.CareerId == career.Id && (c.Status == ContractStatus.Accepted || c.Status == ContractStatus.InProgress))
            .Select(c => c.AircraftId).ToHashSet();
        foreach (var ended in fleet.Where(a => a.Ownership == Ownership.Leased && a.LeaseEndsAt <= career.GameTime && !busy.Contains(a.Id)))
        {
            if (ended.LeaseDeposit > 0)
                Book(db, career, LedgerCategory.LeaseDeposit, ended.LeaseDeposit, L.F("Lease deposit refund {0}", ended.Registration), ended.Id);
            db.Fleet.Remove(ended);
        }
    }

    private static void RestoreComponents(FleetAircraft aircraft, double amount)
    {
        if (aircraft.ComponentWear is not null) aircraft.ComponentWear = aircraft.Components.Restore(amount).Serialize();
    }

    /// <summary>The check falls due where the aircraft is; at a hub its own hangar does it cheaper and faster.</summary>
    private void PerformDueCheck(SkyCareerDb db, Career career, FleetAircraft aircraft, AircraftProfile profile, bool atHub)
    {
        if (aircraft.Ownership == Ownership.Rented || aircraft.HoursSinceCheck < FleetEconomics.CheckIntervalHours(profile)) return;
        Book(db, career, LedgerCategory.Maintenance, -HubEconomics.MaintenanceCost(FleetEconomics.CheckCost(profile), atHub),
            L.F("Scheduled check {0}", aircraft.Registration), aircraft.Id);
        aircraft.HoursSinceCheck = 0;
        aircraft.Condition = Math.Min(100, aircraft.Condition + 15);
        RestoreComponents(aircraft, 0.15);
        aircraft.UnavailableUntil = career.GameTime + HubEconomics.MaintenanceDowntime(FleetEconomics.CheckDowntime(profile), atHub);
        aircraft.UnavailableReason = L.T("Scheduled check");
    }

    /// <summary>
    /// Turns an offer's later legs into contracts of one package with the first leg <paramref name="first"/>: the same
    /// market stream, consecutive flight numbers (a round trip's way back gets the next, even number as airlines do).
    /// </summary>
    private static List<MissionContract> AddFollowUps(SkyCareerDb db, MissionContract first, MissionOffer offer, Career career, FleetAircraft aircraft)
    {
        var package = Guid.NewGuid();
        var legs = new List<MissionContract>();
        first.PackageId = package;
        first.PackageLeg = 1;
        first.PackageLegs = offer.FollowUps.Count + 1;
        first.PackageKind = offer.PackageKind.ToString();
        first.PackageBonusShare = offer.PackageBonus;
        int number = 2;
        foreach (var followUp in offer.FollowUps)
        {
            var leg = ToContract(followUp, career, aircraft);
            (leg.MarketStream, leg.MarketIndex) = (first.MarketStream, first.MarketIndex);
            leg.FlightNumber = first.FlightNumber + number - 1;
            (leg.PackageId, leg.PackageLeg, leg.PackageLegs, leg.PackageKind, leg.PackageBonusShare) =
                (package, number++, first.PackageLegs, first.PackageKind, first.PackageBonusShare);
            db.Contracts.Add(leg);
            legs.Add(leg);
        }
        return legs;
    }

    /// <summary>
    /// The package bonus, paid with the last leg once every earlier leg was flown (on time or late): the bonus share on
    /// the payouts of all legs. Packages from before 0.6 are round trips and use the type's return flight bonus.
    /// </summary>
    private static async Task<decimal> PackageBonusAsync(SkyCareerDb db, MissionContract c, MissionType type)
    {
        if (c is not { IsFollowUpLeg: true, IsLastLeg: true, PackageId: { } package }) return 0;
        var earlier = await db.Contracts.Where(x => x.PackageId == package && x.Id != c.Id).ToListAsync();
        if (earlier.Count < c.LegCount - 1 || earlier.Any(x => x.Status != ContractStatus.Completed)) return 0;
        decimal share = c.PackageBonusShare ?? type.ReturnFlight?.Bonus ?? 0.1m;
        return share * (earlier.Sum(x => x.Payout) + c.Payout);
    }

    /// <summary>
    /// Offers are made for the aircraft's current airport; once it has moved they can never start. A package's return
    /// leg starts elsewhere and stays as long as its outbound is still on offer here.
    /// </summary>
    private static Task<int> DropOffersAwayFromAsync(SkyCareerDb db, FleetAircraft aircraft, CancellationToken ct = default)
    {
        var startable = db.Contracts
            .Where(o => o.AircraftId == aircraft.Id && o.Status == ContractStatus.Offered && o.PackageLeg == 1 && o.Origin == aircraft.Location)
            .Select(o => o.PackageId);
        return db.Contracts.Where(c => c.AircraftId == aircraft.Id && c.Status == ContractStatus.Offered
                                       && (c.PackageLeg > 1 ? !startable.Contains(c.PackageId) : c.Origin != aircraft.Location))
            .ExecuteDeleteAsync(ct);
    }

    private static void ExpireOffers(SkyCareerDb db, Career career)
    {
        foreach (var c in db.Contracts.Where(c => c.CareerId == career.Id && c.Status == ContractStatus.Offered).AsEnumerable()
                     .Where(c => c.ExpiresAt < career.GameTime))
            c.Status = ContractStatus.Expired;
    }

    private static void Book(SkyCareerDb db, Career career, LedgerCategory category, decimal amount, string description,
        Guid? aircraftId = null, Guid? flightId = null) =>
        BookAt(db, career, career.GameTime, category, amount, description, aircraftId, flightId);

    private static LedgerEntry BookAt(SkyCareerDb db, Career career, DateTime time, LedgerCategory category, decimal amount, string description,
        Guid? aircraftId = null, Guid? flightId = null)
    {
        career.Cash += amount;
        var entry = new LedgerEntry
        {
            CareerId = career.Id, GameTime = time, Category = category, Amount = amount,
            Description = description, AircraftId = aircraftId, FlightId = flightId
        };
        db.Ledger.Add(entry);
        return entry;
    }

    private static MissionContract ToContract(MissionOffer o, Career career, FleetAircraft aircraft) => new()
    {
        CareerId = career.Id,
        AircraftId = aircraft.Id,
        MissionTypeId = o.Type.Id,
        Origin = o.Origin.Ident,
        Destination = o.Destination.Ident,
        DistanceNm = Math.Round(o.DistanceNm, 1),
        Adults = o.Passengers.Adults,
        Children = o.Passengers.Children,
        Infants = o.Passengers.Infants,
        PassengerMassKg = Math.Round(o.PlannedLoad.PassengerMass.Kg, 1),
        BaggageKg = Math.Round(o.PlannedLoad.BaggageMass.Kg, 1),
        CargoKg = o.Cargo.Kg,
        CargoKind = o.CargoKind,
        PlannedBlockFuelKg = Math.Round(o.PlannedLoad.Fuel.Block.Kg),
        Payout = o.Payout.Amount,
        OfferedAt = career.GameTime,
        ExpiresAt = o.ExpiresAt.UtcDateTime,
        Deadline = o.Deadline.UtcDateTime,
        DemandEvent = o.Demand?.Kind.ToString(),
        Waypoints = o.Waypoints.Count > 0 ? TourWaypoint.Serialize(o.Waypoints) : null,
        Search = o.SearchArea?.Serialize()
    };

    /// <summary>
    /// Odd flight number for a new outbound: scheduled flights (category "airline") keep one number per route, other jobs
    /// draw one from 1000–9999 (reproducible through the market stream).
    /// </summary>
    private static int NewFlightNumber(Career career, MissionType type, MissionOffer offer, Random draw)
    {
        int number = type.Category == "airline"
            ? 100 + StableHash.Of(MarketSeedOf(career), offer.Origin.Ident, offer.Destination.Ident) % 8900
            : draw.Next(1000, AirlineCodes.MaxFlightNumber);
        return number | 1;
    }

    /// <summary>Key of the reproducible offer stream for an aircraft and search on the current game date.</summary>
    internal static string MarketStream(Career career, FleetAircraft aircraft, MissionSearch search)
    {
        object[] parts =
        [
            career.MarketSeed, career.GameTime.ToString("d-M-yyyy", CultureInfo.InvariantCulture),
            aircraft.Location.ToUpperInvariant(), aircraft.Registration.ToUpperInvariant(), search.Fingerprint
        ];
        return $"{StableHash.Of(parts):x8}{StableHash.Of([.. parts, "stream"]):x8}";
    }

    private static MissionType PickWeighted(List<MissionType> types, Random rng)
    {
        double total = types.Sum(t => Math.Max(0.01, t.Weight));
        double roll = rng.NextDouble() * total;
        foreach (var t in types)
        {
            roll -= Math.Max(0.01, t.Weight);
            if (roll <= 0) return t;
        }
        return types[^1];
    }

    private static async Task<List<Airport>> AirportsWithinAsync(SkyCareerDb db, GeoPosition center, double radiusNm, double minRunwayM,
        IReadOnlyDictionary<string, bool?>? ilsCache = null, CancellationToken ct = default)
    {
        double dLat = radiusNm / 60.0;
        double dLon = Math.Min(180, radiusNm / (60.0 * Math.Max(0.05, Math.Cos(center.Latitude * Math.PI / 180))));
        double minLat = center.Latitude - dLat, maxLat = center.Latitude + dLat;
        var rows = await db.Airports
            .Where(a => a.Latitude >= minLat && a.Latitude <= maxLat && a.LongestRunwayM >= minRunwayM)
            .ToListAsync(ct);
        // Longitude filtered in memory so boxes crossing the antimeridian still work.
        return rows.Where(a => dLon >= 180 || LonDiff(a.Longitude, center.Longitude) <= dLon)
            .Select(a => FromRow(a, ilsCache))
            .ToList();
    }

    /// <summary>All ILS results learned from the simulator so far (small table; null = sim didn't know the airport).</summary>
    private static async Task<Dictionary<string, bool?>> LoadIlsCacheAsync(SkyCareerDb db, CancellationToken ct) =>
        await db.AirportFacilities.ToDictionaryAsync(f => f.Ident, f => f.HasIls, StringComparer.OrdinalIgnoreCase, ct);

    private static async Task<Airport?> LoadAirportAsync(SkyCareerDb db, string ident)
    {
        var row = await db.Airports.FindAsync(ident);
        if (row is null) return null;
        var ils = await db.AirportFacilities.FindAsync(ident);
        return ils is null ? row.ToDomain() : row.ToDomain(ils.HasIls, inSim: ils.HasIls is not null);
    }

    private static double LonDiff(double a, double b)
    {
        double d = Math.Abs(a - b) % 360;
        return d > 180 ? 360 - d : d;
    }

    private static async Task<Airport?> NearestAirportAsync(SkyCareerDb db, GeoPosition p)
    {
        var near = await AirportsWithinAsync(db, p, 15, 0);
        return near.OrderBy(a => a.Position.DistanceNmTo(p)).FirstOrDefault();
    }

    /// <summary>Registration in the style of the home base's country (D-SCAA, OE-SCAA, N100SC, …).</summary>
    private static async Task<string> NextRegistrationAsync(SkyCareerDb db, Career career)
    {
        string? prefix = career.HomeBase.Length < 2 ? null : career.HomeBase[..2] switch
        {
            "ED" or "ET" => "D-", "LO" => "OE-", "LS" => "HB-", "EG" => "G-", "LF" => "F-", "EH" => "PH-", "EB" => "OO-", _ => null
        };
        int n = await db.Fleet.CountAsync(f => f.CareerId == career.Id);
        while (true)
        {
            string reg = prefix is null
                ? $"N{100 + n}SC"
                : $"{prefix}SC{(char)('A' + n / 26 % 26)}{(char)('A' + n % 26)}";
            if (!await db.Fleet.AnyAsync(f => f.CareerId == career.Id && f.Registration == reg)) return reg;
            n++;
        }
    }

    private Guid RequireCareerId() => ActiveCareerId ?? throw new CareerException(L.T("No career active."));

    private async Task<Career> RequireCareer(SkyCareerDb db) =>
        await db.Careers.FindAsync(RequireCareerId()) ?? throw new CareerException(L.T("Career not found."));

    private async Task<FleetAircraft> RequireAircraft(SkyCareerDb db, Guid id) =>
        await db.Fleet.FirstOrDefaultAsync(f => f.Id == id && f.CareerId == RequireCareerId()) ?? throw new CareerException(L.T("Aircraft not found."));

    private async Task<MissionContract> RequireContract(SkyCareerDb db, Guid id) =>
        await db.Contracts.FirstOrDefaultAsync(c => c.Id == id && c.CareerId == RequireCareerId()) ?? throw new CareerException(L.T("Job not found."));

    private static async Task<Airport> RequireAirport(SkyCareerDb db, string ident) =>
        await LoadAirportAsync(db, ident) ?? throw new CareerException(L.F("Airport {0} not in the database.", ident));
}
