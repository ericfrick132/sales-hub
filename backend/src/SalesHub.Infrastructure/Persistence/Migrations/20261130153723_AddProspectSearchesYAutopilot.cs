using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProspectSearchesYAutopilot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "prospect_autopilots",
                columns: table => new
                {
                    product_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    daily_searches = table.Column<int>(type: "integer", nullable: false),
                    per_query = table.Column<int>(type: "integer", nullable: false),
                    reserve_days = table.Column<int>(type: "integer", nullable: false),
                    min_fit = table.Column<int>(type: "integer", nullable: false),
                    skip_other_apps = table.Column<bool>(type: "boolean", nullable: false),
                    zones = table.Column<List<string>>(type: "text[]", nullable: false),
                    from_hour = table.Column<int>(type: "integer", nullable: false),
                    to_hour = table.Column<int>(type: "integer", nullable: false),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_prospect_autopilots", x => x.product_key);
                });

            migrationBuilder.CreateTable(
                name: "prospect_searches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    arca_code = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: true),
                    rubro_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    zone_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    term = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    per_query = table.Column<int>(type: "integer", nullable: false),
                    found = table.Column<int>(type: "integer", nullable: false),
                    created = table.Column<int>(type: "integer", nullable: false),
                    duplicates = table.Column<int>(type: "integer", nullable: false),
                    discarded = table.Column<int>(type: "integer", nullable: false),
                    auto = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_prospect_searches", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_prospect_searches_product_key_arca_code",
                table: "prospect_searches",
                columns: new[] { "product_key", "arca_code" });

            migrationBuilder.CreateIndex(
                name: "ix_prospect_searches_product_key_created_at",
                table: "prospect_searches",
                columns: new[] { "product_key", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "prospect_autopilots");

            migrationBuilder.DropTable(
                name: "prospect_searches");
        }
    }
}
