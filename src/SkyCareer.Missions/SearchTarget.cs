using SkyCareer.Localization;

namespace SkyCareer.Missions;

public enum SearchSurface { Land, Sea }

/// <summary>
/// The search of a search-and-rescue type (generator "search"): where it takes place, how large the circle may get and what
/// the job pays depending on the result.
/// </summary>
public sealed record SearchRule
{
    public SearchSurface Surface { get; init; }
    /// <summary>Entries of the target catalogue (content/sar) this type looks for; empty = all of its surface.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];
    /// <summary>Distance the target keeps from the coast (the land map is only accurate to about 1 nm).</summary>
    public double CoastMarginNm { get; init; } = 1.5;
    /// <summary>Planned ground speed while searching.</summary>
    public double SpeedKt { get; init; } = 120;
    /// <summary>The circle never gets larger than what can be searched completely in this time.</summary>
    public double MaxSearchHours { get; init; } = 1;
    /// <summary>An aircraft with one of these tags can pick people up (helicopters, amphibians); empty = no rescue.</summary>
    public IReadOnlyList<string> RescueTags { get; init; } = [];
    public SearchPayRule Pay { get; init; } = new();
}

/// <summary>Shares of the payout, and reputation, by the result of the search.</summary>
public sealed record SearchPayRule
{
    /// <summary>Not found, but the search area was reached.</summary>
    public decimal Reached { get; init; } = 0.2m;
    /// <summary>Not found: added in proportion to the searched share of the circle.</summary>
    public decimal Coverage { get; init; } = 0.4m;
    public decimal Found { get; init; } = 1m;
    public decimal Rescued { get; init; } = 1.3m;
    public int FoundReputation { get; init; } = 2;
    public int RescuedReputation { get; init; } = 4;
}

/// <summary>Translated texts of a search target.</summary>
public sealed record SearchTargetText(string? Name = null, string? Briefing = null);

/// <summary>One thing to look for, as defined in content/sar/*.json.</summary>
public sealed record SearchTarget
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>What happened, for the job card.</summary>
    public string Briefing { get; init; } = "";
    public IReadOnlyDictionary<string, SearchTargetText> Texts { get; init; } = new Dictionary<string, SearchTargetText>();
    public SearchSurface Surface { get; init; }
    /// <summary>
    /// Objects put into the world, the most visible first. People are hard to see from the air and can't stand on water,
    /// so a target always starts with a vehicle or vessel.
    /// </summary>
    public IReadOnlyList<SearchObject> Objects { get; init; } = [];
    /// <summary>How many people are missing; null when only the object is.</summary>
    public CountRange? People { get; init; }
    public double SightingNm { get; init; }
    /// <summary>
    /// Distance the target keeps from the coast, when more than the mission type's: a trawler or a ship doesn't drift
    /// right off the beach. Null = the type's <see cref="SearchRule.CoastMarginNm"/>.
    /// </summary>
    public double? CoastMarginNm { get; init; }
    public double MinRadiusNm { get; init; }
    public double MaxRadiusNm { get; init; }
    public double Weight { get; init; } = 1;

    public string DisplayName => Texts.TryGetValue(L.Language, out var t) && !string.IsNullOrEmpty(t.Name) ? t.Name : Name;
    public string DisplayBriefing => Texts.TryGetValue(L.Language, out var t) && !string.IsNullOrEmpty(t.Briefing) ? t.Briefing : Briefing;

    /// <summary>What makes the entry unusable (for the content error list); null when it's fine.</summary>
    public string? Problem =>
        SightingNm <= 0 ? "sightingNm must be above 0"
        : MinRadiusNm <= 0 || MaxRadiusNm < MinRadiusNm ? "minRadiusNm must be above 0 and not above maxRadiusNm"
        : People is { } p && (p.Min < 0 || p.Max < p.Min) ? "people.min must not be negative or above people.max"
        : Objects.Count == 0 || Objects.Any(o => o.Titles.Count == 0) ? "every target needs objects with titles"
        : Objects[0].PerPerson ? "the first object must be a vehicle or vessel, not a person"
        : null;
}

public sealed record CountRange(int Min, int Max);

/// <summary>
/// A simulator object of a target. <see cref="Titles"/> are alternatives: one is picked at random, the others are the
/// fallback when the simulator doesn't know it.
/// </summary>
public sealed record SearchObject
{
    public IReadOnlyList<string> Titles { get; init; } = [];
    /// <summary>Placed once for every missing person instead of once.</summary>
    public bool PerPerson { get; init; }
    /// <summary>Distance from the target position in meters.</summary>
    public double DistanceM { get; init; }
}
