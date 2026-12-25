namespace SkyCareer.Domain.Career;

/// <summary>
/// How fast a career progresses: mission pay and starting capital are multiplied by <see cref="Finance.CareerPaces.Factor"/>,
/// costs stay realistic. <see cref="Realistic"/> is real-world economics.
/// </summary>
public enum CareerPace { Realistic, Relaxed, Fast, Rapid, Arcade }

public enum Ownership { Owned, Leased, Rented }

public enum ContractStatus { Offered, Accepted, InProgress, Completed, Failed, Expired, Cancelled }

/// <summary>Something that happened during a flight and asked the crew for a decision.</summary>
public enum InFlightEventKind { MedicalEmergency, DestinationChange, TechnicalWarning }

/// <summary>The kind of a package of legs: a round trip, a run over several stops, an aircraft delivery or a client's story step.</summary>
public enum PackageKind { Return, MultiStop, Delivery, Story }

public enum FlightOutcome { Completed, Late, Diverted, Failed, Crashed, Cancelled }

public enum LedgerCategory
{
    MissionRevenue, Bonus, Penalty,
    Fuel, LandingFee, Handling, Navigation, Catering, Crew,
    Maintenance, Repair, Lease, Rent, Insurance,
    AircraftPurchase, AircraftSale, StartingCapital,
    /// <summary>Manual balance correction from the debug tools; not part of the operating result.</summary>
    Adjustment,
    /// <summary>Lease security deposit paid (negative) or refunded (positive); not part of the operating result.</summary>
    LeaseDeposit,
    /// <summary>Loan paid out for a financed purchase; not part of the operating result.</summary>
    LoanDrawdown,
    /// <summary>Loan principal paid back; not part of the operating result.</summary>
    LoanRepayment,
    /// <summary>Interest on aircraft loans.</summary>
    Interest,
    /// <summary>Station fees at hubs, opening hubs and routes.</summary>
    Station
}

