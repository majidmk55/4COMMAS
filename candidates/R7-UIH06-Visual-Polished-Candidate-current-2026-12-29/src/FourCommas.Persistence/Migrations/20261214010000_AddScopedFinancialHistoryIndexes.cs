using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FourCommas.Persistence.Migrations;

[DbContext(typeof(TradingDbContext))]
[Migration("20261214010000_AddScopedFinancialHistoryIndexes")]
public sealed class AddScopedFinancialHistoryIndexes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(name: "IX_financial_events_scoped_page", table: "financial_events",
            columns: new[] { "AccountScope", "Environment", "DealId", "OccurredAtUtc", "Id" });
        migrationBuilder.CreateIndex(name: "IX_financial_settlements_scoped_page", table: "financial_settlement_receipts",
            columns: new[] { "AccountScope", "Environment", "DealId", "CreatedAtUtc", "Id" });
        migrationBuilder.CreateIndex(name: "IX_financial_events_recent_page", table: "financial_events",
            columns: new[] { "OccurredAtUtc", "Id" });
        migrationBuilder.CreateIndex(name: "IX_financial_settlements_recent_page", table: "financial_settlement_receipts",
            columns: new[] { "CreatedAtUtc", "Id" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_financial_events_scoped_page", table: "financial_events");
        migrationBuilder.DropIndex(name: "IX_financial_settlements_scoped_page", table: "financial_settlement_receipts");
        migrationBuilder.DropIndex(name: "IX_financial_events_recent_page", table: "financial_events");
        migrationBuilder.DropIndex(name: "IX_financial_settlements_recent_page", table: "financial_settlement_receipts");
    }
}
