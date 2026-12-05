namespace SkyCareer.Domain.Career;

/// <summary>
/// A station of the airline: aircraft are based there, handling, fuel and maintenance are cheaper, and routes start
/// there. Every career has one main hub (<see cref="Career.HomeBase"/>).
/// </summary>
public sealed class Hub
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CareerId { get; set; }
    public required string Ident { get; set; }
    /// <summary>Game time the hub was opened.</summary>
    public DateTime OpenedAt { get; set; }
    public bool IsMain { get; set; }
}
