using SkyCareer.Application;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.World;
using SkyCareer.Integrations.BeyondAtc;
using SkyCareer.Localization;
using SkyCareer.Missions;
using SkyCareer.Missions.Departure;
using SkyCareer.Missions.Settlement;
using SkyCareer.Sim;
using SkyCareer.Sim.Tracking;

namespace SkyCareer.App.Services.Efb;

/// <summary>
/// Builds the EFB snapshot from the same sources as the Live-Flug page. The tracked job, its airports and its load
/// sheet are cached and only reloaded when the job, the career data or an event decision changes.
/// </summary>
public sealed class EfbStatusBuilder
{
    private readonly FlightMonitorService _monitor;
    private readonly DepartureCoordinator _departure;
    private readonly CareerService _career;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private JobInfo? _job;
    private (Guid? Job, int EventVersion, int CareerVersion, Guid? Career) _jobKey;
    private int _careerVersion;
    private static readonly string[] TabIds = ["flight", "load", "data", "settlement"];
    private volatile string _tab = "flight";
    /// <summary>The shell's last answer to a route hand-over and the job it was for.</summary>
    private volatile RouteAnswer? _routeAnswer;
    private int _routeAnswers;

    public EfbStatusBuilder(FlightMonitorService monitor, DepartureCoordinator departure, CareerService career)
    {
        _monitor = monitor;
        _departure = departure;
        _career = career;
        _career.Changed += () => Interlocked.Increment(ref _careerVersion);
    }

    /// <summary>
    /// The tab the pilot chose last. Kept here, not in the page, so it survives reloads of the EFB's iframe (MSFS
    /// rebuilds the view now and then, and the shell reloads it after losing the app).
    /// </summary>
    public bool SelectTab(string? tab)
    {
        if (tab is null || !TabIds.Contains(tab)) return false;
        _tab = tab;
        return true;
    }

    public async Task<EfbStatus> BuildAsync()
    {
        var automation = _departure.Automation;
        var jobId = _monitor.ContractId;
        var job = await JobAsync(jobId, automation.EventVersion).ConfigureAwait(false);
        var now = _monitor.Latest;

        string? notice = !_monitor.Connected ? L.T("Not connected to MSFS.")
            : _career.ActiveCareerId is null ? L.T("No career open in SkyCareer.")
            : null;

        var tabs = new List<EfbTab>
        {
            new("flight", L.T("Flight"), FlightSections(job, now)),
            new("load", L.T("Load"), LoadSections(job, now)),
            new("data", L.T("Flight data"), DataSections()),
            new("settlement", L.T("Settlement"), SettlementSections())
        };

        return new EfbStatus
        {
            AppVersion = typeof(EfbStatusBuilder).Assembly.GetName().Version?.ToString(3) ?? "",
            Language = L.Language,
            Tab = _tab,
            Texts = new EfbChrome(L.T("SkyCareer"),
                L.T("No job is being tracked. An accepted job is tracked automatically as soon as the aircraft is at the departure airport."),
                L.T("Connection to SkyCareer lost – retrying…"), L.T("Sending…")),
            Connected = _monitor.Connected,
            Notice = notice,
            Header = Header(job, jobId),
            Event = automation.PendingEvent is { } e
                ? new EfbEvent(e.Title, e.Message, e.AcceptText, e.DeclineText,
                    L.F("Without an answer the flight continues as planned in {0:N0} min.", Math.Max(0, Math.Ceiling((e.DecideByUtc - DateTime.UtcNow).TotalMinutes))))
                : null,
            Waiting = automation.Waiting is { } waiting && jobId is { } waitingJob
                ? new EfbWaiting(waitingJob, L.F("{0} – the GSX receipts then belong to the settlement.", waiting), L.T("Settle now"))
                : null,
            Route = RoutePanel(job),
            Tabs = tabs
        };
    }

    // ---------- Route for the EFB and the avionics ----------