/// <summary>
/// One career save. Game time only moves forward through flights and explicit waiting (flight-based time),
/// so a player who pauses for a week isn't charged for it.
/// </summary>
public sealed class Career
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public required string AirlineName { get; set; }
    /// <summary>ICAO designator (3 letters) for callsigns and SimBrief; null = derived from the name (<see cref="AirlineCodes"/>).</summary>
    public string? AirlineIcao { get; set; }
    /// <summary>Radiotelephony callsign ("SKY CAREER"); null = derived from the name.</summary>
    public string? AirlineTelephony { get; set; }
    /// <summary>Ident of the main hub (<see cref="Hub.IsMain"/>): new aircraft are delivered here, registrations follow its country.</summary>
    public required string HomeBase { get; set; }
    public CareerPace Pace { get; set; } = CareerPace.Realistic;
    public decimal Cash { get; set; }
    public int Reputation { get; set; } = 10;
    /// <summary>Game clock (UTC).</summary>
    public DateTime GameTime { get; set; }
    /// <summary>First day of the last month for which monthly fixed costs were booked (before 0.8; lease and insurance are now charged per block hour).</summary>
    public DateTime FixedCostsBookedThrough { get; set; }
    public string? SimBriefUser { get; set; }
    /// <summary>Load the aircraft in step with GSX boarding/deboarding instead of all at once.</summary>
    public bool GsxSyncEnabled { get; set; }
    /// <summary>Standard mass per passenger for new offers (default SimBrief's 175 lb).</summary>
    public double PassengerWeightKg { get; set; } = Loading.PassengerMassTable.SimBriefAdultKg;
    /// <summary>Mass of the one checked bag per passenger for new offers (default SimBrief's 50 lb).</summary>
    public double BagWeightKg { get; set; } = Loading.PassengerMassTable.SimBriefBagKg;
    /// <summary>
    /// Sends SimBrief the crew as passengers and bags, freight and mass differences as cargo, and varies bag weights per
    /// passenger. Needs bag weight 0 in the SimBrief airframe; off = SimBrief's standard model (fixed bag per passenger).
    /// </summary>
    public bool SimBriefDetailedLoad { get; set; }
    /// <summary>Fuel stays in the aircraft between flights: restored in the sim when a job is armed, only uplift is paid.</summary>
    public bool PersistFuel { get; set; } = true;
    /// <summary>Book GSX receipts (handling, buses, catering, fuel) instead of the model's costs for them.</summary>
    public bool GsxCostsEnabled { get; set; }
    /// <summary>When the GSX cost option was switched on; older receipts are never booked.</summary>
    public DateTime? GsxCostsSinceUtc { get; set; }
    /// <summary>Seed of the job market: with the game date it makes offer generation reproducible. 0 = not set yet.</summary>
    public int MarketSeed { get; set; }
    /// <summary>The market page's filter (JSON, written by the app), kept per career.</summary>
    public string? MarketFilterJson { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class FleetAircraft
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    public required string ProfileId { get; set; }
    public required string Registration { get; set; }
    public Ownership Ownership { get; set; }
    public required string Location { get; set; }
    /// <summary>The hub the aircraft is based at (<see cref="Hub.Ident"/>); null = the main hub (<see cref="Career.HomeBase"/>).</summary>
    public string? HubIdent { get; set; }
    public double AirframeHours { get; set; }
    public int Cycles { get; set; }
    /// <summary>0–100. Wears with hours, drops on hard landings, restored by checks and repairs.</summary>
    public double Condition { get; set; } = 100;
    public double HoursSinceCheck { get; set; }
    /// <summary>Fuel on board after the last flight (kg); null when unknown, e.g. a newly acquired aircraft.</summary>
    public double? FuelKg { get; set; }
    /// <summary>
    /// SkyCareer's own condition per MSFS wear component (<see cref="Aircraft.AircraftWear"/> text), worn by the sim's
    /// per-flight deltas and restored by repairs and checks. Null until the first flight with sim wear data.
    /// </summary>
    public string? ComponentWear { get; set; }
    /// <summary>Price paid (owned) – basis for resale value.</summary>
    public decimal PurchasePrice { get; set; }
    /// <summary>Monthly lease rate (leased only), charged per block hour via <see cref="Finance.FleetEconomics.LeasePerBlockHour"/>.</summary>
    public decimal MonthlyRate { get; set; }
    /// <summary>Security deposit paid for the lease, refunded when the aircraft is handed back (0 for leases from before 0.8).</summary>
    public decimal LeaseDeposit { get; set; }
    /// <summary>Outstanding loan of a financed aircraft (owned); 0 = paid off or bought for cash.</summary>
    public decimal LoanBalance { get; set; }
    /// <summary>Principal repaid per block hour flown (<see cref="Finance.Financing"/>).</summary>
    public decimal LoanPrincipalPerBlockHour { get; set; }
    /// <summary>Annual interest rate of the loan, e.g. 0.06.</summary>
    public decimal LoanInterestRate { get; set; }
    /// <summary>Rent per block hour (rented only).</summary>
    public decimal RentPerBlockHour { get; set; }
    public DateTime AcquiredAt { get; set; }
    /// <summary>When a used aircraft was built (game time); null = bought new, built when acquired.</summary>
    public DateTime? BuiltAt { get; set; }
    /// <summary>The used-market listing it was bought from (<see cref="Finance.UsedListing.Key"/>), so it isn't offered again.</summary>
    public string? ListingKey { get; set; }
    public DateTime? LeaseEndsAt { get; set; }
    /// <summary>Aircraft is in maintenance (or being ferried) until this game time.</summary>
    public DateTime? UnavailableUntil { get; set; }
    /// <summary>Why the aircraft is unavailable, e.g. "Scheduled check" or "Ferry flight to LOWW" (localized when set); null = maintenance.</summary>
    public string? UnavailableReason { get; set; }

    public bool IsAvailable(DateTime gameTime) => UnavailableUntil is null || UnavailableUntil <= gameTime;

    public Aircraft.AircraftWear Components => Aircraft.AircraftWear.Parse(ComponentWear);

    /// <summary>Condition that drives maintenance and repair costs: the overall condition or the worst component, whichever is lower.</summary>
    public double EffectiveCondition => Math.Min(Condition, Components.WorstLevel * 100);
}

