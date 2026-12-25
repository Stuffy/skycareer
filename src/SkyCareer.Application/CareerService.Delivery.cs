using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.Loading;
using SkyCareer.Domain.World;
using SkyCareer.Localization;
using SkyCareer.Missions;

namespace SkyCareer.Application;

/// <summary>How a newly bought or leased aircraft gets to its hub.</summary>
public enum DeliveryMode
{
    /// <summary>The manufacturer flies it over: costs like a ferry flight, the aircraft is unavailable meanwhile.</summary>
    Delivered,
    /// <summary>It waits at the delivery airport and the player flies the delivery job(s) to the hub.</summary>
    PickUp
}

/// <summary>Where a new aircraft would come from and what having it delivered costs; null fields when no delivery is needed.</summary>
/// <param name="Hub">The hub the aircraft goes to.</param>
/// <param name="Stops">Airports of a self-flown delivery between the delivery airport and the hub (fuel stops).</param>
public sealed record DeliveryQuote(Airport? From, Airport Hub, FerryEstimate? Delivery, IReadOnlyList<Airport> Stops)
{
    public bool Needed => From is not null && Delivery is not null;
}

public sealed partial class CareerService
{
    /// <summary>The mission type of self-flown delivery jobs (content/missions/delivery.json).</summary>
    public const string DeliveryMissionType = "delivery";
    /// <summary>Game time allowed to fly a delivery to the hub.</summary>
    public static readonly TimeSpan DeliveryDeadline = TimeSpan.FromDays(14);
    /// <summary>Legs of a self-flown delivery stay within this share of the aircraft's range.</summary>
    public const double DeliveryLegRangeShare = 0.8;

    /// <summary>
    /// Where a new aircraft of <paramref name="profileId"/> comes from: the profile's delivery airport or delivery centre
    /// nearest to the hub, or nothing when it has none, none is in the airport data or it is the hub itself (the aircraft
    /// is then ready there at once).
    /// </summary>
    /// <param name="from">Where the aircraft stands instead of the profile's delivery airport (a used aircraft's seller).</param>
    /// <param name="hubIdent">The hub it goes to; null = the main hub.</param>
    public async Task<DeliveryQuote> QuoteDeliveryAsync(string profileId, string? from = null, string? hubIdent = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        string hub = hubIdent is null ? career.HomeBase : (await RequireHubAsync(db, career, hubIdent)).Ident;
        return await QuoteDeliveryAsync(db, career, Profile(profileId), hub, from);
    }

    private async Task<DeliveryQuote> QuoteDeliveryAsync(SkyCareerDb db, Career career, AircraftProfile profile, string hubIdent, string? fromIdent)
    {
        var hub = await RequireAirport(db, hubIdent);
        var from = fromIdent is not null ? await LoadAirportAsync(db, fromIdent.Trim().ToUpperInvariant()) : await DeliveryOriginAsync(db, profile, hub);
        if (from is null || from.Ident == hub.Ident) return new DeliveryQuote(null, hub, null, []);
        var probe = new FleetAircraft { ProfileId = profile.Id, Registration = "", Location = from.Ident, Ownership = Ownership.Owned };
        var estimate = CostModel.Ferry(new EconomyTables(), profile, probe, from, hub, career.GameTime);
        var stops = await DeliveryStopsAsync(db, profile, from, hub);
        return new DeliveryQuote(from, hub, estimate, stops);
    }

