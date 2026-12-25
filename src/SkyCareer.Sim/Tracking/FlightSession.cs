using SkyCareer.Localization;

namespace SkyCareer.Sim.Tracking;

public sealed record FlightSummary(
    FlightPhase FinalPhase,
    DateTimeOffset? BlockOff,
    DateTimeOffset? TakeoffTime,
    DateTimeOffset? LandingTime,
    DateTimeOffset? BlockOn,
    double DistanceFlownNm,
    double FuelUsedKg,
    double MaxGForce,
    double MinGForce,
    int OverspeedSeconds,
    int StallWarningSeconds,
    TouchdownReport? FinalTouchdown,
    IReadOnlyList<IntegrityViolation> Violations,
    double FinalLatitude,
    double FinalLongitude,
    bool Resumed = false,
    int ManualPhaseChanges = 0,
    double? FuelAtBlockOffKg = null,
    double FinalFuelKg = 0,
    IReadOnlyList<string>? Notes = null,
    Domain.Career.ComfortStats? Comfort = null,
    IReadOnlyList<string>? MissedWaypoints = null,
    Domain.World.SearchProgress? Search = null)
{
    public TimeSpan? BlockTime => BlockOn - BlockOff;
    public TimeSpan? AirTime => LandingTime - TakeoffTime;
}

/// <summary>
/// One tracked flight: feeds telemetry into the phase tracker and integrity monitor, records every sample
/// for the logbook/replay, and accumulates statistics for scoring and billing.
/// </summary>
public sealed class FlightSession
{
    private readonly List<Telemetry> _samples = [];
    private Telemetry? _first, _last;
    private double _distanceNm, _maxG = 1, _minG = 1, _overspeedSec, _stallSec;
    private double? _fuelAtBlockOff;
    /// <summary>
    /// Fuel when the aircraft was confirmed parked. Ending the flight in MSFS resets the aircraft to its defaults (Citation X:
    /// 50 % fuel, 2026-11-03) before the settlement, so the final fuel and burn come from block-on, not the last sample.
    /// </summary>
    private double? _fuelAtBlockOn;
    private readonly List<string> _notes = [];
    private readonly ComfortTracker _comfort = new();
    private IReadOnlyList<Domain.World.TourWaypoint> _waypoints = [];
    private readonly HashSet<int> _passed = [];

    /// <summary>Waypoints of a round trip; samples already recorded (journal replay) are checked against them too.</summary>
    public IReadOnlyList<Domain.World.TourWaypoint> Waypoints => _waypoints;

    public void SetWaypoints(IReadOnlyList<Domain.World.TourWaypoint> waypoints)
    {
        _waypoints = waypoints;
        _passed.Clear();
        foreach (var t in _samples) CheckWaypoints(t);
    }

    /// <summary>Indices of the waypoints passed so far.</summary>
    public IReadOnlySet<int> PassedWaypoints => _passed;

    private void CheckWaypoints(Telemetry t)
    {
        if (t.OnGround || t.Slew) return;
        for (int i = 0; i < _waypoints.Count; i++)
            if (!_passed.Contains(i) && _waypoints[i].PassedBy(t.Position, t.AltitudeAglFt)) _passed.Add(i);
    }

    /// <summary>The search of a search-and-rescue job; null for other flights.</summary>
    public SearchTracker? Search { get; private set; }

    /// <summary>
    /// Follows a search. Set it before feeding samples (also before replaying a journal): stopping next to the target then
    /// doesn't end the flight. <paramref name="earlier"/> is the stored progress when the samples so far are lost.
    /// </summary>
    public void SetSearch(Domain.World.SearchArea area, Domain.World.SearchProgress? earlier = null)
    {
        var search = Search = new SearchTracker(area, earlier);
        // People winched aboard weigh something; at a stop in the field the load is free anyway until liftoff.
        Search.PeopleRescued += () => Integrity.UnlockPayload();
        AllowFieldStops(position => position.DistanceNmTo(search.Area.Target) <= SearchTracker.FieldStopRadiusNm);
        foreach (var t in _samples) Search.Process(t);
    }

    private DateTimeOffset? _restartedAt;

    /// <summary>A pause in the samples longer than this after an app restart is treated as a gap without data.</summary>
    public static readonly TimeSpan RestartGap = TimeSpan.FromSeconds(30);

