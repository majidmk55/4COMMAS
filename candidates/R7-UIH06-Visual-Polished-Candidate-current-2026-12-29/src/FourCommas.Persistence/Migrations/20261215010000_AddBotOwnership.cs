using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FourCommas.Persistence.Migrations;

[DbContext(typeof(TradingDbContext))]
[Migration("20261215010000_AddBotOwnership")]
public sealed class AddBotOwnership : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(name: "AccountId", table: "bots", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "Environment", table: "bots", type: "TEXT", maxLength: 64, nullable: true);
        migrationBuilder.CreateIndex(name: "IX_bots_AccountId_Environment", table: "bots", columns: new[] { "AccountId", "Environment" });
        migrationBuilder.AddColumn<string>(name: "Environment", table: "deals", type: "TEXT", maxLength: 64, nullable: true);
        migrationBuilder.CreateIndex(name: "IX_deals_AccountId_Environment", table: "deals", columns: new[] { "AccountId", "Environment" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_deals_AccountId_Environment", table: "deals");
        migrationBuilder.DropColumn(name: "Environment", table: "deals");
        migrationBuilder.DropIndex(name: "IX_bots_AccountId_Environment", table: "bots");
        migrationBuilder.DropColumn(name: "AccountId", table: "bots");
        migrationBuilder.DropColumn(name: "Environment", table: "bots");
    }
}
