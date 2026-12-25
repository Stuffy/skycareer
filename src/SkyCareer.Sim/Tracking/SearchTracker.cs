using SkyCareer.Domain;
using SkyCareer.Domain.World;

namespace SkyCareer.Sim.Tracking;

/// <summary>
/// Follows a search-and-rescue flight: how much of the circle was searched, when the target came into sight and whether the
/// people were picked up. Pure and fed by telemetry, so it works the same live, in a replay and from a journal.
/// </summary>
public sealed class SearchTracker
{
    /// <summary>The aircraft stands (or hovers just above the ground) this close to the people to take them aboard.</summary>
    public const double LandingRadiusNm = 0.3;
    /// <summary>With a hoist: hovering this close above them, at most <see cref="HoistMaxAglFt"/> high.</summary>
    public const double HoistRadiusNm = 0.1, HoistMaxAglFt = 300;
    /// <summary>Shutting down this close to the target is a stop in the field, not the end of the flight.</summary>
    public const double FieldStopRadiusNm = 0.5;
    public static readonly TimeSpan RescueTime = TimeSpan.FromSeconds(60);

    private const double StoppedKt = 5, HoverKt = 10, TouchingAglFt = 15;
    /// <summary>Samples further apart than this are not connected by a line (a gap or a jump in the recording).</summary>
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
    private const double MaxStepNm = 3;

    private readonly (double X, double Y)[] _cells;
    private readonly bool[] _seen;
    private readonly double _step;
    private readonly SearchProgress _earlier;
    private int _seenCount;
    private Telemetry? _last;
    private double _rescueSeconds;

    /// <param name="earlier">Progress stored before an app restart whose samples are lost.</param>
    public SearchTracker(SearchArea area, SearchProgress? earlier = null)
    {
        Area = area;
        _earlier = earlier ?? new SearchProgress();
        (Reached, Found, Rescued) = (_earlier.Reached, _earlier.Found, _earlier.Rescued);
        // Cell centres, a quarter of the sighting distance apart: a single leg then counts by its true width.
        double step = _step = Math.Max(area.SightingNm / 4, area.RadiusNm / 90);
        int n = (int)Math.Ceiling(area.RadiusNm / step);
        _cells = (from i in Enumerable.Range(-n, 2 * n)
                  from j in Enumerable.Range(-n, 2 * n)
                  let x = (i + 0.5) * step
                  let y = (j + 0.5) * step
                  where x * x + y * y <= area.RadiusNm * area.RadiusNm
                  select (x, y)).ToArray();
        _seen = new bool[_cells.Length];
    }

    public SearchArea Area { get; private set; }

    /// <summary>Moves the target while it wasn't sighted yet (its first place was unsuitable in the sim); false afterwards.</summary>
    public bool MoveTarget(Domain.GeoPosition position)
    {
        if (Found) return false;
        Area = Area with { Target = position };
        return true;
    }

    public bool Reached { get; private set; }
    public bool Found { get; private set; }
    public bool Rescued { get; private set; }
    public DateTimeOffset? FoundAt { get; private set; }
    /// <summary>Share of the circle (0–1) that came within sighting distance.</summary>
    public double Coverage => Math.Max(_earlier.Coverage, (double)_seenCount / _cells.Length);
    /// <summary>How long the pick-up has been going on, 0–1; people climb aboard (or are winched up) for <see cref="RescueTime"/>.</summary>
    public double RescueShare => Rescued ? 1 : Math.Min(1, _rescueSeconds / RescueTime.TotalSeconds);
    public SearchProgress Progress => new(Reached, Coverage, Found, Rescued);

    public event Action? Sighted;
    public event Action? PeopleRescued;

