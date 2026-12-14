using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OutboundColaDeFollow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ig_follow_status",
                table: "leads",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ig_followed_at",
                table: "leads",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "follow_blocked_until",
                table: "ig_dm_settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "follow_cap",
                table: "ig_dm_settings",
                type: "integer",
                nullable: false,
                defaultValue: 20);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_follow_at",
                table: "ig_dm_settings",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ig_follow_status",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "ig_followed_at",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "follow_blocked_until",
                table: "ig_dm_settings");

            migrationBuilder.DropColumn(
                name: "follow_cap",
                table: "ig_dm_settings");

            migrationBuilder.DropColumn(
                name: "next_follow_at",
                table: "ig_dm_settings");
        }
    }
}
