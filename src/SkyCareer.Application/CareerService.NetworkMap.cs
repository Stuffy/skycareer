using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.World;

namespace SkyCareer.Application;

/// <summary>
/// The part of the world a map shows: its bounds and zoom level. Longitudes may run past ±180 (Leaflet's wrapped world
/// copies); a view at least 360° wide shows every longitude.
/// </summary>
public sealed record MapView(double South, double West, double North, double East, int Zoom);

/// <summary>An airport the hubs page's map offers: a possible new hub, or a possible destination of a route from a hub.</summary>
/// <param name="Cost">Opening cost of the hub or route.</param>
/// <param name="DistanceNm">Route length from the hub; null for hub candidates.</param>
/// <param name="Flyable">A route candidate that an aircraft of the fleet can fly; always true for hub candidates.</param>
public sealed record MapAirport(string Ident, string Name, double Latitude, double Longitude, AirportSize Size, decimal Cost,
    double? DistanceNm = null, bool Flyable = true);

public sealed partial class CareerService
{
    /// <summary>Most airports one map view gets; the largest airports and cities come first.</summary>
    public const int MaxMapAirports = 1500;

    /// <summary>Medium airports appear from this zoom level on (before only large ones), so a zoomed-out map stays readable.</summary>
    public const int MapZoomMedium = 5;

    /// <summary>Small airfields, heliports and seaplane bases appear from this zoom level on.</summary>
    public const int MapZoomSmall = 7;

    /// <summary>Airports in the view that can become a hub (the same rules as <see cref="QuoteHubAsync"/>).</summary>
    public async Task<List<MapAirport>> GetHubCandidatesAsync(MapView view, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var career = await RequireCareer(db);
        var hubs = await HubIdentsAsync(db, career);
        return (await AirportsInViewAsync(db, view, _ => true, ct))
            .Where(a => !hubs.Contains(a.Ident))
            .Take(MaxMapAirports)
            .Select(a => new MapAirport(a.Ident, a.Name, a.Latitude, a.Longitude, a.Size, HubEconomics.OpeningCost(a.Size)))
            .ToList();
    }

    /// <summary>
    /// Airports in the view that a new route from the hub can serve (the same rules as <see cref="QuoteRouteAsync(string, string)"/>);
    /// empty when the hub already serves its maximum of routes.
    /// </summary>
    public async Task<List<MapAirport>> GetRouteCandidatesAsync(string hubIdent, MapView view, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var career = await RequireCareer(db);
        string key = hubIdent.Trim().ToUpperInvariant();
        if (!(await HubIdentsAsync(db, career)).Contains(key) || await LoadAirportAsync(db, key) is not { } hub) return [];
        var routes = await db.Routes.Where(r => r.CareerId == career.Id && r.HubIdent == hub.Ident).Select(r => r.Destination).ToListAsync(ct);
        if (routes.Count >= HubEconomics.MaxRoutes(hub.Size)) return [];
        var served = routes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var types = RouteTypes;
        var profiles = (await db.Fleet.Where(f => f.CareerId == career.Id).Select(f => f.ProfileId).ToListAsync(ct))
            .Distinct().Select(Profile).ToList();

        var result = new List<MapAirport>();
        foreach (var row in await AirportsInViewAsync(db, view, size => types.Any(t => t.Destinations.Allows(size)), ct))
        {
            if (row.Ident == hub.Ident || served.Contains(row.Ident)) continue;
            var dest = row.ToDomain();
            double distance = hub.Position.DistanceNmTo(dest.Position);
            var fitting = types.Where(t => t.Destinations.Allows(dest.Size) && distance >= t.Distance.MinNm && distance <= t.Distance.MaxNm).ToList();
            if (fitting.Count == 0) continue;
            bool flyable = profiles.Any(p => CanFlyRoute(p, fitting, hub, dest, distance));
            result.Add(new MapAirport(dest.Ident, dest.Name, row.Latitude, row.Longitude, dest.Size, HubEconomics.RouteOpeningCost(hub, dest),
                distance, flyable));
            if (result.Count >= MaxMapAirports) break;
        }
        return result;
    }

    /// <summary>
    /// Civil airports in the view whose size the zoom level shows and <paramref name="sizeAllowed"/> accepts, largest
    /// first, then by the population of the city they serve.
    /// </summary>
    private static async Task<List<AirportRow>> AirportsInViewAsync(SkyCareerDb db, MapView view, Func<AirportSize, bool> sizeAllowed,
        CancellationToken ct)
    {
        bool medium = view.Zoom >= MapZoomMedium && sizeAllowed(AirportSize.Medium);
        bool large = sizeAllowed(AirportSize.Large);
        bool small = view.Zoom >= MapZoomSmall;
        double south = view.South, north = view.North;
        var rows = await db.Airports
            .Where(a => a.Latitude >= south && a.Latitude <= north && !a.IsMilitary
                        && ((large && a.Size == AirportSize.Large) || (medium && a.Size == AirportSize.Medium)
                            || (small && a.Size != AirportSize.Large && a.Size != AirportSize.Medium)))
            .ToListAsync(ct);
        return rows
            .Where(a => sizeAllowed(a.Size) && InLongitudes(a.Longitude, view.West, view.East))
            .OrderByDescending(a => a.Size == AirportSize.Large).ThenByDescending(a => a.Size == AirportSize.Medium)
            .ThenByDescending(a => a.CityPopulation).ThenBy(a => a.Ident, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Whether a longitude lies between west and east, which may run past ±180 or wrap across the antimeridian.</summary>
    public static bool InLongitudes(double longitude, double west, double east)
    {
        if (east - west >= 360) return true;
        static double Wrap(double lon) => ((lon + 180) % 360 + 360) % 360 - 180;
        double w = Wrap(west), e = Wrap(east), lon = Wrap(longitude);
        return w <= e ? lon >= w && lon <= e : lon >= w || lon <= e;
    }
}
