using SkyCareer.Domain;
using SkyCareer.Domain.World;
using SkyCareer.Sim.Tracking;

namespace SkyCareer.Sim.Tests;

public class SearchTrackingTests
{
    private static readonly GeoPosition Home = new(50, 8), Center = Home.Toward(0, 20);

    /// <summary>A car with three people, 2 nm east of the centre of a 4 nm circle 20 nm north of the airfield.</summary>
    private static SearchArea Area(RescueMethod rescue = RescueMethod.None) => new("test", Center, 4, Center.Toward(90, 2), 0.8, 3, rescue);

    /// <summary>Flies a track of points in a straight line each, one sample per second.</summary>
    private sealed class Track
    {
        private Telemetry _t = new()
        {
            Timestamp = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero), Latitude = Home.Latitude, Longitude = Home.Longitude,
            OnGround = true, ParkingBrake = true, AnyEngineRunning = true, FuelKg = 400, PayloadKg = 100, AircraftTitle = "Airbus H145"
        };
        public List<Telemetry> Samples { get; } = [];

        public Track Hold(int seconds, Func<Telemetry, Telemetry> change)
        {
            for (int i = 0; i < seconds; i++) Samples.Add(_t = change(_t) with { Timestamp = _t.Timestamp.AddSeconds(1) });
            return this;
        }

        public Track To(GeoPosition target, double knots = 120, double aglFt = 500)
        {
            double step = knots / 3600;
            while (_t.Position.DistanceNmTo(target) is var left && left > 0.0001)
            {
                var next = left <= step ? target : _t.Position.Toward(_t.Position.InitialCourseTo(target), step);
                Hold(1, t => t with { Latitude = next.Latitude, Longitude = next.Longitude, GroundSpeedKt = knots, AltitudeAglFt = aglFt, AltitudeFt = aglFt, OnGround = false, ParkingBrake = false });
            }
            return this;
        }

        public Track Land() => Hold(40, t => t with { OnGround = true, GroundSpeedKt = 0, AltitudeAglFt = 0, AltitudeFt = 0, VerticalSpeedFpm = 0 });
        public Track ShutDown() => Land().Hold(60, t => t with { AnyEngineRunning = false, ParkingBrake = true });
        public Track Hover(int seconds, double aglFt) => Hold(seconds, t => t with { GroundSpeedKt = 2, AltitudeAglFt = aglFt, AltitudeFt = aglFt });

