using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SkyCareer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFleetFinancing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LoanBalance",
                table: "Fleet",
                type: "TEXT",
                nullable: false,
                defaultValue: "0");

            migrationBuilder.AddColumn<string>(
                name: "LoanInterestRate",
                table: "Fleet",
                type: "TEXT",
                nullable: false,
                defaultValue: "0");

            migrationBuilder.AddColumn<string>(
                name: "LoanPrincipalPerBlockHour",
                table: "Fleet",
                type: "TEXT",
                nullable: false,
                defaultValue: "0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LoanBalance",
                table: "Fleet");

            migrationBuilder.DropColumn(
                name: "LoanInterestRate",
                table: "Fleet");

            migrationBuilder.DropColumn(
                name: "LoanPrincipalPerBlockHour",
                table: "Fleet");
        }
    }
}