    private EfbRoutePanel? RoutePanel(JobInfo? job)
    {
        if (job?.Route is not { } route) return null;
        var answer = _routeAnswer is { } a && a.Job == job.Contract.Id ? a.Result : null;
        string? result = answer switch
        {
            null => null,
            { Ok: false } => L.T("MSFS didn't take the route over. Details are in the SkyCareer log."),
            { Target: "avionics" } => L.T("Route sent to the avionics. Check it there."),
            { Kept: var kept, Total: var total } when kept < total => L.F("The EFB only kept {0} of {1} waypoints.", kept, total),
            _ => L.T("The route is in the EFB.")
        };
        var ends = new[] { route.Departure?.Ident }.Concat(route.Waypoints.Select(PlnExporter.WaypointId)).Append(route.Destination?.Ident);
        return new EfbRoutePanel(string.Join(" → ", ends.Where(x => x is not null)), L.T("Route to EFB"), L.T("Route to avionics"),
            L.T("MSFS doesn't answer. Restart MSFS so it loads the current SkyCareer EFB app."),
            Volatile.Read(ref _routeAnswers), result, answer is null ? null : !answer.Ok || answer.Kept < answer.Total && answer.Target != "avionics" ? "bad" : "ok");
    }

    /// <summary>The tracked job's route for the shell; null without a job or when its OFP has the route.</summary>
    public async Task<EfbRoute?> RouteAsync()
    {
        var job = await JobAsync(_monitor.ContractId, _departure.Automation.EventVersion).ConfigureAwait(false);
        return job?.Route is not { } r ? null : new EfbRoute(r.Departure?.Ident, r.Destination?.Ident, r.Rules == PlanRules.Vfr, r.CruiseAltitudeFt,
            r.Waypoints.Select(p => new EfbRoutePoint(PlnExporter.WaypointId(p), p.Latitude, p.Longitude)).ToList());
    }

    public void RouteHandedOver(EfbRouteResult result)
    {
        if (_monitor.ContractId is not { } job) return;
        _routeAnswer = new RouteAnswer(job, result);
        Interlocked.Increment(ref _routeAnswers);
    }

    private sealed record RouteAnswer(Guid Job, EfbRouteResult Result);

    /// <summary>Direct route incl. search centre or tour waypoints, like the .pln export; an OFP's own route comes from SimBrief.</summary>
    private async Task<PlanRoute?> LoadRouteAsync(MissionContract c, MissionType? type, Airport? from, Airport? to)
    {
        if (from is null || to is null || type is null || !string.IsNullOrWhiteSpace(c.OfpRoute)) return null;
        var originAnchor = from.KnownToSim ? null : await _career.NearestSimAirportAsync(from.Position).ConfigureAwait(false) ?? (to.KnownToSim ? to : null);
        var destinationAnchor = to.KnownToSim ? null : await _career.NearestSimAirportAsync(to.Position).ConfigureAwait(false) ?? (from.KnownToSim ? from : null);
        return PlnExporter.Route(from, to, type.FlightRules == FlightRulesRequirement.Vfr ? PlanRules.Vfr : PlanRules.Ifr,
            originAnchor: originAnchor, destinationAnchor: destinationAnchor,
            via: c.SearchArea is { } area ? [new TourWaypoint("SEARCH", area.Center)] : c.WaypointList);
    }

    // ---------- Header and flight tab ----------

    private EfbHeader? Header(JobInfo? job, Guid? jobId)
    {
        if (jobId is null) return null;
        string phase = MissionTexts.Phase(_monitor.Phase);
        if (job is null) return new EfbHeader(L.T("Job in flight"), "", phase, null, null, null);

        var c = job.Contract;
        var readiness = _departure.Automation.Readiness.GetValueOrDefault(c.Id);
        // No round arrow here: the EFB's font doesn't have it.
        string route = c.SearchArea is { } area ? $"{c.Origin} → {MissionTexts.SearchTarget(_career, area)} → {c.Destination}"
            : c.IsTour ? L.F("{0} – round trip", c.Origin)
            : c.RevisedDestination is not null ? $"{c.Origin} → {c.EffectiveDestination} ({L.F("instead of {0}", c.Destination)})"
            : $"{c.Origin} → {c.Destination}";
        string subtitle = c.LegCount > 1 ? $"{job.TypeName} · {L.F("leg {0} of {1}", c.PackageLeg ?? 1, c.LegCount)}" : job.TypeName;
        return new EfbHeader(job.Callsign, route, phase,
            readiness is null ? null : LightTone(readiness.Overall),
            readiness is null ? null : L.F("Departure check: {0}", MissionTexts.LightText(readiness.Overall)),
            subtitle);
    }

