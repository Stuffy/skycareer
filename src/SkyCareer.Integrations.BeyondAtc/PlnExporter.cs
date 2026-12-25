using System.Globalization;
using System.Xml.Linq;
using SkyCareer.Domain;
using SkyCareer.Domain.World;

namespace SkyCareer.Integrations.BeyondAtc;

public enum PlanRules { Vfr, Ifr }

/// <summary>
/// A direct route: departure → waypoints → destination. An end is null when no airport the sim knows is there; the plan
/// then starts or ends at a waypoint.
/// </summary>
public sealed record PlanRoute(Airport? Departure, IReadOnlyList<GeoPosition> Waypoints, Airport? Destination, PlanRules Rules, int CruiseAltitudeFt);

/// <summary>
/// Writes an MSFS flight plan (.pln, AceXML) the way the MSFS 2024 EFB saves its own: airports only as DepartureID and
/// DestinationID, and between them user waypoints that consist of a coordinate id and a WorldPosition. BeyondATC has no
/// public API but imports .pln files, so this is how missions without a SimBrief OFP – VFR, bush, short hops – reach ATC.
/// Direct routing between the two airports; IFR routes should come from SimBrief.
/// MSFS only loads plans that start and end at airports it knows, so an airfield the sim doesn't know
/// (<see cref="Airport.KnownToSim"/>, e.g. OurAirports strips like "BR-2197") becomes a user waypoint with its coordinates
/// next to an anchor airport the sim knows: departure = anchor → strip → …, or … → strip → destination = anchor. The GPS
/// then leads to the strip; the leg beyond it is simply not flown. Without an anchor the plan starts or ends at the strip.
/// </summary>
public static class PlnExporter
{
    /// <param name="originAnchor">Airport the sim knows near an unknown origin (departure of the plan).</param>
    /// <param name="destinationAnchor">Airport the sim knows near an unknown destination (end of the plan).</param>
    /// <param name="via">Waypoints of a round trip, written as user waypoints between departure and destination.</param>
    public static XDocument Build(Airport origin, Airport destination, PlanRules rules, int? cruiseAltitudeFt = null, string? title = null,
        Airport? originAnchor = null, Airport? destinationAnchor = null, IReadOnlyList<TourWaypoint>? via = null)
    {
        var route = Route(origin, destination, rules, cruiseAltitudeFt, originAnchor, destinationAnchor, via);
        // Element names and order as in a plan saved by the EFB. Without an ID the plan starts or ends at a waypoint.
        var plan = new XElement("FlightPlan.FlightPlan",
            route.Departure is null ? null : new XElement("DepartureID", route.Departure.Ident),
            route.Destination is null ? null : new XElement("DestinationID", route.Destination.Ident),
            new XElement("Title", title ?? $"{origin.Ident} to {destination.Ident}"),
            new XElement("Descr", $"Flight from {origin.Ident} to {destination.Ident}"),
            new XElement("FPType", rules == PlanRules.Vfr ? "VFR" : "IFR"),
            new XElement("CruisingAlt", route.CruiseAltitudeFt.ToString("0.000", CultureInfo.InvariantCulture)),
            new XElement("AppVersion",
                new XElement("AppVersionMajor", "12"),
                new XElement("AppVersionMinor", "2"),
                new XElement("AppVersionBuild", "282174")),
            route.Waypoints.Select(p => new XElement("ATCWaypoint",
                new XAttribute("id", WaypointId(p)),
                new XElement("WorldPosition", Lla(p, 0)))));

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("SimBase.Document", plan));
    }

    /// <summary>The route of a job, for the file and for the EFB app (parameters as in <see cref="Build"/>).</summary>
    public static PlanRoute Route(Airport origin, Airport destination, PlanRules rules, int? cruiseAltitudeFt = null,
        Airport? originAnchor = null, Airport? destinationAnchor = null, IReadOnlyList<TourWaypoint>? via = null)
    {
        var points = new List<GeoPosition>();
        if (!origin.KnownToSim) points.Add(origin.Position);
        points.AddRange((via ?? []).Select(w => w.Position));
        if (!destination.KnownToSim) points.Add(destination.Position);
        return new PlanRoute(
            origin.KnownToSim ? origin : originAnchor is { KnownToSim: true } ? originAnchor : null,
            points,
            destination.KnownToSim ? destination : destinationAnchor is { KnownToSim: true } ? destinationAnchor : null,
            rules, cruiseAltitudeFt ?? CruiseAltitude(origin.Position, destination.Position, rules));
    }

    public static async Task<string> SaveAsync(XDocument plan, string directory, string fileName, CancellationToken ct = default)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName.EndsWith(".pln", StringComparison.OrdinalIgnoreCase) ? fileName : fileName + ".pln");
        await using var stream = File.Create(path);
        await plan.SaveAsync(stream, SaveOptions.None, ct);
        return path;
    }

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SkyCareer", "Flugplaene");

    /// <summary>
    /// Semicircular cruising levels: eastbound (true course 0–179°) odd thousands, westbound even thousands,
    /// plus 500 ft for VFR. Height grows with distance so short hops stay low.
    /// </summary>
    public static int CruiseAltitude(GeoPosition from, GeoPosition to, PlanRules rules)
    {
        double distance = from.DistanceNmTo(to);
        bool eastbound = from.InitialCourseTo(to) < 180;
        int thousands = rules == PlanRules.Vfr
            ? distance switch { < 40 => 3, < 120 => 5, _ => 7 }
            : distance switch { < 80 => 9, < 200 => 15, < 400 => 25, _ => 35 };
        if (eastbound != (thousands % 2 == 1)) thousands++;
        return thousands * 1000 + (rules == PlanRules.Vfr ? 500 : 0);
    }

    /// <summary>MSFS position format, e.g. N50° 2' 0.0000",E8° 34' 14.0000",+000364.00</summary>
    public static string Lla(GeoPosition p, double elevationFt) =>
        $"{Dms(p.Latitude, 'N', 'S')},{Dms(p.Longitude, 'E', 'W')},{elevationFt.ToString("+000000.00;-000000.00", CultureInfo.InvariantCulture)}";

    private static string Dms(double value, char positive, char negative)
    {
        double abs = Math.Abs(value);
        int deg = (int)abs;
        double minutesFull = (abs - deg) * 60;
        int min = (int)minutesFull;
        double sec = Math.Round((minutesFull - min) * 60, 4);
        if (sec >= 60) { sec = 0; min++; }
        if (min >= 60) { min = 0; deg++; }
        return $"{(value >= 0 ? positive : negative)}{deg}° {min}' {sec.ToString("0.0000", CultureInfo.InvariantCulture)}\"";
    }

    /// <summary>
    /// Id of a user waypoint as the EFB writes it: degrees and minutes, "2017S14449E" for S20° 17', E144° 49'.
    /// </summary>
    public static string WaypointId(GeoPosition p) => Id(p.Latitude, 2, 'N', 'S') + Id(p.Longitude, 3, 'E', 'W');

    private static string Id(double value, int degreeDigits, char positive, char negative)
    {
        // The same rounding as in the position, then the seconds are cut off.
        int minutes = (int)(Math.Round(Math.Abs(value) * 3600, 4) / 60);
        return (minutes / 60).ToString(CultureInfo.InvariantCulture).PadLeft(degreeDigits, '0')
            + (minutes % 60).ToString("00", CultureInfo.InvariantCulture) + (value >= 0 ? positive : negative);
    }
}
