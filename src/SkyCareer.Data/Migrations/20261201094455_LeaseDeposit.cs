using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SkyCareer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLeaseDeposit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LeaseDeposit",
                table: "Fleet",
                type: "TEXT",
                nullable: false,
                defaultValue: "0"); // decimals are stored as text; "" would not parse for existing aircraft
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LeaseDeposit",
                table: "Fleet");
        }
    }
}