    private IReadOnlyList<EfbSection> FlightSections(JobInfo? job, Telemetry? now)
    {
        if (job is null) return [];
        var c = job.Contract;
        var sections = new List<EfbSection>();
        var automation = _departure.Automation;

        var rows = new List<EfbRow>
        {
            new(L.T("Phase"), MissionTexts.Phase(_monitor.Phase)),
            new(L.T("Aircraft"), job.AircraftText),
            new(L.T("Deadline"), L.F("{0:dd.MM. HH:mm} UTC", c.Deadline)),
            new(L.T("Payout"), L.Eur(c.Payout))
        };
        if (job.Client is { } client) rows.Add(new(L.T("Client"), client));
        var notes = new List<EfbNote>();
        if (automation.NotStarted.GetValueOrDefault(c.Id) is { } notStarted) notes.Add(new(notStarted, "warn"));
        sections.Add(new EfbSection(L.T("Job"), rows) { Notes = notes });

        if (automation.Readiness.GetValueOrDefault(c.Id) is { } readiness)
        {
            var checks = readiness.Items
                .Select(i => new EfbRow(i.Label, string.IsNullOrEmpty(i.Detail) ? MissionTexts.LightText(i.Light) : i.Detail, LightTone(i.Light)))
                .ToList();
            sections.Add(new EfbSection(L.F("Departure check: {0}", MissionTexts.LightText(readiness.Overall)), checks));
        }

        if (_monitor.SearchStatus is { } search && now is { } searching)
        {
            // On top in flight: it is what the pilot looks at while searching.
            sections.Insert(searching.OnGround ? sections.Count : 0, SearchSection(search, searching));
        }

        if (job.Destination is { } dest && now is { } here && (here.Latitude != 0 || here.Longitude != 0))
        {
            var nav = Navigation.DirectTo(here.Position, dest.Position, here.GroundSpeedKt, here.MagVar, here.TrackTrueDeg ?? here.HeadingTrueDeg);
            var navRows = new List<EfbRow>
            {
                new(L.T("Course"), nav.CourseText),
                new(L.T("Distance"), nav.DistanceNm.ToString(nav.DistanceNm < 10 ? "N1" : "N0") + " nm",
                    nav.DistanceNm <= Navigation.ArrivalRadiusNm ? "ok" : null),
                new("ETE", nav.Ete is { } ete ? Navigation.EteText(ete) : "–"),
                new(L.T("Elevation"), L.F("{0:N0} ft · pattern {1:N0} ft", dest.ElevationFt, Navigation.PatternAltitudeFt(dest.ElevationFt))),
                new(L.T("Runway"), L.F("{0:N0} m", dest.LongestRunwayM)),
                new(L.T("Coordinates"), Navigation.DegreesMinutes(dest.Position))
            };
            if (nav.TrackOffset is { } offset && here.GroundSpeedKt >= Navigation.MinGroundSpeedKt)
                navRows.Insert(1, new(L.T("Track"), Math.Abs(offset) < 1 ? L.T("on course")
                    : offset > 0 ? L.F("{0:N0}° right of course", offset) : L.F("{0:N0}° left of course", -offset),
                    Math.Abs(offset) <= 5 ? "ok" : Math.Abs(offset) <= 20 ? null : "bad"));
            var navNotes = dest.KnownToSim ? new List<EfbNote>()
                : [new EfbNote(L.T("MSFS doesn't know this airfield: it can't be selected in the GPS or a flight plan. Navigate by course and distance or enter the coordinates as a user waypoint."), "warn")];
            sections.Add(new EfbSection(L.F("Direct to {0}:", dest.Ident).TrimEnd(':'), navRows) { Notes = navNotes });
        }

        if (_monitor.TourProgress is { Waypoints.Count: > 0 } tour && now is { } pos)
        {
            var tourRows = new List<EfbRow>();
            for (int i = 0; i < tour.Waypoints.Count; i++)
            {
                var wp = tour.Waypoints[i];
                bool passed = tour.Passed.Contains(i);
                string value = passed ? L.T("passed") : Navigation.DirectTo(pos.Position, wp.Position, pos.GroundSpeedKt, pos.MagVar) is var nav
                    ? $"{nav.CourseText} · {nav.DistanceNm:N1} nm" : "";
                tourRows.Add(new EfbRow(wp.Name, value, passed ? "ok" : null));
            }
            var next = tour.Waypoints.Select((w, i) => (w, i)).FirstOrDefault(x => !tour.Passed.Contains(x.i)).w;
            var tourNotes = new List<EfbNote>();
            if (next is { MinAglFt: not null } or { MaxAglFt: not null })
            {
                bool inBand = pos.AltitudeAglFt >= (next.MinAglFt ?? double.MinValue) && pos.AltitudeAglFt <= (next.MaxAglFt ?? double.MaxValue);
                tourNotes.Add(new EfbNote(L.F("{0:N0} ft AGL", pos.AltitudeAglFt), inBand ? "ok" : "bad"));
            }
            else if (next is null) tourNotes.Add(new EfbNote(L.T("all waypoints passed – return to base"), "ok"));
            sections.Add(new EfbSection(L.F("Waypoints {0}/{1}", tour.Passed.Count, tour.Waypoints.Count), tourRows) { Notes = tourNotes });
        }

        if (job.Handling is { HasLimits: true } handling && now is { } flying)
        {
            double sink = Math.Max(0, -flying.VerticalSpeedFpm), bank = Math.Abs(flying.BankDeg ?? 0);
            var limits = new List<EfbRow>();
            bool airborne = !flying.OnGround;
            if (handling.MaxGForce is { } maxG)
                limits.Add(new("G", $"{(airborne ? flying.GForce.ToString("0.00") : "–")} / {maxG:0.0} G", airborne ? (flying.GForce > maxG ? "bad" : "ok") : null));
            if (handling.MaxBankDeg is { } maxBank)
                limits.Add(new(L.T("Bank"), $"{(airborne ? bank.ToString("N0") : "–")}° / {maxBank:N0}°", airborne ? (bank > maxBank ? "bad" : "ok") : null));
            if (handling.MaxSinkFpm is { } maxSink)
                limits.Add(new(L.T("Sink rate"), $"{(airborne ? sink.ToString("N0") : "–")} / {maxSink:N0} fpm", airborne ? (sink > maxSink ? "bad" : "ok") : null));
            sections.Add(new EfbSection(handling.ReasonText, limits));
        }
        return sections;
    }

