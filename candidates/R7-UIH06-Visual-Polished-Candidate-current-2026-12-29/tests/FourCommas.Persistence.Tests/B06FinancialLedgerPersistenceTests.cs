using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FourCommas.Persistence.Tests;

public sealed class B06FinancialLedgerPersistenceTests : IDisposable
{
    private static readonly Guid SyntheticDealId = Guid.Parse("d4cb0477-6bd5-4db8-8fbd-05e5526f77bb");
    private readonly string root = Path.Combine(Path.GetTempPath(), $"4commas-b06-{Guid.NewGuid():N}");
    private readonly string databasePath;

    public B06FinancialLedgerPersistenceTests()
    {
        Directory.CreateDirectory(root);
        databasePath = Path.Combine(root, "ledger.db");
    }

    [Fact]
    public async Task Exact_rational_event_is_durable_and_equivalent_replay_contributes_once()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        var input = Event("fee-1", ExactRational.FromInteger(1) / ExactRational.FromInteger(3));

        var first = await store.AppendEventAsync(input);
        var reopened = new FinancialEventStore(CreateFactory(databasePath));
        var replay = await reopened.AppendEventAsync(input);

        Assert.Equal(FinancialEventAppendDisposition.Added, first.Disposition);
        Assert.Equal(FinancialEventAppendDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(first.EventId, replay.EventId);
        await using var verify = await factory.CreateDbContextAsync();
        var row = await verify.FinancialEvents.AsNoTracking().SingleAsync();
        Assert.Equal("1", row.AmountNumerator);
        Assert.Equal("3", row.AmountDenominator);
        Assert.Equal(input.Event.DealId, row.DealId);
        Assert.Equal(input.Event.Category.ToString(), row.Category);
        Assert.Equal(input.Event.SourceRevision, row.SourceRevision);
        Assert.Equal(input.Event.SourceObservationId, row.SourceObservationId);
        Assert.Equal(input.Event.SourceObservedAtUtc, row.SourceObservedAtUtc);
        Assert.Equal(input.Event.CanonicalPayload, row.CanonicalPayloadJson);
        Assert.Equal(1, await verify.FinancialEvents.CountAsync());
    }

