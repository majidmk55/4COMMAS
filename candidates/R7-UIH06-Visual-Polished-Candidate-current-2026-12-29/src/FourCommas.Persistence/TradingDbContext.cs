using System.Globalization;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Persistence;

public sealed class TradingDbContext(DbContextOptions<TradingDbContext> options) : DbContext(options)
{
    public DbSet<BotRow> Bots => Set<BotRow>();
    public DbSet<DealRow> Deals => Set<DealRow>();
    public DbSet<OrderIntentRow> OrderIntents => Set<OrderIntentRow>();
    public DbSet<DomainEventRow> DomainEvents => Set<DomainEventRow>();
    public DbSet<DurableOperationRow> IntentOperations => Set<DurableOperationRow>();
    public DbSet<IntentReceiptBindingRow> IntentReceiptBindings => Set<IntentReceiptBindingRow>();
    public DbSet<FinancialEventRow> FinancialEvents => Set<FinancialEventRow>();
    public DbSet<FinancialEventConflictRow> FinancialEventConflicts => Set<FinancialEventConflictRow>();
    public DbSet<FinancialHistoryCoverageRow> FinancialHistoryCoverages => Set<FinancialHistoryCoverageRow>();
    public DbSet<FinancialHistoryCoverageConflictRow> FinancialHistoryCoverageConflicts => Set<FinancialHistoryCoverageConflictRow>();
    public DbSet<FinancialSettlementReceiptRow> FinancialSettlementReceipts => Set<FinancialSettlementReceiptRow>();
    public DbSet<FinancialSettlementReceiptEventRow> FinancialSettlementReceiptEvents => Set<FinancialSettlementReceiptEventRow>();
    public DbSet<FinancialSettlementReceiptCoverageRow> FinancialSettlementReceiptCoverages => Set<FinancialSettlementReceiptCoverageRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BotRow>(entity =>
        {
            entity.ToTable("bots");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Environment).HasMaxLength(64);
            entity.HasIndex(x => new { x.AccountId, x.Environment });
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.ConfigurationJson).IsRequired();
            entity.Property(x => x.CreatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<DealRow>(entity =>
        {
            entity.ToTable("deals");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Environment).HasMaxLength(64);
            entity.HasIndex(x => new { x.AccountId, x.Environment });
            entity.Property(x => x.Symbol).HasMaxLength(48).IsRequired();
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.ConfigurationSnapshotJson).IsRequired();
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.AccountId, x.Symbol, x.State });
        });

        modelBuilder.Entity<OrderIntentRow>(entity =>
        {
            entity.ToTable("order_intents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Symbol).HasMaxLength(48).IsRequired();
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.AmountUnit).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.RequestedAmount).HasPrecision(38, 18).IsRequired();
            entity.Property(x => x.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Version).IsConcurrencyToken().HasDefaultValue(1L);
            entity.HasIndex(x => x.IdempotencyKey).IsUnique();
            entity.HasIndex(x => new { x.AccountId, x.Symbol, x.State });
        });

        modelBuilder.Entity<DurableOperationRow>(entity =>
        {
            entity.ToTable("intent_operations", table => table.HasCheckConstraint("CK_intent_operations_contract",
                "ContractVersion = 1 AND length(RequestDigest) = 64 AND RequestDigest NOT GLOB '*[^0-9a-f]*' AND State IN ('Prepared', 'Unknown', 'Reconciled')"));
            entity.HasKey(x => x.IntentId);
            entity.Property(x => x.RequestDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.AccountScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.ExecutionScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.RequestPayloadJson).IsRequired();
            entity.Property(x => x.State).HasMaxLength(24).IsRequired();
            entity.HasIndex(x => x.OperationId).IsUnique();
            entity.HasOne<OrderIntentRow>().WithOne().HasForeignKey<DurableOperationRow>(x => x.IntentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IntentReceiptBindingRow>(entity =>
        {
            entity.ToTable("intent_receipt_bindings", table => table.HasCheckConstraint("CK_intent_receipt_bindings_contract",
                "ContractVersion = 1 AND length(RequestDigest) = 64 AND RequestDigest NOT GLOB '*[^0-9a-f]*' AND length(ReceiptDigest) = 64 AND ReceiptDigest NOT GLOB '*[^0-9a-f]*' AND RecoveryState IN ('Committed', 'Recovered') AND BindingState = 'Validated'"));
            entity.HasKey(x => x.IntentId);
            entity.Property(x => x.ReceiptId).HasMaxLength(160).IsRequired();
            entity.Property(x => x.RequestDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ReceiptDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.AccountScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.ExecutionScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.RecoveryState).HasMaxLength(24).IsRequired();
            entity.Property(x => x.BindingState).HasMaxLength(24).IsRequired();
            entity.Property(x => x.EvidenceReferencesJson).IsRequired();
            entity.Property(x => x.ReceiptPayloadJson).IsRequired();
            entity.HasIndex(x => x.OperationId).IsUnique();
            entity.HasIndex(x => x.ReceiptId).IsUnique();
            entity.HasOne<DurableOperationRow>().WithOne().HasForeignKey<IntentReceiptBindingRow>(x => x.IntentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DomainEventRow>(entity =>
        {
            entity.ToTable("domain_events");
            entity.HasKey(x => x.Sequence);
            entity.Property(x => x.EventId).IsRequired();
            entity.HasIndex(x => x.EventId).IsUnique();
            entity.Property(x => x.EventType).HasMaxLength(96).IsRequired();
            entity.Property(x => x.AggregateType).HasMaxLength(64).IsRequired();
            entity.Property(x => x.PayloadJson).IsRequired();
        });

        modelBuilder.Entity<FinancialEventRow>(entity =>
        {
            entity.ToTable("financial_events", table =>
            {
                table.HasCheckConstraint("CK_financial_events_exact_amount",
                    "((AmountNumerator = '0') OR (AmountNumerator GLOB '[1-9]*' AND AmountNumerator NOT GLOB '*[^0-9]*') OR (AmountNumerator GLOB '-[1-9]*' AND substr(AmountNumerator,2) NOT GLOB '*[^0-9]*')) AND AmountDenominator GLOB '[1-9]*' AND AmountDenominator NOT GLOB '*[^0-9]*'");
                table.HasCheckConstraint("CK_financial_events_contract",
                    "Source IN ('Account','Orders','Fills','Position','Costs','History') AND Category IN ('Fill','TradingFee','Funding','RealizedPnl','Adjustment','SettlementCorrection') AND Dimension IN ('BaseQuantity','AccountBalance','AvailableBalance','QuoteNotional','ReservedCapital','PendingOrderCommitment','CrossMarginCommitment','ModeledWorstCaseLoss','RemainingRiskAllowance','TradingFee','Funding','RealizedPnl','UnrealizedPnl') AND Attribution IN ('Resolved','Unresolved') AND CorrectionTreatment IN ('None','Unresolved','AdditiveAdjustment','ReplaceParent') AND ((CorrectionParentId IS NULL AND CorrectionTreatment = 'None') OR (CorrectionParentId IS NOT NULL AND CorrectionTreatment <> 'None')) AND length(PayloadDigest) = 64 AND PayloadDigest NOT GLOB '*[^0-9a-f]*'");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Source).HasMaxLength(32).IsRequired();
            entity.Property(x => x.SourceSystemId).HasMaxLength(160).IsRequired();
            entity.Property(x => x.NativeSourceId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.AccountScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Environment).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Category).HasMaxLength(32).IsRequired();
            entity.Property(x => x.SourceRevision).HasMaxLength(160).IsRequired();
            entity.Property(x => x.SourceObservationId).HasMaxLength(200).IsRequired();
            entity.Property(x => x.DealScope).HasMaxLength(160);
            entity.Property(x => x.EventIdentity).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Dimension).HasMaxLength(48).IsRequired();
            entity.Property(x => x.AmountNumerator).HasMaxLength(512).IsRequired();
            entity.Property(x => x.AmountDenominator).HasMaxLength(512).IsRequired();
            entity.Property(x => x.Currency).HasMaxLength(16).IsRequired();
            entity.Property(x => x.OccurredAtUtc).HasConversion(
                value => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            entity.Property(x => x.CorrectionOf).HasMaxLength(200);
            entity.Property(x => x.CorrectionTreatment).HasMaxLength(32).IsRequired();
            entity.Property(x => x.CorrectionAuthorizationReference).HasMaxLength(256);
            entity.Property(x => x.CorrectionParentSourceRevision).HasMaxLength(160);
            entity.Property(x => x.Attribution).HasMaxLength(32).IsRequired();
            entity.Property(x => x.ContractVersion).HasMaxLength(64).IsRequired();
            entity.Property(x => x.PayloadDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CanonicalPayloadJson).IsRequired();
            entity.Property(x => x.EvidenceReferencesJson).IsRequired();
            entity.HasIndex(x => new { x.Source, x.AccountScope, x.DealId, x.Environment, x.EventIdentity })
                .IsUnique().HasDatabaseName("IX_financial_events_economic_identity");
            entity.HasIndex(x => new { x.AccountScope, x.Environment, x.DealId, x.SourceSystemId, x.NativeSourceId })
                .IsUnique().HasDatabaseName("IX_financial_events_native_source");
            entity.HasIndex(x => new { x.AccountScope, x.Environment, x.DealId, x.DealScope, x.OccurredAtUtc })
                .HasDatabaseName("IX_financial_events_scope_time");
            entity.HasIndex(x => new { x.AccountScope, x.Environment, x.DealId, x.OccurredAtUtc, x.Id })
                .HasDatabaseName("IX_financial_events_scoped_page");
            entity.HasIndex(x => new { x.OccurredAtUtc, x.Id })
                .HasDatabaseName("IX_financial_events_recent_page");
            entity.HasOne<FinancialEventRow>().WithMany().HasForeignKey(x => x.CorrectionParentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FinancialEventConflictRow>(entity =>
        {
            entity.ToTable("financial_event_conflicts", table => table.HasCheckConstraint("CK_financial_event_conflicts_digest",
                "length(AttemptedPayloadDigest) = 64 AND AttemptedPayloadDigest NOT GLOB '*[^0-9a-f]*'"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AccountScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Environment).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Source).HasMaxLength(32).IsRequired();
            entity.Property(x => x.EventIdentity).HasMaxLength(200).IsRequired();
            entity.Property(x => x.AttemptedPayloadDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.AttemptedCanonicalPayloadJson).IsRequired();
            entity.Property(x => x.AttemptedEventJson).IsRequired();
            entity.Property(x => x.ConflictCode).HasMaxLength(64).IsRequired();
            entity.HasOne<FinancialEventRow>().WithMany().HasForeignKey(x => x.OriginalEventId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FinancialHistoryCoverageRow>(entity =>
        {
            entity.ToTable("financial_history_coverages", table =>
            {
                table.HasCheckConstraint("CK_financial_history_coverages_bounds",
                    "IntervalStartUtc < IntervalEndUtc AND PageCount > 0 AND TotalReturnedCount >= 0 AND FinalPageReturnedCount >= 0 AND MaximumPageSize > 0 AND FinalPageReturnedCount <= MaximumPageSize AND SequenceGapCount >= 0");
                table.HasCheckConstraint("CK_financial_history_coverages_digest",
                    "length(CoverageKeyDigest) = 64 AND CoverageKeyDigest NOT GLOB '*[^0-9a-f]*' AND length(ResponseDigest) = 64 AND ResponseDigest NOT GLOB '*[^0-9a-f]*'");
            });
            entity.HasKey(x => x.CoverageId);
            entity.Property(x => x.CoverageKeyDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Source).HasMaxLength(32).IsRequired();
            entity.Property(x => x.SourceSystemId).HasMaxLength(160).IsRequired();
            entity.Property(x => x.AccountScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Environment).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DealId).IsRequired();
            entity.Property(x => x.DealScope).HasMaxLength(160);
            entity.Property(x => x.SourceRevision).HasMaxLength(160).IsRequired();
            entity.Property(x => x.ResponseDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ExhaustionContractReference).HasMaxLength(256);
            entity.Property(x => x.ContractVersion).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CanonicalEvidenceJson).IsRequired();
            entity.Property(x => x.IntervalStartUtc).HasConversion(
                value => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            entity.Property(x => x.IntervalEndUtc).HasConversion(
                value => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            entity.HasIndex(x => x.CoverageKeyDigest).IsUnique();
            entity.HasIndex(x => new { x.AccountScope, x.Environment, x.DealScope, x.Source, x.IntervalStartUtc, x.IntervalEndUtc, x.ObservedAtUtc });
        });

        modelBuilder.Entity<FinancialHistoryCoverageConflictRow>(entity =>
        {
            entity.ToTable("financial_history_coverage_conflicts", table => table.HasCheckConstraint("CK_financial_history_coverage_conflicts_digest",
                "length(AttemptedCoverageDigest) = 64 AND AttemptedCoverageDigest NOT GLOB '*[^0-9a-f]*'"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.AttemptedCoverageDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.AttemptedEvidenceJson).IsRequired();
            entity.Property(x => x.ConflictCode).HasMaxLength(64).IsRequired();
            entity.HasOne<FinancialHistoryCoverageRow>().WithMany().HasForeignKey(x => x.OriginalCoverageId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FinancialSettlementReceiptRow>(entity =>
        {
            entity.ToTable("financial_settlement_receipts", table => table.HasCheckConstraint("CK_financial_settlement_receipts_contract",
                "Revision > 0 AND HistoryStartUtc < HistoryEndUtc AND length(RequestDigest) = 64 AND RequestDigest NOT GLOB '*[^0-9a-f]*' AND length(InputEventDigest) = 64 AND InputEventDigest NOT GLOB '*[^0-9a-f]*' AND length(CoverageDigest) = 64 AND CoverageDigest NOT GLOB '*[^0-9a-f]*' AND length(ReceiptDigest) = 64 AND ReceiptDigest NOT GLOB '*[^0-9a-f]*'"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SettlementIdentity).HasMaxLength(200).IsRequired();
            entity.Property(x => x.AccountScope).HasMaxLength(160).IsRequired();
            entity.Property(x => x.DealId).IsRequired();
            entity.Property(x => x.Environment).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DealScope).HasMaxLength(160);
            entity.Property(x => x.SourceContractRevision).HasMaxLength(64).IsRequired();
            entity.Property(x => x.RequestDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.InputEventDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CoverageDigest).HasMaxLength(64).IsRequired();
            entity.Property(x => x.TotalsJson).IsRequired();
            entity.Property(x => x.CanonicalReceiptJson).IsRequired();
            entity.Property(x => x.ReceiptDigest).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.SettlementIdentity, x.Revision }).IsUnique();
            entity.HasIndex(x => x.ReceiptDigest).IsUnique();
            entity.HasIndex(x => new { x.AccountScope, x.Environment, x.DealId, x.CreatedAtUtc, x.Id })
                .HasDatabaseName("IX_financial_settlements_scoped_page");
            entity.HasIndex(x => new { x.CreatedAtUtc, x.Id })
                .HasDatabaseName("IX_financial_settlements_recent_page");
        });

        modelBuilder.Entity<FinancialSettlementReceiptEventRow>(entity =>
        {
            entity.ToTable("financial_settlement_receipt_events", table => table.HasCheckConstraint("CK_financial_settlement_receipt_events_amount",
                "((ContributionNumerator = '0') OR (ContributionNumerator GLOB '[1-9]*' AND ContributionNumerator NOT GLOB '*[^0-9]*') OR (ContributionNumerator GLOB '-[1-9]*' AND substr(ContributionNumerator,2) NOT GLOB '*[^0-9]*')) AND ContributionDenominator GLOB '[1-9]*' AND ContributionDenominator NOT GLOB '*[^0-9]*'"));
            entity.HasKey(x => new { x.ReceiptId, x.FinancialEventId });
            entity.Property(x => x.ContributionTreatment).HasMaxLength(48).IsRequired();
            entity.Property(x => x.ContributionNumerator).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ContributionDenominator).HasMaxLength(512).IsRequired();
            entity.HasOne<FinancialSettlementReceiptRow>().WithMany().HasForeignKey(x => x.ReceiptId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<FinancialEventRow>().WithMany().HasForeignKey(x => x.FinancialEventId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FinancialSettlementReceiptCoverageRow>(entity =>
        {
            entity.ToTable("financial_settlement_receipt_coverages");
            entity.HasKey(x => new { x.ReceiptId, x.CoverageId });
            entity.HasOne<FinancialSettlementReceiptRow>().WithMany().HasForeignKey(x => x.ReceiptId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<FinancialHistoryCoverageRow>().WithMany().HasForeignKey(x => x.CoverageId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