    /// <summary>The search: where the circle is and how it goes; the target's position only once it was sighted.</summary>
    private EfbSection SearchSection((SearchArea Area, SearchProgress Progress, double RescueShare) search, Telemetry now)
    {
        var (area, progress, rescueShare) = search;
        string To(Domain.GeoPosition p) => Navigation.DirectTo(now.Position, p, now.GroundSpeedKt, now.MagVar) is var nav
            ? $"{nav.CourseText} · {nav.DistanceNm:N1} nm" : "";
        var rows = new List<EfbRow>();
        var notes = new List<EfbNote>();
        if (area.People > 0) rows.Add(new(L.T("People"), area.People.ToString()));
        if (progress.Found)
        {
            bool pickUp = area.RescuePossible && !progress.Rescued;
            rows.Add(new(L.T("Search target"), pickUp ? To(area.Target) : progress.Rescued ? L.T("rescued") : L.T("sighted"), "ok"));
            if (pickUp)
            {
                if (rescueShare > 0) rows.Add(new(L.T("Pick-up"), rescueShare.ToString("P0"), "ok"));
                notes.Add(new(MissionTexts.Rescue(area)));
            }
            else notes.Add(new(L.T("Return to base."), "ok"));
            if (_departure.SearchScene.TargetMissing && !progress.Rescued) notes.Add(new(L.T("MSFS couldn't show the target. Its position counts all the same."), "warn"));
        }
        else
        {
            rows.Add(new(L.T("Centre of the circle"), To(area.Center)));
            rows.Add(new(L.T("Coordinates"), Navigation.DegreesMinutes(area.Center)));
            rows.Add(new(L.T("Radius"), $"{area.RadiusNm:0.#} nm"));
            rows.Add(new(L.T("Searched"), progress.Coverage.ToString("P0")));
            rows.Add(new(L.T("Search height"), L.F("{0:N0} of at most {1:N0} ft AGL", now.AltitudeAglFt, area.MaxAglFt),
                now.OnGround ? null : now.AltitudeAglFt <= area.MaxAglFt ? "ok" : "bad"));
            rows.Add(new(L.T("Leg spacing"), L.F("about {0:0.0} nm", 2 * area.SightingNm)));
        }
        EfbPoint Point(Domain.GeoPosition p)
        {
            var (east, north) = area.OffsetNm(p);
            return new EfbPoint(Math.Round(east / area.RadiusNm, 3), Math.Round(north / area.RadiusNm, 3));
        }
        var sketch = _monitor.SearchedMap is { } searched && (now.Latitude != 0 || now.Longitude != 0)
            ? new EfbSketch(Point(now.Position), now.HeadingTrueDeg ?? now.TrackTrueDeg ?? 0, searched, SearchTracker.MapSize, progress.Found ? Point(area.Target) : null)
            : null;
        return new EfbSection(L.F("Search: {0}", MissionTexts.SearchTarget(_career, area)), rows) { Notes = notes, Sketch = sketch };
    }

