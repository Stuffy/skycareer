using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.World;
using SkyCareer.Localization;

namespace SkyCareer.Application;

/// <summary>A hub with its airport, the aircraft based there and its routes, for the hubs page.</summary>
public sealed record HubOverview(Hub Hub, Airport Airport, IReadOnlyList<FleetAircraft> Aircraft, int Routes, int MaxRoutes);

public sealed partial class CareerService
{
    /// <summary>The career's hubs, main hub first, then by ident.</summary>
    public async Task<List<HubOverview>> GetHubsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var hubs = await HubsAsync(db, career);
        await db.SaveChangesAsync();
        var fleet = await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync();
        var routes = await RouteCountsAsync(db, career);
        var result = new List<HubOverview>();
        foreach (var hub in hubs.OrderByDescending(h => h.IsMain).ThenBy(h => h.Ident, StringComparer.Ordinal))
        {
            var airport = await LoadAirportAsync(db, hub.Ident);
            if (airport is null) continue;
            result.Add(new HubOverview(hub, airport, fleet.Where(f => HubOf(career, f) == hub.Ident).OrderBy(f => f.Registration).ToList(),
                routes.GetValueOrDefault(hub.Ident), HubEconomics.MaxRoutes(airport.Size)));
        }
        return result;
    }

    /// <summary>The airport and opening cost of a possible new hub; throws when no hub can be opened there.</summary>
    public async Task<(Airport Airport, decimal Cost)> QuoteHubAsync(string ident)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var airport = await CheckNewHubAsync(db, career, ident);
        return (airport, HubEconomics.OpeningCost(airport.Size));
    }

    /// <summary>Opens a hub at the airport and books its opening cost.</summary>
    public async Task<Hub> OpenHubAsync(string ident)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        await HubsAsync(db, career);
        var airport = await CheckNewHubAsync(db, career, ident);
        var cost = HubEconomics.OpeningCost(airport.Size);
        if (career.Cash < cost) throw new CareerException(L.F("Not enough money: {0} required.", L.Eur(cost)));
        var hub = new Hub { CareerId = career.Id, Ident = airport.Ident, OpenedAt = career.GameTime };
        db.Hubs.Add(hub);
        Book(db, career, LedgerCategory.Station, -cost, L.F("Hub opened at {0}", airport.Ident));
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return hub;
    }

    /// <summary>
    /// Closes a hub: its routes close and its aircraft are based at the main hub from now on. Nothing is refunded. The main
    /// hub only closes when <paramref name="newMainIdent"/> names another hub to succeed it; the last hub always stays.
    /// </summary>
    public async Task CloseHubAsync(string ident, string? newMainIdent = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var hubs = await HubsAsync(db, career);
        var hub = hubs.FirstOrDefault(h => h.Ident.Equals(ident.Trim(), StringComparison.OrdinalIgnoreCase))
                  ?? throw new CareerException(L.F("{0} is not a hub.", ident));
        if (hub.IsMain && newMainIdent is not null) await SetMainHubAsync(db, career, newMainIdent);
        if (hub.IsMain) throw new CareerException(L.T("The main hub can't be closed. Make another hub the main hub first."));
        // Compared in memory: the change of the main hub above isn't in the database yet.
        foreach (var aircraft in (await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync()).Where(f => f.HubIdent == hub.Ident))
            aircraft.HubIdent = null;
        await CloseRoutesOfHubAsync(db, career, hub.Ident);
        db.Hubs.Remove(hub);
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Makes a hub the main hub: new aircraft are delivered there by default from now on. Aircraft based at the old main hub stay
    /// based there.
    /// </summary>
    public async Task SetMainHubAsync(string ident)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        await SetMainHubAsync(db, career, ident);
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    private async Task SetMainHubAsync(SkyCareerDb db, Career career, string ident)
    {
        var hubs = await HubsAsync(db, career);
        var hub = hubs.FirstOrDefault(h => h.Ident.Equals(ident.Trim(), StringComparison.OrdinalIgnoreCase))
                  ?? throw new CareerException(L.F("{0} is not a hub. Open a hub there first.", ident.Trim().ToUpperInvariant()));
        if (hub.IsMain) return;
        string oldMain = career.HomeBase;
        foreach (var aircraft in await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync())
        {
            if (aircraft.HubIdent is null) aircraft.HubIdent = oldMain;
            if (aircraft.HubIdent == hub.Ident) aircraft.HubIdent = null;
        }
        foreach (var h in hubs) h.IsMain = h == hub;
        career.HomeBase = hub.Ident;
    }

    /// <summary>Bases an aircraft at one of the career's hubs.</summary>
    public async Task AssignAircraftHubAsync(Guid aircraftId, string hubIdent)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var aircraft = await RequireAircraft(db, aircraftId);
        var hub = await RequireHubAsync(db, career, hubIdent);
        aircraft.HubIdent = hub.IsMain ? null : hub.Ident;
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    private static async Task<Hub> RequireHubAsync(SkyCareerDb db, Career career, string ident) =>
        (await HubsAsync(db, career)).FirstOrDefault(h => h.Ident.Equals(ident.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new CareerException(L.F("{0} is not a hub.", ident));

    /// <summary>The hub an aircraft is based at.</summary>
    public static string HubOf(Career career, FleetAircraft aircraft) => aircraft.HubIdent ?? career.HomeBase;

    /// <summary>The idents of the career's hubs.</summary>
    public async Task<IReadOnlySet<string>> GetHubIdentsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        return await HubIdentsAsync(db, career);
    }

    /// <summary>
    /// The career's hubs; a career without any (created before hubs, or a test database) gets its home base as main hub.
    /// The caller saves.
    /// </summary>
    private static async Task<List<Hub>> HubsAsync(SkyCareerDb db, Career career)
    {
        var hubs = await db.Hubs.Where(h => h.CareerId == career.Id).ToListAsync();
        hubs.AddRange(db.Hubs.Local.Where(h => h.CareerId == career.Id && db.Entry(h).State == EntityState.Added && !hubs.Contains(h)));
        if (hubs.Count == 0)
        {
            var main = new Hub { CareerId = career.Id, Ident = career.HomeBase, OpenedAt = career.GameTime, IsMain = true };
            db.Hubs.Add(main);
            hubs.Add(main);
        }
        return hubs;
    }

    private static async Task<IReadOnlySet<string>> HubIdentsAsync(SkyCareerDb db, Career career)
    {
        var idents = (await db.Hubs.Where(h => h.CareerId == career.Id).Select(h => h.Ident).ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        idents.Add(career.HomeBase);
        return idents;
    }

    /// <summary>The hub discounts and the aircraft's station fee for a flight's costs.</summary>
    private async Task<HubTerms> HubTermsAsync(SkyCareerDb db, Career career, FleetAircraft aircraft, AircraftProfile profile)
    {
        var idents = await HubIdentsAsync(db, career);
        var hub = await LoadAirportAsync(db, HubOf(career, aircraft));
        // Rentals come with the lessor's handling at the hub but pay no station fee: they aren't based anywhere.
        decimal fee = hub is null || aircraft.Ownership == Ownership.Rented ? 0 : HubEconomics.StationFeePerBlockHour(hub.Size, profile);
        return new HubTerms(idents, fee);
    }

    private async Task<Airport> CheckNewHubAsync(SkyCareerDb db, Career career, string ident)
    {
        ident = ident.Trim().ToUpperInvariant();
        if (ident.Length == 0) throw new CareerException(L.T("Please enter an airport."));
        var airport = await LoadAirportAsync(db, ident) ?? throw new CareerException(L.F("Airport {0} is unknown.", ident));
        if (airport.IsMilitary) throw new CareerException(L.T("Military airfields can't be hubs."));
        if ((await HubIdentsAsync(db, career)).Contains(airport.Ident)) throw new CareerException(L.F("{0} is already a hub.", airport.Ident));
        return airport;
    }
}
