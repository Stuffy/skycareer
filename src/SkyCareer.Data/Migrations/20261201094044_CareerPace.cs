using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SkyCareer.Data.Migrations
{
    /// <inheritdoc />
    public partial class IntroduceCareerPace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Difficulty",
                table: "Careers",
                newName: "Pace");
            // Difficulty → pace: Easy had 750 000 € and 20 % lower costs, so it becomes ×2 pay; Normal and Hard are realistic.
            migrationBuilder.Sql("UPDATE Careers SET Pace = CASE Pace WHEN 'Easy' THEN 'Relaxed' ELSE 'Realistic' END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE Careers SET Pace = CASE Pace WHEN 'Relaxed' THEN 'Easy' ELSE 'Normal' END;");
            migrationBuilder.RenameColumn(
                name: "Pace",
                table: "Careers",
                newName: "Difficulty");
        }
    }
}
