using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.Data.Sqlite;

namespace FourCommas.OfflineIntegration;

public sealed record SyntheticCB06EventReferenceV1(FinancialEventSource Source, string EventIdentity,
    string EventDigest);

public sealed record SyntheticCB06CoverageReferenceV1(FinancialEventSource Source, Guid CoverageId,
    string CoverageDigest);

/// <summary>Source evidence supplied only by the separately configured synthetic C-disposition authority.</summary>
public sealed record SyntheticCIndependentSourceEvidenceV1(FinancialEventSource Source,
    string SourceSystemId, string AccountScope, Guid DealId, string Environment, int DealGeneration,
    int StrategyRevision, string SourceRevision, string EventSetDigest, string CoverageDigest,
    DateTimeOffset IntervalStartUtc, DateTimeOffset IntervalEndUtc, DateTimeOffset ObservedAtUtc,
    int RecordCount, bool RecordsComplete, bool Exhaustive, bool StableRevision, bool NoSequenceGaps,
    bool AllOrdersTerminal, bool AllFillsAttributedAndStable, string? PositionNumerator,
    string? PositionDenominator, bool FeesFundingAndSettlementHistoryComplete, int ConflictCount,
    int UnresolvedCorrectionCount, int StableRecordIdCount, int AttributedFillCount,
    int? OpenOrderCount, string? QuoteNotionalNumerator, string? QuoteNotionalDenominator,
    string? AmountUnit);

public sealed record SyntheticCReleaseEvidenceV1(int SchemaVersion, string AuthorityId,
    string AuthorityRevision, Guid EvidenceId, Guid OperationId, Guid IntentId, Guid ReservationId,
    Guid ReservationReceiptId, string ReservationRequestDigest, string ReservationReceiptDigest,
    BcReservationReceiptScopeV1 Scope, int ExpectedStateVersion, int ExpectedCapacityVersion,
    string SettlementIdentity, int SettlementRevision, string SettlementReceiptDigest,
    string InputEventDigest, string CoverageDigest,
    IReadOnlyList<SyntheticCB06EventReferenceV1> B06Events,
    IReadOnlyList<SyntheticCB06CoverageReferenceV1> B06Coverages,
    string B06EventReferenceDigest, string B06CoverageReferenceDigest,
    bool AccountPerimeterComplete, bool AllRelatedOrdersTerminal, bool AllFillsStableAndAttributed,
    bool ExactZeroPosition, bool FeeFundingAndSettlementHistoryComplete,
    bool NoConflictsOrUnresolvedCorrections, bool AllEvidenceReconciled,
    IReadOnlyList<SyntheticCIndependentSourceEvidenceV1> IndependentSources,
    DateTimeOffset ObservedAtUtc, string EvidenceDigest);

public sealed record SyntheticCDispositionSourceDigestV1(FinancialEventSource Source,
    string SourceSystemId, string SourceRevision, string EventSetDigest, string CoverageDigest);

public sealed record SyntheticCReservationDispositionSnapshotV1(BcReservationReceiptV1 ReservationReceipt,
    string CurrentStatus, int StateVersion, int CapacityVersion, int ReservedCount,
    SyntheticCDispositionReceiptV1? LatestDispositionReceipt);

public sealed record SyntheticCReleaseEvidenceRequestV1(BcReservationReceiptV1 ReservationReceipt,
    FinancialSettlementReceipt SettlementReceipt, IReadOnlyList<SyntheticCB06EventReferenceV1> B06Events,
    IReadOnlyList<SyntheticCB06CoverageReferenceV1> B06Coverages,
    SyntheticCReservationDispositionSnapshotV1 CurrentDisposition, DateTimeOffset RequestedAtUtc);

/// <summary>Host-controlled seam for independent synthetic evidence. Ordinary API request data is never authority.</summary>
public interface ISyntheticCDispositionEvidenceAuthority
{
    Task<SyntheticCReleaseEvidenceV1?> CollectCompleteEvidenceAsync(SyntheticCReleaseEvidenceRequestV1 request,
        CancellationToken cancellationToken = default);
}

/// <summary>Immutable C-issued receipt for a state transition and its capacity CAS.</summary>
public sealed record SyntheticCDispositionReceiptV1(int SchemaVersion, int DigestSchemaVersion,
    string Issuer, string DispositionKind, Guid ReceiptId, Guid DispositionOperationId,
    Guid OperationId, Guid IntentId, Guid ReservationId, Guid ReservationReceiptId,
    string ReservationRequestDigest, string ReservationReceiptDigest, string AccountScope,
    string Environment, Guid DealId, int DealGeneration, int StrategyRevision,
    string PreviousState, string NextState, int PreviousStateVersion, int NextStateVersion,
    int PreviousCapacityVersion, int NextCapacityVersion, int ReservedCountBefore, int ReservedCountAfter,
    string RequestDigest, string EvidenceDigest, string? EvidenceAuthorityId,
    string? SettlementIdentity, int? SettlementRevision, string? SettlementReceiptDigest,
    string? InputEventDigest, string? CoverageDigest,
    IReadOnlyList<SyntheticCDispositionSourceDigestV1> SourceEvidenceDigests,
    DateTimeOffset CreatedAtUtc, string ReceiptDigest);

public static class SyntheticCDispositionEvidenceCodec
{
    public const string AuthorityId = "HOST_SYNTHETIC_INDEPENDENT_C_AUTHORITY_V1";
    public const string Issuer = "C_LOCAL_SYNTHETIC_RESERVATION_STORE";
    public const string FixtureSourceSystemId = "4COMMAS-R3.3-SYNTHETIC-B06-FIXTURE";

