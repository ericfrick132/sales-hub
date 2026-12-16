using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AnuncioAVenta : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "demo_objection",
                table: "leads",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "demo_outcome",
                table: "leads",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "demo_outcome_at",
                table: "leads",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "demo_outcome_by",
                table: "leads",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "demo_outcome_note",
                table: "leads",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "first_ad_id",
                table: "leads",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ad_id",
                table: "app_tenants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "email",
                table: "app_tenants",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "lead_id",
                table: "app_tenants",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "lead_match",
                table: "app_tenants",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "phones",
                table: "app_tenants",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "total_paid",
                table: "app_tenants",
                type: "numeric(14,2)",
                precision: 14,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "ix_leads_demo_scheduled_at",
                table: "leads",
                column: "demo_scheduled_at",
                filter: "demo_scheduled_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_app_tenants_lead_id",
                table: "app_tenants",
                column: "lead_id",
                filter: "lead_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_leads_demo_scheduled_at",
                table: "leads");

            migrationBuilder.DropIndex(
                name: "ix_app_tenants_lead_id",
                table: "app_tenants");

            migrationBuilder.DropColumn(
                name: "demo_objection",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "demo_outcome",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "demo_outcome_at",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "demo_outcome_by",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "demo_outcome_note",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "first_ad_id",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "ad_id",
                table: "app_tenants");

            migrationBuilder.DropColumn(
                name: "email",
                table: "app_tenants");

            migrationBuilder.DropColumn(
                name: "lead_id",
                table: "app_tenants");

            migrationBuilder.DropColumn(
                name: "lead_match",
                table: "app_tenants");

            migrationBuilder.DropColumn(
                name: "phones",
                table: "app_tenants");

            migrationBuilder.DropColumn(
                name: "total_paid",
                table: "app_tenants");
        }
    }
}
