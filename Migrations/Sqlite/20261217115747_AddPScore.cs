using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LoggingWayMaster.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddPScore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "p_score",
                table: "encounter_player_stats",
                type: "REAL",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_encounters_cfc_id",
                table: "encounters",
                column: "cfc_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_encounters_cfc_id",
                table: "encounters");

            migrationBuilder.DropColumn(
                name: "p_score",
                table: "encounter_player_stats");
        }
    }
}
