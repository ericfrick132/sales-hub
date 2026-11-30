using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BusquedasDesdeLaExtension : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "note",
                table: "prospect_searches",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "query",
                table: "prospect_searches",
                type: "character varying(240)",
                maxLength: 240,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source",
                table: "prospect_searches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "places");

            migrationBuilder.AddColumn<string>(
                name: "status",
                table: "prospect_searches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "done");

            migrationBuilder.AddColumn<string>(
                name: "source",
                table: "prospect_autopilots",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "extension");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "note",
                table: "prospect_searches");

            migrationBuilder.DropColumn(
                name: "query",
                table: "prospect_searches");

            migrationBuilder.DropColumn(
                name: "source",
                table: "prospect_searches");

            migrationBuilder.DropColumn(
                name: "status",
                table: "prospect_searches");

            migrationBuilder.DropColumn(
                name: "source",
                table: "prospect_autopilots");
        }
    }
}
