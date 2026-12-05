using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.World;

namespace SkyCareer.Domain.Finance;

/// <summary>
/// What hubs cost and save: an opening fee, a station fee per block hour for every aircraft based there, and at any own
/// hub cheaper handling, fuel (contract price) and maintenance (own hangar).
/// </summary>
public static class HubEconomics
{
    public const decimal HandlingFactor = 0.70m;
    public const decimal FuelFactor = 0.90m;
    public const decimal MaintenanceCostFactor = 0.80m;
    public const double MaintenanceDowntimeFactor = 0.5;

    /// <summary>Heliports and seaplane bases are priced like small airports.</summary>
    public static AirportSize Tier(AirportSize size) => size is AirportSize.Large or AirportSize.Medium ? size : AirportSize.Small;

    /// <summary>One-off fee to open a hub (the first, main hub is free).</summary>
    public static decimal OpeningCost(AirportSize size) => Tier(size) switch
    {
        AirportSize.Large => 400_000m,
        AirportSize.Medium => 100_000m,
        _ => 25_000m
    };

    /// <summary>
    /// Station fee per block hour of an aircraft based at a hub of this size: small aircraft (MTOW below 5.7 t) pay 30 %,
    /// heavies (50 t and more) twice the base.
    /// </summary>
    public static decimal StationFeePerBlockHour(AirportSize hubSize, AircraftProfile a) => StationFeePerBlockHour(hubSize, a.MaxTakeoffKg);

    public static decimal StationFeePerBlockHour(AirportSize hubSize, double maxTakeoffKg)
    {
        decimal fee = Tier(hubSize) switch { AirportSize.Large => 100m, AirportSize.Medium => 50m, _ => 20m };
        decimal weight = maxTakeoffKg switch { < 5_700 => 0.3m, < 50_000 => 1m, _ => 2m };
        return fee * weight;
    }

    /// <summary>Most routes a hub of this size can serve.</summary>
    public static int MaxRoutes(AirportSize size) => Tier(size) switch { AirportSize.Large => 12, AirportSize.Medium => 6, _ => 3 };

    /// <summary>Opening a route: marketing and setup plus slot fees at large airports (and a smaller fee at medium destinations).</summary>
    public static decimal RouteOpeningCost(Airport hub, Airport destination)
    {
        decimal cost = 5_000m;
        if (hub.Size == AirportSize.Large) cost += 20_000m;
        if (destination.Size == AirportSize.Large) cost += 20_000m;
        else if (destination.Size == AirportSize.Medium) cost += 5_000m;
        return cost;
    }

    public static decimal MaintenanceCost(decimal cost, bool atHub) => atHub ? Math.Round(cost * MaintenanceCostFactor, 0) : cost;

    public static TimeSpan MaintenanceDowntime(TimeSpan downtime, bool atHub) => atHub ? downtime * MaintenanceDowntimeFactor : downtime;
}

/// <summary>The career's hubs as a flight's costs see them: where the discounts apply and the aircraft's station fee.</summary>
public sealed record HubTerms(IReadOnlySet<string> Idents, decimal StationFeePerBlockHour = 0)
{
    public static HubTerms None { get; } = new(new HashSet<string>());

    public bool IsHub(Airport airport) => Idents.Contains(airport.Ident);

    public decimal Handling(Airport airport, decimal amount) => IsHub(airport) ? Math.Round(amount * HubEconomics.HandlingFactor, 2) : amount;

    public decimal FuelPrice(Airport airport, decimal pricePerKg) => IsHub(airport) ? Math.Round(pricePerKg * HubEconomics.FuelFactor, 3) : pricePerKg;
}
