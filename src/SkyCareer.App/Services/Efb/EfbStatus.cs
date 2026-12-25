namespace SkyCareer.App.Services.Efb;

/// <summary>
/// What the EFB page shows, as JSON for <c>/api/status</c>. Texts are already translated and formatted, so the
/// page in the sim only lays them out (efb/web/efb.js).
/// </summary>
public sealed record EfbStatus
{
    public required string AppVersion { get; init; }
    public required string Language { get; init; }
    /// <summary>Tab the pilot chose last (flight, load, data, settlement); the page opens it after a reload.</summary>
    public required string Tab { get; init; }
    public required EfbChrome Texts { get; init; }
    /// <summary>Connected to MSFS.</summary>
    public bool Connected { get; init; }
    /// <summary>"Not connected to MSFS" or "No career open" etc.; null when everything is fine.</summary>
    public string? Notice { get; init; }
    public EfbHeader? Header { get; init; }
    public EfbEvent? Event { get; init; }
    public EfbWaiting? Waiting { get; init; }
    /// <summary>Buttons that hand the job's route to MSFS; null without a job or when its OFP has the route.</summary>
    public EfbRoutePanel? Route { get; init; }
    public required IReadOnlyList<EfbTab> Tabs { get; init; }
}

/// <param name="Text">The route, e.g. "YCKN → 1506S14522E → YCKN".</param>
/// <param name="ResultId">Counts the shell's answers, so the page knows when the one to its click is in.</param>
/// <param name="NoAnswer">Shown by the page when no answer comes (an older shell is still loaded).</param>
public sealed record EfbRoutePanel(string Text, string EfbButton, string AvionicsButton, string NoAnswer, int ResultId, string? Result, string? Tone);

/// <summary>The tracked job's route for the shell (<c>/api/route</c>), which passes it to MSFS' planned route API.</summary>
public sealed record EfbRoute(string? Departure, string? Destination, bool Vfr, int CruiseAltitudeFt, IReadOnlyList<EfbRoutePoint> Points);

public sealed record EfbRoutePoint(string Name, double Lat, double Lon);

/// <summary>What the shell reports after handing the route over (<c>/api/route-result</c>).</summary>
/// <param name="Target">"efb" or "avionics".</param>
/// <param name="Kept">Coordinate waypoints in the route read back from the EFB.</param>
/// <param name="Before">The route the EFB had before, and <paramref name="After"/> the one afterwards, as JSON for the log.</param>
public sealed record EfbRouteResult(string? Target, bool Ok, int Kept, int Total, string? Method, string? Error, string? Before, string? After);

/// <summary>Fixed texts of the page (button labels, empty states).</summary>
public sealed record EfbChrome(string Title, string NoJob, string Offline, string Sending);

/// <summary>Top bar: callsign, route, phase and the departure light.</summary>
public sealed record EfbHeader(string Title, string Route, string Phase, string? Light, string? LightText, string? Subtitle);

/// <summary>An in-flight event that waits for a decision.</summary>
public sealed record EfbEvent(string Title, string Message, string Accept, string Decline, string Countdown);

/// <summary>The settlement waits for GSX; the button settles at once.</summary>
public sealed record EfbWaiting(Guid ContractId, string Text, string Button);

public sealed record EfbTab(string Id, string Title, IReadOnlyList<EfbSection> Sections);

public sealed record EfbSection(string Title, IReadOnlyList<EfbRow> Rows)
{
    /// <summary>Free text lines under the rows (remarks, passenger comments).</summary>
    public IReadOnlyList<EfbNote> Notes { get; init; } = [];
    /// <summary>A drawing above the rows (search circle); null for plain sections.</summary>
    public EfbSketch? Sketch { get; init; }
}

/// <summary>
/// The search circle as seen from above, north up. Positions are in radii of the circle from its centre (x east, y north).
/// </summary>
/// <param name="Searched">Grid of <paramref name="Size"/>² characters from the northwest corner, 1 = searched.</param>
/// <param name="Target">The target, only once it was sighted.</param>
public sealed record EfbSketch(EfbPoint Aircraft, double HeadingDeg, string Searched, int Size, EfbPoint? Target);

public sealed record EfbPoint(double X, double Y);

/// <param name="Tone">"ok", "warn", "bad" or null for neutral.</param>
public sealed record EfbRow(string Label, string Value, string? Tone = null);

/// <param name="Tone">"ok", "warn", "bad", "quote" or null for neutral.</param>
public sealed record EfbNote(string Text, string? Tone = null);
