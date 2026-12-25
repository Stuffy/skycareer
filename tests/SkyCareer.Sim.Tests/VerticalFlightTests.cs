using SkyCareer.Domain;
using SkyCareer.Sim.Tracking;

namespace SkyCareer.Sim.Tests;

/// <summary>Helicopters lift off without a takeoff roll, hover taxi and may stop in the field during a job.</summary>
public class VerticalFlightTests
{
    private static FlightSession Run(SyntheticFlight flight, Func<GeoPosition, bool>? fieldStop = null)
    {
        var session = new FlightSession();
        if (fieldStop is not null) session.AllowFieldStops(fieldStop);
        foreach (var t in flight.Samples) session.Process(t);
        return session;
    }

    private static SyntheticFlight OnThePad() => new SyntheticFlight()
        .Hold(30, t => t with { AnyEngineRunning = true, AircraftTitle = "Airbus H145" });

    /// <summary>Straight up from the pad, then 10 minutes at 120 kt and an approach to the hover.</summary>
    private static SyntheticFlight Flown(SyntheticFlight from) => from
        .Hold(60, t => t with { OnGround = false, ParkingBrake = false, VerticalSpeedFpm = 500 })
        .Hold(600, t => t with { VerticalSpeedFpm = 0, GroundSpeedKt = 120 })
        .Hold(118, t => t with { VerticalSpeedFpm = -250, GroundSpeedKt = 40 });

    private static SyntheticFlight Landed(SyntheticFlight from) => Flown(from)
        .Hold(60, t => t with { OnGround = true, GroundSpeedKt = 0, VerticalSpeedFpm = 0, TouchdownVsFpm = -90 });

    private static SyntheticFlight ShutDown(SyntheticFlight from, int seconds = 60) =>
        from.Hold(seconds, t => t with { AnyEngineRunning = false, ParkingBrake = true });

    [Fact]
    public void Vertical_takeoff_and_landing_make_a_complete_flight()
    {
        var phases = new List<FlightPhase>();
        var session = new FlightSession();
        session.Phases.PhaseChanged += (_, c) => phases.Add(c.To);
        foreach (var t in ShutDown(Landed(OnThePad())).Samples) session.Process(t);

        Assert.Equal(FlightPhase.Climb, phases[0]);
        Assert.Equal(FlightPhase.Arrived, phases[^1]);
        var summary = session.Summarize();
        Assert.Equal(summary.BlockOff, summary.TakeoffTime);   // block-off is the lift-off
        Assert.InRange(summary.AirTime!.Value.TotalMinutes, 12, 14);
        Assert.Equal(-90, summary.FinalTouchdown!.VerticalSpeedFpm);
        Assert.Empty(summary.Violations);
        Assert.True(session.Integrity.PayloadLocked);
    }

    [Fact]
    public void Takeoff_after_ground_taxi_is_recognised()
    {
        var flight = OnThePad().Hold(20, t => t with { ParkingBrake = false, GroundSpeedKt = 6 })
            .Hold(60, t => t with { OnGround = false, GroundSpeedKt = 0, VerticalSpeedFpm = 500 });
        Assert.Equal(FlightPhase.Climb, Run(flight).Phases.Phase);
    }

    [Fact]
    public void Hover_check_and_hover_taxi_are_no_takeoff()
    {
        var hover = OnThePad().Hold(1, t => t with { OnGround = false, VerticalSpeedFpm = 600 })
            .Hold(60, t => t with { VerticalSpeedFpm = 0, GroundSpeedKt = 10 });
        var session = Run(hover);
        Assert.Equal(FlightPhase.Preflight, session.Phases.Phase);
        Assert.False(session.Integrity.PayloadLocked);

        // Accelerating out of the hover is the departure, also below 50 ft.
        var departing = hover.Hold(10, t => t with { GroundSpeedKt = 60 });
        Assert.Equal(FlightPhase.Climb, Run(departing).Phases.Phase);
    }

    [Fact]
    public void Hover_taxi_after_landing_stays_taxi_and_keeps_the_landing()
    {
        var flight = ShutDown(Landed(OnThePad())
            .Hold(30, t => t with { OnGround = false, GroundSpeedKt = 10 })
            .Hold(20, t => t with { OnGround = true, GroundSpeedKt = 0, TouchdownVsFpm = -20 }));
        var session = Run(flight);
        Assert.Equal(FlightPhase.Arrived, session.Phases.Phase);
        Assert.Equal(-90, Assert.Single(session.Phases.Touchdowns).VerticalSpeedFpm);
    }

    [Fact]
    public void Height_counts_from_a_rooftop_pad_not_from_the_street_below()
    {
        var session = new FlightSession();
        var t = OnThePad().Samples[^1] with { AltitudeFt = 400 };
        session.Process(t);
        void Hold(int seconds, double altitude)
        {
            for (int i = 0; i < seconds; i++)
                session.Process(t = t with { Timestamp = t.Timestamp.AddSeconds(1), OnGround = false, AltitudeFt = altitude, AltitudeAglFt = altitude });
        }
        Hold(20, 408);
        Assert.Equal(FlightPhase.Preflight, session.Phases.Phase);
        Hold(10, 470);
        Assert.Equal(FlightPhase.Climb, session.Phases.Phase);
    }

    [Fact]
    public void An_aircraft_put_into_the_air_did_not_take_off()
    {
        // Slewed up, or the flight reloaded on final: no lift-off from the spot.
        var slewed = OnThePad().Hold(20, t => t with { OnGround = false, Slew = true, VerticalSpeedFpm = 3000 })
            .Hold(20, t => t with { Slew = false, VerticalSpeedFpm = 0 });
        Assert.Equal(FlightPhase.Preflight, Run(slewed).Phases.Phase);

        var reloaded = OnThePad().Hold(1, t => t with { OnGround = false, Latitude = t.Latitude + 0.05, VerticalSpeedFpm = 60_000 })
            .Hold(20, t => t with { GroundSpeedKt = 100, VerticalSpeedFpm = -300 });
        Assert.Equal(FlightPhase.Preflight, Run(reloaded).Phases.Phase);
    }

    [Fact]
    public void A_field_stop_with_engines_off_does_not_end_the_flight_and_may_change_the_payload()
    {
        double site = Landed(OnThePad()).Samples[^1].Latitude;
        bool IsSite(GeoPosition p) => Math.Abs(p.Latitude - site) < 0.01;

        SyntheticFlight Stop() => ShutDown(Landed(OnThePad()), 300);
        Assert.Equal(FlightPhase.Arrived, Run(Stop()).Phases.Phase);          // ordinary job
        Assert.Equal(FlightPhase.TaxiIn, Run(Stop(), IsSite).Phases.Phase);   // still under way

        // Two people picked up, then back in the air and to the home base.
        var flight = ShutDown(Landed(Stop().Hold(60, t => t with { AnyEngineRunning = true, PayloadKg = t.PayloadKg + 170 })));
        var session = Run(flight, IsSite);
        Assert.Equal(FlightPhase.Arrived, session.Phases.Phase);
        Assert.Empty(session.Integrity.Violations);
        Assert.Equal(2, session.Phases.Touchdowns.Count);

        // Without a field stop the changed payload stays a violation.
        var elsewhere = Landed(Landed(OnThePad()).Hold(5, t => t with { PayloadKg = t.PayloadKg + 170 }));
        Assert.Contains(Run(elsewhere).Integrity.Violations, v => v.Kind == ViolationKind.PayloadChanged);
    }
}