/// <summary>A mission offer on the market or a job the player has taken. Load figures are frozen at offer time.</summary>
public sealed class MissionContract
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    public Guid AircraftId { get; set; }
    public required string MissionTypeId { get; set; }
    public required string Origin { get; set; }
    public required string Destination { get; set; }
    public double DistanceNm { get; set; }
    public int Adults { get; set; }
    public int Children { get; set; }
    public int Infants { get; set; }
    public double PassengerMassKg { get; set; }
    public double BaggageKg { get; set; }
    public double CargoKg { get; set; }
    public string CargoKind { get; set; } = "";
    public double PlannedBlockFuelKg { get; set; }
    public decimal Payout { get; set; }
    public DateTime OfferedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime Deadline { get; set; }
    public ContractStatus Status { get; set; } = ContractStatus.Offered;
    /// <summary>Block fuel from an imported SimBrief OFP; overrides the app's own fuel plan.</summary>
    public double? OfpBlockFuelKg { get; set; }
    public double? OfpTripFuelKg { get; set; }
    public string? OfpRoute { get; set; }
    /// <summary>Real time (UTC) of the liftoff that started the job; used to resume tracking after an app restart.</summary>
    public DateTime? FlightStartedAtUtc { get; set; }
    /// <summary>Departure checks that were red at liftoff, one per line; each costs part of the payout at settlement.</summary>
    public string? DepartureIssues { get; set; }
    /// <summary>GSX services completed before departure (<see cref="GroundServiceCodec"/> text), stored at liftoff; earn reputation.</summary>
    public string? GroundServices { get; set; }
    /// <summary>When the aircraft's stored fuel was set in the sim for this job; it's done once so later uplift stays.</summary>
    public DateTime? FuelRestoredAtUtc { get; set; }
    /// <summary>The sim's wear components when the job was armed (<see cref="Aircraft.AircraftWear"/> text); the settlement uses the difference.</summary>
    public string? SimWearAtStart { get; set; }
    /// <summary>Fuel on board at block-off, stored at liftoff so a resume without journal still knows the uplift.</summary>
    public double? FuelAtBlockOffKg { get; set; }
    /// <summary>Real time (UTC) the job was first armed at its origin; older GSX receipts there belong to the previous flight.</summary>
    public DateTime? ArmedAtUtc { get; set; }
    /// <summary>Shared by all legs of a package (return flight, multi-stop run, delivery); null for single jobs.</summary>
    public Guid? PackageId { get; set; }
    /// <summary>Position of the leg in its package, 1 = first; legs are flown in order.</summary>
    public int? PackageLeg { get; set; }
    /// <summary>Number of legs in the package; null on packages from before 0.6, which were round trips of two legs.</summary>
    public int? PackageLegs { get; set; }
    /// <summary>What the package is (<see cref="global::SkyCareer.Domain.Career.PackageKind"/> name); null = <see cref="PackageKind.Return"/>.</summary>
    public string? PackageKind { get; set; }
    /// <summary>Bonus share on all payouts once every leg is flown; null = the mission type's return flight bonus.</summary>
    public decimal? PackageBonusShare { get; set; }
    /// <summary>Flight number (1–9999): fixed per route for scheduled flights, random otherwise, return legs +1.</summary>
    public int? FlightNumber { get; set; }
    /// <summary>Event during the flight (<see cref="InFlightEventKind"/> name) and the crew's decision; null without one.</summary>
    public string? EventKind { get; set; }
    /// <summary>True = diverted / accepted the change, false = flew on as planned.</summary>
    public bool? EventAccepted { get; set; }
    /// <summary>Where the flight now goes after an event (diversion, new destination); null = <see cref="Destination"/>.</summary>
    public string? RevisedDestination { get; set; }
    /// <summary>Waypoints of a round trip (<see cref="World.TourWaypoint"/> text); null for ordinary jobs.</summary>
    public string? Waypoints { get; set; }
    /// <summary>Search circle and hidden target of a search-and-rescue job (<see cref="World.SearchArea"/> text); null for other jobs.</summary>
    public string? Search { get; set; }
    /// <summary>How far the search had come (<see cref="World.SearchProgress"/> text), stored in flight for a restart without recording.</summary>
    public string? SearchState { get; set; }
    /// <summary>The recurring client the job is for (content/clients); null for anonymous jobs.</summary>
    public string? ClientId { get; set; }
    /// <summary>The client's story chain and the step (0-based) this job is; null for ordinary jobs.</summary>
    public string? ChainId { get; set; }
    public int? ChainStep { get; set; }
    /// <summary>Demand event at the destination that raised the payout (the event kind's name); null for none.</summary>
    public string? DemandEvent { get; set; }
    /// <summary>Market stream the offer was generated from (career seed, game date, origin, aircraft, search).</summary>
    public string? MarketStream { get; set; }
    /// <summary>Attempt number within <see cref="MarketStream"/>; the next search of the stream continues after the highest.</summary>
    public int? MarketIndex { get; set; }
    /// <summary>The network route the job is a scheduled flight of (<see cref="NetworkRoute"/>); null for market jobs.</summary>
    public Guid? RouteId { get; set; }

    /// <summary>A later leg of a package: accepted, cancelled and offered only together with the first one.</summary>
    public bool IsFollowUpLeg => PackageLeg > 1;
    public int LegCount => PackageLegs ?? (PackageId is null ? 1 : 2);
    public bool IsLastLeg => PackageLeg is null || PackageLeg >= LegCount;
    public PackageKind Kind => Enum.TryParse<PackageKind>(PackageKind, out var kind) ? kind : global::SkyCareer.Domain.Career.PackageKind.Return;
    /// <summary>The way back of a round trip.</summary>
    public bool IsReturnFlight => IsFollowUpLeg && Kind == global::SkyCareer.Domain.Career.PackageKind.Return;

    public int TotalPassengers => Adults + Children + Infants;
    public IReadOnlyList<World.TourWaypoint> WaypointList => World.TourWaypoint.Parse(Waypoints);
    /// <summary>The airport the flight is settled against: the revised one after a diversion or change, else the destination.</summary>
    public string EffectiveDestination => RevisedDestination ?? Destination;
    public InFlightEventKind? Event => Enum.TryParse<InFlightEventKind>(EventKind, out var kind) ? kind : null;
    public bool IsTour => !string.IsNullOrEmpty(Waypoints);
    /// <summary>Parsed <see cref="Search"/>. Its target position must stay hidden until it was sighted.</summary>
    public World.SearchArea? SearchArea => World.SearchArea.Parse(Search);
    public bool IsSearch => !string.IsNullOrEmpty(Search);
    public IReadOnlyList<string> DepartureIssueList =>
        string.IsNullOrEmpty(DepartureIssues) ? [] : DepartureIssues.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    public IReadOnlyList<GroundService> GroundServiceList => GroundServiceCodec.Parse(GroundServices);
}