    // ---------- Load tab ----------

    private static IReadOnlyList<EfbSection> LoadSections(JobInfo? job, Telemetry? now)
    {
        if (job is null) return [];
        var c = job.Contract;
        var load = new List<EfbRow>();
        if (c.TotalPassengers > 0)
        {
            load.Add(new(L.T("Passengers"), c.Children + c.Infants > 0
                ? L.F("{0} ({1} adults, {2} children, {3} infants)", c.TotalPassengers, c.Adults, c.Children, c.Infants)
                : c.TotalPassengers.ToString()));
            load.Add(new(L.T("Passenger mass"), Kg(c.PassengerMassKg)));
        }
        if (job.Sheet is { } s)
        {
            if (s.BaggageMass.Kg > 0) load.Add(new(L.T("Baggage"), Kg(s.BaggageMass.Kg)));
        }
        else if (c.BaggageKg > 0) load.Add(new(L.T("Baggage"), Kg(c.BaggageKg)));
        if (c.CargoKg > 0) load.Add(new(L.T("Cargo"), string.IsNullOrEmpty(c.CargoKind) ? Kg(c.CargoKg) : $"{Kg(c.CargoKg)} · {c.CargoKind}"));

        if (job.Sheet is { } sheet)
        {
            load.Add(new(L.T("Payload (planned)"), Kg(sheet.Payload.Kg)));
            load.Add(new(L.T("Payload + crew (sim)"), Kg(sheet.SimPayload.Kg)));
            if (now is not null)
                load.Add(new(L.T("Payload in the sim"), Kg(now.PayloadKg), Math.Abs(now.PayloadKg - sheet.SimPayload.Kg) <= 50 ? "ok" : "warn"));
            load.Add(new("ZFW", Kg(sheet.ZeroFuelWeight.Kg)));
            load.Add(new("TOW", Kg(sheet.TakeoffWeight.Kg)));
        }
        var sections = new List<EfbSection> { new(L.T("Load"), load) };

        double plannedFuel = c.OfpBlockFuelKg ?? c.PlannedBlockFuelKg;
        var fuel = new List<EfbRow>
        {
            new(c.OfpBlockFuelKg is not null ? L.T("Block fuel (OFP)") : L.T("Block fuel (planned)"), Kg(plannedFuel))
        };
        if (c.OfpTripFuelKg is { } trip) fuel.Add(new(L.T("Trip fuel (OFP)"), Kg(trip)));
        else if (job.Sheet is { } fs) fuel.Add(new(L.T("Trip fuel"), Kg(fs.Fuel.Trip.Kg)));
        if (now is not null)
            fuel.Add(new(L.T("Fuel on board"), Kg(now.FuelKg), c.Status == ContractStatus.Accepted && plannedFuel > 0
                ? (now.FuelKg >= plannedFuel * 0.97 ? "ok" : "warn") : null));
        if (now is not null) fuel.Add(new(L.T("Gross weight"), Kg(now.TotalWeightKg)));
        sections.Add(new EfbSection(L.T("Fuel"), fuel));
        if (!string.IsNullOrWhiteSpace(c.OfpRoute))
            sections.Add(new EfbSection(L.T("Route (OFP)"), []) { Notes = [new EfbNote(c.OfpRoute!)] });
        return sections;
    }

    // ---------- Flight data tab ----------

