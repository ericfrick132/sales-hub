using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IgSeguidoresNuevosPorExtension : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "follow_status",
                table: "ig_followers",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "followed_at",
                table: "ig_followers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "follower_baseline_at",
                table: "ig_dm_settings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_follower_scan_at",
                table: "ig_dm_settings",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "follow_status",
                table: "ig_followers");

            migrationBuilder.DropColumn(
                name: "followed_at",
                table: "ig_followers");

            migrationBuilder.DropColumn(
                name: "follower_baseline_at",
                table: "ig_dm_settings");

            migrationBuilder.DropColumn(
                name: "next_follower_scan_at",
                table: "ig_dm_settings");
        }
    }
}
