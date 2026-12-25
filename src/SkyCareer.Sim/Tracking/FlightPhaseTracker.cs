namespace SkyCareer.Sim.Tracking;

public enum FlightPhase
{
    Preflight,
    TaxiOut,
    TakeoffRoll,
    Climb,
    Cruise,
    Descent,
    Approach,
    Rollout,
    TaxiIn,
    Arrived,
    Crashed
}

public sealed record PhaseChange(FlightPhase From, FlightPhase To, Telemetry At);

public sealed record TouchdownReport(DateTimeOffset Time, double VerticalSpeedFpm, double GForce, double GroundSpeedKt,
    double Latitude, double Longitude, int Bounces, Domain.Career.LandingConditions? Conditions = null);

/// <summary>
/// Derives the flight phase from a telemetry stream. Transitions require their condition to hold for a
/// short time (hysteresis) so turbulence or a single bad sample can't flip the phase.
/// </summary>
public sealed class FlightPhaseTracker
{
    public sealed record Options
    {
        public double TaxiSpeedKt { get; init; } = 3;
        public double TakeoffRollSpeedKt { get; init; } = 30;
        public double RolloutEndSpeedKt { get; init; } = 30;
        public double LevelVsFpm { get; init; } = 300;
        public double ClimbDescentVsFpm { get; init; } = 500;
        public double ApproachAglFt { get; init; } = 2500;
        public TimeSpan LiftoffConfirm { get; init; } = TimeSpan.FromSeconds(3);
        /// <summary>
        /// Without a takeoff roll (helicopters, very short takeoffs) the aircraft has departed once it is this far above the
        /// spot it left, or faster than <see cref="TakeoffRollSpeedKt"/>. Lower and slower is a hover taxi or hover check.
        /// </summary>
        public double DepartureHeightFt { get; init; } = 50;
        public TimeSpan LevelConfirm { get; init; } = TimeSpan.FromSeconds(60);
        public TimeSpan VerticalConfirm { get; init; } = TimeSpan.FromSeconds(30);
        public TimeSpan ParkedConfirm { get; init; } = TimeSpan.FromSeconds(5);
        /// <summary>
        /// Stationary with all engines off counts as parked after this long even without the parking brake: add-on
        /// aircraft (e.g. Fenix) drive their own brake logic and never set BRAKE PARKING POSITION.
        /// </summary>
        public TimeSpan ParkedWithoutBrakeConfirm { get; init; } = TimeSpan.FromSeconds(30);
    }

    private readonly Options _opt;
    private readonly Dictionary<string, DateTimeOffset> _since = new();
    private Telemetry? _last;
    private DateTimeOffset? _touchdownAt;
    private TouchdownReport? _pendingTouchdown;
    private bool _airborneDuringRollout;
    /// <summary>The last sample on the ground before the aircraft left it; null on the ground or when it didn't lift off by itself.</summary>
    private Telemetry? _liftoff;

    /// <summary>Between two samples a lift-off moves the aircraft less than this; more is a reloaded flight or a reposition.</summary>
    private const double LiftoffMaxNm = 0.5, LiftoffMaxFt = 300;

    public FlightPhaseTracker(Options? options = null) => _opt = options ?? new Options();

    public FlightPhase Phase { get; private set; } = FlightPhase.Preflight;
    public DateTimeOffset? BlockOff { get; private set; }
    public DateTimeOffset? TakeoffTime { get; private set; }
    public DateTimeOffset? LandingTime { get; private set; }
    public DateTimeOffset? BlockOn { get; private set; }
    public IReadOnlyList<TouchdownReport> Touchdowns => _touchdowns;
    private readonly List<TouchdownReport> _touchdowns = [];

    /// <summary>
    /// Whether parking at a position ends the flight; null = anywhere. A job with a stop in the field (e.g. picking somebody
    /// up) shuts down there without having arrived.
    /// </summary>
    public Func<Domain.GeoPosition, bool>? EndsFlightAt { get; set; }

    public event EventHandler<PhaseChange>? PhaseChanged;
    public event EventHandler<TouchdownReport>? TouchedDown;

    /// <summary>
    /// Continues a flight whose earlier samples are lost (app restarted without a journal): airborne → Cruise, on the
    /// ground → TaxiIn, or Arrived when already parked. Times before the restart are taken from <paramref name="startedAt"/>.
    /// </summary>
    public void Resume(Telemetry current, DateTimeOffset startedAt)
    {
        BlockOff ??= startedAt;
        TakeoffTime ??= startedAt;
        if (current.OnGround)
        {
            LandingTime ??= current.Timestamp;
            bool parked = !current.AnyEngineRunning && current.ParkingBrake && current.GroundSpeedKt < _opt.TaxiSpeedKt
                          && EndsFlightAt?.Invoke(current.Position) != false;
            if (parked) BlockOn ??= current.Timestamp;
            Phase = parked ? FlightPhase.Arrived : FlightPhase.TaxiIn;
        }
        else
        {
            Phase = FlightPhase.Cruise;
        }
        _since.Clear();
        _last = current;
    }

