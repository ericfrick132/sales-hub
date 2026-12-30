using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class VisitasGrabadas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "web_sessions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    site = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    visitor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    visit_number = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    entry_path = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    last_path = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    paths = table.Column<List<string>>(type: "text[]", nullable: false),
                    referrer = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    source = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    medium = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    campaign = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ad_id = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    click_id = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    click_id_type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    device = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    viewport_w = table.Column<int>(type: "integer", nullable: false),
                    viewport_h = table.Column<int>(type: "integer", nullable: false),
                    user_agent = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    language = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    time_zone = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    is_bot = table.Column<bool>(type: "boolean", nullable: false),
                    visible_ms = table.Column<long>(type: "bigint", nullable: false),
                    max_scroll = table.Column<int>(type: "integer", nullable: false),
                    clicks = table.Column<int>(type: "integer", nullable: false),
                    step = table.Column<int>(type: "integer", nullable: false),
                    last_field = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    filled_fields = table.Column<List<string>>(type: "text[]", nullable: false),
                    form_errors = table.Column<int>(type: "integer", nullable: false),
                    lead_id = table.Column<Guid>(type: "uuid", nullable: true),
                    bytes = table.Column<long>(type: "bigint", nullable: false),
                    chunk_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_web_sessions", x => x.id);
                    table.ForeignKey(
                        name: "fk_web_sessions_leads_lead_id",
                        column: x => x.lead_id,
                        principalTable: "leads",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "web_session_chunks",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    load_id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<int>(type: "integer", nullable: false),
                    start_ms = table.Column<long>(type: "bigint", nullable: false),
                    event_count = table.Column<int>(type: "integer", nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_web_session_chunks", x => x.id);
                    table.ForeignKey(
                        name: "fk_web_session_chunks_web_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "web_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "web_session_marks",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    path = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    detail = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_web_session_marks", x => x.id);
                    table.ForeignKey(
                        name: "fk_web_session_marks_web_sessions_session_id",
                        column: x => x.session_id,
                        principalTable: "web_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_web_session_chunks_session_id_load_id_seq",
                table: "web_session_chunks",
                columns: new[] { "session_id", "load_id", "seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_web_session_marks_path_name_at",
                table: "web_session_marks",
                columns: new[] { "path", "name", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_web_session_marks_session_id_at",
                table: "web_session_marks",
                columns: new[] { "session_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_web_sessions_lead_id",
                table: "web_sessions",
                column: "lead_id");

            migrationBuilder.CreateIndex(
                name: "ix_web_sessions_site_started_at",
                table: "web_sessions",
                columns: new[] { "site", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_web_sessions_visitor_id",
                table: "web_sessions",
                column: "visitor_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "web_session_chunks");

            migrationBuilder.DropTable(
                name: "web_session_marks");

            migrationBuilder.DropTable(
                name: "web_sessions");
        }
    }
}
