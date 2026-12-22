using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LoggingWayMaster.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AddEncounterOutcome : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "outcome",
                table: "encounters",
                type: "smallint",
                nullable: false,
                defaultValue: (byte)0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "outcome",
                table: "encounters");
        }
    }
}
