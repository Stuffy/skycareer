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

    /// <summary>
    /// Inserts a row into a table of an older schema: the current model has columns the old schema lacks, so rows go in by
    /// SQL. NOT NULL columns without a value get 0 (they are numbers, decimals stored as text, or dates).
    /// </summary>
    private static async Task InsertOldRowAsync(SkyCareerDb db, string table, Dictionary<string, object?> values)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        var required = new List<string>();
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info({table})";
            await using var reader = await info.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (reader.GetInt32(3) == 1 && reader.IsDBNull(4)) required.Add(reader.GetString(1));
        }
        var all = new Dictionary<string, object?>(values, StringComparer.OrdinalIgnoreCase);
        foreach (var column in required.Where(c => !all.ContainsKey(c))) all[column] = 0;
        await using var insert = connection.CreateCommand();
        insert.CommandText = $"INSERT INTO {table} ({string.Join(", ", all.Keys)}) VALUES ({string.Join(", ", all.Keys.Select((_, i) => $"$p{i}"))})";
        int n = 0;
        foreach (var value in all.Values)
        {
            var parameter = insert.CreateParameter();
            parameter.ParameterName = $"$p{n++}";
            parameter.Value = value switch { null => DBNull.Value, Guid g => g.ToString().ToUpperInvariant(), DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss"), _ => value };
            insert.Parameters.Add(parameter);
        }
        await insert.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Every_career_gets_its_home_base_as_main_hub()
    {
        var options = SkyCareerDb.Options(_dbPath);
        await using (var db = new SkyCareerDb(options))
            await db.GetService<IMigrator>().MigrateAsync("20261204171259_RestoreSimWearCondition");
        var first = new Career { Name = "A", AirlineName = "A Air", HomeBase = "EDDF", GameTime = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc) };
        var second = new Career { Name = "B", AirlineName = "B Air", HomeBase = "LOWW" };
        await using (var db = new SkyCareerDb(options))
        {
            db.Careers.AddRange(first, second);
            await db.SaveChangesAsync();
        }

        await using (var db = new SkyCareerDb(options)) await db.Database.MigrateAsync();

        await using var check = new SkyCareerDb(options);
        var hubs = await check.Hubs.OrderBy(h => h.Ident).ToListAsync();
        Assert.Equal(["EDDF", "LOWW"], hubs.Select(h => h.Ident));
        Assert.All(hubs, h => Assert.True(h.IsMain));
        Assert.Equal(first.Id, hubs[0].CareerId);
        Assert.Equal(first.GameTime, hubs[0].OpenedAt);
        Assert.NotEqual(hubs[0].Id, hubs[1].Id);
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
            await db.SaveChangesAsync();
            // The current model has Fleet and Flights columns the old schema lacks, so those rows go in by SQL.
            foreach (var a in new[] { worn, nearlyNew })
                await InsertOldRowAsync(db, "Fleet", new()
                {
                    ["Id"] = a.Id, ["CareerId"] = a.CareerId, ["ProfileId"] = a.ProfileId, ["Registration"] = a.Registration,
                    ["Ownership"] = "Owned", ["Location"] = a.Location, ["Condition"] = a.Condition, ["AcquiredAt"] = t0
                });
            foreach (var f in new[]
                     {
                         Flight(worn, 1, "MSFS wear: Tires −2 %, Engine −1 % (condition −9.5 %)."), // before the full repair
                         Flight(worn, 3, "Hard landing.\nMSFS wear: Flight controls −8 % (condition −3.5 %)."),
                         Flight(worn, 4, "Abnutzung laut MSFS: Elektrik −6 % (Zustand −2,25 %)."),
                         Flight(worn, 5, "MSFS wear: none measurable."),
                         Flight(nearlyNew, 2, "MSFS wear: Tires −10 % (condition −5 %).")
                     })
                await InsertOldRowAsync(db, "Flights", new()
                {
                    ["Id"] = f.Id, ["CareerId"] = f.CareerId, ["AircraftId"] = f.AircraftId, ["ContractId"] = f.ContractId,
                    ["MissionTypeId"] = f.MissionTypeId, ["Origin"] = f.Origin, ["Destination"] = f.Destination,
                    ["ArrivedGameTime"] = f.ArrivedGameTime, ["Notes"] = f.Notes, ["Outcome"] = "Completed"
                });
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
