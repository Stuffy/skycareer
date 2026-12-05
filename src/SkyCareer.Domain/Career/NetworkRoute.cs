namespace SkyCareer.Domain.Career;

/// <summary>
/// A route of the airline's network: scheduled flights from a hub to a destination and back. Its demand (0–1) grows
/// with every punctual flight and fades slowly while the route isn't served; it fills the cabin and raises the fare.
/// </summary>
public sealed class NetworkRoute
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    /// <summary>The hub the route starts at (<see cref="Hub.Ident"/>).</summary>
    public required string HubIdent { get; set; }
    public required string Destination { get; set; }
    /// <summary>The scheduled mission type flown on the route (category "airline").</summary>
    public required string MissionTypeId { get; set; }
    /// <summary>Game time the route was opened.</summary>
    public DateTime OpenedAt { get; set; }
    /// <summary>Demand when last served (or opened); it fades from <see cref="LastServedAt"/> on (<c>RouteDemand.Current</c>).</summary>
    public double Demand { get; set; }
    public DateTime? LastServedAt { get; set; }
    /// <summary>Legs flown on the route (outbound and return).</summary>
    public int Flights { get; set; }
    /// <summary>Legs that arrived on time.</summary>
    public int OnTime { get; set; }
}
