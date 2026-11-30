using System.Text.Json;
using SkyCareer.Data;

namespace SkyCareer.App.Services;

/// <summary>
/// App-wide settings that don't belong to a career, stored as JSON next to the database (so SKYCAREER_DB test setups
/// get their own copy). A missing or broken file means defaults.
/// </summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _lock = new();
    private Values _values;

    public AppSettings() : this(Path.Combine(Path.GetDirectoryName(SkyCareerDb.DefaultPath)!, "appsettings.json"))
    {
    }

    public AppSettings(string path)
    {
        _path = path;
        try
        {
            _values = File.Exists(path) ? JsonSerializer.Deserialize<Values>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _values = new();
        }
    }

    /// <summary>Shows the debug menu, debug tools and developer functions (replay, free relocation).</summary>
    public bool DebugMode => _values.DebugMode;

    /// <summary>UI language ("en", "de"); null follows the Windows display language.</summary>
    public string? Language => _values.Language;

    /// <summary>Events during flights (medical emergency, change of destination, technical warning); on by default.</summary>
    public bool InFlightEvents => _values.InFlightEvents;

    public void SetInFlightEvents(bool enabled) => Update(v => v with { InFlightEvents = enabled });

    /// <summary>Port of the local server the EFB app in the sim connects to (127.0.0.1 only).</summary>
    public int EfbPort => _values.EfbPort is >= 1024 and <= 65535 ? _values.EfbPort : SkyCareer.Application.Efb.EfbPackage.DefaultPort;

    public void SetEfbPort(int port) => Update(v => v with { EfbPort = port });

    /// <summary>MSFS Community folder chosen by the user; null = found automatically from UserCfg.opt.</summary>
    public string? CommunityFolder => _values.CommunityFolder;

    public void SetCommunityFolder(string? folder) => Update(v => v with { CommunityFolder = string.IsNullOrWhiteSpace(folder) ? null : folder });

    /// <summary>App version the changelog pop-up was last shown for (or the first start was seen with); null on a fresh install or before this setting existed.</summary>
    public string? LastSeenVersion => _values.LastSeenVersion;

    public void SetLastSeenVersion(string version) => Update(v => v with { LastSeenVersion = version });

    public event Action? Changed;

    public void SetDebugMode(bool enabled) => Update(v => v with { DebugMode = enabled });

    /// <summary>Stores the UI language and applies it to the whole app (texts, number and date formats).</summary>
    public void SetLanguage(string? code)
    {
        Update(v => v with { Language = code });
        Localization.L.SetLanguage(code);
    }

    private void Update(Func<Values, Values> change)
    {
        lock (_lock)
        {
            var changed = change(_values);
            if (changed == _values) return;
            _values = changed;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_values, Json));
        }
        Changed?.Invoke();
    }

    private sealed record Values
    {
        public bool DebugMode { get; init; }
        public string? Language { get; init; }
        public bool InFlightEvents { get; init; } = true;
        public int EfbPort { get; init; } = SkyCareer.Application.Efb.EfbPackage.DefaultPort;
        public string? CommunityFolder { get; init; }
        public string? LastSeenVersion { get; init; }
    }
}