    public static string ComputeEvidenceDigest(SyntheticCReleaseEvidenceV1 evidence) =>
        FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(evidence with { EvidenceDigest = string.Empty })));

    public static string ComputeReceiptDigest(SyntheticCDispositionReceiptV1 receipt) =>
        FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(receipt with { ReceiptDigest = string.Empty })));

    public static string ComputeEventReferenceDigest(IReadOnlyList<SyntheticCB06EventReferenceV1> references) =>
        FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(
            references.OrderBy(x => x.Source).ThenBy(x => x.EventIdentity, StringComparer.Ordinal).ToArray())));

    public static string ComputeCoverageReferenceDigest(IReadOnlyList<SyntheticCB06CoverageReferenceV1> references) =>
        FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(
            references.OrderBy(x => x.Source).ThenBy(x => x.CoverageId).ToArray())));

    public static bool IsValidReceipt(SyntheticCDispositionReceiptV1? receipt)
    {
        if (receipt is null || receipt.SourceEvidenceDigests is null) return false;
        var basicValid = receipt.SchemaVersion == 1 && receipt.DigestSchemaVersion == 1 && receipt.Issuer == Issuer &&
            receipt.ReceiptId != Guid.Empty && receipt.DispositionOperationId != Guid.Empty &&
            receipt.OperationId != Guid.Empty && receipt.IntentId != Guid.Empty && receipt.ReservationId != Guid.Empty &&
            receipt.ReservationReceiptId != Guid.Empty && IsDigest(receipt.ReservationRequestDigest) &&
            IsDigest(receipt.ReservationReceiptDigest) && IsDigest(receipt.RequestDigest) &&
            IsDigest(receipt.EvidenceDigest) && IsDigest(receipt.ReceiptDigest) &&
            receipt.PreviousStateVersion >= 1 && receipt.NextStateVersion == receipt.PreviousStateVersion + 1 &&
            receipt.PreviousCapacityVersion >= 1 && receipt.NextCapacityVersion == receipt.PreviousCapacityVersion + 1 &&
            receipt.ReservedCountBefore >= 0 && receipt.ReservedCountAfter >= 0;
        var unknownTransition = receipt.DispositionKind == "MARK_UNKNOWN" && receipt.PreviousState == "HELD" &&
            receipt.NextState == "UNKNOWN" && receipt.ReservedCountAfter == receipt.ReservedCountBefore &&
            receipt.EvidenceAuthorityId is null && receipt.SettlementIdentity is null &&
            receipt.SettlementRevision is null && receipt.SettlementReceiptDigest is null &&
            receipt.InputEventDigest is null && receipt.CoverageDigest is null && receipt.SourceEvidenceDigests.Count == 0;
        var expectedSources = Enum.GetValues<FinancialEventSource>().OrderBy(x => x).ToArray();
        var releaseTransition = receipt.DispositionKind == "RELEASE" &&
            (receipt.PreviousState == "HELD" || receipt.PreviousState == "UNKNOWN") &&
            receipt.NextState == "RELEASED" && receipt.ReservedCountBefore > 0 &&
            receipt.ReservedCountAfter == receipt.ReservedCountBefore - 1 &&
            receipt.RequestDigest == receipt.EvidenceDigest &&
            receipt.EvidenceAuthorityId == AuthorityId && !string.IsNullOrWhiteSpace(receipt.SettlementIdentity) &&
            receipt.SettlementRevision is > 0 && IsDigest(receipt.SettlementReceiptDigest) &&
            IsDigest(receipt.InputEventDigest) && IsDigest(receipt.CoverageDigest) &&
            receipt.SourceEvidenceDigests.Count == expectedSources.Length &&
            receipt.SourceEvidenceDigests.Select(x => x.Source).OrderBy(x => x).SequenceEqual(expectedSources) &&
            receipt.SourceEvidenceDigests.All(x => !string.IsNullOrWhiteSpace(x.SourceSystemId) &&
                x.SourceSystemId != FixtureSourceSystemId &&
                x.SourceSystemId.StartsWith("HOST-SYNTHETIC-INDEPENDENT-", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(x.SourceRevision) && IsDigest(x.EventSetDigest) && IsDigest(x.CoverageDigest));
        if (!basicValid || !(unknownTransition || releaseTransition)) return false;
        return FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(receipt with { ReceiptDigest = string.Empty }))) == receipt.ReceiptDigest;
    }

    internal static void ValidateReleaseEvidence(SyntheticCReleaseEvidenceV1 evidence,
        BcReservationReceiptV1 reservationReceipt, FinancialSettlementReceipt settlement,
        int stateVersion, int capacityVersion, IReadOnlyList<SyntheticCB06EventReferenceV1> b06Events,
        IReadOnlyList<SyntheticCB06CoverageReferenceV1> b06Coverages)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (!BcReservationReceiptCodec.IsValid(reservationReceipt) ||
            evidence.SchemaVersion != 1 || evidence.AuthorityId != AuthorityId ||
            string.IsNullOrWhiteSpace(evidence.AuthorityRevision) || evidence.EvidenceId == Guid.Empty ||
            evidence.OperationId != reservationReceipt.OperationId || evidence.IntentId != reservationReceipt.Scope.BIntentId ||
            evidence.ReservationId != reservationReceipt.ReservationId ||
            evidence.ReservationReceiptId != reservationReceipt.ReceiptId ||
            evidence.ReservationRequestDigest != reservationReceipt.RequestDigest ||
            evidence.ReservationReceiptDigest != reservationReceipt.ReceiptDigest ||
            evidence.Scope != reservationReceipt.Scope || evidence.ExpectedStateVersion != stateVersion ||
            evidence.ExpectedCapacityVersion != capacityVersion || stateVersion < 1 || capacityVersion < 1 ||
            evidence.SettlementIdentity != settlement.SettlementIdentity || evidence.SettlementRevision != settlement.Revision ||
            evidence.SettlementReceiptDigest != settlement.ReceiptDigest ||
            evidence.InputEventDigest != settlement.InputEventDigest || evidence.CoverageDigest != settlement.CoverageDigest ||
            !IsDigest(settlement.ReceiptDigest) || !IsDigest(settlement.InputEventDigest) || !IsDigest(settlement.CoverageDigest) ||
            !SequenceEqual(evidence.B06Events, b06Events) || !SequenceEqual(evidence.B06Coverages, b06Coverages) ||
            evidence.B06EventReferenceDigest != ComputeEventReferenceDigest(b06Events) ||
            evidence.B06CoverageReferenceDigest != ComputeCoverageReferenceDigest(b06Coverages) ||
            !evidence.AccountPerimeterComplete || !evidence.AllRelatedOrdersTerminal ||
            !evidence.AllFillsStableAndAttributed || !evidence.ExactZeroPosition ||
            !evidence.FeeFundingAndSettlementHistoryComplete || !evidence.NoConflictsOrUnresolvedCorrections ||
            !evidence.AllEvidenceReconciled || evidence.ObservedAtUtc < settlement.CreatedAtUtc ||
            !IsDigest(evidence.EvidenceDigest) || evidence.EvidenceDigest != ComputeEvidenceDigest(evidence))
            throw new InvalidDataException("Independent synthetic C disposition evidence does not bind complete current settlement and scope.");

        var sources = evidence.IndependentSources;
        var required = Enum.GetValues<FinancialEventSource>().OrderBy(x => x).ToArray();
        if (b06Events.Count != required.Length || b06Coverages.Count != required.Length ||
            !b06Events.Select(x => x.Source).OrderBy(x => x).SequenceEqual(required) ||
            !b06Coverages.Select(x => x.Source).OrderBy(x => x).SequenceEqual(required) ||
            b06Events.Select(x => x.EventIdentity).Distinct(StringComparer.Ordinal).Count() != required.Length ||
            b06Coverages.Select(x => x.CoverageId).Distinct().Count() != required.Length ||
            b06Events.Any(x => string.IsNullOrWhiteSpace(x.EventIdentity) || !IsDigest(x.EventDigest)) ||
            b06Coverages.Any(x => x.CoverageId == Guid.Empty || !IsDigest(x.CoverageDigest)) ||
            sources.Count != required.Length || !sources.Select(x => x.Source).OrderBy(x => x).SequenceEqual(required) ||
            sources.Select(x => x.SourceSystemId).Distinct(StringComparer.Ordinal).Count() != required.Length)
            throw new InvalidDataException("Independent synthetic authority evidence must cover each B06 source exactly once.");

        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.SourceSystemId) ||
                source.SourceSystemId == FixtureSourceSystemId ||
                !source.SourceSystemId.StartsWith("HOST-SYNTHETIC-INDEPENDENT-", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(source.AccountScope) || source.AccountScope != reservationReceipt.Scope.AccountId.ToString("D") ||
                source.DealId != reservationReceipt.Scope.DealId || source.Environment != reservationReceipt.Scope.Environment ||
                source.DealGeneration != reservationReceipt.Scope.DealGeneration ||
                source.StrategyRevision != reservationReceipt.Scope.StrategyRevision ||
                string.IsNullOrWhiteSpace(source.SourceRevision) || !IsDigest(source.EventSetDigest) ||
                !IsDigest(source.CoverageDigest) || source.IntervalEndUtc <= source.IntervalStartUtc ||
                source.ObservedAtUtc < source.IntervalEndUtc || source.RecordCount < 1 || !source.RecordsComplete ||
                !source.Exhaustive || !source.StableRevision || !source.NoSequenceGaps || source.ConflictCount != 0 ||
                source.UnresolvedCorrectionCount != 0 || source.ObservedAtUtc > evidence.ObservedAtUtc ||
                source.IntervalStartUtc > settlement.CreatedAtUtc || source.IntervalEndUtc < settlement.CreatedAtUtc ||
                source.StableRecordIdCount != source.RecordCount)
                throw new InvalidDataException($"Independent synthetic source evidence is incomplete or out of scope for {source.Source}.");
        }

        var orders = sources.Single(x => x.Source == FinancialEventSource.Orders);
        var fills = sources.Single(x => x.Source == FinancialEventSource.Fills);
        var positions = sources.Single(x => x.Source == FinancialEventSource.Position);
        var costs = sources.Single(x => x.Source == FinancialEventSource.Costs);
        var history = sources.Single(x => x.Source == FinancialEventSource.History);
        if (!orders.AllOrdersTerminal || !fills.AllFillsAttributedAndStable ||
            orders.OpenOrderCount != 0 || fills.AttributedFillCount != fills.RecordCount ||
            fills.QuoteNotionalNumerator != reservationReceipt.AmountNumerator ||
            fills.QuoteNotionalDenominator != reservationReceipt.AmountDenominator || fills.AmountUnit != reservationReceipt.AmountUnit ||
            positions.PositionNumerator != "0" || positions.PositionDenominator != "1" ||
            !costs.FeesFundingAndSettlementHistoryComplete || !history.FeesFundingAndSettlementHistoryComplete)
            throw new InvalidDataException("Independent synthetic source evidence does not establish terminal orders, attributed fills, zero position, and complete financial history.");
    }

    internal static Guid DeterministicGuid(string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(digest.AsSpan(0, 16));
    }

    internal static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool SequenceEqual<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) =>
        left.Count == right.Count && left.SequenceEqual(right);
}