    [Fact]
    public async Task Same_source_identity_is_independent_across_deals()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        var first = Event("fee-same-id", ExactRational.Parse("1"));
        var second = Event("fee-same-id", ExactRational.Parse("2"), dealId: Guid.Parse("6829dc26-d546-4f4a-af67-fde813e8511d"));

        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(first)).Disposition);
        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(second)).Disposition);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.FinancialEvents.CountAsync());
    }

    [Fact]
    public async Task Conflicting_replay_preserves_original_and_records_conflict()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        var original = Event("fill-1", ExactRational.Parse("1"), payload: "{\"qty\":1}");
        var conflicting = Event("fill-1", ExactRational.Parse("2"), payload: "{\"qty\":2}");

        var first = await store.AppendEventAsync(original);
        var conflict = await store.AppendEventAsync(conflicting);

        Assert.Equal(FinancialEventAppendDisposition.Added, first.Disposition);
        Assert.Equal(FinancialEventAppendDisposition.Conflict, conflict.Disposition);
        await using var verify = await factory.CreateDbContextAsync();
        var row = await verify.FinancialEvents.AsNoTracking().SingleAsync();
        Assert.Equal("1", row.AmountNumerator);
        Assert.Equal(original.Event.PayloadDigest, row.PayloadDigest);
        Assert.Equal(1, await verify.FinancialEventConflicts.CountAsync());
        var conflictEvidence = await verify.FinancialEventConflicts.AsNoTracking().SingleAsync();
        using var attempted = JsonDocument.Parse(conflictEvidence.AttemptedEventJson);
        var attemptedEvent = attempted.RootElement;
        Assert.Equal("B06.AttemptedFinancialEvent.v1", attemptedEvent.GetProperty("snapshotVersion").GetString());
        Assert.Equal(conflicting.Event.DealId.ToString("N").ToLowerInvariant(), attemptedEvent.GetProperty("dealId").GetString());
        Assert.Equal(conflicting.Event.AccountScope, attemptedEvent.GetProperty("accountScope").GetString());
        Assert.Equal(conflicting.Event.Environment, attemptedEvent.GetProperty("environment").GetString());
        Assert.Equal(conflicting.Event.Source.ToString(), attemptedEvent.GetProperty("source").GetString());
        Assert.Equal(conflicting.SourceSystemId, attemptedEvent.GetProperty("sourceSystemId").GetString());
        Assert.Equal(conflicting.NativeSourceId, attemptedEvent.GetProperty("nativeSourceId").GetString());
        Assert.Equal(conflicting.Event.EventIdentity, attemptedEvent.GetProperty("eventIdentity").GetString());
        Assert.Equal(conflicting.Event.Category.ToString(), attemptedEvent.GetProperty("category").GetString());
        Assert.Equal(conflicting.Event.SourceRevision, attemptedEvent.GetProperty("sourceRevision").GetString());
        Assert.Equal(conflicting.Event.SourceObservationId, attemptedEvent.GetProperty("sourceObservationId").GetString());
        Assert.Equal(conflicting.Event.SourceObservedAtUtc.ToString("O"), attemptedEvent.GetProperty("sourceObservedAtUtc").GetString());
        Assert.Equal(conflicting.Event.OccurredAtUtc.ToString("O"), attemptedEvent.GetProperty("occurredAtUtc").GetString());
        Assert.Equal("2", attemptedEvent.GetProperty("amountNumerator").GetString());
        Assert.Equal("1", attemptedEvent.GetProperty("amountDenominator").GetString());
        Assert.Equal(conflicting.Event.Dimension.ToString(), attemptedEvent.GetProperty("dimension").GetString());
        Assert.Equal(conflicting.Event.Currency, attemptedEvent.GetProperty("currency").GetString());
        Assert.Equal(conflicting.Event.CanonicalPayload, attemptedEvent.GetProperty("canonicalPayload").GetString());
        Assert.Equal(conflicting.Event.PayloadDigest, attemptedEvent.GetProperty("payloadDigest").GetString());
        Assert.Equal(conflicting.DealScope, attemptedEvent.GetProperty("dealScope").GetString());
        Assert.Equal(conflicting.DealRevision.ToString(), attemptedEvent.GetProperty("dealRevision").GetString());
        Assert.Equal(conflicting.EvidenceComplete.ToString().ToLowerInvariant(), attemptedEvent.GetProperty("evidenceComplete").GetString());
        Assert.Equal(conflicting.CorrectionTreatment.ToString(), attemptedEvent.GetProperty("correctionTreatment").GetString());
    }

    [Fact]
    public async Task Same_native_event_cannot_be_aliased_to_a_second_economic_identity()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        var first = Event("fill-1", ExactRational.Parse("1"));
        var alias = Event("fill-alias", ExactRational.Parse("1")) with { NativeSourceId = first.NativeSourceId };

        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(first)).Disposition);
        Assert.Equal(FinancialEventAppendDisposition.Conflict, (await store.AppendEventAsync(alias)).Disposition);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.FinancialEvents.CountAsync());
        Assert.Equal(1, await verify.FinancialEventConflicts.CountAsync());
    }

    [Fact]
    public async Task Saturated_history_blocks_settlement_until_exhaustive_contract_proof_is_recorded()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCoverageExceptHistoryAsync(store);
        var saturated = Coverage(FinancialEventSource.History, count: 100, pageSize: 100, saturated: true);
        await store.RecordHistoryCoverageAsync(saturated);
        var blocked = await store.CreateSettlementAsync(SettlementRequest());
        Assert.Equal(FinancialSettlementDisposition.Blocked, blocked.Disposition);
        Assert.Contains("HISTORY_SATURATED", blocked.Reasons);
        Assert.Null(blocked.ReceiptId);

        var exhaustive = saturated with
        {
            CoverageId = Guid.NewGuid(),
            ExhaustiveRetrievalVerified = true,
            ExhaustionContractReference = "synthetic-contract:exhaustive-v1",
            ObservedAtUtc = new DateTimeOffset(2026, 12, 12, 15, 2, 0, TimeSpan.Zero)
        };
        await store.RecordHistoryCoverageAsync(exhaustive);
        var created = await store.CreateSettlementAsync(SettlementRequest());
        Assert.True(created.Disposition == FinancialSettlementDisposition.Created, string.Join(";", created.Reasons));
        Assert.NotNull(created.ReceiptId);
    }

    [Fact]
    public async Task Incomplete_history_persists_across_restart_and_valid_evidence_unblocks_deterministically()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCoverageExceptHistoryAsync(store);
        await store.RecordHistoryCoverageAsync(Coverage(FinancialEventSource.History, count: 25, pageSize: 100,
            recordsComplete: false, paginationAmbiguous: true));

        var afterRestart = new FinancialEventStore(CreateFactory(databasePath));
        var blocked = await afterRestart.CreateSettlementAsync(SettlementRequest());
        Assert.Equal(FinancialSettlementDisposition.Blocked, blocked.Disposition);
        Assert.Contains("HISTORY_INCOMPLETE", blocked.Reasons);

        await afterRestart.RecordHistoryCoverageAsync(Coverage(FinancialEventSource.History, count: 25, pageSize: 100) with
        {
            CoverageId = Guid.NewGuid(),
            ObservedAtUtc = new DateTimeOffset(2026, 12, 12, 15, 3, 0, TimeSpan.Zero)
        });
        var ready = await afterRestart.CreateSettlementAsync(SettlementRequest());
        Assert.True(ready.Disposition == FinancialSettlementDisposition.Created, string.Join(";", ready.Reasons));
        Assert.Equal("5/1", ready.Totals["TradingFee|USDT"]);
    }

    [Fact]
    public async Task Settlement_identity_read_preserves_immutable_historical_receipt_after_successor_revision()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var first = await store.CreateSettlementAsync(SettlementRequest(revision: 1));
        Assert.Equal(FinancialSettlementDisposition.Created, first.Disposition);
        var originalDigest = first.ReceiptDigest;
        var correction = Event("fee-1-replacement", ExactRational.Parse("7")) with
        {
            Event = Event("fee-1-replacement", ExactRational.Parse("7"), correctionOf: "fee-1").Event,
            CorrectionTreatment = FinancialCorrectionTreatment.ReplaceParent,
            CorrectionAuthorizationReference = "synthetic-policy:replace-v1"
        };
        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(correction)).Disposition);
        await using (var verify = await factory.CreateDbContextAsync())
        {
            var correctionRow = await verify.FinancialEvents.AsNoTracking().SingleAsync(x => x.EventIdentity == "fee-1-replacement");
            Assert.Equal("source-revision-1", correctionRow.CorrectionParentSourceRevision);
            Assert.NotNull(correctionRow.CorrectionParentId);
        }
        var second = await store.CreateSettlementAsync(SettlementRequest(revision: 2));

        Assert.Equal(FinancialSettlementDisposition.Created, second.Disposition);
        Assert.Equal("7/1", second.Totals["TradingFee|USDT"]);
        var original = await store.ReadSettlementAsync("settlement-1", 1);
        Assert.Equal(originalDigest, original!.ReceiptDigest);
        Assert.Equal("5/1", original.Totals["TradingFee|USDT"]);
    }

    [Fact]
    public async Task Settlement_exact_replay_validates_and_preserves_the_original_receipt()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var request = SettlementRequest();

        var created = await store.CreateSettlementAsync(request);
        var replay = await store.CreateSettlementAsync(request);

        Assert.Equal(FinancialSettlementDisposition.Created, created.Disposition);
        Assert.Equal(FinancialSettlementDisposition.ExactReplay, replay.Disposition);
        Assert.Equal(created.ReceiptId, replay.ReceiptId);
        Assert.Equal(created.ReceiptDigest, replay.ReceiptDigest);
        var verified = await store.ReadSettlementAsync(request);
        Assert.Equal(created.ReceiptDigest, verified!.ReceiptDigest);
    }

    [Fact]
    public async Task Settlement_replay_and_readback_reject_a_tampered_receipt_digest()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var request = SettlementRequest();
        var created = await store.CreateSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Created, created.Disposition);

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var dropAppendOnlyGuard = connection.CreateCommand();
            dropAppendOnlyGuard.CommandText = "DROP TRIGGER \"TR_financial_settlement_receipts_no_update\";";
            await dropAppendOnlyGuard.ExecuteNonQueryAsync();
            await using var corruptReceipt = connection.CreateCommand();
            corruptReceipt.CommandText = "UPDATE financial_settlement_receipts SET ReceiptDigest = $digest;";
            corruptReceipt.Parameters.AddWithValue("$digest", new string('0', 64));
            await corruptReceipt.ExecuteNonQueryAsync();
        }

        var replay = await store.CreateSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Conflict, replay.Disposition);
        Assert.Contains("SETTLEMENT_RECEIPT_INTEGRITY_INVALID", replay.Reasons);
        var error = await Assert.ThrowsAsync<FinancialLedgerContractException>(() =>
            store.ReadSettlementAsync("settlement-1", 1));
        Assert.Equal("SETTLEMENT_RECEIPT_INTEGRITY_INVALID", error.Code);
    }

    [Fact]
    public async Task Settlement_replay_recomputes_event_digest_from_linked_financial_events()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var request = SettlementRequest();
        var created = await store.CreateSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Created, created.Disposition);

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            FinancialSettlementReceiptRow row;
            await using (var read = connection.CreateCommand())
            {
                read.CommandText = "SELECT Id, SettlementIdentity, Revision, AccountScope, DealId, Environment, DealScope, HistoryStartUtc, HistoryEndUtc, SourceContractRevision, RequestDigest, InputEventDigest, CoverageDigest, TotalsJson, CanonicalReceiptJson, ReceiptDigest, CreatedAtUtc FROM financial_settlement_receipts LIMIT 1;";
                await using var reader = await read.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                row = new FinancialSettlementReceiptRow
                {
                    Id = Guid.Parse(reader.GetString(0)), SettlementIdentity = reader.GetString(1), Revision = reader.GetInt32(2),
                    AccountScope = reader.GetString(3), DealId = Guid.Parse(reader.GetString(4)), Environment = reader.GetString(5),
                    DealScope = reader.GetString(6), HistoryStartUtc = DateTimeOffset.Parse(reader.GetString(7)),
                    HistoryEndUtc = DateTimeOffset.Parse(reader.GetString(8)), SourceContractRevision = reader.GetString(9),
                    RequestDigest = reader.GetString(10), InputEventDigest = reader.GetString(11), CoverageDigest = reader.GetString(12),
                    TotalsJson = reader.GetString(13), CanonicalReceiptJson = reader.GetString(14), ReceiptDigest = reader.GetString(15),
                    CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(16))
                };
            }
            await using (var dropAppendOnlyGuard = connection.CreateCommand())
            {
                dropAppendOnlyGuard.CommandText = "DROP TRIGGER \"TR_financial_settlement_receipts_no_update\";";
                await dropAppendOnlyGuard.ExecuteNonQueryAsync();
            }
            var alteredEventDigest = new string('a', 64);
            row.InputEventDigest = alteredEventDigest;
            var alteredCanonicalReceipt = CanonicalReceiptForTamper(row);
            await using var alter = connection.CreateCommand();
            alter.CommandText = "UPDATE financial_settlement_receipts SET InputEventDigest = $eventDigest, CanonicalReceiptJson = $canonical, ReceiptDigest = $receiptDigest;";
            alter.Parameters.AddWithValue("$eventDigest", alteredEventDigest);
            alter.Parameters.AddWithValue("$canonical", alteredCanonicalReceipt);
            alter.Parameters.AddWithValue("$receiptDigest", FinancialCanonicalJson.Digest(alteredCanonicalReceipt));
            await alter.ExecuteNonQueryAsync();
        }

        var replay = await store.CreateSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Conflict, replay.Disposition);
        Assert.Contains("SETTLEMENT_INPUT_EVENT_DIGEST_INVALID", replay.Reasons);
        await Assert.ThrowsAsync<FinancialLedgerContractException>(() => store.ReadSettlementAsync(request));
    }

    [Fact]
    public async Task Settlement_replay_rejects_a_modified_persisted_event_contribution()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var request = SettlementRequest();
        Assert.Equal(FinancialSettlementDisposition.Created,
            (await store.CreateSettlementAsync(request)).Disposition);

        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var dropAppendOnlyGuard = connection.CreateCommand();
            dropAppendOnlyGuard.CommandText = "DROP TRIGGER \"TR_financial_settlement_receipt_events_no_update\";";
            await dropAppendOnlyGuard.ExecuteNonQueryAsync();
            await using var alterContribution = connection.CreateCommand();
            alterContribution.CommandText = "UPDATE financial_settlement_receipt_events SET ContributionNumerator = '999' WHERE FinancialEventId = (SELECT Id FROM financial_events WHERE EventIdentity = 'fee-1');";
            await alterContribution.ExecuteNonQueryAsync();
        }

        var replay = await store.CreateSettlementAsync(request);
        Assert.Equal(FinancialSettlementDisposition.Conflict, replay.Disposition);
        Assert.Contains("SETTLEMENT_EVENT_CONTRIBUTION_INVALID", replay.Reasons);
        var error = await Assert.ThrowsAsync<FinancialLedgerContractException>(() => store.ReadSettlementAsync(request));
        Assert.Equal("SETTLEMENT_RECEIPT_INTEGRITY_INVALID", error.Code);
    }

    [Fact]
    public async Task Settlement_replay_rejects_a_changed_current_event_set()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var request = SettlementRequest();
        Assert.Equal(FinancialSettlementDisposition.Created,
            (await store.CreateSettlementAsync(request)).Disposition);
        Assert.Equal(FinancialEventAppendDisposition.Added,
            (await store.AppendEventAsync(Event("fee-added-after-settlement", ExactRational.Parse("2")))).Disposition);

        var replay = await store.CreateSettlementAsync(request);

        Assert.Equal(FinancialSettlementDisposition.Conflict, replay.Disposition);
        Assert.Contains("SETTLEMENT_INPUT_EVENT_SET_CHANGED", replay.Reasons);
        var error = await Assert.ThrowsAsync<FinancialLedgerContractException>(() => store.ReadSettlementAsync(request));
        Assert.Equal("SETTLEMENT_RECEIPT_INTEGRITY_INVALID", error.Code);
    }

    [Fact]
    public async Task Settlement_replay_rejects_superseded_current_coverage()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var request = SettlementRequest();
        Assert.Equal(FinancialSettlementDisposition.Created,
            (await store.CreateSettlementAsync(request)).Disposition);
        var newer = Coverage(FinancialEventSource.Costs, count: 10, pageSize: 100) with
        {
            ObservedAtUtc = new DateTimeOffset(2026, 12, 12, 15, 2, 0, TimeSpan.Zero)
        };
        Assert.Equal(FinancialHistoryCoverageDisposition.Added,
            (await store.RecordHistoryCoverageAsync(newer)).Disposition);

        var replay = await store.CreateSettlementAsync(request);

        Assert.Equal(FinancialSettlementDisposition.Conflict, replay.Disposition);
        Assert.Contains("SETTLEMENT_INPUT_COVERAGE_SET_CHANGED", replay.Reasons);
        var error = await Assert.ThrowsAsync<FinancialLedgerContractException>(() => store.ReadSettlementAsync(request));
        Assert.Equal("SETTLEMENT_RECEIPT_INTEGRITY_INVALID", error.Code);
    }

    [Fact]
    public async Task Unresolved_correction_blocks_settlement_and_wrong_parent_latches_scope_conflict()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(store);
        await AddCompleteCoverageAsync(store);
        var unresolved = Event("fee-correction", ExactRational.Parse("1"), correctionOf: "fee-1");
        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(unresolved)).Disposition);
        var blocked = await store.CreateSettlementAsync(SettlementRequest());
        Assert.Equal(FinancialSettlementDisposition.Blocked, blocked.Disposition);
        Assert.Contains("CORRECTION_TREATMENT_UNRESOLVED", blocked.Reasons);

        var invalid = Event("wrong-parent-correction", ExactRational.Parse("1"), correctionOf: "missing-parent") with
        {
            CorrectionTreatment = FinancialCorrectionTreatment.AdditiveAdjustment,
            CorrectionAuthorizationReference = "synthetic-policy:additive-v1"
        };
        Assert.Equal(FinancialEventAppendDisposition.Conflict, (await store.AppendEventAsync(invalid)).Disposition);
        var wrongDeal = Event("wrong-deal-correction", ExactRational.Parse("1"), correctionOf: "fee-1",
            dealId: Guid.Parse("6829dc26-d546-4f4a-af67-fde813e8511d")) with
        {
            CorrectionTreatment = FinancialCorrectionTreatment.AdditiveAdjustment,
            CorrectionAuthorizationReference = "synthetic-policy:additive-v1"
        };
        Assert.Equal(FinancialEventAppendDisposition.Conflict, (await store.AppendEventAsync(wrongDeal)).Disposition);
        var wrongCategoryEvent = Event("wrong-category-correction", ExactRational.Parse("1"), correctionOf: "fee-1").Event with
        {
            Category = FinancialEventCategory.Adjustment
        };
        var wrongCategory = Event("wrong-category-correction", ExactRational.Parse("1"), correctionOf: "fee-1") with
        {
            Event = wrongCategoryEvent,
            CorrectionTreatment = FinancialCorrectionTreatment.AdditiveAdjustment,
            CorrectionAuthorizationReference = "synthetic-policy:additive-v1"
        };
        Assert.Equal(FinancialEventAppendDisposition.Conflict, (await store.AppendEventAsync(wrongCategory)).Disposition);
        var reopened = new FinancialEventStore(CreateFactory(databasePath));
        var latched = await reopened.CreateSettlementAsync(SettlementRequest(revision: 1));
        Assert.Equal(FinancialSettlementDisposition.Blocked, latched.Disposition);
        Assert.Contains("FINANCIAL_SCOPE_CONFLICT_LATCHED", latched.Reasons);
        await using var verify = await factory.CreateDbContextAsync();
        var latches = await verify.FinancialEventConflicts.AsNoTracking().ToListAsync();
        Assert.Equal(3, latches.Count(x => x.OriginalEventId is null));
        Assert.Contains(latches, x => x.ConflictCode == "CORRECTION_PARENT_INVALID");
        var invalidEvidence = latches.Single(x => x.ConflictCode == "CORRECTION_PARENT_INVALID"
            && JsonDocument.Parse(x.AttemptedEventJson).RootElement.GetProperty("eventIdentity").GetString() == "wrong-parent-correction");
        using var attemptedInvalid = JsonDocument.Parse(invalidEvidence.AttemptedEventJson);
        var attemptedInvalidEvent = attemptedInvalid.RootElement;
        Assert.Equal(invalid.Event.DealId.ToString("N").ToLowerInvariant(), attemptedInvalidEvent.GetProperty("dealId").GetString());
        Assert.Equal(invalid.Event.AccountScope, attemptedInvalidEvent.GetProperty("accountScope").GetString());
        Assert.Equal(invalid.Event.Environment, attemptedInvalidEvent.GetProperty("environment").GetString());
        Assert.Equal(invalid.Event.Source.ToString(), attemptedInvalidEvent.GetProperty("source").GetString());
        Assert.Equal(invalid.SourceSystemId, attemptedInvalidEvent.GetProperty("sourceSystemId").GetString());
        Assert.Equal(invalid.NativeSourceId, attemptedInvalidEvent.GetProperty("nativeSourceId").GetString());
        Assert.Equal(invalid.Event.EventIdentity, attemptedInvalidEvent.GetProperty("eventIdentity").GetString());
        Assert.Equal(invalid.Event.Category.ToString(), attemptedInvalidEvent.GetProperty("category").GetString());
        Assert.Equal(invalid.Event.SourceRevision, attemptedInvalidEvent.GetProperty("sourceRevision").GetString());
        Assert.Equal(invalid.Event.SourceObservationId, attemptedInvalidEvent.GetProperty("sourceObservationId").GetString());
        Assert.Equal(invalid.Event.SourceObservedAtUtc.ToString("O"), attemptedInvalidEvent.GetProperty("sourceObservedAtUtc").GetString());
        Assert.Equal(invalid.Event.OccurredAtUtc.ToString("O"), attemptedInvalidEvent.GetProperty("occurredAtUtc").GetString());
        Assert.Equal(invalid.Event.Amount.Numerator.ToString(), attemptedInvalidEvent.GetProperty("amountNumerator").GetString());
        Assert.Equal(invalid.Event.Amount.Denominator.ToString(), attemptedInvalidEvent.GetProperty("amountDenominator").GetString());
        Assert.Equal(invalid.Event.Dimension.ToString(), attemptedInvalidEvent.GetProperty("dimension").GetString());
        Assert.Equal(invalid.Event.Currency, attemptedInvalidEvent.GetProperty("currency").GetString());
        Assert.Equal(invalid.Event.CanonicalPayload, attemptedInvalidEvent.GetProperty("canonicalPayload").GetString());
        Assert.Equal(invalid.Event.PayloadDigest, attemptedInvalidEvent.GetProperty("payloadDigest").GetString());
        Assert.Equal(invalid.Event.CorrectionOf, attemptedInvalidEvent.GetProperty("correctionOf").GetString());
        Assert.Equal(invalid.DealScope, attemptedInvalidEvent.GetProperty("dealScope").GetString());
        Assert.Equal(invalid.DealRevision.ToString(), attemptedInvalidEvent.GetProperty("dealRevision").GetString());
        Assert.Equal(invalid.CorrectionTreatment.ToString(), attemptedInvalidEvent.GetProperty("correctionTreatment").GetString());
        Assert.Equal(invalid.CorrectionAuthorizationReference, attemptedInvalidEvent.GetProperty("correctionAuthorizationReference").GetString());
    }

    [Fact]
    public async Task Injected_failure_rolls_back_event_and_its_contribution()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory, new ThrowAfterEventInsert());
        await Assert.ThrowsAsync<InjectedPersistenceFailure>(() => store.AppendEventAsync(Event("fee-rollback", ExactRational.Parse("3"))));
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Empty(await verify.FinancialEvents.ToListAsync());
        Assert.Empty(await verify.FinancialEventConflicts.ToListAsync());
    }

    [Fact]
    public async Task Fill_batch_is_atomic_across_a_mid_batch_failure_and_replays_stable_ids()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var third = ExactRational.FromInteger(1) / ExactRational.FromInteger(3);
        var fills = new[] { Fill("order-fill-1", third),
            Fill("order-fill-2", ExactRational.FromInteger(2) * third) };
        var faulting = new FinancialEventStore(factory, new ThrowAfterEventInsertNumber(2));

        await Assert.ThrowsAsync<InjectedPersistenceFailure>(() =>
            faulting.AppendFillBatchAtomicallyAsync(fills));
        await using (var afterCrash = await factory.CreateDbContextAsync())
            Assert.Empty(await afterCrash.FinancialEvents.ToListAsync());

        var committed = await new FinancialEventStore(CreateFactory(databasePath))
            .AppendFillBatchAtomicallyAsync(fills);
        var replay = await new FinancialEventStore(CreateFactory(databasePath))
            .AppendFillBatchAtomicallyAsync(fills);

        Assert.All(committed, x => Assert.Equal(FinancialEventAppendDisposition.Added, x.Disposition));
        Assert.All(replay, x => Assert.Equal(FinancialEventAppendDisposition.ExactReplay, x.Disposition));
        Assert.Equal(committed.Select(x => x.EventId), replay.Select(x => x.EventId));
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(2, await verify.FinancialEvents.CountAsync());
        Assert.Empty(await verify.FinancialEventConflicts.ToListAsync());
    }

    [Fact]
    public async Task Fill_batch_conflict_prevents_new_rows_and_persists_conflict_evidence()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var store = new FinancialEventStore(factory);
        var original = Fill("order-fill-1", ExactRational.Parse("1"));
        Assert.Equal(FinancialEventAppendDisposition.Added, (await store.AppendEventAsync(original)).Disposition);
        var inputs = new[]
        {
            Fill("order-fill-2", ExactRational.Parse("2")),
            Fill("order-fill-1", ExactRational.Parse("3"))
        };

        var result = await store.AppendFillBatchAtomicallyAsync(inputs);

        Assert.Contains(result, x => x.Disposition == FinancialEventAppendDisposition.Conflict);
        Assert.DoesNotContain(result, x => x.Disposition == FinancialEventAppendDisposition.Added);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Single(await verify.FinancialEvents.ToListAsync());
        Assert.Single(await verify.FinancialEventConflicts.ToListAsync());
    }

    [Fact]
    public async Task Injected_failure_after_receipt_insert_rolls_back_receipt_and_all_links()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var setup = new FinancialEventStore(factory);
        await AddRequiredEventsAsync(setup);
        await AddCompleteCoverageAsync(setup);
        var store = new FinancialEventStore(factory, new ThrowAfterSettlementInsert());

        await Assert.ThrowsAsync<InjectedPersistenceFailure>(() => store.CreateSettlementAsync(SettlementRequest()));

        await using var verify = await factory.CreateDbContextAsync();
        Assert.Empty(await verify.FinancialSettlementReceipts.ToListAsync());
        Assert.Empty(await verify.FinancialSettlementReceiptEvents.ToListAsync());
        Assert.Empty(await verify.FinancialSettlementReceiptCoverages.ToListAsync());
    }

    [Fact]
    public async Task Concurrent_equivalent_replay_uses_separate_connections_and_contributes_once()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var input = Event("fill-concurrent", ExactRational.Parse("2"));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            new FinancialEventStore(CreateFactory(databasePath)).AppendEventAsync(input)));
        Assert.Single(results, x => x.Disposition == FinancialEventAppendDisposition.Added);
        Assert.Equal(7, results.Count(x => x.Disposition == FinancialEventAppendDisposition.ExactReplay));
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.FinancialEvents.CountAsync());
    }

    [Fact]
    public async Task Concurrent_conflicting_replay_preserves_winner_and_records_each_conflict()
    {
        var factory = await MigratedFactoryAsync(databasePath);
        var inputs = new[]
        {
            Event("fill-race", ExactRational.Parse("1"), payload: "{\"qty\":1}"),
            Event("fill-race", ExactRational.Parse("2"), payload: "{\"qty\":2}")
        };
        var results = await Task.WhenAll(inputs.Select(x =>
            new FinancialEventStore(CreateFactory(databasePath)).AppendEventAsync(x)));
        Assert.Single(results, x => x.Disposition == FinancialEventAppendDisposition.Added);
        Assert.Single(results, x => x.Disposition == FinancialEventAppendDisposition.Conflict);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.FinancialEvents.CountAsync());
        Assert.Equal(1, await verify.FinancialEventConflicts.CountAsync());
    }

    [Fact]
    public async Task B06_migration_preserves_w5_operations_receipts_unknown_state_and_intent_version()
    {
        var factory = CreateFactory(databasePath);
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.GetService<IMigrator>().MigrateAsync("20261212133240_BindReservationReceipt");
            var intentId = Guid.NewGuid();
            var operationId = Guid.NewGuid();
            var digest = new string('a', 64);
            var at = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
            await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO order_intents (Id, BotId, DealId, AccountId, Symbol, Kind, State, RequestedAmount, AmountUnit, IdempotencyKey, Version, CreatedAtUtc) VALUES ({intentId}, {Guid.NewGuid()}, {Guid.NewGuid()}, {Guid.NewGuid()}, 'BTCUSDT', 'Entry', 'Durable', '100', 'QuoteNotional', 'b06-legacy', 3, {at});");
            await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO intent_operations (IntentId, OperationId, ContractVersion, RequestDigest, AccountScope, ExecutionScope, RequestPayloadJson, State, IntentVersion, PreparedAtUtc) VALUES ({intentId}, {operationId}, 1, {digest}, 'account:test', 'execution:test', '{{}}', 'Unknown', 3, {at});");
            await context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO intent_receipt_bindings (IntentId, OperationId, ContractVersion, ReceiptId, RequestDigest, ReceiptDigest, AccountScope, ExecutionScope, BoundIntentVersion, RecoveryState, BindingState, EvidenceReferencesJson, ReceiptPayloadJson, BoundAtUtc) VALUES ({intentId}, {operationId}, 1, 'receipt-b06-legacy', {digest}, {new string('b', 64)}, 'account:test', 'execution:test', 3, 'Recovered', 'Validated', '[]', '{{}}', {at});");
        }

        await using (var context = await factory.CreateDbContextAsync()) await context.Database.MigrateAsync();
        var reopened = CreateFactory(databasePath);
        await using var verify = await reopened.CreateDbContextAsync();
        var intent = await verify.OrderIntents.AsNoTracking().SingleAsync();
        Assert.Equal(3, intent.Version);
        Assert.Equal("Unknown", (await verify.IntentOperations.AsNoTracking().SingleAsync()).State);
        Assert.Equal("receipt-b06-legacy", (await verify.IntentReceiptBindings.AsNoTracking().SingleAsync()).ReceiptId);
        Assert.Empty(await verify.FinancialEvents.ToListAsync());
        Assert.Equal("ok", await IntegrityAsync(databasePath));
        Assert.Empty(await ForeignKeyViolationsAsync(databasePath));
    }

    private async Task AddRequiredEventsAsync(FinancialEventStore store)
    {
        foreach (var source in Enum.GetValues<FinancialEventSource>())
        {
            var amount = source == FinancialEventSource.Costs ? ExactRational.Parse("5") : ExactRational.Zero;
            Assert.Equal(FinancialEventAppendDisposition.Added,
                (await store.AppendEventAsync(Event(source == FinancialEventSource.Costs ? "fee-1" : $"{source}-1", amount, source))).Disposition);
        }
    }

    private async Task AddCompleteCoverageAsync(FinancialEventStore store)
    {
        foreach (var source in Enum.GetValues<FinancialEventSource>())
            await store.RecordHistoryCoverageAsync(Coverage(source, count: 10, pageSize: 100));
    }

    private async Task AddCoverageExceptHistoryAsync(FinancialEventStore store)
    {
        foreach (var source in Enum.GetValues<FinancialEventSource>().Where(x => x != FinancialEventSource.History))
            await store.RecordHistoryCoverageAsync(Coverage(source, count: 10, pageSize: 100));
    }

    private FinancialEventEvidenceV1 Event(string identity, ExactRational amount,
        FinancialEventSource source = FinancialEventSource.Costs, string? correctionOf = null,
        string payload = "{\"evidence\":\"synthetic\"}", Guid? dealId = null)
    {
        var canonical = FinancialCanonicalJson.Canonicalize(payload);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        var at = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);
        var category = source == FinancialEventSource.Fills ? FinancialEventCategory.Fill : FinancialEventCategory.TradingFee;
        var item = new FinancialEvent(source, "account:test", dealId ?? SyntheticDealId, "Synthetic", category,
            identity, "source-revision-1", $"observation:{identity}", canonical, digest,
            FinancialDimension.TradingFee, amount, "USDT", at, at, correctionOf,
            AttributionStatus.Resolved, "B06.synthetic.v1");
        return new FinancialEventEvidenceV1(item, "WEEX-V3-SYNTHETIC", identity, "deal:test", 1,
            true, correctionOf is null ? FinancialCorrectionTreatment.None : FinancialCorrectionTreatment.Unresolved,
            null, ["synthetic:evidence-1"]);
    }

    private FinancialEventEvidenceV1 Fill(string identity, ExactRational amount) =>
        Event(identity, amount, FinancialEventSource.Fills) with
        {
            Event = Event(identity, amount, FinancialEventSource.Fills).Event with
            {
                Dimension = FinancialDimension.QuoteNotional
            }
        };

    private FinancialHistoryCoverageV1 Coverage(FinancialEventSource source, int count, int pageSize,
        bool saturated = false, bool recordsComplete = true, bool paginationAmbiguous = false) =>
        new(Guid.NewGuid(), source, "WEEX-V3-SYNTHETIC", "account:test", SyntheticDealId, "Synthetic", "deal:test",
            new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero), "revision-1",
            new string('c', 64), 1, count, count, pageSize, saturated, paginationAmbiguous,
            false, null, false, null, null, 0, recordsComplete,
            new DateTimeOffset(2026, 12, 12, 15, 1, 0, TimeSpan.Zero), "B06.synthetic.v1");

    private FinancialSettlementRequestV1 SettlementRequest(int revision = 1) =>
        new("settlement-1", revision, "account:test", SyntheticDealId, "Synthetic", "deal:test",
            new DateTimeOffset(2026, 12, 12, 13, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero),
            Enum.GetValues<FinancialEventSource>(), "B06.synthetic.v1",
            new DateTimeOffset(2026, 12, 12, 15, 2, 0, TimeSpan.Zero));

    private static string CanonicalReceiptForTamper(FinancialSettlementReceiptRow row)
    {
        var totals = JsonSerializer.Deserialize<Dictionary<string, string>>(row.TotalsJson) ?? new();
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["settlementIdentity"] = row.SettlementIdentity,
            ["revision"] = row.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["accountScope"] = row.AccountScope,
            ["dealId"] = row.DealId.ToString("N"),
            ["environment"] = row.Environment,
            ["dealScope"] = row.DealScope ?? string.Empty,
            ["historyStartUtc"] = row.HistoryStartUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["historyEndUtc"] = row.HistoryEndUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["sourceContractRevision"] = row.SourceContractRevision,
            ["requestDigest"] = row.RequestDigest,
            ["inputEventDigest"] = row.InputEventDigest,
            ["coverageDigest"] = row.CoverageDigest,
            ["totals"] = JsonSerializer.Serialize(totals.OrderBy(x => x.Key, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal))
        };
        return FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(fields));
    }

    private static async Task<IDbContextFactory<TradingDbContext>> MigratedFactoryAsync(string path)
    {
        var factory = CreateFactory(path);
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.MigrateAsync();
        return factory;
    }

    private static IDbContextFactory<TradingDbContext> CreateFactory(string path)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite(LocalDatabaseOptions.CreateConnectionString(path))
            .Options;
        return new TestDbContextFactory(options);
    }

    private static async Task<string> IntegrityAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand(); command.CommandText = "PRAGMA integrity_check;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task<List<string>> ForeignKeyViolationsAsync(string path)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand(); command.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await command.ExecuteReaderAsync(); var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
        return rows;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class TestDbContextFactory(DbContextOptions<TradingDbContext> options) : IDbContextFactory<TradingDbContext>
    {
        public TradingDbContext CreateDbContext() => new(options);
        public Task<TradingDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TradingDbContext(options));
    }

    private sealed class ThrowAfterEventInsert : IB06PersistenceFaultInjector
    {
        public ValueTask AfterFinancialEventInsertedAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InjectedPersistenceFailure());
        public ValueTask AfterSettlementReceiptInsertedAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class ThrowAfterEventInsertNumber(int throwOnCall) : IB06PersistenceFaultInjector
    {
        private int callCount;
        public ValueTask AfterFinancialEventInsertedAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref callCount) == throwOnCall
                ? ValueTask.FromException(new InjectedPersistenceFailure())
                : ValueTask.CompletedTask;
        public ValueTask AfterSettlementReceiptInsertedAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class ThrowAfterSettlementInsert : IB06PersistenceFaultInjector
    {
        public ValueTask AfterFinancialEventInsertedAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AfterSettlementReceiptInsertedAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new InjectedPersistenceFailure());
    }

    private sealed class InjectedPersistenceFailure : Exception { }
}
