using SkyCareer.Application.Changelog;
using SkyCareer.Application.Logging;

namespace SkyCareer.App.Services;

/// <summary>The CHANGELOG.md embedded in the app, parsed once.</summary>
public sealed class ChangelogService
{
    private readonly Lazy<IReadOnlyList<ChangelogRelease>> _all = new(Load);

    public IReadOnlyList<ChangelogRelease> All => _all.Value;

    private static IReadOnlyList<ChangelogRelease> Load()
    {
        try
        {
            using var stream = typeof(ChangelogService).Assembly.GetManifestResourceStream("CHANGELOG.md");
            if (stream is null)
            {
                AppLog.Warn("Changelog", "CHANGELOG.md is not embedded");
                return [];
            }
            using var reader = new StreamReader(stream);
            return ChangelogParser.Parse(reader.ReadToEnd());
        }
        catch (Exception ex)
        {
            AppLog.Warn("Changelog", "CHANGELOG.md could not be read", ex);
            return [];
        }
    }
}
