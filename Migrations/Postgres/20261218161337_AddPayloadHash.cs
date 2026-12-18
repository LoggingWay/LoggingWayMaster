using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LoggingWayMaster.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AddPayloadHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "payload_hash",
                table: "encounters",
                type: "bytea",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_encounters_uploaded_by_payload_hash",
                table: "encounters",
                columns: new[] { "uploaded_by", "payload_hash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_encounters_uploaded_by_payload_hash",
                table: "encounters");

            migrationBuilder.DropColumn(
                name: "payload_hash",
                table: "encounters");
        }
    }
}