        public FlightSession Fly(SearchArea area, SearchProgress? earlier = null)
        {
            var session = new FlightSession();
            session.SetSearch(area, earlier);
            foreach (var t in Samples) session.Process(t);
            return session;
        }
    }

    private static Track Start() => new Track().Hold(10, t => t)
        .Hold(50, t => t with { OnGround = false, ParkingBrake = false, VerticalSpeedFpm = 600, AltitudeFt = t.AltitudeFt + 10, AltitudeAglFt = t.AltitudeAglFt + 10 });

    [Fact]
    public void The_searched_part_can_be_drawn_north_up()
    {
        var empty = Start().Fly(Area()).Search!.SearchedMap();
        Assert.Equal(SearchTracker.MapSize * SearchTracker.MapSize, empty.Length);
        Assert.DoesNotContain('1', empty);

        // One leg from south to north through the western half.
        var west = Center.Toward(270, 2);
        var search = Start().To(west.Toward(180, 5)).To(west.Toward(0, 5)).Fly(Area()).Search!;
        var map = search.SearchedMap();
        bool At(double east, double north) =>   // in radii from the centre
            map[(int)((1 - north) / 2 * SearchTracker.MapSize) * SearchTracker.MapSize + (int)((east + 1) / 2 * SearchTracker.MapSize)] == '1';
        Assert.True(At(-0.5, 0));
        Assert.True(At(-0.5, 0.7));
        Assert.True(At(-0.5, -0.7));
        Assert.False(At(0.5, 0));
        Assert.False(At(-0.9, 0));
        Assert.False(At(-0.95, 0.95));   // outside the circle
        Assert.Equal(search.Coverage, map.Count(c => c == '1') / (Math.PI / 4 * map.Length), 0.03);

        // Only the north: the first rows are the northern ones.
        var north = Center.Toward(0, 3);
        map = Start().To(north.Toward(270, 6)).To(north.Toward(90, 6)).Fly(Area()).Search!.SearchedMap();
        Assert.Contains('1', map[..(map.Length / 4)]);
        Assert.DoesNotContain('1', map[(map.Length / 2)..]);
    }

    [Fact]
    public void Nothing_is_found_without_flying_there()
    {
        var search = Start().To(Home.Toward(180, 10)).To(Home).ShutDown().Fly(Area()).Summarize().Search!;
        Assert.Equal(new SearchProgress(), search);
        Assert.Null(new FlightSession().Summarize().Search);
    }

    [Fact]
    public void The_target_is_sighted_within_range_and_below_the_height_limit()
    {
        var area = Area();
        Assert.Equal(5000, area.MaxAglFt);
        int sightings = 0;
        var session = new FlightSession();
        session.SetSearch(area);
        session.Search!.Sighted += () => sightings++;
        foreach (var t in Start().To(area.Target.Toward(270, 0.7)).To(area.Target.Toward(90, 1)).To(Home).Samples) session.Process(t);
        Assert.True(session.Search.Found);
        Assert.Equal(1, sightings);
        Assert.False(session.Search.Rescued);

        Assert.False(Start().To(area.Target.Toward(270, 1)).To(Home).Fly(area).Search!.Found);                        // passed too far away
        var high = Start().To(area.Target, aglFt: 5500).To(Home, aglFt: 5500).Fly(area).Summarize().Search!;
        Assert.Equal(new SearchProgress(Reached: true), high);                                                       // too high to see anything
        Assert.False(Start().To(Center).Hold(1, t => t with { Slew = true, Latitude = area.Target.Latitude, Longitude = area.Target.Longitude }).Fly(area).Search!.Found);
    }

    [Fact]
    public void A_search_pattern_covers_the_circle_by_the_track_flown()
    {
        // One leg straight across: a strip of 2 × 0.8 nm, a little less than 8 × 1.6 of the 50 square miles.
        var area = Area() with { Target = Center.Toward(90, 3.9) };
        double once = Start().To(Center.Toward(180, 5)).To(Center.Toward(0, 5)).Fly(area).Search!.Coverage;
        Assert.InRange(once, 0.20, 0.28);

        // North-south legs 1.5 nm apart: everything seen, and about as long as the planned track.
        var pattern = Start();
        bool north = true;
        for (double x = -3.6; x <= 3.6; x += 1.44, north = !north)
            foreach (double y in north ? new[] { -4.0, 4.0 } : [4.0, -4.0])
                pattern.To(Center.Toward(90, x).Toward(0, y));
        var search = pattern.Fly(area).Search!;
        Assert.InRange(search.Coverage, 0.97, 1);
        Assert.True(search.Found);
    }

    [Fact]
    public void Coverage_does_not_bridge_gaps_in_the_recording()
    {
        var area = Area();
        var flight = Start().To(Center.Toward(180, 5)).Hold(1, t => t with { Timestamp = t.Timestamp.AddMinutes(10), Latitude = Center.Toward(0, 5).Latitude });
        Assert.InRange(flight.Fly(area).Search!.Coverage, 0, 0.02);
    }

    [Fact]
    public void Landing_next_to_them_rescues_the_people_and_the_flight_goes_on()
    {
        var area = Area(RescueMethod.Landing);
        var beside = area.Target.Toward(45, 0.2);
        // Engines off in the field, three people aboard, and home.
        var flight = Start().To(beside).ShutDown().Hold(30, t => t with { AnyEngineRunning = true, ParkingBrake = false, PayloadKg = 355 }).To(Home).ShutDown();
        var session = flight.Fly(area);
        Assert.Equal(new SearchProgress(true, session.Search!.Coverage, true, true), session.Summarize().Search);
        Assert.Equal(FlightPhase.Arrived, session.Phases.Phase);
        Assert.Empty(session.Integrity.Violations);
        Assert.True(Home.DistanceNmTo(new GeoPosition(session.Summarize().FinalLatitude, session.Summarize().FinalLongitude)) < 0.1);

        Assert.False(flight.Fly(Area()).Search!.Rescued);                                                  // not an aircraft for a rescue
        Assert.False(Start().To(area.Target.Toward(45, 0.4)).ShutDown().Fly(area).Search!.Rescued);        // too far to walk
        Assert.False(Start().To(beside).Land().To(Home).Fly(area).Search!.Rescued);                        // gone again after 40 s
    }

    [Fact]
    public void A_hoist_rescues_from_the_hover()
    {
        var flight = Start().To(Area().Target.Toward(0, 0.05)).Hover(40, 150)
            .Hold(5, t => t with { GroundSpeedKt = 15 })          // blown off for a moment
            .Hover(30, 150).Hold(20, t => t with { PayloadKg = 355 }).To(Home).ShutDown();
        var session = flight.Fly(Area(RescueMethod.Hoist));
        Assert.True(session.Search!.Rescued);
        Assert.Empty(session.Integrity.Violations);
        Assert.False(flight.Fly(Area(RescueMethod.Landing)).Search!.Rescued);
        Assert.False(Start().To(Area().Target).Hover(90, 600).Fly(Area(RescueMethod.Hoist)).Search!.Rescued);   // too high
    }

    [Fact]
    public void Progress_before_a_restart_without_recording_counts()
    {
        var session = Start().To(Home.Toward(180, 3)).Fly(Area(), new SearchProgress(true, 0.6, true));
        Assert.Equal(new SearchProgress(true, 0.6, true), session.Summarize().Search);
    }

    [Fact]
    public void Area_and_progress_survive_the_contract_text()
    {
        var area = new SearchArea("stranded_car", new GeoPosition(50.123456, -8.5), 4.5, new GeoPosition(-0.000001, 179.9), 0.15, 2, RescueMethod.Hoist);
        Assert.Equal(area, SearchArea.Parse(area.Serialize()));
        Assert.Equal(1000, area.MaxAglFt);
        Assert.Null(SearchArea.Parse(null));
        Assert.Null(SearchArea.Parse("a|b"));
        var progress = new SearchProgress(true, 0.425, false, false);
        Assert.Equal(progress, SearchProgress.Parse(progress.Serialize()));
        Assert.Null(SearchProgress.Parse(""));
    }
}
