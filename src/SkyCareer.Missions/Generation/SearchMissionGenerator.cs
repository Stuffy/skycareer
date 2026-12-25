using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Loading;
using SkyCareer.Domain.World;

namespace SkyCareer.Missions.Generation;

/// <summary>
/// Search and rescue: out to a search circle, a search for a target hidden at random inside it and back to the same
/// airfield. The job's distance is the way out and back plus the track that covers the whole circle, so pay, deadline and
/// fuel plan allow for a complete search.
/// </summary>
public sealed class SearchMissionGenerator(LandMask? mask = null) : IMissionGenerator
{
    /// <summary>Targets keep away from airfields, and on land from the cities around large airports.</summary>
    public const double AirfieldMarginNm = 1.5, LargeAirportMarginNm = 8;
    /// <summary>Share of the still-air range a job may use.</summary>
    public const double MaxRangeShare = 0.8;
    private const int Attempts = 60;

    private readonly LandMask _mask = mask ?? LandMask.Default;

    public string Name => "search";

    public MissionOffer? TryGenerate(GenerationContext ctx)
    {
        var (type, aircraft, origin, airports, now, rng) = ctx;
        var rule = type.Search ?? new SearchRule();
        // The job ends where it starts, so destination criteria apply to this airfield.
        if (!ctx.Search.AcceptsDestination(origin)) return null;

        double maxTrack = Math.Min(aircraft.CruiseKtas, rule.SpeedKt) * rule.MaxSearchHours;
        double MaxRadius(SearchTarget t) => Math.Min(t.MaxRadiusNm, SearchArea.MaxRadiusNm(maxTrack, t.SightingNm));
        var targets = ctx.SearchTargets
            .Where(t => t.Surface == rule.Surface && t.Weight > 0 && (rule.Targets.Count == 0 || rule.Targets.Contains(t.Id, StringComparer.OrdinalIgnoreCase))
                        && MaxRadius(t) >= t.MinRadiusNm)
            .ToList();
        if (targets.Count == 0) return null;
        var target = Pick(targets, rng);

        double radius = target.MinRadiusNm + rng.NextDouble() * (MaxRadius(target) - target.MinRadiusNm);
        // Rounded down, so the circle stays within the limit.
        radius = Math.Max(target.MinRadiusNm, Math.Floor(radius * 2) / 2);
        double track = SearchArea.FullTrackNm(radius, target.SightingNm);
        double longest = Math.Min(RequirementEvaluator.EstimatedRangeNm(aircraft) * MaxRangeShare, LongestByFuel(type, aircraft, track));
        double maxOut = Math.Min(type.Distance.MaxNm, (longest - track) / 2);
        // Nothing may be in sight right after takeoff.
        double minOut = Math.Max(type.Distance.MinNm, radius + target.SightingNm + AirfieldMarginNm);
        if (minOut > maxOut || Place(rule, Math.Max(rule.CoastMarginNm, target.CoastMarginNm ?? 0), origin, airports, radius, minOut, maxOut, rng) is not { } place) return null;

        double length = 2 * origin.Position.DistanceNmTo(place.Center) + track;
        if (!ctx.Search.AcceptsDistance(length)) return null;
        var offer = StandardMissionGenerator.BuildLeg(ctx, origin, origin, length, now, ctx.Search, searchTrackNm: track);
        if (offer is null) return null;

        int people = target.People is { } p ? rng.Next(p.Min, p.Max + 1) : 0;
        return offer with
        {
            SearchArea = new SearchArea(target.Id, place.Center, radius, place.Target, target.SightingNm, people,
                people == 0 || !CanRescue(ctx, rule, offer, people) ? RescueMethod.None
                : aircraft.HasTag("hoist") ? RescueMethod.Hoist : RescueMethod.Landing)
        };
    }

    /// <summary>
    /// The longest job (out, search, back) whose planned fuel, search time and reserves included, fills at most
    /// <see cref="MaxTankShare"/> of the tanks.
    /// </summary>
    public static double LongestByFuel(MissionType type, AircraftProfile aircraft, double trackNm)
    {
        double limit = aircraft.MaxFuelKg * MaxTankShare, low = 0, high = RequirementEvaluator.EstimatedRangeNm(aircraft);
        if (MissionFuel.Plan(type, aircraft, trackNm, trackNm).Block.Kg > limit) return 0;
        for (int i = 0; i < 30; i++)
        {
            double mid = (low + high) / 2;
            if (MissionFuel.Plan(type, aircraft, mid, trackNm).Block.Kg <= limit) low = mid; else high = mid;
        }
        return low;
    }

    /// <summary>Share of the tanks a search job may plan to use, leaving room for the payload and the people picked up.</summary>
    public const double MaxTankShare = 0.95;

    /// <summary>A circle around a point on the right surface, and the target at random (evenly over the area) inside it.</summary>
    private (GeoPosition Center, GeoPosition Target)? Place(SearchRule rule, double coastMarginNm, Airport origin, IReadOnlyList<Airport> airports,
        double radius, double minOut, double maxOut, Random rng)
    {
        bool land = rule.Surface == SearchSurface.Land;
        for (int i = 0; i < Attempts; i++)
        {
            var center = origin.Position.Toward(rng.NextDouble() * 360, minOut + rng.NextDouble() * (maxOut - minOut));
            var target = center.Toward(rng.NextDouble() * 360, radius * Math.Sqrt(rng.NextDouble()));
            if (_mask.IsLand(center) != land || !_mask.IsAll(land, target, coastMarginNm)) continue;
            if (airports.Append(origin).Any(a => a.Position.DistanceNmTo(target) < (land && a.Size == AirportSize.Large ? LargeAirportMarginNm : AirfieldMarginNm))) continue;
            return (center, target);
        }
        return null;
    }

    /// <summary>Whether the aircraft may land or hover there and has the seats and the payload for the missing people.</summary>
    private static bool CanRescue(GenerationContext ctx, SearchRule rule, MissionOffer offer, int people)
    {
        var aircraft = ctx.Aircraft;
        int aboard = offer.Passengers.Seated + people;
        if (!rule.RescueTags.Any(aircraft.HasTag) || aboard > aircraft.PassengerSeats) return false;
        var load = LoadSheetBuilder.Build(aircraft, new PassengerCount(aboard), BaggageProfile.None, offer.Cargo, offer.PlannedLoad.Fuel, table: ctx.Masses);
        return load.IsWithinLimits;
    }

    private static SearchTarget Pick(IReadOnlyList<SearchTarget> targets, Random rng)
    {
        double roll = rng.NextDouble() * targets.Sum(t => t.Weight);
        foreach (var t in targets)
            if ((roll -= t.Weight) <= 0) return t;
        return targets[^1];
    }
}