    /// <summary>While true, telemetry no longer changes the phase (debug: hold a forced phase).</summary>
    public bool Frozen { get; set; }

    /// <summary>
    /// Debug: jumps to <paramref name="phase"/> regardless of telemetry. Times of milestones the flight now has passed are
    /// filled with <paramref name="at"/>'s timestamp (earlier ones are kept), those it hasn't reached yet are cleared.
    /// Raises <see cref="PhaseChanged"/> like a detected change.
    /// </summary>
    public void ForcePhase(FlightPhase phase, Telemetry at)
    {
        if (phase == Phase) return;
        var now = at.Timestamp;
        int target = (int)phase;
        bool passed(FlightPhase milestone) => phase != FlightPhase.Crashed && target >= (int)milestone;

        BlockOff = passed(FlightPhase.TaxiOut) ? BlockOff ?? now : null;
        TakeoffTime = passed(FlightPhase.Climb) ? TakeoffTime ?? now : null;
        LandingTime = passed(FlightPhase.Rollout) ? LandingTime ?? now : null;
        BlockOn = passed(FlightPhase.Arrived) ? BlockOn ?? now : null;
        if (phase == FlightPhase.Crashed)
        {
            // A crash keeps whatever the flight reached.
            BlockOff ??= now;
        }
        _pendingTouchdown = null;
        _touchdownAt = null;
        _airborneDuringRollout = false;
        _last = at;
        SetPhase(phase, at);
    }

    public void Process(Telemetry t)
    {
        if (Frozen)
        {
            _last = t;
            return;
        }

        if (Phase is FlightPhase.Crashed or FlightPhase.Arrived)
        {
            _last = t;
            return;
        }

        if (t.Crashed)
        {
            SetPhase(FlightPhase.Crashed, t);
            _last = t;
            return;
        }

        UpdatePendingTouchdown(t);
        FollowLiftoff(t);

        switch (Phase)
        {
            case FlightPhase.Preflight:
                if (t.OnGround && t.GroundSpeedKt > _opt.TaxiSpeedKt && !t.ParkingBrake)
                {
                    BlockOff = t.Timestamp;
                    SetPhase(FlightPhase.TaxiOut, t);
                }
                else if (_liftoff is not null && Departed(t)) TakeOffVertically(t);
                break;

            case FlightPhase.TaxiOut:
                if (t.OnGround && t.GroundSpeedKt > _opt.TakeoffRollSpeedKt)
                    SetPhase(FlightPhase.TakeoffRoll, t);
                else if (_liftoff is not null && Departed(t)) TakeOffVertically(t);
                break;

            case FlightPhase.TakeoffRoll:
                if (Held("liftoff", !t.OnGround, _opt.LiftoffConfirm, t))
                {
                    TakeoffTime ??= t.Timestamp;
                    SetPhase(FlightPhase.Climb, t);
                }
                else if (t.OnGround && t.GroundSpeedKt < _opt.TaxiSpeedKt * 5)
                    SetPhase(FlightPhase.TaxiOut, t); // rejected takeoff
                break;

            case FlightPhase.Climb:
            case FlightPhase.Cruise:
            case FlightPhase.Descent:
            case FlightPhase.Approach:
                if (t.OnGround)
                {
                    RegisterTouchdown(t);
                    SetPhase(FlightPhase.Rollout, t);
                    break;
                }
                UpdateAirbornePhase(t);
                break;

            case FlightPhase.Rollout:
                if (!t.OnGround)
                {
                    // Sustained lift-off is a touch-and-go; anything shorter is a bounce counted on re-contact.
                    _airborneDuringRollout = true;
                    if (Held("rollout-airborne", true, _opt.LiftoffConfirm, t))
                    {
                        _airborneDuringRollout = false;
                        SetPhase(FlightPhase.Climb, t);
                    }
                    break;
                }
                _since.Remove("rollout-airborne");
                if (_airborneDuringRollout)
                {
                    _airborneDuringRollout = false;
                    RegisterBounce(t);
                }
                if (t.GroundSpeedKt < _opt.RolloutEndSpeedKt)
                    SetPhase(FlightPhase.TaxiIn, t);
                break;

            case FlightPhase.TaxiIn:
                if (Departed(t))
                {
                    SetPhase(FlightPhase.Climb, t);
                    break;
                }
                bool stopped = t.OnGround && t.GroundSpeedKt < 1 && !t.AnyEngineRunning && EndsFlightAt?.Invoke(t.Position) != false;
                // Evaluate both so each hold timer stays current.
                bool withBrake = Held("parked", stopped && t.ParkingBrake, _opt.ParkedConfirm, t);
                bool withoutBrake = Held("parked-nobrake", stopped, _opt.ParkedWithoutBrakeConfirm, t);
                if (withBrake || withoutBrake)
                {
                    BlockOn = t.Timestamp;
                    SetPhase(FlightPhase.Arrived, t);
                }
                break;
        }

        _last = t;
    }

