using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using SkyCareer.Domain.Career;

namespace SkyCareer.Data;

/// <summary>
/// One SQLite database holds all careers (scoped by CareerId) plus the shared airport master data.
/// Enums are stored as strings so the file stays readable and reordering enum members can't corrupt saves.
/// </summary>
public sealed class SkyCareerDb(DbContextOptions<SkyCareerDb> options) : DbContext(options)
{
    public DbSet<Career> Careers => Set<Career>();
    public DbSet<FleetAircraft> Fleet => Set<FleetAircraft>();
    public DbSet<MissionContract> Contracts => Set<MissionContract>();
    public DbSet<FlightRecord> Flights => Set<FlightRecord>();
    public DbSet<LedgerEntry> Ledger => Set<LedgerEntry>();
    public DbSet<GsxReceiptRecord> GsxReceipts => Set<GsxReceiptRecord>();
    public DbSet<ClientStanding> ClientStandings => Set<ClientStanding>();
    public DbSet<Hub> Hubs => Set<Hub>();
    public DbSet<NetworkRoute> Routes => Set<NetworkRoute>();
    public DbSet<AirportRow> Airports => Set<AirportRow>();
    public DbSet<AirportFacilityCacheRow> AirportFacilities => Set<AirportFacilityCacheRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        b.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
        // SQLite has no decimal type; store as TEXT (exact) - sums are done in memory.
        b.Properties<decimal>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder m)
    {
        m.Entity<Career>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.AirlineName).HasMaxLength(100);
            e.Property(x => x.HomeBase).HasMaxLength(16);
            e.Property(x => x.AirlineIcao).HasMaxLength(3);
            e.Property(x => x.AirlineTelephony).HasMaxLength(30);
        });

        m.Entity<FleetAircraft>(e =>
        {
            e.HasIndex(x => x.CareerId);
            e.HasIndex(x => new { x.CareerId, x.Registration }).IsUnique();
            e.Property(x => x.HubIdent).HasMaxLength(16);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<MissionContract>(e =>
        {
            e.HasIndex(x => new { x.CareerId, x.Status });
            e.HasIndex(x => new { x.CareerId, x.MarketStream });
            e.Property(x => x.MarketStream).HasMaxLength(32);
            e.Ignore(x => x.WaypointList);
            e.Ignore(x => x.SearchArea);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<FlightRecord>(e =>
        {
            e.HasIndex(x => x.CareerId);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<LedgerEntry>(e =>
        {
            e.HasIndex(x => new { x.CareerId, x.GameTime });
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<GsxReceiptRecord>(e =>
        {
            e.HasIndex(x => new { x.CareerId, x.ReceiptId }).IsUnique();
            e.Property(x => x.ReceiptId).HasMaxLength(64);
            e.Property(x => x.Icao).HasMaxLength(16);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<ClientStanding>(e =>
        {
            e.HasIndex(x => new { x.CareerId, x.ClientId }).IsUnique();
            e.Property(x => x.ClientId).HasMaxLength(64);
            e.Property(x => x.ChainId).HasMaxLength(64);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<Hub>(e =>
        {
            e.HasIndex(x => new { x.CareerId, x.Ident }).IsUnique();
            e.Property(x => x.Ident).HasMaxLength(16);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<NetworkRoute>(e =>
        {
            e.HasIndex(x => new { x.CareerId, x.HubIdent, x.Destination }).IsUnique();
            e.Property(x => x.HubIdent).HasMaxLength(16);
            e.Property(x => x.Destination).HasMaxLength(16);
            e.Property(x => x.MissionTypeId).HasMaxLength(64);
            e.HasOne<Career>().WithMany().HasForeignKey(x => x.CareerId).OnDelete(DeleteBehavior.Cascade);
        });

        m.Entity<AirportRow>(e =>
        {
            e.HasKey(x => x.Ident);
            e.Property(x => x.Ident).HasMaxLength(16);
            e.HasIndex(x => new { x.Latitude, x.Longitude });
        });

        m.Entity<AirportFacilityCacheRow>(e =>
        {
            e.HasKey(x => x.Ident);
            e.Property(x => x.Ident).HasMaxLength(16);
        });
    }

    /// <summary>The SKYCAREER_DB environment variable points the app at another database (testing, development).</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("SKYCAREER_DB") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyCareer", "skycareer.db");

    public static DbContextOptions<SkyCareerDb> Options(string path) =>
        new DbContextOptionsBuilder<SkyCareerDb>().UseSqlite($"Data Source={path}").Options;
}

/// <summary>Used by `dotnet ef` to create migrations.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<SkyCareerDb>
{
    public SkyCareerDb CreateDbContext(string[] args) => new(SkyCareerDb.Options("design.db"));
}