    /// <summary>The factory or delivery centre of the type nearest to the hub that the airport data knows.</summary>
    private static async Task<Airport?> DeliveryOriginAsync(SkyCareerDb db, AircraftProfile profile, Airport hub)
    {
        var idents = new[] { profile.DeliveryAirport }.Concat(profile.DeliveryCentres)
            .Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!.Trim().ToUpperInvariant()).Distinct().ToList();
        if (idents.Count == 0) return null;
        var rows = await db.Airports.Where(a => idents.Contains(a.Ident)).ToListAsync();
        return rows.Select(r => r.ToDomain()).OrderBy(a => a.Position.DistanceNmTo(hub.Position)).ThenBy(a => a.Ident, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// Fuel stops for flying an aircraft from <paramref name="from"/> to <paramref name="to"/> when that is beyond
    /// <see cref="DeliveryLegRangeShare"/> of its range: each hop to the medium or large airport within reach that is
    /// nearest to the destination. Empty when one leg does it; null-free but possibly short if no stop is found.
    /// </summary>
    private async Task<List<Airport>> DeliveryStopsAsync(SkyCareerDb db, AircraftProfile profile, Airport from, Airport to)
    {
        double hop = RequirementEvaluator.EstimatedRangeNm(profile) * DeliveryLegRangeShare;
        var stops = new List<Airport>();
        var at = from;
        for (int i = 0; i < 12 && at.Position.DistanceNmTo(to.Position) > hop; i++)
        {
            var next = (await AirportsWithinAsync(db, at.Position, hop, profile.MinRunwayM))
                .Where(a => a.Size is AirportSize.Medium or AirportSize.Large && !a.IsMilitary && a.Ident != at.Ident
                            && a.Position.DistanceNmTo(at.Position) <= hop && a.KnownToSim)
                .OrderBy(a => a.Position.DistanceNmTo(to.Position))
                .FirstOrDefault();
            if (next is null || next.Position.DistanceNmTo(to.Position) >= at.Position.DistanceNmTo(to.Position)) break;
            stops.Add(next);
            at = next;
        }
        return stops;
    }

    /// <summary>
    /// Brings a new aircraft to its hub (<see cref="FleetAircraft.HubIdent"/>): delivered (ferry costs, unavailable for the
    /// ferry time) or waiting at the delivery airport with accepted delivery job(s) to the hub, one per leg when fuel stops
    /// are needed.
    /// </summary>
    private async Task ArrangeDeliveryAsync(SkyCareerDb db, Career career, FleetAircraft aircraft, AircraftProfile profile, DeliveryMode mode,
        string? fromIdent = null)
    {
        var quote = await QuoteDeliveryAsync(db, career, profile, HubOf(career, aircraft), fromIdent);
        if (!quote.Needed || aircraft.Ownership == Ownership.Rented) return;
        var from = quote.From!;
        if (mode == DeliveryMode.Delivered)
        {
            var delivery = quote.Delivery!;
            Book(db, career, LedgerCategory.AircraftPurchase, -Math.Round(delivery.Total, 0),
                L.F("Delivery flight {0} {1} → {2}", aircraft.Registration, from.Ident, quote.Hub.Ident), aircraft.Id);
            aircraft.UnavailableUntil = career.GameTime.AddHours(delivery.BlockHours);
            aircraft.UnavailableReason = L.F("Delivery flight to {0}", quote.Hub.Ident);
            return;
        }

        aircraft.Location = from.Ident;
        var route = new List<Airport> { from };
        route.AddRange(quote.Stops);
        route.Add(quote.Hub);
        var package = route.Count > 2 ? Guid.NewGuid() : (Guid?)null;
        int flightNumber = 9000 + StableHash.Of(aircraft.Registration) % 900;
        for (int leg = 0; leg < route.Count - 1; leg++)
        {
            double dist = route[leg].Position.DistanceNmTo(route[leg + 1].Position);
            var fuel = FuelPlanner.Plan(profile, dist, FlightRules.Vfr, 0);
            db.Contracts.Add(new MissionContract
            {
                CareerId = career.Id, AircraftId = aircraft.Id, MissionTypeId = DeliveryMissionType,
                Origin = route[leg].Ident, Destination = route[leg + 1].Ident, DistanceNm = Math.Round(dist, 1),
                PlannedBlockFuelKg = Math.Round(fuel.Block.Kg), Payout = 0, OfferedAt = career.GameTime,
                ExpiresAt = career.GameTime + DeliveryDeadline, Deadline = career.GameTime + DeliveryDeadline,
                Status = ContractStatus.Accepted, FlightNumber = flightNumber + leg,
                PackageId = package, PackageLeg = package is null ? null : leg + 1, PackageLegs = package is null ? null : route.Count - 1,
                PackageKind = package is null ? null : nameof(Domain.Career.PackageKind.Delivery), PackageBonusShare = package is null ? null : 0
            });
        }
    }
}