    private IReadOnlyList<EfbSection> DataSections()
    {
        var sections = new List<EfbSection>();
        if (_monitor.Latest is { } t)
        {
            sections.Add(new EfbSection(L.T("Telemetry"),
            [
                new(L.T("Altitude / AGL"), $"{t.AltitudeFt:N0} ft / {t.AltitudeAglFt:N0} ft"),
                new("GS / IAS", $"{t.GroundSpeedKt:N0} kt / {t.IndicatedAirspeedKt:N0} kt"),
                new("V/S", $"{t.VerticalSpeedFpm:N0} fpm"),
                new("G", t.GForce.ToString("0.00"))
            ]));
        }
        if (_monitor.Summarize() is not { } sum) return sections;

        var flight = new List<EfbRow>
        {
            new("Block-Off / Takeoff", $"{Time(sum.BlockOff)} / {Time(sum.TakeoffTime)}"),
            new(L.T("Landing / Block-On"), $"{Time(sum.LandingTime)} / {Time(sum.BlockOn)}")
        };
        if (sum.BlockTime is { } block) flight.Add(new(L.T("Block time"), Navigation.EteText(block)));
        if (sum.AirTime is { } air) flight.Add(new(L.T("Air time"), Navigation.EteText(air)));
        flight.Add(new(L.T("Distance"), $"{sum.DistanceFlownNm:N1} nm"));
        flight.Add(new(L.T("Fuel burn"), Kg(sum.FuelUsedKg)));
        flight.Add(new("G min / max", $"{sum.MinGForce:N2} / {sum.MaxGForce:N2}"));
        sections.Add(new EfbSection(L.T("Flight"), flight));

        if (sum.FinalTouchdown is { } td)
        {
            var landing = new List<EfbRow>
            {
                new(L.T("Touchdown"), $"{td.VerticalSpeedFpm:N0} fpm", Math.Abs(td.VerticalSpeedFpm) <= 300 ? "ok" : Math.Abs(td.VerticalSpeedFpm) <= 600 ? "warn" : "bad"),
                new("G", td.GForce.ToString("N2")),
                new(L.T("Bounces"), td.Bounces.ToString(), td.Bounces == 0 ? "ok" : "warn"),
                new(L.T("Ground speed"), $"{td.GroundSpeedKt:N0} kt")
            };
            if (td.Conditions is { } cond)
            {
                var parts = new List<string>();
                if (cond.Night == true) parts.Add(L.T("night"));
                if (cond.VisibilityM is { } vis) parts.Add(L.F("visibility {0:0.0} km", vis / 1000));
                if (cond.CrosswindKt is { } cross) parts.Add(L.F("crosswind {0:N0} kt", cross));
                if (parts.Count > 0) landing.Add(new(L.T("Conditions"), string.Join(" · ", parts)));
            }
            sections.Add(new EfbSection(L.T("Landing"), landing));
        }

        var remarks = new List<EfbNote>();
        if (sum.Violations.Count == 0) remarks.Add(new EfbNote(L.T("No violations"), "ok"));
        else
        {
            var violations = sum.Violations.Select(v => new RuleViolation(FlightResultMapper.Type(v.Kind), v.Detail)).ToList();
            var penalties = FlightSettlement.ViolationPenalties(violations);
            foreach (var kind in violations.Select(v => v.Type).Distinct())
                remarks.Add(new EfbNote(FlightSettlement.ViolationText(kind) +
                    (penalties.FirstOrDefault(p => p.Type == kind) is { Share: > 0 } p ? L.F(" (−{0:P0} pay)", p.Share) : L.T(" (noted only)")), "bad"));
        }
        foreach (var issue in _monitor.DepartureIssues)
            remarks.Add(new EfbNote(L.F("Departure check red at liftoff: {0}", issue), "warn"));
        sections.Add(new EfbSection(L.T("Violations"), []) { Notes = remarks });
        return sections;
    }

    // ---------- Settlement tab ----------

