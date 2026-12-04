using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SkyCareer.Data.Migrations
{
    /// <summary>
    /// Until 0.8.0 the sim's wear during a flight lowered the components and, a second time, the overall condition. The
    /// settlement now only wears the components; this gives every aircraft back the condition the sim's wear took since
    /// its last full repair (which set it to 100 %), read from the flights' notes ("(condition −3.56 %)" in English,
    /// "(Zustand −3,56 %)" in German), capped at 100.
    /// </summary>
    public partial class RestoreSimWearCondition : Migration
    {
        private const string English = "(condition −", German = "(Zustand −";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            string tail = $"(CASE WHEN instr(f.Notes, '{English}') > 0 " +
                          $"THEN substr(f.Notes, instr(f.Notes, '{English}') + {English.Length}) " +
                          $"ELSE substr(f.Notes, instr(f.Notes, '{German}') + {German.Length}) END)";
            string value = $"CAST(replace(substr({tail}, 1, instr({tail}, ' %)') - 1), ',', '.') AS REAL)";

            migrationBuilder.Sql($"""
                UPDATE Fleet SET Condition = min(100, Condition + coalesce((
                    SELECT sum({value})
                    FROM Flights f
                    WHERE f.AircraftId = Fleet.Id
                      AND (instr(f.Notes, '{English}') > 0 OR instr(f.Notes, '{German}') > 0)
                      AND f.ArrivedGameTime > coalesce((
                          SELECT max(l.GameTime) FROM Ledger l
                          WHERE l.AircraftId = Fleet.Id AND l.Category = 'Repair'
                            AND (l.Description LIKE 'Repair % (%' OR l.Description LIKE 'Reparatur % (%')), '')
                ), 0));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
