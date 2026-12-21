using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalesHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CampanaPorMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "channel",
                table: "video_campaigns",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "whatsapp");

            migrationBuilder.AddColumn<string>(
                name: "email_subject",
                table: "video_campaigns",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "email",
                table: "video_campaign_recipients",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "channel",
                table: "video_campaigns");

            migrationBuilder.DropColumn(
                name: "email_subject",
                table: "video_campaigns");

            migrationBuilder.DropColumn(
                name: "email",
                table: "video_campaign_recipients");
        }
    }
}