    /// <summary>Stall warnings below this height (flare, touchdown) are not counted.</summary>
    public const double StallWarningMinAglFt = 100;

    public FlightSession(FlightPhaseTracker.Options? phaseOptions = null, IntegrityMonitor.Options? integrityOptions = null)
    {
        Phases = new FlightPhaseTracker(phaseOptions);
        Integrity = new IntegrityMonitor(integrityOptions);
        // Loading may change as long as the aircraft is on the ground; it is locked when the takeoff roll starts and
        // released again after a rejected takeoff.
        Phases.PhaseChanged += (_, change) =>
        {
            // From block-off on, adding fuel is a violation: what's in the tanks now is what was bought for this flight.
            if (change.From == FlightPhase.Preflight) _fuelAtBlockOff ??= change.At.FuelKg;
            if (change.To == FlightPhase.Arrived) _fuelAtBlockOn ??= change.At.FuelKg;
            // A vertical takeoff has no roll; after a stop in the field what was taken aboard there counts.
            bool liftoff = change.To == FlightPhase.Climb && (change.From is FlightPhase.Preflight or FlightPhase.TaxiOut
                                                              || change.From == FlightPhase.TaxiIn && _leavingField);
            if (change.To == FlightPhase.TakeoffRoll || liftoff) Integrity.LockPayload(change.At.PayloadKg);
            else if (change.From == FlightPhase.TakeoffRoll && change.To == FlightPhase.TaxiOut) Integrity.UnlockPayload();
        };
    }

    private Func<Domain.GeoPosition, bool>? _isFieldStop;
    private bool _leavingField;

    /// <summary>
    /// Allows stops away from the destination: where <paramref name="isFieldStop"/> is true, shutting down doesn't end the
    /// flight and the payload may change on the ground (it is locked again at liftoff). Set it before feeding samples, also
    /// before replaying a journal.
    /// </summary>
    public void AllowFieldStops(Func<Domain.GeoPosition, bool> isFieldStop)
    {
        _isFieldStop = isFieldStop;
        Phases.EndsFlightAt = position => !isFieldStop(position);
    }

    public FlightPhaseTracker Phases { get; }
    public IntegrityMonitor Integrity { get; }
    public IReadOnlyList<Telemetry> Samples => _samples;
    public bool IsFinished => Phases.Phase is FlightPhase.Arrived or FlightPhase.Crashed;

    /// <summary>
    /// Picks up a flight in progress without its earlier samples (see <see cref="FlightPhaseTracker.Resume"/>).
    /// <paramref name="fuelAtBlockOffKg"/> (stored with the job at liftoff) keeps fuel used and uplift right.
    /// </summary>
    public void Resume(Telemetry current, DateTimeOffset startedAt, double? fuelAtBlockOffKg = null)
    {
        Phases.Resume(current, startedAt);
        Resumed = true;
        _fuelAtBlockOff ??= fuelAtBlockOffKg;
        if (Phases.Phase != FlightPhase.Arrived) Integrity.LockPayload(current.PayloadKg);
        _first ??= current;
        _samples.Add(current);
        _last = current;
    }

    /// <summary>True when the flight was picked up without its full history; the result notes the gap.</summary>
    public bool Resumed { get; private set; }

    /// <summary>
    /// Call after replaying the journal of a flight the app was closed during. If the next live sample comes after a
    /// gap, what happened without data isn't judged: a different payload becomes the new lock (noted, not flagged) and a
    /// landing in the gap continues on the ground without a touchdown rating. Changes after that count as usual.
    /// </summary>
    public void ContinueAfterRestart(DateTimeOffset startedAt)
    {
        if (_last is null) return;
        _restartedAt = startedAt;
    }

    /// <summary>Remarks for the settlement (e.g. what changed while the app was closed).</summary>
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>Phases set by hand in debug mode; the result notes them.</summary>
    public int ManualPhaseChanges { get; private set; }

