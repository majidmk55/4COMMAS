using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FourCommas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BindReservationReceipt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "Version",
                table: "order_intents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1L);

            migrationBuilder.CreateTable(
                name: "intent_operations",
                columns: table => new
                {
                    IntentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OperationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ContractVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    RequestDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    AccountScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    ExecutionScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    RequestPayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    IntentVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    PreparedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_intent_operations", x => x.IntentId);
                    table.CheckConstraint("CK_intent_operations_contract", "ContractVersion = 1 AND length(RequestDigest) = 64 AND RequestDigest NOT GLOB '*[^0-9a-f]*' AND State IN ('Prepared', 'Unknown', 'Reconciled')");
                    table.ForeignKey(
                        name: "FK_intent_operations_order_intents_IntentId",
                        column: x => x.IntentId,
                        principalTable: "order_intents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "intent_receipt_bindings",
                columns: table => new
                {
                    IntentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OperationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ContractVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    ReceiptId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    RequestDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ReceiptDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    AccountScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    ExecutionScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    BoundIntentVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    RecoveryState = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    BindingState = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    EvidenceReferencesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ReceiptPayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                    BoundAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_intent_receipt_bindings", x => x.IntentId);
                    table.CheckConstraint("CK_intent_receipt_bindings_contract", "ContractVersion = 1 AND length(RequestDigest) = 64 AND RequestDigest NOT GLOB '*[^0-9a-f]*' AND length(ReceiptDigest) = 64 AND ReceiptDigest NOT GLOB '*[^0-9a-f]*' AND RecoveryState IN ('Committed', 'Recovered') AND BindingState = 'Validated'");
                    table.ForeignKey(
                        name: "FK_intent_receipt_bindings_intent_operations_IntentId",
                        column: x => x.IntentId,
                        principalTable: "intent_operations",
                        principalColumn: "IntentId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_intent_operations_OperationId",
                table: "intent_operations",
                column: "OperationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_intent_receipt_bindings_OperationId",
                table: "intent_receipt_bindings",
                column: "OperationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_intent_receipt_bindings_ReceiptId",
                table: "intent_receipt_bindings",
                column: "ReceiptId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "intent_receipt_bindings");

            migrationBuilder.DropTable(
                name: "intent_operations");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "order_intents");
        }
    }
}