    public void Process(Telemetry t)
    {
        var before = _last;
        _last = t;
        if (t.Slew || t.Paused) return;
        double distance = t.Position.DistanceNmTo(Area.Center);
        // Nothing of the circle is in sight further out, so most of the flight costs nothing.
        if (distance > Area.RadiusNm + Area.SightingNm + MaxStepNm)
        {
            _rescueSeconds = 0;
            return;
        }
        if (!t.OnGround && distance <= Area.RadiusNm) Reached = true;
        if (!t.OnGround && t.AltitudeAglFt <= Area.MaxAglFt) Look(before, t);
        if (Found && !Rescued && Area.RescuePossible) PickUp(before, t);
    }

    /// <summary>Marks what came into sight on the way from the last sample.</summary>
    private void Look(Telemetry? before, Telemetry t)
    {
        var to = Plane(t.Position);
        bool connected = before is { OnGround: false, Slew: false } && t.Timestamp - before.Timestamp <= MaxGap
                         && before.AltitudeAglFt <= Area.MaxAglFt && before.Position.DistanceNmTo(t.Position) <= MaxStepNm;
        var from = connected ? Plane(before!.Position) : to;
        for (int i = 0; i < _cells.Length; i++)
            if (!_seen[i] && Distance(_cells[i], from, to) <= Area.SightingNm)
            {
                _seen[i] = true;
                _seenCount++;
            }
        if (Found || Distance(Plane(Area.Target), from, to) > Area.SightingNm) return;
        Found = true;
        FoundAt = t.Timestamp;
        Sighted?.Invoke();
    }

    private void PickUp(Telemetry? before, Telemetry t)
    {
        double distance = t.Position.DistanceNmTo(Area.Target);
        if (distance > LandingRadiusNm)
        {
            _rescueSeconds = 0;
            return;
        }
        bool stopped = t.GroundSpeedKt <= StoppedKt && (t.OnGround || t.AltitudeAglFt <= TouchingAglFt);
        bool winching = Area.Rescue == RescueMethod.Hoist && distance <= HoistRadiusNm && t.GroundSpeedKt <= HoverKt && t.AltitudeAglFt <= HoistMaxAglFt;
        // A gust out of the hover only interrupts the pick-up, it doesn't start over.
        if (before is null || !stopped && !winching) return;
        _rescueSeconds += Math.Clamp((t.Timestamp - before.Timestamp).TotalSeconds, 0, 5);
        if (_rescueSeconds < RescueTime.TotalSeconds) return;
        Rescued = true;
        PeopleRescued?.Invoke();
    }

    private (double X, double Y) Plane(GeoPosition p) => Area.OffsetNm(p);

    private (int, int) Cell(double x, double y) => ((int)Math.Floor(x / _step), (int)Math.Floor(y / _step));

    /// <summary>Rows and columns of <see cref="SearchedMap"/>.</summary>
    public const int MapSize = 48;
    private (int Seen, string Text)? _map;

    /// <summary>
    /// What was searched, for drawing: <see cref="MapSize"/>² characters over the square around the circle, row by row from
    /// the northwest; 1 = searched. Coverage from before a restart without recording isn't in it.
    /// </summary>
    public string SearchedMap()
    {
        if (_map is { } known && known.Seen == _seenCount) return known.Text;
        var seen = new HashSet<(int, int)>();
        for (int i = 0; i < _cells.Length; i++)
            if (_seen[i]) seen.Add(Cell(_cells[i].X, _cells[i].Y));
        // The cell under the middle of each field: the cells may be larger or smaller than the fields.
        var text = string.Create(MapSize * MapSize, seen, (chars, s) =>
        {
            for (int i = 0; i < chars.Length; i++)
            {
                double x = ((i % MapSize + 0.5) / MapSize * 2 - 1) * Area.RadiusNm, y = (1 - (i / MapSize + 0.5) / MapSize * 2) * Area.RadiusNm;
                chars[i] = s.Contains(Cell(x, y)) ? '1' : '0';
            }
        });
        _map = (_seenCount, text);
        return text;
    }

    private static double Distance((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, length = dx * dx + dy * dy;
        double s = length == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
        return Math.Sqrt(Math.Pow(p.X - a.X - s * dx, 2) + Math.Pow(p.Y - a.Y - s * dy, 2));
    }
}