    /// <summary>
    /// Debug: sets the flight phase by hand (and keeps the payload lock consistent with it). With
    /// <paramref name="freeze"/> telemetry can't move the phase on until <see cref="FlightPhaseTracker.Frozen"/> is cleared.
    /// </summary>
    public void ForcePhase(FlightPhase phase, Telemetry at, bool freeze)
    {
        Phases.Frozen = freeze;
        if (phase == Phases.Phase) return;
        ManualPhaseChanges++;
        Phases.ForcePhase(phase, at);
        bool flying = phase is >= FlightPhase.TakeoffRoll and < FlightPhase.Arrived;
        if (flying && !Integrity.PayloadLocked) Integrity.LockPayload(at.PayloadKg);
        else if (phase is FlightPhase.Preflight or FlightPhase.TaxiOut) Integrity.UnlockPayload();
    }

    public void Process(Telemetry t)
    {
        _first ??= t;
        _samples.Add(t);
        if (t.OnGround) _leavingField = _isFieldStop?.Invoke(t.Position) == true;
        if (_restartedAt is { } startedAt && _last is { } before)
        {
            _restartedAt = null;
            if (t.Timestamp - before.Timestamp > RestartGap) BridgeGap(before, t, startedAt);
            else Phases.Process(t);
        }
        else Phases.Process(t);
        Integrity.Process(t, Phases.Phase);

        if (_last is { } prev && !t.Paused)
        {
            if (!t.Slew) _distanceNm += prev.Position.DistanceNmTo(t.Position);
            double dt = (t.Timestamp - prev.Timestamp).TotalSeconds;
            if (t.OverspeedWarning) _overspeedSec += dt;
            // The stall horn in the flare is normal (and wanted in light aircraft).
            if (t.StallWarning && !t.OnGround && t.AltitudeAglFt > StallWarningMinAglFt) _stallSec += dt;
        }
        if (_waypoints.Count > 0) CheckWaypoints(t);
        Search?.Process(t);
        if (_last is { } before2 && !t.OnGround && !t.Paused && !t.Slew)
            _comfort.Add(t, Math.Clamp((t.Timestamp - before2.Timestamp).TotalSeconds, 0, 5));
        if (!t.OnGround || Phases.Phase == FlightPhase.Rollout)
        {
            _maxG = Math.Max(_maxG, t.GForce);
            _minG = Math.Min(_minG, t.GForce);
        }
        _last = t;
    }

    private void BridgeGap(Telemetry before, Telemetry t, DateTimeOffset startedAt)
    {
        var minutes = (t.Timestamp - before.Timestamp).TotalMinutes;
        _notes.Add(L.F("App closed for {0:N0} min; flight then continued from the recording.", minutes));
        bool flying = Phases.Phase is >= FlightPhase.TakeoffRoll and <= FlightPhase.Approach;
        if (flying && t.OnGround)
        {
            // Landed while nobody was watching: continue on the ground, the landing rate is unknown.
            Phases.Resume(t, startedAt);
            _notes.Add(L.T("Landed while the app was closed – landing rate not recorded."));
        }
        else Phases.Process(t);

        if (Integrity.PayloadLocked && Math.Abs(t.PayloadKg - before.PayloadKg) > 10)
        {
            Integrity.LockPayload(t.PayloadKg);
            _notes.Add(L.F("Weight changed after restart: {0:N0} → {1:N0} kg (not rated).", before.PayloadKg, t.PayloadKg));
        }
    }

    public FlightSummary Summarize() => new(
        Phases.Phase,
        Phases.BlockOff,
        Phases.TakeoffTime,
        Phases.LandingTime,
        Phases.BlockOn,
        _distanceNm,
        _last is null ? 0 : Math.Max(0, (_fuelAtBlockOff ?? _first?.FuelKg ?? 0) - (_fuelAtBlockOn ?? _last.FuelKg)),
        _maxG,
        _minG,
        (int)_overspeedSec,
        (int)_stallSec,
        Phases.Touchdowns.Count > 0 ? Phases.Touchdowns[^1] : null,
        Integrity.Violations,
        _last?.Latitude ?? 0,
        _last?.Longitude ?? 0,
        Resumed,
        ManualPhaseChanges,
        _fuelAtBlockOff,
        _fuelAtBlockOn ?? _last?.FuelKg ?? 0,
        _notes,
        _comfort.Stats,
        _waypoints.Count == 0 ? null : _waypoints.Where((_, i) => !_passed.Contains(i)).Select(w => w.Name).ToList(),
        Search?.Progress);
}