public sealed class FlightRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    public Guid AircraftId { get; set; }
    public Guid ContractId { get; set; }
    public required string MissionTypeId { get; set; }
    public required string Origin { get; set; }
    public required string Destination { get; set; }
    public string? ArrivedAt { get; set; }
    public DateTime DepartedGameTime { get; set; }
    public DateTime ArrivedGameTime { get; set; }
    public double BlockHours { get; set; }
    public double AirHours { get; set; }
    public double DistanceNm { get; set; }
    public double FuelUsedKg { get; set; }
    public double TouchdownFpm { get; set; }
    public double MaxGForce { get; set; }
    public int Score { get; set; }
    /// <summary>Passenger comfort 0–100; null on flights without passengers or from before 0.5.</summary>
    public int? Comfort { get; set; }
    /// <summary>What the passengers said, one comment per line (in the language of the settlement).</summary>
    public string? PassengerComments { get; set; }
    public decimal Revenue { get; set; }
    public decimal Costs { get; set; }
    /// <summary>The job's flight number (callsign = airline ICAO + number); null for flights from before 0.3.</summary>
    public int? FlightNumber { get; set; }
    public FlightOutcome Outcome { get; set; }
    public string Notes { get; set; } = "";
    public string? TrackFile { get; set; }
    /// <summary>The network route flown (<see cref="NetworkRoute"/>); null for other flights.</summary>
    public Guid? RouteId { get; set; }
}

public sealed class LedgerEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    public DateTime GameTime { get; set; }
    public LedgerCategory Category { get; set; }
    /// <summary>Positive = income, negative = expense.</summary>
    public decimal Amount { get; set; }
    public required string Description { get; set; }
    public Guid? AircraftId { get; set; }
    public Guid? FlightId { get; set; }
}

/// <summary>A GSX receipt booked into the ledger; the unique (CareerId, ReceiptId) keeps it from being booked twice.</summary>
public sealed class GsxReceiptRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    public required string ReceiptId { get; set; }
    public LedgerCategory Category { get; set; }
    public required string Icao { get; set; }
    public string Operator { get; set; } = "";
    public required string Title { get; set; }
    public decimal AmountEur { get; set; }
    public DateTime CreatedUtc { get; set; }
    /// <summary>Item and tax lines of the receipt, one per line.</summary>
    public string Lines { get; set; } = "";
    public Guid? AircraftId { get; set; }
    public Guid? ContractId { get; set; }
    public Guid LedgerEntryId { get; set; }
    /// <summary>Copy of the GSX HTML invoice next to the database, if GSX wrote one.</summary>
    public string? StoredHtml { get; set; }
}
