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
    public required IReadOnlyList<EfbTab> Tabs { get; init; }
}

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
}

/// <param name="Tone">"ok", "warn", "bad" or null for neutral.</param>
public sealed record EfbRow(string Label, string Value, string? Tone = null);

/// <param name="Tone">"ok", "warn", "bad", "quote" or null for neutral.</param>
public sealed record EfbNote(string Text, string? Tone = null);
