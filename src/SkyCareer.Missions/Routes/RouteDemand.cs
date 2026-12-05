using SkyCareer.Domain.Career;

namespace SkyCareer.Missions.Routes;

/// <summary>
/// Demand on a network route (0–1): a new route starts at <see cref="Start"/>, each flight moves it by its outcome, and
/// after <see cref="GraceDays"/> game days without service it fades by <see cref="DecayPerDay"/> a day down to
/// <see cref="Floor"/>. Never punishes beyond that: an unserved route just gets quieter.
/// </summary>
public static class RouteDemand
{
    public const double Start = 0.4;
    public const double Floor = 0.2;
    public const double GraceDays = 7;
    public const double DecayPerDay = 0.02;

    /// <summary>Demand now: the stored value, faded for the days since the route was last served (or opened).</summary>
    public static double Current(NetworkRoute route, DateTime now) => Current(route.Demand, route.LastServedAt ?? route.OpenedAt, now);

    public static double Current(double demand, DateTime since, DateTime now)
    {
        double days = (now - since).TotalDays - GraceDays;
        if (days <= 0 || demand <= Floor) return demand;
        return Math.Max(Floor, demand - days * DecayPerDay);
    }

    /// <summary>Demand after a flight with this outcome.</summary>
    public static double AfterFlight(double current, FlightOutcome outcome) => Math.Clamp(current + outcome switch
    {
        FlightOutcome.Completed => 0.08,
        FlightOutcome.Late => 0.03,
        FlightOutcome.Diverted => -0.05,
        FlightOutcome.Crashed => -0.2,
        _ => 0
    }, 0, 1);

    /// <summary>Mean seat occupancy of the route's offers: 60 % on a new, empty route up to 95 % at full demand.</summary>
    public static double LoadFactor(double demand) => 0.6 + 0.35 * Math.Clamp(demand, 0, 1);

    /// <summary>Fare level: 90 % on a route nobody knows up to 110 % at full demand.</summary>
    public static decimal PayFactor(double demand) => 0.9m + 0.2m * (decimal)Math.Clamp(demand, 0, 1);

    /// <summary>Applies a flight to the route: fades the demand to now, then moves it by the outcome and counts the leg.</summary>
    public static void Record(NetworkRoute route, FlightOutcome outcome, DateTime now)
    {
        route.Demand = AfterFlight(Current(route, now), outcome);
        route.LastServedAt = now;
        route.Flights++;
        if (outcome == FlightOutcome.Completed) route.OnTime++;
    }
}
