using SkyCareer.Sim.Tracking;

namespace SkyCareer.Sim.Tests;

public class ComfortTrackingTests
{
    private static FlightSession Run(IEnumerable<Telemetry> samples)
    {
        var session = new FlightSession();
        foreach (var t in samples) session.Process(t);
        return session;
    }

    [Fact]
    public void A_standard_flight_is_comfortable()
    {
        var stats = Run(SyntheticFlight.Standard().Samples).Summarize().Comfort!;

        Assert.InRange(stats.AirborneSeconds, 1100, 1200);
        Assert.Equal(800, stats.MaxSinkFpm);
        Assert.Equal(800, stats.SustainedSinkFpm);
        Assert.Equal(800, stats.MaxClimbFpm);
        Assert.Equal(0, stats.MaxBankDeg);
        Assert.Equal(0, stats.GExcursionSeconds);
        Assert.Equal(1, stats.SustainedG, 3);
    }

    [Fact]
    public void Steep_turns_fast_descents_and_g_are_recorded_in_the_air_only()
    {
        var flight = new SyntheticFlight()
            // Banking on the ground (a taxi turn) doesn't count.
            .Hold(20, t => t with { AnyEngineRunning = true, ParkingBrake = false, GroundSpeedKt = 15, BankDeg = 45 })
            .Hold(20, t => t with { GroundSpeedKt = 60, BankDeg = 0 })
            .Hold(120, t => t with { OnGround = false, GroundSpeedKt = 110, VerticalSpeedFpm = 800 })
            .Hold(20, t => t with { VerticalSpeedFpm = 0, BankDeg = -40 })
            .Hold(2, t => t with { BankDeg = 60, GForce = 2.0 })
            .Hold(30, t => t with { BankDeg = 5, GForce = 1 })
            .Hold(10, t => t with { VerticalSpeedFpm = -3500 })
            .Hold(1, t => t with { VerticalSpeedFpm = -6000 })
            .Hold(60, t => t with { VerticalSpeedFpm = -700 });

        var stats = Run(flight.Samples).Summarize().Comfort!;

        Assert.Equal(60, stats.MaxBankDeg);
        Assert.Equal(40, stats.SustainedBankDeg);      // the 2 s at 60° are a spike, not a sustained bank
        Assert.Equal(22, stats.SteepBankSeconds);
        Assert.Equal(6000, stats.MaxSinkFpm);
        Assert.Equal(3500, stats.SustainedSinkFpm);
        Assert.Equal(11, stats.HighSinkSeconds);
        Assert.Equal(2, stats.GExcursionSeconds);
        Assert.Equal(2.0, stats.SustainedG, 3);
    }

    [Fact]
    public void Waypoints_count_when_passed_in_the_air_and_in_the_height_band()
    {
        // The synthetic flight heads north from 50° N / 8° E at 110–160 kt.
        var near = new Domain.World.TourWaypoint("Near", new Domain.GeoPosition(50.15, 8), MaxAglFt: 3000);
        var high = new Domain.World.TourWaypoint("Band", new Domain.GeoPosition(50.45, 8), MinAglFt: 100, MaxAglFt: 500);
        var away = new Domain.World.TourWaypoint("Away", new Domain.GeoPosition(50.3, 8.5));
        var samples = SyntheticFlight.Standard().Samples;

        var session = new FlightSession();
        session.SetWaypoints([near, high, away]);
        foreach (var t in samples) session.Process(t);
        Assert.Equal(["Band", "Away"], session.Summarize().MissedWaypoints);

        // Set after a journal replay, the waypoints are checked against the samples already recorded.
        var replayed = new FlightSession();
        foreach (var t in samples) replayed.Process(t);
        replayed.SetWaypoints([near, high, away]);
        Assert.Equal(["Band", "Away"], replayed.Summarize().MissedWaypoints);
        Assert.Null(new FlightSession().Summarize().MissedWaypoints);
    }