    private IReadOnlyList<EfbSection> SettlementSections()
    {
        var automation = _departure.Automation;
        if (automation.LastSettlement is not { } s) return [];
        var sections = new List<EfbSection>();
        string title = automation.LastSettledContract is { } settled
            ? $"{settled.Origin} → {settled.EffectiveDestination}"
            : L.T("Last settlement");

        var rows = new List<EfbRow>
        {
            new(L.T("Result"), MissionTexts.Outcome(s.Outcome), s.Outcome is FlightOutcome.Completed ? "ok" : s.Outcome is FlightOutcome.Late ? "warn" : "bad"),
            new(L.T("Score"), s.Score.Total.ToString(), s.Score.Total >= 80 ? "ok" : s.Score.Total >= 50 ? "warn" : "bad"),
            new(L.T("Landing"), s.Score.Landing.ToString()),
            new(L.T("Smoothness"), s.Score.Smoothness.ToString()),
            new(L.T("Punctuality"), s.Score.Punctuality.ToString())
        };
        if (s.Score.SafetyPenalty > 0) rows.Add(new(L.T("Safety deduction"), "−" + s.Score.SafetyPenalty, "bad"));
        rows.Add(new(L.T("Reputation"), (s.ReputationChange >= 0 ? "+" : "") + s.ReputationChange, s.ReputationChange >= 0 ? "ok" : "bad"));
        rows.Add(new(L.T("Location"), s.FinalLocation));
        var notes = new List<EfbNote>();
        if (s.ClientNote is { } client) notes.Add(new EfbNote(client));
        notes.AddRange(s.Notes.Select(n => new EfbNote(n, "warn")));
        sections.Add(new EfbSection(title, rows) { Notes = notes });

        if (s.Comfort is { } comfort)
        {
            sections.Add(new EfbSection(L.F("Passenger comfort {0}", comfort.Score),
            [
                new(L.T("G load"), comfort.GLoad.ToString()),
                new(L.T("Turns"), comfort.Bank.ToString()),
                new(L.T("Descent"), comfort.Descent.ToString()),
                new(L.T("Landing"), comfort.Landing.ToString())
            ]) { Notes = s.PassengerComments.Select(c => new EfbNote($"“{c}”", "quote")).ToList() });
        }

        var lines = s.Lines.Select(l => new EfbRow(l.Description, L.Eur(l.Amount), l.Amount < 0 ? "bad" : "ok")).ToList();
        lines.Add(new EfbRow(L.T("Result"), L.Eur(s.Profit), s.Profit >= 0 ? "ok" : "bad"));
        sections.Add(new EfbSection(L.T("Revenue and costs"), lines));
        return sections;
    }

    // ---------- Job cache ----------

    private sealed record JobInfo(MissionContract Contract, string Callsign, string TypeName, string AircraftText, string? Client,
        Airport? Destination, HandlingRule? Handling, Domain.Loading.LoadSheet? Sheet, PlanRoute? Route);

    private async Task<JobInfo?> JobAsync(Guid? jobId, int eventVersion)
    {
        var key = (jobId, eventVersion, Volatile.Read(ref _careerVersion), _career.ActiveCareerId);
        if (key == _jobKey) return _job;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (key == _jobKey) return _job;
            _job = jobId is { } id && _career.ActiveCareerId is not null ? await LoadJobAsync(id).ConfigureAwait(false) : null;
            _jobKey = key;
            return _job;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JobInfo?> LoadJobAsync(Guid id)
    {
        try
        {
            var c = (await _career.GetContractsAsync(ContractStatus.Accepted, ContractStatus.InProgress).ConfigureAwait(false)).FirstOrDefault(x => x.Id == id);
            if (c is null) return null;
            var career = await _career.GetCareerAsync().ConfigureAwait(false);
            var airports = await _career.GetAirportsAsync([c.Origin, c.EffectiveDestination]).ConfigureAwait(false);
            var aircraft = (await _career.GetFleetAsync().ConfigureAwait(false)).FirstOrDefault(a => a.Id == c.AircraftId);
            MissionType? type = null;
            try { type = _career.MissionType(c.MissionTypeId); } catch (CareerException) { }
            Domain.Loading.LoadSheet? sheet = null;
            string aircraftText = "";
            if (aircraft is not null)
            {
                aircraftText = $"{aircraft.Registration} · {_career.ProfileName(aircraft.ProfileId)}";
                try { sheet = _career.BuildLoadSheet(c, _career.Profile(aircraft.ProfileId)); } catch (CareerException) { }
            }
            return new JobInfo(c, CareerService.CallsignOf(career, c), type?.DisplayName ?? c.MissionTypeId, aircraftText,
                _career.Client(c.ClientId)?.Name, airports.GetValueOrDefault(c.EffectiveDestination), type?.Handling, sheet,
                await LoadRouteAsync(c, type, airports.GetValueOrDefault(c.Origin), airports.GetValueOrDefault(c.EffectiveDestination)).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is CareerException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string LightTone(Light light) => light switch
    {
        Light.Green => "ok",
        Light.Yellow => "warn",
        Light.Red => "bad",
        _ => "unknown"
    };

    private static string Kg(double kg) => $"{kg:N0} kg";

    private static string Time(DateTimeOffset? t) => t?.ToLocalTime().ToString("HH:mm") ?? "–";
}
