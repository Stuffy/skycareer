using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SkyCareer.Data;
using SkyCareer.Domain.Career;

namespace SkyCareer.Application.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"skycareer-migration-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    [Fact]
    public async Task Condition_taken_by_sim_wear_since_the_last_full_repair_is_given_back()
    {
        var options = SkyCareerDb.Options(_dbPath);
        await using (var db = new SkyCareerDb(options))
            await db.GetService<IMigrator>().MigrateAsync("20261201095203_UsedAircraft");

        var career = new Career { Name = "Test", AirlineName = "Test Air", HomeBase = "EDDF" };
        var worn = new FleetAircraft { CareerId = career.Id, ProfileId = "c208b", Registration = "D-TEST", Location = "EDDF", Condition = 80 };
        var nearlyNew = new FleetAircraft { CareerId = career.Id, ProfileId = "c172", Registration = "D-TESU", Location = "EDDF", Condition = 97 };
        var t0 = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        FlightRecord Flight(FleetAircraft a, int hours, string notes) => new()
        {
            CareerId = career.Id, AircraftId = a.Id, ContractId = Guid.NewGuid(), MissionTypeId = "pax", Origin = "EDDF",
            Destination = "EDDM", ArrivedGameTime = t0.AddHours(hours), Notes = notes
        };
        await using (var db = new SkyCareerDb(options))
        {
            db.Careers.Add(career);
            db.Fleet.AddRange(worn, nearlyNew);
            db.Flights.AddRange(
                Flight(worn, 1, "MSFS wear: Tires −2 %, Engine −1 % (condition −9.5 %)."), // before the full repair
                Flight(worn, 3, "Hard landing.\nMSFS wear: Flight controls −8 % (condition −3.5 %)."),
                Flight(worn, 4, "Abnutzung laut MSFS: Elektrik −6 % (Zustand −2,25 %)."),
                Flight(worn, 5, "MSFS wear: none measurable."),
                Flight(nearlyNew, 2, "MSFS wear: Tires −10 % (condition −5 %)."));
            db.Ledger.AddRange(
                new LedgerEntry { CareerId = career.Id, AircraftId = worn.Id, GameTime = t0.AddHours(2), Category = LedgerCategory.Repair, Amount = -1000, Description = "Repair D-TEST (88% → 100%)" },
                new LedgerEntry { CareerId = career.Id, AircraftId = worn.Id, GameTime = t0.AddHours(4.5), Category = LedgerCategory.Repair, Amount = -100, Description = "Repair D-TEST: Tires 90% → 100%" });
            await db.SaveChangesAsync();
        }

        await using (var db = new SkyCareerDb(options)) await db.Database.MigrateAsync();

        await using (var check = new SkyCareerDb(options))
        {
            Assert.Equal(80 + 3.5 + 2.25, (await check.Fleet.SingleAsync(a => a.Id == worn.Id)).Condition, 3);
            Assert.Equal(100, (await check.Fleet.SingleAsync(a => a.Id == nearlyNew.Id)).Condition, 3);
        }
    }
}
