using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.Loading;
using SkyCareer.Domain.World;
using SkyCareer.Localization;
using SkyCareer.Missions;
using SkyCareer.Missions.Generation;
using SkyCareer.Missions.Routes;

namespace SkyCareer.Application;

/// <summary>A network route with its current demand and what it has earned, for the hubs page.</summary>
public sealed record RouteOverview(NetworkRoute Route, Airport Destination, MissionType? Type, double DistanceNm, double Demand,
    double? OnTimeShare, decimal Revenue, decimal Costs);

/// <summary>What opening a route would cost and who could fly it.</summary>
public sealed record RouteQuote(Airport Hub, Airport Destination, double DistanceNm, decimal Cost, IReadOnlyList<MissionType> Types,
    IReadOnlyList<FleetAircraft> Aircraft);

public sealed partial class CareerService
{
    /// <summary>Route offers stay on the market this long; the next search at the hub makes them again.</summary>
    public static readonly TimeSpan RouteOfferValidity = TimeSpan.FromDays(3);

    /// <summary>The scheduled mission types a route can be flown as (category "airline").</summary>
    public IReadOnlyList<MissionType> RouteTypes => content.MissionTypes.Where(t => t.Category == "airline").ToList();

    /// <summary>The career's routes, by hub and destination.</summary>
    public async Task<List<RouteOverview>> GetRoutesAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var routes = await db.Routes.Where(r => r.CareerId == career.Id).ToListAsync();
        var flights = await db.Flights.Where(f => f.CareerId == career.Id && f.RouteId != null).ToListAsync();
        var result = new List<RouteOverview>();
        foreach (var route in routes.OrderBy(r => r.HubIdent, StringComparer.Ordinal).ThenBy(r => r.Destination, StringComparer.Ordinal))
        {
            var hub = await LoadAirportAsync(db, route.HubIdent);
            var destination = await LoadAirportAsync(db, route.Destination);
            if (hub is null || destination is null) continue;
            var flown = flights.Where(f => f.RouteId == route.Id).ToList();
            result.Add(new RouteOverview(route, destination, content.MissionTypes.FirstOrDefault(t => t.Id == route.MissionTypeId),
                hub.Position.DistanceNmTo(destination.Position), RouteDemand.Current(route, career.GameTime),
                route.Flights == 0 ? null : route.OnTime / (double)route.Flights, flown.Sum(f => f.Revenue), flown.Sum(f => f.Costs)));
        }
        return result;
    }

    /// <summary>Cost, distance, fitting mission types and aircraft of a possible route; throws when it can't be opened.</summary>
    public async Task<RouteQuote> QuoteRouteAsync(string hubIdent, string destination)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        return await QuoteRouteAsync(db, career, hubIdent, destination);
    }

    /// <summary>Opens a route from a hub, flown as the given scheduled mission type, and books its opening cost.</summary>
    public async Task<NetworkRoute> OpenRouteAsync(string hubIdent, string destination, string missionTypeId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var quote = await QuoteRouteAsync(db, career, hubIdent, destination);
        var type = quote.Types.FirstOrDefault(t => t.Id == missionTypeId)
                   ?? throw new CareerException(L.T("This kind of scheduled flight doesn't fit the route."));
        if (career.Cash < quote.Cost) throw new CareerException(L.F("Not enough money: {0} required.", L.Eur(quote.Cost)));
        var route = new NetworkRoute
        {
            CareerId = career.Id, HubIdent = quote.Hub.Ident, Destination = quote.Destination.Ident, MissionTypeId = type.Id,
            OpenedAt = career.GameTime, Demand = RouteDemand.Start
        };
        db.Routes.Add(route);
        Book(db, career, LedgerCategory.Station, -quote.Cost, L.F("Route {0}–{1} opened", route.HubIdent, route.Destination));
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return route;
    }

    /// <summary>Closes a route: its open offers go, accepted jobs are still flown (without changing the route).</summary>
    public async Task CloseRouteAsync(Guid routeId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var route = await db.Routes.FirstOrDefaultAsync(r => r.Id == routeId && r.CareerId == career.Id)
                    ?? throw new CareerException(L.T("Route not found."));
        await CloseRoutesAsync(db, [route]);
        await db.SaveChangesAsync();
        Changed?.Invoke();
    }

    private async Task<RouteQuote> QuoteRouteAsync(SkyCareerDb db, Career career, string hubIdent, string destination)
    {
        string hubKey = hubIdent.Trim().ToUpperInvariant(), destKey = destination.Trim().ToUpperInvariant();
        if (destKey.Length == 0) throw new CareerException(L.T("Please enter an airport."));
        if (!(await HubIdentsAsync(db, career)).Contains(hubKey)) throw new CareerException(L.F("{0} is not a hub.", hubKey));
        var hub = await RequireAirport(db, hubKey);
        var dest = await LoadAirportAsync(db, destKey) ?? throw new CareerException(L.F("Airport {0} is unknown.", destKey));
        if (dest.Ident == hub.Ident) throw new CareerException(L.T("A route needs a destination other than its hub."));
        if (dest.IsMilitary) throw new CareerException(L.T("Military airfields can't be served by scheduled flights."));
        var routes = await db.Routes.Where(r => r.CareerId == career.Id && r.HubIdent == hub.Ident).ToListAsync();
        if (routes.Any(r => r.Destination == dest.Ident)) throw new CareerException(L.F("The route {0}–{1} already exists.", hub.Ident, dest.Ident));
        int max = HubEconomics.MaxRoutes(hub.Size);
        if (routes.Count >= max) throw new CareerException(L.F("The hub {0} already serves {1} routes, its maximum.", hub.Ident, max));

        double distance = hub.Position.DistanceNmTo(dest.Position);
        var types = RouteTypes.Where(t => t.Destinations.Allows(dest.Size) && distance >= t.Distance.MinNm && distance <= t.Distance.MaxNm).ToList();
        if (types.Count == 0) throw new CareerException(L.F("No scheduled flight fits a {0:N0} nm route to {1}.", distance, dest.Ident));
        var fleet = await db.Fleet.Where(f => f.CareerId == career.Id).ToListAsync();
        var aircraft = fleet.Where(f => CanFlyRoute(Profile(f.ProfileId), types, hub, dest, distance)).OrderBy(f => f.Registration).ToList();
        return new RouteQuote(hub, dest, distance, HubEconomics.RouteOpeningCost(hub, dest), types, aircraft);
    }

    private static bool CanFlyRoute(Domain.Aircraft.AircraftProfile profile, IEnumerable<MissionType> types, Airport hub, Airport dest, double distance) =>
        types.Any(t => RequirementEvaluator.Evaluate(t, profile).Eligible)
        && distance <= RequirementEvaluator.EstimatedRangeNm(profile) * 0.9
        && StandardMissionGenerator.IsUsable(dest, profile) && StandardMissionGenerator.IsUsable(hub, profile);

    /// <summary>Routes per hub ident.</summary>
    private static async Task<Dictionary<string, int>> RouteCountsAsync(SkyCareerDb db, Career career) =>
        (await db.Routes.Where(r => r.CareerId == career.Id).Select(r => r.HubIdent).ToListAsync())
        .GroupBy(h => h, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

    private static async Task CloseRoutesOfHubAsync(SkyCareerDb db, Career career, string hubIdent) =>
        await CloseRoutesAsync(db, await db.Routes.Where(r => r.CareerId == career.Id && r.HubIdent == hubIdent).ToListAsync());

    private static async Task CloseRoutesAsync(SkyCareerDb db, IReadOnlyCollection<NetworkRoute> routes)
    {
        var ids = routes.Select(r => (Guid?)r.Id).ToList();
        db.Contracts.RemoveRange(await db.Contracts.Where(c => ids.Contains(c.RouteId) && c.Status == ContractStatus.Offered).ToListAsync());
        db.Routes.RemoveRange(routes);
    }

    /// <summary>
    /// Keeps one scheduled round trip per route on the market for every aircraft at the route's hub that can fly it. Pay
    /// and cabin follow the route's demand; the offer is reproducible per route, game day and aircraft.
    /// </summary>
    private async Task<int> EnsureRouteOffersAsync(SkyCareerDb db, Career career, List<FleetAircraft> fleet, List<MissionContract> offers,
        CancellationToken ct)
    {
        var routes = await db.Routes.Where(r => r.CareerId == career.Id).ToListAsync(ct);
        if (routes.Count == 0) return 0;
        int created = 0;
        int demandSeed = MarketSeedOf(career);
        string day = career.GameTime.ToString("d-M-yyyy", CultureInfo.InvariantCulture);
        foreach (var route in routes)
        {
            if (content.MissionTypes.FirstOrDefault(t => t.Id == route.MissionTypeId) is not { } type) continue;
            if (await LoadAirportAsync(db, route.HubIdent) is not { } hub || await LoadAirportAsync(db, route.Destination) is not { } dest) continue;
            double distance = hub.Position.DistanceNmTo(dest.Position);
            double demand = RouteDemand.Current(route, career.GameTime);
            foreach (var aircraft in fleet.Where(f => f.IsAvailable(career.GameTime) && f.Location.Equals(route.HubIdent, StringComparison.OrdinalIgnoreCase)))
            {
                if (offers.Any(o => o.RouteId == route.Id && o.AircraftId == aircraft.Id && o.Status == ContractStatus.Offered)) continue;
                var profile = Profile(aircraft.ProfileId);
                if (!CanFlyRoute(profile, [type], hub, dest, distance)) continue;
                // The route fixes the destination and always comes as a round trip; demand sets the cabin and the fare.
                var routeType = type with
                {
                    Distance = new DistanceRule(1, Math.Max(type.Distance.MaxNm, distance + 1)),
                    Passengers = type.Passengers is { } pax ? pax with { LoadFactor = RouteDemand.LoadFactor(demand) } : null,
                    ReturnFlight = new ReturnRule(1, type.ReturnFlight?.Bonus ?? 0.1m),
                    MultiStop = null
                };
                var draw = new Random(StableHash.Of(demandSeed, "route", route.Id, day, aircraft.Registration));
                MissionOffer? offer = null;
                for (int attempt = 0; attempt < 10 && offer is null; attempt++)
                    offer = generators.Get(type).TryGenerate(new GenerationContext(routeType, profile, hub, [dest], career.GameTime, draw)
                    {
                        Masses = PassengerMassTable.ForCareer(career.PassengerWeightKg, career.BagWeightKg), VaryBaggage = career.SimBriefDetailedLoad,
                        Reputation = career.Reputation, PayFactor = CareerPaces.PayFactor(career.Pace) * RouteDemand.PayFactor(demand),
                        Demand = a => DemandEvents.At(demandSeed, career.GameTime, a)
                    });
                if (offer is null) continue;
                var contract = ToContract(offer, career, aircraft);
                contract.FlightNumber = NewFlightNumber(career, type, offer, draw);
                db.Contracts.Add(contract);
                offers.Add(contract);
                var legs = offer.FollowUps.Count > 0 ? AddFollowUps(db, contract, offer, career, aircraft) : [];
                offers.AddRange(legs);
                foreach (var leg in legs.Prepend(contract))
                {
                    leg.RouteId = route.Id;
                    leg.ExpiresAt = career.GameTime + RouteOfferValidity;
                }
                created++;
            }
        }
        return created;
    }

    /// <summary>After a scheduled flight on a route: its demand moves with the outcome.</summary>
    private static async Task RecordRouteFlightAsync(SkyCareerDb db, MissionContract c, FlightOutcome outcome, DateTime now)
    {
        if (c.RouteId is not { } id || await db.Routes.FindAsync(id) is not { } route) return;
        RouteDemand.Record(route, outcome, now);
    }
}