    [Fact]
    public void A_pressurized_cabin_is_rated_by_its_own_sink_rate()
    {
        // A jet climbs to FL250 with the cabin at 6000 ft, then descends at 4000 fpm while the cabin follows at 500 fpm.
        var flight = new SyntheticFlight()
            .Hold(5, t => t with { AnyEngineRunning = true, ParkingBrake = false, GroundSpeedKt = 15, CabinAltitudeFt = 0 })
            .Hold(10, t => t with { GroundSpeedKt = 120 })
            .Hold(500, t => t with { OnGround = false, GroundSpeedKt = 300, VerticalSpeedFpm = 3000 });
        double cabin = 6000;
        for (int i = 0; i < 300; i++)
        {
            cabin -= 500 / 60.0;
            double c = cabin;
            flight.Hold(1, t => t with { VerticalSpeedFpm = -4000, CabinAltitudeFt = c });
        }

        var stats = Run(flight.Samples).Summarize().Comfort!;
        Assert.True(stats.Pressurized);
        Assert.Equal(4000, stats.SustainedSinkFpm);
        Assert.Equal(500, stats.SustainedCabinSinkFpm, 0);
        Assert.Equal(0, stats.HighCabinSinkSeconds);

        // Without cabin altitude (old recordings, unpressurized types) the cabin is never pressurized.
        Assert.False(Run(SyntheticFlight.Standard().Samples).Summarize().Comfort!.Pressurized);
        // A cabin that follows the aircraft (no pressurization modelled) isn't either.
        var open = new SyntheticFlight()
            .Hold(5, t => t with { AnyEngineRunning = true, ParkingBrake = false, GroundSpeedKt = 15 })
            .Hold(10, t => t with { GroundSpeedKt = 120 })
            .Hold(400, t => t with { OnGround = false, GroundSpeedKt = 300, VerticalSpeedFpm = 3000, CabinAltitudeFt = 0 });
        var samples = open.Samples.Select(t => t with { CabinAltitudeFt = t.AltitudeFt }).ToList();
        Assert.False(Run(samples).Summarize().Comfort!.Pressurized);
    }

    [Fact]
    public void A_flight_that_never_left_the_ground_has_no_comfort_data()
    {
        var taxi = new SyntheticFlight().Hold(60, t => t with { AnyEngineRunning = true, ParkingBrake = false, GroundSpeedKt = 15 });
        Assert.Null(Run(taxi.Samples).Summarize().Comfort);
    }

    [Fact]
    public void Touchdown_notes_night_visibility_and_crosswind()
    {
        // Midsummer, 00:00 UTC at 50° N / 8° E: local solar midnight, the sun about 16° below the horizon.
        var flight = new SyntheticFlight()
            .Hold(5, t => t with { AnyEngineRunning = true, ParkingBrake = false, GroundSpeedKt = 15 })
            .Hold(10, t => t with { GroundSpeedKt = 60 })
            .Hold(120, t => t with { OnGround = false, GroundSpeedKt = 90, VerticalSpeedFpm = 500 })
            .Hold(1, t => t with
            {
                OnGround = true, VerticalSpeedFpm = 0, TouchdownVsFpm = -200, GroundSpeedKt = 65,
                HeadingTrueDeg = 360, WindDirectionDeg = 270, WindSpeedKt = 20, VisibilityM = 3000, ZuluSeconds = 0, ZuluDayOfYear = 172
            })
            .Hold(10, t => t with { GroundSpeedKt = 20 });

        var conditions = Assert.Single(Run(flight.Samples).Phases.Touchdowns).Conditions!;
        Assert.True(conditions.Night);
        Assert.Equal(3000, conditions.VisibilityM);
        Assert.Equal(20, conditions.CrosswindKt!.Value, 3);

        // Old recordings have none of this: nothing is known, nothing is paid.
        var old = Assert.Single(Run(SyntheticFlight.Standard().Samples).Phases.Touchdowns).Conditions!;
        Assert.Null(old.Night);
        Assert.Null(old.VisibilityM);
        Assert.Null(old.CrosswindKt);
    }
}
