using SkyCareer.Application.Changelog;

namespace SkyCareer.Application.Tests;

public sealed class ChangelogParserTests
{
    private const string Sample = """
        # Changelog

        Intro text that is not a release.

        ## Unreleased

        ## 0.6.1 – 2026-11-26

        ### Fixed
        - **Ice no longer counts:** MSFS adds ice
          to the weight.

        ### Changed
        - Fairer safety deduction.

        ## 0.6.0 – 2026-11-24

        ### Added
        - Jobs with several stops.

        - Recurring clients.

        ## 0.5.0 – 2026-11-20

        ### Added
        - Flight variety.
        """;

    [Fact]
    public void Parses_versions_groups_and_continuation_lines()
    {
        var releases = ChangelogParser.Parse(Sample);

        Assert.Equal(["0.6.1 – 2026-11-26", "0.6.0 – 2026-11-24", "0.5.0 – 2026-11-20"], releases.Select(r => r.Title));
        var r061 = releases[0];
        Assert.Equal(new Version(0, 6, 1), r061.Version);
        Assert.Equal("2026-11-26", r061.Date);
        Assert.Equal(["Fixed", "Changed"], r061.Groups.Select(g => g.Title));
        Assert.Equal("**Ice no longer counts:** MSFS adds ice to the weight.", r061.Groups[0].Items.Single());
        Assert.Equal(2, releases[1].Groups.Single().Items.Count);
    }

    [Fact]
    public void Keeps_unreleased_with_items_without_version()
    {
        var releases = ChangelogParser.Parse("## Unreleased\n\n### Added\n- Something\n");

        Assert.Null(releases.Single().Version);
        Assert.Equal("Unreleased", releases.Single().Title);
    }

    [Fact]
    public void Release_notes_without_heading_are_one_release()
    {
        var release = ChangelogParser.Parse("### Fixed\n- One\n- Two\n").Single();

        Assert.Null(release.Version);
        Assert.Equal(["One", "Two"], release.Groups.Single().Items);
    }

    [Fact]
    public void Newer_than_compares_versions()
    {
        var releases = ChangelogParser.Parse(Sample);

        Assert.Equal(["0.6.1", "0.6.0"], ChangelogParser.NewerThan(releases, new Version(0, 5, 0)).Select(r => r.Version!.ToString()));
        Assert.Empty(ChangelogParser.NewerThan(releases, new Version(0, 6, 1, 0)));
    }

    [Fact]
    public void Inline_html_encodes_before_formatting()
    {
        var html = ChangelogParser.InlineHtml("**Bold** <script> `code` [GitHub](https://github.com/x?a=1&b=2) [bad](javascript:alert)");

        Assert.Contains("<b>Bold</b>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("<code>code</code>", html);
        Assert.Contains("<a href=\"https://github.com/x?a=1&amp;b=2\" target=\"_blank\">GitHub</a>", html);
        Assert.DoesNotContain("href=\"javascript", html);
    }

    [Fact]
    public void After_start_shows_versions_since_the_last_seen_one()
    {
        var releases = ChangelogParser.Parse(Sample);
        var current = new Version(0, 6, 1);

        Assert.Equal(2, WhatsNew.AfterStart(releases, "0.5.0", current, existingUser: true).Count);
        Assert.Single(WhatsNew.AfterStart(releases, "0.6.0", new Version(0, 6, 1, 0), existingUser: true));
        Assert.Empty(WhatsNew.AfterStart(releases, "0.6.1", current, existingUser: true));
        // Downgrade or a newer section than the running build: nothing past the current version.
        Assert.Single(WhatsNew.AfterStart(releases, "0.5.0", new Version(0, 6, 0), existingUser: true));
    }

    [Fact]
    public void After_start_without_stored_version_only_for_existing_users()
    {
        var releases = ChangelogParser.Parse(Sample);

        Assert.Equal("0.6.1 – 2026-11-26", WhatsNew.AfterStart(releases, null, new Version(0, 6, 1), existingUser: true).Single().Title);
        Assert.Empty(WhatsNew.AfterStart(releases, null, new Version(0, 6, 1), existingUser: false));
    }

    [Fact]
    public void Shipped_changelog_parses()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyCareer.sln"))) dir = dir.Parent;
        var releases = ChangelogParser.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "CHANGELOG.md")));

        Assert.Contains(releases, r => r.Version == new Version(0, 6, 1));
        Assert.All(releases, r => Assert.All(r.Groups, g => Assert.NotEmpty(g.Items)));
    }
}
