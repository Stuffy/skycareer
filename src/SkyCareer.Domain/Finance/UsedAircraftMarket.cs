using System.Globalization;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.World;

namespace SkyCareer.Domain.Finance;

/// <summary>A used aircraft for sale: its history, where it stands and what the seller asks.</summary>
public sealed record UsedListing(string Key, string ProfileId, DateTime BuiltAt, double AirframeHours, int Cycles,
    double Condition, double HoursSinceCheck, string SellerIdent, decimal Price)
{
    public int BuiltYear => BuiltAt.Year;
}

/// <summary>
/// The used-aircraft market: a handful of listings per game week, reproducible from the career's market seed (same seed
/// and week = same listings). Prices follow <see cref="FleetEconomics.ValueAt"/> with ±10 % haggling room, so a used
/// aircraft is bought near its market value.
/// </summary>
public static class UsedAircraftMarket
{
    public const int MinListings = 6, MaxListings = 10;
    public const int MinAgeYears = 2, MaxAgeYears = 25;
    public const double MinCondition = 55, MaxCondition = 95;
    /// <summary>Sellers are medium and large airports within this distance of the home base.</summary>
    public const double SellerRadiusNm = 1_500;

    /// <summary>The game week (ISO) the listings belong to, e.g. "2026W48".</summary>
    public static string WeekOf(DateTime gameTime) =>
        $"{ISOWeek.GetYear(gameTime)}W{ISOWeek.GetWeekOfYear(gameTime):00}";

    /// <summary>
    /// This week's listings. <paramref name="sellers"/> are the candidate airports (in a stable order); a listing only
    /// stands at one its type can use. Types are weighted towards cheaper ones.
    /// </summary>
    public static IReadOnlyList<UsedListing> Listings(int seed, DateTime gameTime, IReadOnlyList<AircraftProfile> profiles, IReadOnlyList<Airport> sellers)
    {
        var buyable = profiles.Where(p => p.Economics.PurchasePriceNew > 0).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        if (buyable.Count == 0 || sellers.Count == 0) return [];
        string week = WeekOf(gameTime);
        // Ages count from the week's Monday, so the listings stay the same all week.
        var weekStart = DateTime.SpecifyKind(ISOWeek.ToDateTime(ISOWeek.GetYear(gameTime), ISOWeek.GetWeekOfYear(gameTime), DayOfWeek.Monday), DateTimeKind.Utc);
        int count = new Random(StableHash.Of(seed, "used", week)).Next(MinListings, MaxListings + 1);
        var weights = buyable.Select(p => 1.0 / Math.Sqrt((double)p.Economics.PurchasePriceNew / 1_000_000)).ToList();

        var listings = new List<UsedListing>(count);
        for (int slot = 0; slot < count; slot++)
        {
            var rng = new Random(StableHash.Of(seed, "used", week, slot));
            var profile = buyable[Pick(weights, rng.NextDouble())];
            var fitting = sellers.Where(a => a.LongestRunwayM >= profile.MinRunwayM && a.Surfaces.Any(profile.Surfaces.Contains)).ToList();
            if (fitting.Count == 0) continue;
            var seller = fitting[rng.Next(fitting.Count)];

            double age = MinAgeYears + rng.NextDouble() * (MaxAgeYears - MinAgeYears);
            double hours = Math.Round(age * FleetEconomics.UtilizationHoursPerMonth(profile) * 12 * (0.5 + rng.NextDouble() * 0.5), 1);
            int cycles = (int)(hours / (profile.CruiseKtas > 300 ? 1.6 : 1.1));
            double condition = Math.Round(MinCondition + rng.NextDouble() * (MaxCondition - MinCondition), 0);
            double sinceCheck = Math.Round(rng.NextDouble() * FleetEconomics.CheckIntervalHours(profile) * 0.9, 1);
            decimal value = FleetEconomics.ValueAt(profile, profile.Economics.PurchasePriceNew, age, condition, hours);
            decimal price = Math.Round(value * (decimal)(0.9 + rng.NextDouble() * 0.2) / 1000m, 0) * 1000m;
            price = Math.Max(price, Math.Round(profile.Economics.PurchasePriceNew * FleetEconomics.MinValueShare, 0));
            listings.Add(new UsedListing($"{week}-{slot}", profile.Id, weekStart.AddDays(-age * 365), hours, cycles, condition,
                sinceCheck, seller.Ident, price));
        }
        return listings;
    }

    private static int Pick(IReadOnlyList<double> weights, double r)
    {
        double total = weights.Sum(), at = r * total;
        for (int i = 0; i < weights.Count; i++)
        {
            at -= weights[i];
            if (at < 0) return i;
        }
        return weights.Count - 1;
    }
}
