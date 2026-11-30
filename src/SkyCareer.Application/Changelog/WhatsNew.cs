namespace SkyCareer.Application.Changelog;

/// <summary>Decides which changelog sections the app shows by itself on the first start after an update.</summary>
public static class WhatsNew
{
    /// <param name="lastSeen">Version stored at the last start; null before this feature existed or on a fresh install.</param>
    /// <param name="existingUser">Careers exist already: a null <paramref name="lastSeen"/> then means an update.</param>
    public static IReadOnlyList<ChangelogRelease> AfterStart(IReadOnlyList<ChangelogRelease> releases, string? lastSeen,
        Version current, bool existingUser)
    {
        if (lastSeen is null)
            return existingUser && ChangelogParser.Of(releases, current) is { } release ? [release] : [];
        if (!Version.TryParse(lastSeen, out var seen)) return [];
        if (ChangelogParser.Normalize(seen) >= ChangelogParser.Normalize(current)) return [];
        // Sections above the current version (an "Unreleased" heading has none) belong to later builds.
        return ChangelogParser.NewerThan(releases, seen)
            .Where(r => ChangelogParser.Normalize(r.Version!) <= ChangelogParser.Normalize(current))
            .ToArray();
    }
}
