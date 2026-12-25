using System.Globalization;

namespace SkyCareer.Domain.World;

/// <summary>How an aircraft can pick people up; a hoist also allows landing.</summary>
public enum RescueMethod { None, Landing, Hoist }

/// <summary>
/// What a search-and-rescue job looks for and where: the circle the pilot is given and, somewhere inside it, the real
/// position. <see cref="Target"/> must never reach the pilot (map, EFB, flight plan) before the target was sighted.
/// Stored on the contract as text.
/// </summary>
/// <param name="TargetId">Entry of the target catalogue (content/sar).</param>
/// <param name="SightingNm">Distance from which the target counts as sighted, below <see cref="MaxAglFt"/>.</param>
/// <param name="People">People to be rescued; 0 when only the object is missing.</param>
/// <param name="Rescue">How this aircraft could pick the people up (optional, pays extra).</param>
public sealed record SearchArea(string TargetId, GeoPosition Center, double RadiusNm, GeoPosition Target, double SightingNm,
    int People = 0, RescueMethod Rescue = RescueMethod.None)
{
    public bool RescuePossible => Rescue != RescueMethod.None;

    /// <summary>
    /// Height above ground up to which the search counts: about a 45° view down at the sighting distance, in steps of
    /// 500 ft between 1,000 ft (people) and 5,000 ft (boats and ships).
    /// </summary>
    public double MaxAglFt => Math.Clamp(Math.Round(SightingNm * 6076 / 500) * 500, 1000, 5000);

    /// <summary>Length of the track that covers the whole circle, with legs two sighting distances apart.</summary>
    public double TrackNm => FullTrackNm(RadiusNm, SightingNm);

    public static double FullTrackNm(double radiusNm, double sightingNm) => Math.PI * radiusNm * radiusNm / (2 * sightingNm);

    /// <summary>The largest circle a track of <paramref name="trackNm"/> can cover.</summary>
    public static double MaxRadiusNm(double trackNm, double sightingNm) => Math.Sqrt(2 * sightingNm * trackNm / Math.PI);

    /// <summary>Position in nm east and north of the centre (flat; the circles are at most 20 nm wide).</summary>
    public (double East, double North) OffsetNm(GeoPosition p)
    {
        double dLon = p.Longitude - Center.Longitude;
        if (dLon > 180) dLon -= 360;
        else if (dLon < -180) dLon += 360;
        return (dLon * 60 * Math.Max(0.01, Math.Cos(Center.Latitude * Math.PI / 180)), (p.Latitude - Center.Latitude) * 60);
    }

    public string Serialize() => string.Join("|", TargetId, Text(Center.Latitude), Text(Center.Longitude), Text(RadiusNm),
        Text(Target.Latitude), Text(Target.Longitude), Text(SightingNm), People.ToString(CultureInfo.InvariantCulture), Rescue);

    public static SearchArea? Parse(string? text)
    {
        var f = text?.Split('|') ?? [];
        if (f.Length < 9 || !Enum.TryParse<RescueMethod>(f[8], out var rescue)
            || !int.TryParse(f[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int people)) return null;
        var n = new double[6];
        for (int i = 0; i < n.Length; i++)
            if (!double.TryParse(f[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out n[i])) return null;
        return n[2] <= 0 || n[5] <= 0 ? null
            : new SearchArea(f[0], new GeoPosition(n[0], n[1]), n[2], new GeoPosition(n[3], n[4]), n[5], people, rescue);
    }

    private static string Text(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>How far a search has come; the settlement pays by it. Stored on the contract as text for a restart without recording.</summary>
/// <param name="Reached">The aircraft flew into the search circle.</param>
/// <param name="Coverage">Share of the circle (0–1) that was searched.</param>
public sealed record SearchProgress(bool Reached = false, double Coverage = 0, bool Found = false, bool Rescued = false)
{
    public string Serialize() => string.Join("|", Reached ? 1 : 0, Coverage.ToString("0.###", CultureInfo.InvariantCulture), Found ? 1 : 0, Rescued ? 1 : 0);

    public static SearchProgress? Parse(string? text)
    {
        var f = text?.Split('|') ?? [];
        return f.Length == 4 && double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double coverage)
            ? new SearchProgress(f[0] == "1", coverage, f[2] == "1", f[3] == "1") : null;
    }
}