    private void FollowLiftoff(Telemetry t)
    {
        if (t.OnGround || t.Slew) _liftoff = null;
        else if (_last is { OnGround: true } ground && ground.Position.DistanceNmTo(t.Position) < LiftoffMaxNm
                 && Math.Abs(t.AltitudeFt - ground.AltitudeFt) < LiftoffMaxFt)
            _liftoff = ground;
    }

    /// <summary>Airborne and clearly under way, not just hovering; height counts from the spot left, so rooftop pads work too.</summary>
    private bool Departed(Telemetry t)
    {
        double height = _liftoff is { } from ? t.AltitudeFt - from.AltitudeFt : t.AltitudeAglFt;
        return Held("departed", !t.OnGround && (t.GroundSpeedKt > _opt.TakeoffRollSpeedKt || height >= _opt.DepartureHeightFt), _opt.LiftoffConfirm, t);
    }

    private void TakeOffVertically(Telemetry t)
    {
        BlockOff ??= _liftoff!.Timestamp;
        TakeoffTime ??= _liftoff!.Timestamp;
        SetPhase(FlightPhase.Climb, t);
    }

    private void UpdateAirbornePhase(Telemetry t)
    {
        bool climbing = Held("climbing", t.VerticalSpeedFpm > _opt.ClimbDescentVsFpm, _opt.VerticalConfirm, t);
        bool descending = Held("descending", t.VerticalSpeedFpm < -_opt.ClimbDescentVsFpm, _opt.VerticalConfirm, t);
        bool level = Held("level", Math.Abs(t.VerticalSpeedFpm) < _opt.LevelVsFpm, _opt.LevelConfirm, t);

        switch (Phase)
        {
            case FlightPhase.Climb:
                if (level && t.AltitudeAglFt > 1000) SetPhase(FlightPhase.Cruise, t);
                else if (descending) SetPhase(FlightPhase.Descent, t);
                break;
            case FlightPhase.Cruise:
                if (descending) SetPhase(FlightPhase.Descent, t);
                else if (climbing) SetPhase(FlightPhase.Climb, t);
                break;
            case FlightPhase.Descent:
                if (t.AltitudeAglFt < _opt.ApproachAglFt) SetPhase(FlightPhase.Approach, t);
                else if (climbing) SetPhase(FlightPhase.Climb, t);
                else if (level) SetPhase(FlightPhase.Cruise, t);
                break;
            case FlightPhase.Approach:
                // Go-around: sustained climb away from the ground.
                if (climbing && t.AltitudeAglFt > _opt.ApproachAglFt * 0.4) SetPhase(FlightPhase.Climb, t);
                break;
        }
    }

    private void RegisterTouchdown(Telemetry t)
    {
        double vs = t.TouchdownVsFpm != 0 ? t.TouchdownVsFpm : _last?.VerticalSpeedFpm ?? t.VerticalSpeedFpm;
        double g = Math.Max(t.GForce, _last?.GForce ?? 1);

        var report = new TouchdownReport(t.Timestamp, vs, g, t.GroundSpeedKt, t.Latitude, t.Longitude, 0, t.Conditions);
        _touchdowns.Add(report);
        _pendingTouchdown = report;
        _touchdownAt = t.Timestamp;
        LandingTime = t.Timestamp;
        TouchedDown?.Invoke(this, report);
    }

    /// <summary>A short hop back into the air during rollout that ended on the ground again.</summary>
    private void RegisterBounce(Telemetry t)
    {
        if (_touchdowns.Count == 0) return;
        var report = _touchdowns[^1];
        _touchdowns[^1] = report with { Bounces = report.Bounces + 1, GForce = Math.Max(report.GForce, t.GForce) };
        _pendingTouchdown = _touchdowns[^1];
        _touchdownAt = t.Timestamp;
    }

    /// <summary>G often peaks one or two samples after the gear touches; keep updating the last report briefly.</summary>
    private void UpdatePendingTouchdown(Telemetry t)
    {
        if (_pendingTouchdown is null || _touchdownAt is null) return;
        if (t.Timestamp - _touchdownAt.Value > TimeSpan.FromSeconds(2))
        {
            _pendingTouchdown = null;
            return;
        }
        if (t.GForce > _pendingTouchdown.GForce)
        {
            _pendingTouchdown = _pendingTouchdown with { GForce = t.GForce };
            _touchdowns[^1] = _pendingTouchdown;
        }
    }

    private bool Held(string key, bool condition, TimeSpan duration, Telemetry t)
    {
        if (!condition)
        {
            _since.Remove(key);
            return false;
        }
        if (!_since.TryGetValue(key, out var start))
            _since[key] = start = t.Timestamp;
        return t.Timestamp - start >= duration;
    }

    private void SetPhase(FlightPhase phase, Telemetry t)
    {
        if (phase == Phase) return;
        var from = Phase;
        Phase = phase;
        _since.Clear();
        PhaseChanged?.Invoke(this, new PhaseChange(from, phase, t));
    }
}
