using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.World;
using SkyCareer.Localization;

namespace SkyCareer.Application;

// The used-aircraft market (Domain/Finance/UsedAircraftMarket): listings per game week, reproducible from the market seed.
public sealed partial class CareerService
{
    /// <summary>This game week's used aircraft, without the ones the airline already bought.</summary>
    public async Task<IReadOnlyList<UsedListing>> GetUsedMarketAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        return await UsedListingsAsync(db, career);
    }

    private async Task<List<UsedListing>> UsedListingsAsync(SkyCareerDb db, Career career)
    {
        // Without airport data there are no sellers; the fleet page still loads.
        if (await LoadAirportAsync(db, career.HomeBase) is not { } home) return [];
        var sellers = (await AirportsWithinAsync(db, home.Position, UsedAircraftMarket.SellerRadiusNm, 800))
            .Where(a => a.Size is AirportSize.Medium or AirportSize.Large && !a.IsMilitary && a.KnownToSim
                        && a.Position.DistanceNmTo(home.Position) <= UsedAircraftMarket.SellerRadiusNm)
            .OrderBy(a => a.Ident, StringComparer.Ordinal)
            .ToList();
        var bought = (await db.Fleet.Where(f => f.CareerId == career.Id && f.ListingKey != null).Select(f => f.ListingKey!).ToListAsync())
            .ToHashSet(StringComparer.Ordinal);
        return UsedAircraftMarket.Listings(MarketSeedOf(career), career.GameTime, content.Aircraft, sellers)
            .Where(l => !bought.Contains(l.Key))
            .ToList();
    }

    /// <summary>
    /// Buys a used aircraft from this week's market, in cash or financed. It stands at the seller: delivered to its
    /// hub (ferry costs) or picked up with delivery jobs, like a new aircraft from the factory.
    /// </summary>
    /// <param name="hubIdent">The hub the aircraft goes to and is based at; null = the main hub.</param>
    public async Task<FleetAircraft> BuyUsedAircraftAsync(string listingKey, FinanceTerms? finance = null, DeliveryMode delivery = DeliveryMode.Delivered,
        string? hubIdent = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var listing = (await UsedListingsAsync(db, career)).FirstOrDefault(l => l.Key == listingKey)
                      ?? throw new CareerException(L.T("This aircraft is no longer for sale."));
        var profile = Profile(listing.ProfileId);
        var hub = hubIdent is null ? null : await RequireHubAsync(db, career, hubIdent);

        var aircraft = new FleetAircraft
        {
            CareerId = career.Id,
            ProfileId = profile.Id,
            Registration = await NextRegistrationAsync(db, career),
            Ownership = Ownership.Owned,
            Location = hub?.Ident ?? career.HomeBase,
            HubIdent = hub is { IsMain: false } ? hub.Ident : null,
            AcquiredAt = career.GameTime,
            BuiltAt = listing.BuiltAt,
            ListingKey = listing.Key,
            AirframeHours = listing.AirframeHours,
            Cycles = listing.Cycles,
            Condition = listing.Condition,
            HoursSinceCheck = listing.HoursSinceCheck
        };
        await PayForAircraftAsync(db, career, aircraft, profile, listing.Price, finance,
            L.F("Purchase {0} {1} (used, built {2})", profile.Name, aircraft.Registration, listing.BuiltYear));
        db.Fleet.Add(aircraft);
        await ArrangeDeliveryAsync(db, career, aircraft, profile, delivery, listing.SellerIdent);
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return aircraft;
    }
}
