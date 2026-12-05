using SkyCareer.Domain.Career;
using SkyCareer.Missions.Routes;

namespace SkyCareer.Missions.Tests;

public sealed class RouteDemandTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Demand_holds_for_a_week_then_fades_to_the_floor()
    {
        Assert.Equal(0.6, RouteDemand.Current(0.6, T0, T0.AddDays(7)), 6);
        Assert.Equal(0.6 - 3 * RouteDemand.DecayPerDay, RouteDemand.Current(0.6, T0, T0.AddDays(10)), 6);
        Assert.Equal(RouteDemand.Floor, RouteDemand.Current(0.6, T0, T0.AddDays(100)), 6);
        Assert.Equal(0.1, RouteDemand.Current(0.1, T0, T0.AddDays(100)), 6);   // below the floor nothing fades
    }

    [Fact]
    public void Flights_move_the_demand_by_their_outcome()
    {
        Assert.Equal(0.48, RouteDemand.AfterFlight(0.4, FlightOutcome.Completed), 6);
        Assert.Equal(0.43, RouteDemand.AfterFlight(0.4, FlightOutcome.Late), 6);
        Assert.Equal(0.35, RouteDemand.AfterFlight(0.4, FlightOutcome.Diverted), 6);
        Assert.Equal(1, RouteDemand.AfterFlight(0.98, FlightOutcome.Completed), 6);
        Assert.Equal(0, RouteDemand.AfterFlight(0.1, FlightOutcome.Crashed), 6);
    }

    [Fact]
    public void Recording_a_flight_fades_first_and_counts_the_leg()
    {
        var route = new NetworkRoute { HubIdent = "EDDF", Destination = "EDDM", MissionTypeId = "scheduled_regional", OpenedAt = T0, Demand = 0.6 };
        RouteDemand.Record(route, FlightOutcome.Completed, T0.AddDays(12));   // faded by 5 days × 0.02 first
        Assert.Equal(0.58, route.Demand, 6);
        Assert.Equal((1, 1, T0.AddDays(12)), (route.Flights, route.OnTime, route.LastServedAt!.Value));
        RouteDemand.Record(route, FlightOutcome.Late, T0.AddDays(13));
        Assert.Equal((2, 1), (route.Flights, route.OnTime));
    }

    [Fact]
    public void Demand_fills_the_cabin_and_raises_the_fare()
    {
        Assert.Equal(0.6, RouteDemand.LoadFactor(0), 6);
        Assert.Equal(0.95, RouteDemand.LoadFactor(1), 6);
        Assert.Equal(0.9m, RouteDemand.PayFactor(0));
        Assert.Equal(1.1m, RouteDemand.PayFactor(1));
    }
}
