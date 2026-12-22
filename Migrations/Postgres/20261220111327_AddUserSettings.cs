using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LoggingWayMaster.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AddUserSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "settings_parses_visibility",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "settings_profile_visibility",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "settings_rankings_visibility",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "settings_parses_visibility",
                table: "users");

            migrationBuilder.DropColumn(
                name: "settings_profile_visibility",
                table: "users");

            migrationBuilder.DropColumn(
                name: "settings_rankings_visibility",
                table: "users");
        }
    }
}
