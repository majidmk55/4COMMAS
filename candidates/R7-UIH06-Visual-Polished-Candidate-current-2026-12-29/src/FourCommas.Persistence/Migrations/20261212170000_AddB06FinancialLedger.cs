using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FourCommas.Persistence.Migrations;

[DbContext(typeof(TradingDbContext))]
[Migration("20261212170000_AddB06FinancialLedger")]
public sealed class AddB06FinancialLedger : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "financial_events",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                SourceSystemId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                NativeSourceId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                AccountScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                Environment = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                DealId = table.Column<Guid>(type: "TEXT", nullable: false),
                Category = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                SourceRevision = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                SourceObservationId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                SourceObservedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                DealScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                DealRevision = table.Column<long>(type: "INTEGER", nullable: true),
                EventIdentity = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Dimension = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                AmountNumerator = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                AmountDenominator = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                Currency = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                OccurredAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                CorrectionOf = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                CorrectionParentId = table.Column<Guid>(type: "TEXT", nullable: true),
                CorrectionParentSourceRevision = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                CorrectionTreatment = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                CorrectionAuthorizationReference = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                Attribution = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                ContractVersion = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                PayloadDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CanonicalPayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                EvidenceReferencesJson = table.Column<string>(type: "TEXT", nullable: false),
                EvidenceComplete = table.Column<bool>(type: "INTEGER", nullable: false),
                RecordedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_events", x => x.Id);
                table.CheckConstraint("CK_financial_events_exact_amount", "((AmountNumerator = '0') OR (AmountNumerator GLOB '[1-9]*' AND AmountNumerator NOT GLOB '*[^0-9]*') OR (AmountNumerator GLOB '-[1-9]*' AND substr(AmountNumerator,2) NOT GLOB '*[^0-9]*')) AND AmountDenominator GLOB '[1-9]*' AND AmountDenominator NOT GLOB '*[^0-9]*'");
                table.CheckConstraint("CK_financial_events_contract", "Source IN ('Account','Orders','Fills','Position','Costs','History') AND Category IN ('Fill','TradingFee','Funding','RealizedPnl','Adjustment','SettlementCorrection') AND Dimension IN ('BaseQuantity','AccountBalance','AvailableBalance','QuoteNotional','ReservedCapital','PendingOrderCommitment','CrossMarginCommitment','ModeledWorstCaseLoss','RemainingRiskAllowance','TradingFee','Funding','RealizedPnl','UnrealizedPnl') AND Attribution IN ('Resolved','Unresolved') AND CorrectionTreatment IN ('None','Unresolved','AdditiveAdjustment','ReplaceParent') AND ((CorrectionParentId IS NULL AND CorrectionTreatment = 'None') OR (CorrectionParentId IS NOT NULL AND CorrectionTreatment <> 'None')) AND length(PayloadDigest) = 64 AND PayloadDigest NOT GLOB '*[^0-9a-f]*'");
                table.ForeignKey("FK_financial_events_financial_events_CorrectionParentId", x => x.CorrectionParentId,
                    "financial_events", "Id", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "financial_event_conflicts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OriginalEventId = table.Column<Guid>(type: "TEXT", nullable: true),
                AccountScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                Environment = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                EventIdentity = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                AttemptedPayloadDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                AttemptedCanonicalPayloadJson = table.Column<string>(type: "TEXT", nullable: false),
                ConflictCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ObservedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_event_conflicts", x => x.Id);
                table.CheckConstraint("CK_financial_event_conflicts_digest", "length(AttemptedPayloadDigest) = 64 AND AttemptedPayloadDigest NOT GLOB '*[^0-9a-f]*'");
                table.ForeignKey("FK_financial_event_conflicts_financial_events_OriginalEventId", x => x.OriginalEventId,
                    "financial_events", "Id", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "financial_history_coverages",
            columns: table => new
            {
                CoverageId = table.Column<Guid>(type: "TEXT", nullable: false),
                CoverageKeyDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                SourceSystemId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                AccountScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                Environment = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                DealId = table.Column<Guid>(type: "TEXT", nullable: false),
                DealScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                IntervalStartUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                IntervalEndUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                SourceRevision = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                ResponseDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                PageCount = table.Column<int>(type: "INTEGER", nullable: false),
                TotalReturnedCount = table.Column<int>(type: "INTEGER", nullable: false),
                FinalPageReturnedCount = table.Column<int>(type: "INTEGER", nullable: false),
                MaximumPageSize = table.Column<int>(type: "INTEGER", nullable: false),
                Saturated = table.Column<bool>(type: "INTEGER", nullable: false),
                PaginationAmbiguous = table.Column<bool>(type: "INTEGER", nullable: false),
                ExhaustiveRetrievalVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                ExhaustionContractReference = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                SequenceAuthorityDefined = table.Column<bool>(type: "INTEGER", nullable: false),
                FirstSequence = table.Column<long>(type: "INTEGER", nullable: true),
                LastSequence = table.Column<long>(type: "INTEGER", nullable: true),
                SequenceGapCount = table.Column<long>(type: "INTEGER", nullable: false),
                RecordsComplete = table.Column<bool>(type: "INTEGER", nullable: false),
                ObservedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                ContractVersion = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CanonicalEvidenceJson = table.Column<string>(type: "TEXT", nullable: false),
                RecordedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_history_coverages", x => x.CoverageId);
                table.CheckConstraint("CK_financial_history_coverages_bounds", "IntervalStartUtc < IntervalEndUtc AND PageCount > 0 AND TotalReturnedCount >= 0 AND FinalPageReturnedCount >= 0 AND MaximumPageSize > 0 AND FinalPageReturnedCount <= MaximumPageSize AND SequenceGapCount >= 0");
                table.CheckConstraint("CK_financial_history_coverages_digest", "length(CoverageKeyDigest) = 64 AND CoverageKeyDigest NOT GLOB '*[^0-9a-f]*' AND length(ResponseDigest) = 64 AND ResponseDigest NOT GLOB '*[^0-9a-f]*'");
            });

        migrationBuilder.CreateTable(
            name: "financial_history_coverage_conflicts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OriginalCoverageId = table.Column<Guid>(type: "TEXT", nullable: false),
                AttemptedCoverageDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                AttemptedEvidenceJson = table.Column<string>(type: "TEXT", nullable: false),
                ConflictCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ObservedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_history_coverage_conflicts", x => x.Id);
                table.CheckConstraint("CK_financial_history_coverage_conflicts_digest", "length(AttemptedCoverageDigest) = 64 AND AttemptedCoverageDigest NOT GLOB '*[^0-9a-f]*'");
                table.ForeignKey("FK_financial_history_coverage_conflicts_financial_history_coverages_OriginalCoverageId", x => x.OriginalCoverageId,
                    "financial_history_coverages", "CoverageId", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "financial_settlement_receipts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                SettlementIdentity = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Revision = table.Column<int>(type: "INTEGER", nullable: false),
                AccountScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                DealId = table.Column<Guid>(type: "TEXT", nullable: false),
                Environment = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                DealScope = table.Column<string>(type: "TEXT", maxLength: 160, nullable: true),
                HistoryStartUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                HistoryEndUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                SourceContractRevision = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                RequestDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                InputEventDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CoverageDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                TotalsJson = table.Column<string>(type: "TEXT", nullable: false),
                CanonicalReceiptJson = table.Column<string>(type: "TEXT", nullable: false),
                ReceiptDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_settlement_receipts", x => x.Id);
                table.CheckConstraint("CK_financial_settlement_receipts_contract", "Revision > 0 AND HistoryStartUtc < HistoryEndUtc AND length(RequestDigest) = 64 AND RequestDigest NOT GLOB '*[^0-9a-f]*' AND length(InputEventDigest) = 64 AND InputEventDigest NOT GLOB '*[^0-9a-f]*' AND length(CoverageDigest) = 64 AND CoverageDigest NOT GLOB '*[^0-9a-f]*' AND length(ReceiptDigest) = 64 AND ReceiptDigest NOT GLOB '*[^0-9a-f]*'");
            });

        migrationBuilder.CreateTable(
            name: "financial_settlement_receipt_events",
            columns: table => new
            {
                ReceiptId = table.Column<Guid>(type: "TEXT", nullable: false),
                FinancialEventId = table.Column<Guid>(type: "TEXT", nullable: false),
                ContributionTreatment = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                ContributionNumerator = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                ContributionDenominator = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_settlement_receipt_events", x => new { x.ReceiptId, x.FinancialEventId });
                table.CheckConstraint("CK_financial_settlement_receipt_events_amount", "((ContributionNumerator = '0') OR (ContributionNumerator GLOB '[1-9]*' AND ContributionNumerator NOT GLOB '*[^0-9]*') OR (ContributionNumerator GLOB '-[1-9]*' AND substr(ContributionNumerator,2) NOT GLOB '*[^0-9]*')) AND ContributionDenominator GLOB '[1-9]*' AND ContributionDenominator NOT GLOB '*[^0-9]*'");
                table.ForeignKey("FK_financial_settlement_receipt_events_financial_events_FinancialEventId", x => x.FinancialEventId,
                    "financial_events", "Id", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_financial_settlement_receipt_events_financial_settlement_receipts_ReceiptId", x => x.ReceiptId,
                    "financial_settlement_receipts", "Id", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "financial_settlement_receipt_coverages",
            columns: table => new
            {
                ReceiptId = table.Column<Guid>(type: "TEXT", nullable: false),
                CoverageId = table.Column<Guid>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_financial_settlement_receipt_coverages", x => new { x.ReceiptId, x.CoverageId });
                table.ForeignKey("FK_financial_settlement_receipt_coverages_financial_history_coverages_CoverageId", x => x.CoverageId,
                    "financial_history_coverages", "CoverageId", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_financial_settlement_receipt_coverages_financial_settlement_receipts_ReceiptId", x => x.ReceiptId,
                    "financial_settlement_receipts", "Id", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(name: "IX_financial_events_economic_identity", table: "financial_events", columns: new[] { "Source", "AccountScope", "DealId", "Environment", "EventIdentity" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_financial_events_native_source", table: "financial_events", columns: new[] { "AccountScope", "Environment", "DealId", "SourceSystemId", "NativeSourceId" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_financial_events_correction_parent", table: "financial_events", column: "CorrectionParentId");
        migrationBuilder.CreateIndex(name: "IX_financial_events_scope_time", table: "financial_events", columns: new[] { "AccountScope", "Environment", "DealId", "DealScope", "OccurredAtUtc" });
        migrationBuilder.CreateIndex(name: "IX_financial_event_conflicts_original", table: "financial_event_conflicts", column: "OriginalEventId");
        migrationBuilder.CreateIndex(name: "IX_financial_history_coverages_digest", table: "financial_history_coverages", column: "CoverageKeyDigest", unique: true);
        migrationBuilder.CreateIndex(name: "IX_financial_history_coverages_scope", table: "financial_history_coverages", columns: new[] { "AccountScope", "Environment", "DealScope", "Source", "IntervalStartUtc", "IntervalEndUtc", "ObservedAtUtc" });
        migrationBuilder.CreateIndex(name: "IX_financial_history_coverage_conflicts_original", table: "financial_history_coverage_conflicts", column: "OriginalCoverageId");
        migrationBuilder.CreateIndex(name: "IX_financial_settlement_receipts_identity_revision", table: "financial_settlement_receipts", columns: new[] { "SettlementIdentity", "Revision" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_financial_settlement_receipts_digest", table: "financial_settlement_receipts", column: "ReceiptDigest", unique: true);
        migrationBuilder.CreateIndex(name: "IX_financial_settlement_receipt_events_event", table: "financial_settlement_receipt_events", column: "FinancialEventId");
        migrationBuilder.CreateIndex(name: "IX_financial_settlement_receipt_coverages_coverage", table: "financial_settlement_receipt_coverages", column: "CoverageId");

        foreach (var table in new[]
        {
            "financial_events", "financial_event_conflicts", "financial_history_coverages",
            "financial_history_coverage_conflicts", "financial_settlement_receipts",
            "financial_settlement_receipt_events", "financial_settlement_receipt_coverages"
        })
        {
            migrationBuilder.Sql($"CREATE TRIGGER \"TR_{table}_no_update\" BEFORE UPDATE ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'B06 evidence is append-only'); END;");
            migrationBuilder.Sql($"CREATE TRIGGER \"TR_{table}_no_delete\" BEFORE DELETE ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'B06 evidence is append-only'); END;");
        }
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var table in new[]
        {
            "financial_events", "financial_event_conflicts", "financial_history_coverages",
            "financial_history_coverage_conflicts", "financial_settlement_receipts",
            "financial_settlement_receipt_events", "financial_settlement_receipt_coverages"
        })
        {
            migrationBuilder.Sql($"DROP TRIGGER IF EXISTS \"TR_{table}_no_update\";");
            migrationBuilder.Sql($"DROP TRIGGER IF EXISTS \"TR_{table}_no_delete\";");
        }
        migrationBuilder.DropTable("financial_settlement_receipt_coverages");
        migrationBuilder.DropTable("financial_settlement_receipt_events");
        migrationBuilder.DropTable("financial_history_coverage_conflicts");
        migrationBuilder.DropTable("financial_event_conflicts");
        migrationBuilder.DropTable("financial_history_coverages");
        migrationBuilder.DropTable("financial_events");
        migrationBuilder.DropTable("financial_settlement_receipts");
    }
}
