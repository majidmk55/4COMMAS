using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FourCommas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PreserveB06ConflictEventEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AttemptedEventJson",
                table: "financial_event_conflicts",
                type: "TEXT",
                nullable: false,
                defaultValue: "{}");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AttemptedEventJson",
                table: "financial_event_conflicts");
        }
    }
}