/// <summary>Independent synthetic C store. Disposition is C-owned and synthetic-evidence-gated.</summary>
public sealed class SqliteSyntheticCReservationStore(string databasePath) : IReservationReceiptLookup
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = false
    }.ToString();
    private readonly string readOnlyConnectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadOnly,
        Cache = SqliteCacheMode.Private,
        Pooling = false
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS c_capacity (
                id INTEGER PRIMARY KEY CHECK(id=1), version INTEGER NOT NULL CHECK(version>=1),
                reserved_count INTEGER NOT NULL CHECK(reserved_count>=0));
            INSERT OR IGNORE INTO c_capacity(id,version,reserved_count) VALUES(1,1,0);
            CREATE TABLE IF NOT EXISTS c_reservations (
                operation_id TEXT PRIMARY KEY, request_digest TEXT NOT NULL, receipt_json TEXT NOT NULL,
                reservation_id TEXT NOT NULL UNIQUE, receipt_id TEXT NOT NULL UNIQUE,
                capacity_version_after INTEGER NOT NULL, status TEXT NOT NULL CHECK(status='HELD'),
                durable_request_digest TEXT NULL, durable_intent_id TEXT NULL,
                durable_account_scope TEXT NULL, durable_execution_scope TEXT NULL);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        // Existing C-only databases remain readable; rows without a durable W5 link fail closed on recovery.
        await EnsureColumnAsync(connection, "durable_request_digest", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "durable_intent_id", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "durable_account_scope", "TEXT NULL", cancellationToken);
        await EnsureColumnAsync(connection, "durable_execution_scope", "TEXT NULL", cancellationToken);

        // Keep the original W5 commit receipt immutable. Current reservation state and later C decisions
        // live in separate versioned rows so old receipt JSON continues to validate as the initial HELD receipt.
        await using var dispositionSchema = connection.CreateCommand();
        dispositionSchema.CommandText = """
            CREATE TABLE IF NOT EXISTS c_reservation_state (
                operation_id TEXT PRIMARY KEY REFERENCES c_reservations(operation_id) ON DELETE RESTRICT,
                current_status TEXT NOT NULL CHECK(current_status IN ('HELD','UNKNOWN','RELEASED')),
                state_version INTEGER NOT NULL CHECK(state_version>=1),
                last_disposition_receipt_id TEXT NULL);
            CREATE TABLE IF NOT EXISTS c_disposition_receipts (
                receipt_id TEXT PRIMARY KEY,
                disposition_operation_id TEXT NOT NULL UNIQUE,
                operation_id TEXT NOT NULL REFERENCES c_reservations(operation_id) ON DELETE RESTRICT,
                request_digest TEXT NOT NULL,
                receipt_digest TEXT NOT NULL,
                receipt_json TEXT NOT NULL,
                created_at_utc TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS c_disposition_receipts_no_update
                BEFORE UPDATE ON c_disposition_receipts BEGIN SELECT RAISE(ABORT,'C disposition receipts are immutable'); END;
            CREATE TRIGGER IF NOT EXISTS c_disposition_receipts_no_delete
                BEFORE DELETE ON c_disposition_receipts BEGIN SELECT RAISE(ABORT,'C disposition receipts are immutable'); END;
            INSERT OR IGNORE INTO c_reservation_state(operation_id,current_status,state_version,last_disposition_receipt_id)
                SELECT operation_id,'HELD',1,NULL FROM c_reservations;
            """;
        await dispositionSchema.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<BcReservationReceiptV1> ReserveOrRecoverAsync(BcReservationReceiptRequestV1 request,
        CancellationToken cancellationToken = default)
        => await ReserveOrRecoverCoreAsync(request, null, cancellationToken);

    public async Task<BcReservationReceiptV1> ReserveOrRecoverAsync(BcReservationReceiptRequestV1 request,
        DurableOperationRequest durableRequest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(durableRequest);
        durableRequest.Validate();
        if (durableRequest.IntentId != request.Scope.BIntentId || durableRequest.OperationId != request.OperationId ||
            durableRequest.AccountScope != request.Scope.AccountId.ToString("D") ||
            durableRequest.ExecutionScope != BuildExecutionScope(request.Scope) ||
            !durableRequest.Fields.TryGetValue("c_request_digest", out var cDigest) ||
            cDigest != BcReservationReceiptCodec.ComputeRequestDigest(request))
            throw new InvalidReceiptContractException("W5 durable request does not match the exact synthetic C request identity and scopes.");
        return await ReserveOrRecoverCoreAsync(request, durableRequest, cancellationToken);
    }

    private async Task<BcReservationReceiptV1> ReserveOrRecoverCoreAsync(BcReservationReceiptRequestV1 request,
        DurableOperationRequest? durableRequest, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var provisional = BcReservationReceiptCodec.Create(request, Guid.NewGuid(), Guid.NewGuid(),
            request.CapacityVersionBefore + 1);
        var requestDigest = provisional.RequestDigest;
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);

        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = "SELECT request_digest,receipt_json,durable_request_digest FROM c_reservations WHERE operation_id=$operation";
            lookup.Parameters.AddWithValue("$operation", request.OperationId.ToString("D"));
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var existingDigest = reader.GetString(0);
                var existingJson = reader.GetString(1);
                var existingDurableDigest = reader.IsDBNull(2) ? null : reader.GetString(2);
                await reader.DisposeAsync();
                if (existingDigest != requestDigest)
                    throw new InvalidOperationException("C operation ID is already bound to another request digest; original hold remains active.");
                if (durableRequest is not null && existingDurableDigest != durableRequest.RequestDigest)
                    throw new InvalidOperationException("C operation exists without the same W5 durable request binding; original hold remains active.");
                if (durableRequest is null && existingDurableDigest is not null)
                    throw new InvalidOperationException("C operation is already bound to W5; use durable receipt recovery.");
                var existing = JsonSerializer.Deserialize<BcReservationReceiptV1>(existingJson);
                if (!BcReservationReceiptCodec.IsValid(existing) || existing!.RequestDigest != existingDigest)
                    throw new InvalidDataException("Persisted C receipt failed integrity validation.");
                await transaction.CommitAsync(cancellationToken);
                return existing;
            }
        }

        int currentVersion;
        await using (var capacity = connection.CreateCommand())
        {
            capacity.Transaction = transaction;
            capacity.CommandText = "SELECT version FROM c_capacity WHERE id=1";
            currentVersion = Convert.ToInt32(await capacity.ExecuteScalarAsync(cancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
        }
        if (request.CapacityVersionBefore != currentVersion)
            throw new InvalidOperationException("C capacity version is stale.");

        var receipt = BcReservationReceiptCodec.Create(request, Guid.NewGuid(), Guid.NewGuid(), currentVersion + 1);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE c_capacity SET version=version+1,reserved_count=reserved_count+1 WHERE id=1 AND version=$version";
            update.Parameters.AddWithValue("$version", currentVersion);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("C capacity version changed during reservation.");
        }
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO c_reservations(operation_id,request_digest,receipt_json,reservation_id,receipt_id,capacity_version_after,status,
                    durable_request_digest,durable_intent_id,durable_account_scope,durable_execution_scope)
                VALUES($operation,$digest,$receipt,$reservation,$receiptId,$version,'HELD',
                    $durableDigest,$intentId,$accountScope,$executionScope)
                """;
            insert.Parameters.AddWithValue("$operation", request.OperationId.ToString("D"));
            insert.Parameters.AddWithValue("$digest", receipt.RequestDigest);
            insert.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt));
            insert.Parameters.AddWithValue("$reservation", receipt.ReservationId.ToString("D"));
            insert.Parameters.AddWithValue("$receiptId", receipt.ReceiptId.ToString("D"));
            insert.Parameters.AddWithValue("$version", receipt.CapacityVersionAfter);
            insert.Parameters.AddWithValue("$durableDigest", (object?)durableRequest?.RequestDigest ?? DBNull.Value);
            insert.Parameters.AddWithValue("$intentId", (object?)durableRequest?.IntentId.ToString("D") ?? DBNull.Value);
            insert.Parameters.AddWithValue("$accountScope", (object?)durableRequest?.AccountScope ?? DBNull.Value);
            insert.Parameters.AddWithValue("$executionScope", (object?)durableRequest?.ExecutionScope ?? DBNull.Value);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var stateInsert = connection.CreateCommand())
        {
            stateInsert.Transaction = transaction;
            stateInsert.CommandText = "INSERT INTO c_reservation_state(operation_id,current_status,state_version,last_disposition_receipt_id) VALUES($operation,'HELD',1,NULL)";
            stateInsert.Parameters.AddWithValue("$operation", request.OperationId.ToString("D"));
            await stateInsert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return receipt;
    }

    public async Task<ReservationReceiptV1?> LoadReceiptAsync(Guid operationId, string requestDigest,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty || !IsDigest(requestDigest))
            throw new InvalidReceiptContractException("Receipt lookup identity is invalid.");
        if (!File.Exists(Path.GetFullPath(databasePath))) return null;
        await using var connection = new SqliteConnection(readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT request_digest,receipt_json,durable_request_digest,durable_intent_id,
                   durable_account_scope,durable_execution_scope
            FROM c_reservations WHERE operation_id=$operation
            """;
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var storedCRequestDigest = reader.GetString(0);
        var cJson = reader.GetString(1);
        var storedDurableDigest = reader.IsDBNull(2) ? null : reader.GetString(2);
        var intentIdText = reader.IsDBNull(3) ? null : reader.GetString(3);
        var accountScope = reader.IsDBNull(4) ? null : reader.GetString(4);
        var executionScope = reader.IsDBNull(5) ? null : reader.GetString(5);
        if (storedDurableDigest is null || intentIdText is null || accountScope is null || executionScope is null)
            return null;
        if (storedDurableDigest != requestDigest)
            throw new InvalidReceiptContractException("C reservation is linked to a different W5 request digest.");
        var cReceipt = JsonSerializer.Deserialize<BcReservationReceiptV1>(cJson);
        if (!BcReservationReceiptCodec.IsValid(cReceipt) || cReceipt!.OperationId != operationId ||
            cReceipt.RequestDigest != storedCRequestDigest || !Guid.TryParseExact(intentIdText, "D", out var intentId) ||
            cReceipt.Scope.BIntentId != intentId || accountScope != cReceipt.Scope.AccountId.ToString("D") ||
            executionScope != BuildExecutionScope(cReceipt.Scope))
            throw new InvalidDataException("Persisted C receipt failed integrity validation during read-only recovery.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["c_receipt_json"] = cJson,
            ["c_request_digest"] = storedCRequestDigest,
            ["c_reservation_id"] = cReceipt.ReservationId.ToString("D"),
            ["c_capacity_version_after"] = cReceipt.CapacityVersionAfter.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["c_status"] = cReceipt.ReservationStatus
        };
        return ReservationReceiptV1.Create(operationId, intentId, 1, cReceipt.ReceiptId.ToString("D"),
            storedDurableDigest, accountScope, executionScope, "Committed",
            [$"offline-bcd:c-reservations:{cReceipt.ReservationId:D}"], fields);
    }

    public async Task<BcReservationReceiptV1?> FindCommittedReceiptAsync(Guid operationId, string durableRequestDigest,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty || !IsDigest(durableRequestDigest))
            throw new InvalidReceiptContractException("Receipt lookup identity is invalid.");
        if (!File.Exists(Path.GetFullPath(databasePath))) return null;
        await using var connection = new SqliteConnection(readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT request_digest,receipt_json,durable_request_digest,durable_intent_id,
                   durable_account_scope,durable_execution_scope
            FROM c_reservations WHERE operation_id=$operation
            """;
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var cRequestDigest = reader.GetString(0);
        var receiptJson = reader.GetString(1);
        var storedDurableDigest = reader.IsDBNull(2) ? null : reader.GetString(2);
        var storedIntentId = reader.IsDBNull(3) ? null : reader.GetString(3);
        var storedAccountScope = reader.IsDBNull(4) ? null : reader.GetString(4);
        var storedExecutionScope = reader.IsDBNull(5) ? null : reader.GetString(5);
        if (storedDurableDigest is null || storedIntentId is null || storedAccountScope is null || storedExecutionScope is null) return null;
        if (storedDurableDigest != durableRequestDigest)
            throw new InvalidReceiptContractException("C reservation is linked to a different W5 request digest.");
        var receipt = JsonSerializer.Deserialize<BcReservationReceiptV1>(receiptJson);
        if (!BcReservationReceiptCodec.IsValid(receipt) || receipt!.OperationId != operationId || receipt.RequestDigest != cRequestDigest ||
            !Guid.TryParseExact(storedIntentId, "D", out var intentId) || receipt.Scope.BIntentId != intentId ||
            storedAccountScope != receipt.Scope.AccountId.ToString("D") ||
            storedExecutionScope != BuildExecutionScope(receipt.Scope))
            throw new InvalidDataException("Persisted C receipt failed integrity validation during lookup.");
        return receipt;
    }

    /// <summary>Read-only collision check used before preparing a W5 operation that has no durable row.</summary>
    public async Task<BcReservationReceiptV1?> FindCommittedReceiptByOperationIdAsync(Guid operationId,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity is required.", nameof(operationId));
        if (!File.Exists(Path.GetFullPath(databasePath))) return null;
        await using var connection = new SqliteConnection(readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT request_digest,receipt_json,durable_request_digest,durable_intent_id,durable_account_scope,durable_execution_scope FROM c_reservations WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var cRequestDigest = reader.GetString(0);
        var receiptJson = reader.GetString(1);
        var durableDigest = reader.IsDBNull(2) ? null : reader.GetString(2);
        var intentText = reader.IsDBNull(3) ? null : reader.GetString(3);
        var accountScope = reader.IsDBNull(4) ? null : reader.GetString(4);
        var executionScope = reader.IsDBNull(5) ? null : reader.GetString(5);
        var receipt = JsonSerializer.Deserialize<BcReservationReceiptV1>(receiptJson);
        if (durableDigest is null || !IsDigest(durableDigest) || intentText is null || accountScope is null || executionScope is null ||
            !BcReservationReceiptCodec.IsValid(receipt) || receipt!.OperationId != operationId || receipt.RequestDigest != cRequestDigest ||
            !Guid.TryParseExact(intentText, "D", out var intentId) || receipt.Scope.BIntentId != intentId ||
            accountScope != receipt.Scope.AccountId.ToString("D") || executionScope != BuildExecutionScope(receipt.Scope))
            throw new InvalidDataException("C operation exists without a matching, integrity-valid durable binding.");
        return receipt;
    }

    /// <summary>Read-only account scan used by startup recovery before it resumes any deal.</summary>
    public Task<IReadOnlyList<BcReservationReceiptV1>> ListCommittedReceiptsForAccountAsync(Guid accountId,
        CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty) throw new ArgumentException("Account identity is required.", nameof(accountId));
        return ListCommittedReceiptsAsync(accountId, null, cancellationToken);
    }

    /// <summary>Read-only collision scan used before reconstructing a deal whose coordinator intent is absent.</summary>
    public Task<IReadOnlyList<BcReservationReceiptV1>> ListCommittedReceiptsForDealAsync(Guid accountId,
        Guid dealId, CancellationToken cancellationToken = default)
    {
        if (accountId == Guid.Empty || dealId == Guid.Empty)
            throw new ArgumentException("Account and deal identities are required.");
        return ListCommittedReceiptsAsync(accountId, dealId, cancellationToken);
    }

    private async Task<IReadOnlyList<BcReservationReceiptV1>> ListCommittedReceiptsAsync(Guid accountId,
        Guid? dealId, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.GetFullPath(databasePath))) return [];
        await using var connection = new SqliteConnection(readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT request_digest,receipt_json,durable_request_digest,durable_intent_id,durable_account_scope,durable_execution_scope FROM c_reservations ORDER BY operation_id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var matches = new List<BcReservationReceiptV1>();
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestDigest = reader.GetString(0);
            var receipt = JsonSerializer.Deserialize<BcReservationReceiptV1>(reader.GetString(1));
            var durableDigest = reader.IsDBNull(2) ? null : reader.GetString(2);
            var intentText = reader.IsDBNull(3) ? null : reader.GetString(3);
            var accountScope = reader.IsDBNull(4) ? null : reader.GetString(4);
            var executionScope = reader.IsDBNull(5) ? null : reader.GetString(5);
            if (!BcReservationReceiptCodec.IsValid(receipt) || receipt!.RequestDigest != requestDigest ||
                durableDigest is null || !IsDigest(durableDigest) || intentText is null || accountScope is null ||
                executionScope is null || !Guid.TryParseExact(intentText, "D", out var intentId) ||
                receipt.Scope.BIntentId != intentId || accountScope != receipt.Scope.AccountId.ToString("D") ||
                executionScope != BuildExecutionScope(receipt.Scope))
                throw new InvalidDataException("A persisted synthetic C receipt failed integrity validation during deal collision scan.");
            if (receipt.Scope.AccountId == accountId && (dealId is null || receipt.Scope.DealId == dealId.Value))
                matches.Add(receipt);
        }
        return matches;
    }

    public async Task<SyntheticCReservationDispositionSnapshotV1?> ReadDispositionSnapshotAsync(Guid operationId,
        CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation identity is required.", nameof(operationId));
        if (!File.Exists(Path.GetFullPath(databasePath))) return null;
        await using var connection = new SqliteConnection(readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.receipt_json,s.current_status,s.state_version,c.version,c.reserved_count,s.last_disposition_receipt_id
            FROM c_reservations r JOIN c_reservation_state s ON s.operation_id=r.operation_id
            CROSS JOIN c_capacity c WHERE r.operation_id=$operation AND c.id=1
            """;
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var reservation = JsonSerializer.Deserialize<BcReservationReceiptV1>(reader.GetString(0));
        var status = reader.GetString(1);
        var stateVersion = reader.GetInt32(2);
        var capacityVersion = reader.GetInt32(3);
        var reservedCount = reader.GetInt32(4);
        var lastReceiptId = reader.IsDBNull(5) ? null : reader.GetString(5);
        if (!BcReservationReceiptCodec.IsValid(reservation) || reservation!.OperationId != operationId ||
            stateVersion < 1 || capacityVersion < 1 || reservedCount < 0 ||
            status is not ("HELD" or "UNKNOWN" or "RELEASED"))
            throw new InvalidDataException("Persisted C reservation disposition failed integrity validation.");
        await reader.DisposeAsync();

        SyntheticCDispositionReceiptV1? latest = null;
        if (lastReceiptId is not null)
        {
            await using var receiptCommand = connection.CreateCommand();
            receiptCommand.CommandText = "SELECT receipt_json FROM c_disposition_receipts WHERE receipt_id=$id";
            receiptCommand.Parameters.AddWithValue("$id", lastReceiptId);
            var json = await receiptCommand.ExecuteScalarAsync(cancellationToken) as string
                ?? throw new InvalidDataException("C reservation references a missing disposition receipt.");
            latest = JsonSerializer.Deserialize<SyntheticCDispositionReceiptV1>(json);
            if (!SyntheticCDispositionEvidenceCodec.IsValidReceipt(latest) || latest!.OperationId != operationId ||
                latest.NextState != status || latest.NextStateVersion != stateVersion ||
                latest.ReservationId != reservation.ReservationId ||
                latest.ReservationReceiptId != reservation.ReceiptId ||
                latest.ReservationRequestDigest != reservation.RequestDigest ||
                latest.ReservationReceiptDigest != reservation.ReceiptDigest ||
                latest.AccountScope != reservation.Scope.AccountId.ToString("D") ||
                latest.Environment != reservation.Scope.Environment || latest.DealId != reservation.Scope.DealId ||
                latest.DealGeneration != reservation.Scope.DealGeneration ||
                latest.StrategyRevision != reservation.Scope.StrategyRevision ||
                latest.NextCapacityVersion > capacityVersion)
                throw new InvalidDataException("Persisted C disposition receipt failed integrity validation.");
        }
        return new SyntheticCReservationDispositionSnapshotV1(reservation, status, stateVersion,
            capacityVersion, reservedCount, latest);
    }

    /// <summary>Fail-closed C transition when synthetic execution outcome is unresolved. It never frees capacity.</summary>
    public async Task<SyntheticCDispositionReceiptV1> MarkUnknownAsync(Guid operationId,
        string reservationRequestDigest, int expectedStateVersion, int expectedCapacityVersion,
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
    {
        if (operationId == Guid.Empty || !SyntheticCDispositionEvidenceCodec.IsDigest(reservationRequestDigest) ||
            expectedStateVersion < 1 || expectedCapacityVersion < 1 || observedAtUtc == default)
            throw new ArgumentException("C UNKNOWN transition identity or CAS version is invalid.");
        var dispositionOperationId = SyntheticCDispositionEvidenceCodec.DeterministicGuid(
            $"C-UNKNOWN|{operationId:N}|{reservationRequestDigest}|{expectedStateVersion}|{expectedCapacityVersion}|{observedAtUtc:O}");
        var requestDigest = FinancialCanonicalJson.Digest(FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(new
        {
            dispositionOperationId,
            operationId,
            reservationRequestDigest,
            expectedStateVersion,
            expectedCapacityVersion,
            observedAtUtc
        })));
        var evidenceDigest = FinancialCanonicalJson.Digest($"C-UNKNOWN-EVIDENCE|{requestDigest}");

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var prior = await ReadDispositionReceiptByOperationAsync(connection, transaction, dispositionOperationId, cancellationToken);
        if (prior is not null)
        {
            if (prior.RequestDigest != requestDigest) throw new InvalidOperationException("C UNKNOWN operation was replayed with different evidence.");
            await transaction.CommitAsync(cancellationToken);
            return prior;
        }

        var row = await ReadMutableReservationAsync(connection, transaction, operationId, cancellationToken)
            ?? throw new InvalidOperationException("C reservation is unavailable for UNKNOWN disposition.");
        var receipt = row.Receipt;
        if (!BcReservationReceiptCodec.IsValid(receipt) || receipt.RequestDigest != reservationRequestDigest ||
            row.Status != "HELD" || row.StateVersion != expectedStateVersion || row.CapacityVersion != expectedCapacityVersion)
            throw new InvalidOperationException("C UNKNOWN transition lost its reservation or capacity CAS.");
        var committed = CreateDispositionReceipt(receipt, dispositionOperationId, "MARK_UNKNOWN", "HELD", "UNKNOWN",
            row.StateVersion, row.CapacityVersion, row.ReservedCount, row.ReservedCount, requestDigest,
            evidenceDigest, null, null, null, null, null, null,
            Array.Empty<SyntheticCDispositionSourceDigestV1>(), observedAtUtc);
        await AdvanceCStateAsync(connection, transaction, operationId, row, "UNKNOWN", committed, decrementCapacity: false,
            cancellationToken);
        await InsertDispositionReceiptAsync(connection, transaction, committed, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return committed;
    }

    /// <summary>Release is internal to the service path and requires a complete Host-supplied independent evidence bundle.</summary>
    internal async Task<SyntheticCDispositionReceiptV1> TryReleaseAsync(SyntheticCReleaseEvidenceV1 evidence,
        FinancialSettlementReceipt settlement, IReadOnlyList<SyntheticCB06EventReferenceV1> b06Events,
        IReadOnlyList<SyntheticCB06CoverageReferenceV1> b06Coverages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var prior = await ReadDispositionReceiptByOperationAsync(connection, transaction,
            SyntheticCDispositionEvidenceCodec.DeterministicGuid($"C-RELEASE|{evidence.OperationId:N}|{evidence.EvidenceDigest}"),
            cancellationToken);
        var row = await ReadMutableReservationAsync(connection, transaction, evidence.OperationId, cancellationToken)
            ?? throw new InvalidOperationException("C reservation is unavailable for release disposition.");
        var reservation = row.Receipt;
        if (prior is not null)
        {
            SyntheticCDispositionEvidenceCodec.ValidateReleaseEvidence(evidence, reservation, settlement,
                prior.PreviousStateVersion, prior.PreviousCapacityVersion, b06Events, b06Coverages);
            if (prior.RequestDigest != evidence.EvidenceDigest || prior.EvidenceDigest != evidence.EvidenceDigest ||
                prior.DispositionKind != "RELEASE" || prior.OperationId != reservation.OperationId ||
                prior.ReservationReceiptDigest != reservation.ReceiptDigest ||
                prior.SettlementReceiptDigest != settlement.ReceiptDigest ||
                prior.InputEventDigest != settlement.InputEventDigest || prior.CoverageDigest != settlement.CoverageDigest ||
                row.Status != "RELEASED" || row.StateVersion != prior.NextStateVersion)
                throw new InvalidOperationException("C release replay identity is already bound to different evidence.");
            await transaction.CommitAsync(cancellationToken);
            return prior;
        }

        if (row.Status is not ("HELD" or "UNKNOWN"))
            throw new InvalidOperationException("C reservation is already released or has an invalid state.");
        SyntheticCDispositionEvidenceCodec.ValidateReleaseEvidence(evidence, reservation, settlement,
            row.StateVersion, row.CapacityVersion, b06Events, b06Coverages);
        var dispositionOperationId = SyntheticCDispositionEvidenceCodec.DeterministicGuid(
            $"C-RELEASE|{evidence.OperationId:N}|{evidence.EvidenceDigest}");
        var committed = CreateDispositionReceipt(reservation, dispositionOperationId, "RELEASE", row.Status,
            "RELEASED", row.StateVersion, row.CapacityVersion, row.ReservedCount, row.ReservedCount - 1,
            evidence.EvidenceDigest, evidence.EvidenceDigest, evidence.AuthorityId,
            settlement.SettlementIdentity, settlement.Revision, settlement.ReceiptDigest,
            settlement.InputEventDigest, settlement.CoverageDigest,
            evidence.IndependentSources.OrderBy(x => x.Source).Select(x => new SyntheticCDispositionSourceDigestV1(
                x.Source, x.SourceSystemId, x.SourceRevision, x.EventSetDigest, x.CoverageDigest)).ToArray(),
            evidence.ObservedAtUtc);
        await AdvanceCStateAsync(connection, transaction, evidence.OperationId, row, "RELEASED", committed,
            decrementCapacity: true, cancellationToken);
        await InsertDispositionReceiptAsync(connection, transaction, committed, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return committed;
    }

    public async Task<(int Version, int ReservedCount, int Holds)> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.version,c.reserved_count,(SELECT count(*) FROM c_reservation_state WHERE current_status IN ('HELD','UNKNOWN')) FROM c_capacity c WHERE c.id=1";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidDataException("C capacity row is missing.");
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    private static async Task<CMutableReservation?> ReadMutableReservationAsync(SqliteConnection connection,
        SqliteTransaction transaction, Guid operationId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT r.receipt_json,s.current_status,s.state_version,c.version,c.reserved_count
            FROM c_reservations r JOIN c_reservation_state s ON s.operation_id=r.operation_id
            CROSS JOIN c_capacity c WHERE r.operation_id=$operation AND c.id=1
            """;
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var receipt = JsonSerializer.Deserialize<BcReservationReceiptV1>(reader.GetString(0));
        var status = reader.GetString(1);
        var stateVersion = reader.GetInt32(2);
        var capacityVersion = reader.GetInt32(3);
        var reservedCount = reader.GetInt32(4);
        if (!BcReservationReceiptCodec.IsValid(receipt) || receipt!.OperationId != operationId ||
            status is not ("HELD" or "UNKNOWN" or "RELEASED") || stateVersion < 1 ||
            capacityVersion < 1 || reservedCount < 0)
            throw new InvalidDataException("C reservation state failed integrity validation during mutation.");
        return new CMutableReservation(receipt, status, stateVersion, capacityVersion, reservedCount);
    }

    private static async Task<SyntheticCDispositionReceiptV1?> ReadDispositionReceiptByOperationAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid dispositionOperationId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT receipt_json FROM c_disposition_receipts WHERE disposition_operation_id=$id";
        command.Parameters.AddWithValue("$id", dispositionOperationId.ToString("D"));
        var json = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (json is null) return null;
        var receipt = JsonSerializer.Deserialize<SyntheticCDispositionReceiptV1>(json);
        if (!SyntheticCDispositionEvidenceCodec.IsValidReceipt(receipt) || receipt!.DispositionOperationId != dispositionOperationId)
            throw new InvalidDataException("Persisted C disposition receipt failed integrity validation.");
        return receipt;
    }

    private static SyntheticCDispositionReceiptV1 CreateDispositionReceipt(BcReservationReceiptV1 reservation,
        Guid dispositionOperationId, string kind, string previousState, string nextState,
        int previousStateVersion, int previousCapacityVersion, int reservedCountBefore, int reservedCountAfter,
        string requestDigest, string evidenceDigest, string? authorityId, string? settlementIdentity,
        int? settlementRevision, string? settlementReceiptDigest, string? inputEventDigest,
        string? coverageDigest, IReadOnlyList<SyntheticCDispositionSourceDigestV1>? sourceEvidenceDigests,
        DateTimeOffset createdAtUtc)
    {
        var receipt = new SyntheticCDispositionReceiptV1(1, 1, SyntheticCDispositionEvidenceCodec.Issuer,
            kind, SyntheticCDispositionEvidenceCodec.DeterministicGuid($"C-DISPOSITION-RECEIPT|{dispositionOperationId:N}"),
            dispositionOperationId, reservation.OperationId, reservation.Scope.BIntentId,
            reservation.ReservationId, reservation.ReceiptId, reservation.RequestDigest, reservation.ReceiptDigest,
            reservation.Scope.AccountId.ToString("D"), reservation.Scope.Environment, reservation.Scope.DealId,
            reservation.Scope.DealGeneration, reservation.Scope.StrategyRevision, previousState, nextState,
            previousStateVersion, checked(previousStateVersion + 1), previousCapacityVersion,
            checked(previousCapacityVersion + 1), reservedCountBefore, reservedCountAfter,
            requestDigest, evidenceDigest, authorityId, settlementIdentity, settlementRevision,
            settlementReceiptDigest, inputEventDigest, coverageDigest,
            sourceEvidenceDigests ?? Array.Empty<SyntheticCDispositionSourceDigestV1>(), createdAtUtc, string.Empty);
        return receipt with { ReceiptDigest = SyntheticCDispositionEvidenceCodec.ComputeReceiptDigest(receipt) };
    }

    private static async Task AdvanceCStateAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid operationId, CMutableReservation current, string nextState,
        SyntheticCDispositionReceiptV1 receipt, bool decrementCapacity, CancellationToken cancellationToken)
    {
        await using (var capacity = connection.CreateCommand())
        {
            capacity.Transaction = transaction;
            capacity.CommandText = """
                UPDATE c_capacity SET version=$nextVersion,reserved_count=$nextCount
                WHERE id=1 AND version=$priorVersion AND reserved_count=$priorCount
                """;
            capacity.Parameters.AddWithValue("$nextVersion", receipt.NextCapacityVersion);
            capacity.Parameters.AddWithValue("$nextCount", receipt.ReservedCountAfter);
            capacity.Parameters.AddWithValue("$priorVersion", current.CapacityVersion);
            capacity.Parameters.AddWithValue("$priorCount", current.ReservedCount);
            if (await capacity.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("C capacity compare-and-swap failed during disposition.");
        }
        await using (var state = connection.CreateCommand())
        {
            state.Transaction = transaction;
            state.CommandText = """
                UPDATE c_reservation_state SET current_status=$nextState,state_version=$nextStateVersion,
                    last_disposition_receipt_id=$receiptId
                WHERE operation_id=$operation AND current_status=$priorState AND state_version=$priorStateVersion
                """;
            state.Parameters.AddWithValue("$nextState", nextState);
            state.Parameters.AddWithValue("$nextStateVersion", receipt.NextStateVersion);
            state.Parameters.AddWithValue("$receiptId", receipt.ReceiptId.ToString("D"));
            state.Parameters.AddWithValue("$operation", operationId.ToString("D"));
            state.Parameters.AddWithValue("$priorState", current.Status);
            state.Parameters.AddWithValue("$priorStateVersion", current.StateVersion);
            if (await state.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("C reservation state compare-and-swap failed during disposition.");
        }
        if (decrementCapacity && receipt.ReservedCountAfter != receipt.ReservedCountBefore - 1)
            throw new InvalidOperationException("C release disposition does not decrement capacity exactly once.");
    }

    private static async Task InsertDispositionReceiptAsync(SqliteConnection connection,
        SqliteTransaction transaction, SyntheticCDispositionReceiptV1 receipt,
        CancellationToken cancellationToken)
    {
        if (!SyntheticCDispositionEvidenceCodec.IsValidReceipt(receipt))
            throw new InvalidDataException("C disposition receipt failed its canonical integrity check before commit.");
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO c_disposition_receipts(receipt_id,disposition_operation_id,operation_id,
                request_digest,receipt_digest,receipt_json,created_at_utc)
            VALUES($receiptId,$dispositionOperation,$operation,$requestDigest,$receiptDigest,$receiptJson,$createdAt)
            """;
        insert.Parameters.AddWithValue("$receiptId", receipt.ReceiptId.ToString("D"));
        insert.Parameters.AddWithValue("$dispositionOperation", receipt.DispositionOperationId.ToString("D"));
        insert.Parameters.AddWithValue("$operation", receipt.OperationId.ToString("D"));
        insert.Parameters.AddWithValue("$requestDigest", receipt.RequestDigest);
        insert.Parameters.AddWithValue("$receiptDigest", receipt.ReceiptDigest);
        insert.Parameters.AddWithValue("$receiptJson", JsonSerializer.Serialize(receipt));
        insert.Parameters.AddWithValue("$createdAt", receipt.CreatedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string BuildExecutionScope(BcReservationReceiptScopeV1 scope) =>
        $"SYNTHETIC:{scope.Environment}:{scope.DealId:D}:{scope.DealGeneration}:{scope.StrategyRevision}";

    private sealed record CMutableReservation(BcReservationReceiptV1 Receipt, string Status,
        int StateVersion, int CapacityVersion, int ReservedCount);

    private static bool IsDigest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static async Task EnsureColumnAsync(SqliteConnection connection, string columnName, string columnType,
        CancellationToken cancellationToken)
    {
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA table_info(c_reservations)";
        await using var reader = await pragma.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase)) return;
        }
        await reader.DisposeAsync();
        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE c_reservations ADD COLUMN {columnName} {columnType}";
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }
}
