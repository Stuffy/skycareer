using System.Net;
using System.Text.RegularExpressions;

namespace SkyCareer.Application.Changelog;

/// <summary>One version's section of the changelog ("## 0.6.1 – 2026-11-26" or "## Unreleased").</summary>
public sealed record ChangelogRelease(string Title, Version? Version, string? Date, IReadOnlyList<ChangelogGroup> Groups);

/// <summary>A "### Added"/"### Fixed" group with its bullet items (raw inline markdown).</summary>
public sealed record ChangelogGroup(string? Title, IReadOnlyList<string> Items);

/// <summary>
/// Reads CHANGELOG.md (Keep a Changelog style: "## version – date", "### group", "- item" with indented continuation
/// lines) and the single-version release notes Velopack carries. Pure, so the app's dialog and tests share it.
/// </summary>
public static partial class ChangelogParser
{
    public static IReadOnlyList<ChangelogRelease> Parse(string markdown)
    {
        var releases = new List<ChangelogRelease>();
        string? title = null;
        bool inRelease = false;
        var groups = new List<ChangelogGroup>();
        string? groupTitle = null;
        var items = new List<string>();
        string? item = null;

        void FlushItem()
        {
            if (item is not null) items.Add(item);
            item = null;
        }

        void FlushGroup()
        {
            FlushItem();
            if (items.Count > 0) groups.Add(new ChangelogGroup(groupTitle, items.ToArray()));
            items.Clear();
            groupTitle = null;
        }

        void FlushRelease()
        {
            FlushGroup();
            if (inRelease && groups.Count > 0)
            {
                var (version, date) = ParseHeading(title ?? "");
                releases.Add(new ChangelogRelease(title ?? "", version, date, groups.ToArray()));
            }
            groups.Clear();
        }

        bool hasHeadings = markdown.Split('\n').Any(l => l.StartsWith("## ", StringComparison.Ordinal));
        inRelease = !hasHeadings; // release notes of one version have no "##" heading

        foreach (var raw in markdown.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                FlushRelease();
                title = line[3..].Trim();
                inRelease = true;
            }
            else if (!inRelease)
            {
                // Intro text before the first version.
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                FlushGroup();
                groupTitle = line[4..].Trim();
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushItem();
                item = line[2..].Trim();
            }
            else if (line.Length == 0)
            {
                FlushItem();
            }
            else if (item is not null && char.IsWhiteSpace(raw[0]))
            {
                item += " " + line.Trim();
            }
            else
            {
                // A loose paragraph counts as an item of its own.
                FlushItem();
                item = line.Trim();
            }
        }
        FlushRelease();
        return releases;
    }

    /// <summary>Releases with a version above <paramref name="seen"/>, newest first as in the file.</summary>
    public static IReadOnlyList<ChangelogRelease> NewerThan(IEnumerable<ChangelogRelease> releases, Version seen) =>
        releases.Where(r => r.Version is { } v && Normalize(v) > Normalize(seen)).ToArray();

    /// <summary>The release of exactly this version, if the changelog has one.</summary>
    public static ChangelogRelease? Of(IEnumerable<ChangelogRelease> releases, Version version) =>
        releases.FirstOrDefault(r => r.Version is { } v && Normalize(v) == Normalize(version));

    /// <summary>
    /// HTML for one item: encoded first, then **bold**, `code` and [text](http…) links, so the markup can be rendered as is.
    /// </summary>
    public static string InlineHtml(string text)
    {
        var html = WebUtility.HtmlEncode(text);
        html = Link().Replace(html, m => $"<a href=\"{m.Groups[2].Value}\" target=\"_blank\">{m.Groups[1].Value}</a>");
        html = Bold().Replace(html, "<b>$1</b>");
        html = Code().Replace(html, "<code>$1</code>");
        return html;
    }

    /// <summary>"0.6.1 – 2026-11-26" → (0.6.1, "2026-11-26"); "Unreleased" → (null, null).</summary>
    private static (Version? Version, string? Date) ParseHeading(string heading)
    {
        var m = Heading().Match(heading);
        if (!m.Success || !Version.TryParse(m.Groups[1].Value, out var version)) return (null, null);
        var date = m.Groups[2].Success ? m.Groups[2].Value : null;
        return (version, date);
    }

    /// <summary>Treats 0.6.1 and 0.6.1.0 as equal (missing parts count as 0).</summary>
    public static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    [GeneratedRegex(@"^\[?v?(\d+\.\d+(?:\.\d+)?)\]?(?:\s*[–—-]\s*(\S+))?")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^\s)]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex Bold();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex Code();
}
