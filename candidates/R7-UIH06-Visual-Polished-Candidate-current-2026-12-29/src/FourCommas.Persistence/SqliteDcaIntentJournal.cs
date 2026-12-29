using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FourCommas.Domain.Trading;
using Microsoft.Data.Sqlite;

namespace FourCommas.Persistence;

/// <summary>
/// Synthetic, isolated SQLite implementation of the Session B coordinator journal seam.
/// It is not registered in product DI and does not dispatch orders.
/// </summary>
public sealed class SqliteDcaIntentJournal : IDcaIntentJournal
{
    private const int SchemaVersion = 1;
    private readonly string _connectionString;
    private readonly JsonSerializerOptions _jsonOptions;

    public SqliteDcaIntentJournal(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        _jsonOptions.Converters.Add(new OrderIntentJsonConverter());
        Initialize();
    }

    public DcaJournalResult PersistIntent(DcaScopedIntent intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        if (intent.Scope is null || !intent.Scope.IsValid || intent.Intent is null ||
            intent.Intent.Id == Guid.Empty || intent.State != DcaCoordinatedOrderState.Durable ||
            intent.AggregateVersion <= 0 || intent.Sequence <= 0 || intent.CreationEventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(intent.CommandFingerprint))
            return Failure;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadState(connection, transaction, intent.Scope.Key);
        if (current is null)
            return Failure;

        var snapshot = current.Snapshot;
        var expectedVersion = intent.AggregateVersion - 1;
        if (!snapshot.Complete || snapshot.Version != expectedVersion || intent.Sequence != snapshot.Sequence + 1)
            return Failure;
        if (snapshot.Intents.Any(x => x.Intent.Id == intent.Intent.Id ||
                                      x.Intent.IdempotencyKey == intent.Intent.IdempotencyKey) ||
            snapshot.EventFingerprints.ContainsKey(intent.CreationEventId))
            return Failure;

        var events = new Dictionary<Guid, string>(snapshot.EventFingerprints)
        {
            [intent.CreationEventId] = intent.CommandFingerprint
        };
        var next = snapshot with
        {
            Version = intent.AggregateVersion,
            Sequence = intent.Sequence,
            Intents = snapshot.Intents.Append(intent).OrderBy(x => x.Intent.Id).ToArray(),
            EventFingerprints = events,
            Acknowledgements = snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>(),
            ApprovedAveragingOrderLimit = intent.Intent.Kind == OrderIntentKind.Averaging
                ? intent.ApprovedAveragingOrderLimit
                : snapshot.ApprovedAveragingOrderLimit
        };

        return WriteState(connection, transaction, current.Version, next)
            ? Success("intent")
            : Failure;
    }

    public DcaJournalResult MarkUnknownBeforeEffect(Guid intentId, string scopeKey, long expectedAggregateVersion)
    {
        if (intentId == Guid.Empty || string.IsNullOrWhiteSpace(scopeKey) || expectedAggregateVersion < 0)
            return Failure;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadState(connection, transaction, scopeKey);
        if (current is null || !current.Snapshot.Complete || current.Version != expectedAggregateVersion)
            return Failure;

        var index = current.Snapshot.Intents.ToList().FindIndex(x => x.Intent.Id == intentId);
        if (index < 0)
            return Failure;
        var intent = current.Snapshot.Intents[index];
        if (intent.Scope.Key != scopeKey || intent.State != DcaCoordinatedOrderState.Durable)
            return Failure;

        var updated = intent with
        {
            State = DcaCoordinatedOrderState.Unknown,
            AggregateVersion = expectedAggregateVersion + 1
        };
        var intents = current.Snapshot.Intents.ToArray();
        intents[index] = updated;
        var next = current.Snapshot with
        {
            Version = expectedAggregateVersion + 1,
            Intents = intents
        };

        // The UNKNOWN intent, aggregate CAS and recovery snapshot share one SQLite commit.
        return WriteState(connection, transaction, current.Version, next)
            ? Success("unknown-claim")
            : Failure;
    }

    public DcaJournalResult PersistObservation(DcaRecoverySnapshot snapshot, Guid eventId, string fingerprint,
        long expectedAggregateVersion)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.Complete || string.IsNullOrWhiteSpace(snapshot.ScopeKey) || eventId == Guid.Empty ||
            string.IsNullOrWhiteSpace(fingerprint) || expectedAggregateVersion < 0 ||
            snapshot.Version != expectedAggregateVersion + 1 ||
            !snapshot.EventFingerprints.TryGetValue(eventId, out var recordedFingerprint) ||
            recordedFingerprint != fingerprint || !IsStructurallyConsistent(snapshot))
            return Failure;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadState(connection, transaction, snapshot.ScopeKey);
        if (current is null || !current.Snapshot.Complete || current.Version != expectedAggregateVersion)
            return Failure;
        if (snapshot.Sequence != current.Snapshot.Sequence + 1 ||
            current.Snapshot.EventFingerprints.ContainsKey(eventId))
            return Failure;
        if (snapshot.Intents.Count != current.Snapshot.Intents.Count ||
            snapshot.EventFingerprints.Count != current.Snapshot.EventFingerprints.Count + 1 ||
            snapshot.Fills.Count < current.Snapshot.Fills.Count ||
            snapshot.Fills.Count > current.Snapshot.Fills.Count + 1 ||
            (snapshot.Acknowledgements?.Count ?? 0) < (current.Snapshot.Acknowledgements?.Count ?? 0) ||
            (snapshot.Acknowledgements?.Count ?? 0) > (current.Snapshot.Acknowledgements?.Count ?? 0) + 1 ||
            current.Snapshot.EventFingerprints.Any(x =>
                !snapshot.EventFingerprints.TryGetValue(x.Key, out var value) || value != x.Value))
            return Failure;
        foreach (var prior in current.Snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>())
            if (!(snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>()).Contains(prior)) return Failure;
        var newAcknowledgements = (snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>())
            .Except(current.Snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>()).ToArray();
        if (newAcknowledgements.Length == 1 &&
            (newAcknowledgements[0].EventId != eventId || newAcknowledgements[0].Sequence != snapshot.Sequence)) return Failure;
        var changedIntents = 0;
        foreach (var prior in current.Snapshot.Intents)
        {
            var next = snapshot.Intents.SingleOrDefault(x => x.Intent.Id == prior.Intent.Id);
            if (next is null)
                return Failure;
            // Risk values are lists that acquire new instances during journal deserialization.
            if (JsonSerializer.Serialize(next, _jsonOptions) != JsonSerializer.Serialize(prior, _jsonOptions))
            {
                changedIntents++;
                if (next.AggregateVersion != snapshot.Version || next.Sequence != snapshot.Sequence)
                    return Failure;
            }
        }
        if (changedIntents != 1 || current.Snapshot.Fills.Any(prior =>
                !snapshot.Fills.Any(next => next.VenueFillId == prior.VenueFillId && next == prior)))
            return Failure;
        return WriteState(connection, transaction, current.Version, snapshot)
            ? Success("observation")
            : Failure;
    }

    public IReadOnlyList<DcaScopedIntent> LoadScope(string scopeKey)
    {
        var state = LoadState(scopeKey);
        return state?.Snapshot.Intents ?? Array.Empty<DcaScopedIntent>();
    }

    public IReadOnlyDictionary<Guid, string> LoadEventFingerprints(string scopeKey)
    {
        var state = LoadState(scopeKey);
        return state?.Snapshot.EventFingerprints ?? new Dictionary<Guid, string>();
    }

    public DcaRecoverySnapshot? LoadRecovery(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
            return null;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadState(connection, transaction, scopeKey);
        if (current is not null)
        {
            transaction.Commit();
            return current.Snapshot;
        }

        var initial = EmptySnapshot(scopeKey);
        var json = Serialize(initial);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO dca_coordinator_journal
                (scope_key, schema_version, state_version, snapshot_json, snapshot_sha256)
            VALUES ($scope, $schema, 0, $snapshot, $hash);
            """;
        command.Parameters.AddWithValue("$scope", scopeKey);
        command.Parameters.AddWithValue("$schema", SchemaVersion);
        command.Parameters.AddWithValue("$snapshot", json);
        command.Parameters.AddWithValue("$hash", Hash(json));
        command.ExecuteNonQuery();
        var initialized = ReadState(connection, transaction, scopeKey);
        transaction.Commit();
        return initialized?.Snapshot;
    }

    /// <summary>Lookup only: does not create a missing journal or authorize a retry.</summary>
    public DcaRecoverySnapshot? FindExistingRecovery(string scopeKey)
    {
        var state = LoadState(scopeKey);
        return state is not null && state.Snapshot.Complete && IsStructurallyConsistent(state.Snapshot)
            ? state.Snapshot : null;
    }

    /// <summary>Returns persisted scope identities for reconciliation. It performs no writes.</summary>
    public IReadOnlyList<string> ListStoredScopeKeys()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT scope_key FROM dca_coordinator_journal ORDER BY scope_key;";
        using var reader = command.ExecuteReader();
        var scopes = new List<string>();
        while (reader.Read()) scopes.Add(reader.GetString(0));
        return scopes;
    }

    public DcaJournalResult PersistRecovery(DcaRecoverySnapshot snapshot, long expectedAggregateVersion)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.Complete || string.IsNullOrWhiteSpace(snapshot.ScopeKey) ||
            snapshot.Version < 0 || expectedAggregateVersion < 0 || !IsStructurallyConsistent(snapshot))
            return Failure;

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = ReadState(connection, transaction, snapshot.ScopeKey);
        if (current is null)
            return Failure;

        if (current.Version == snapshot.Version)
        {
            var same = current.Snapshot.Complete && Serialize(current.Snapshot) == Serialize(snapshot);
            if (same)
            {
                transaction.Commit();
                return Success("recovery-idempotent");
            }
            if (current.Snapshot.Complete)
                return Failure;
            // Repair only the deliberately incomplete intermediate observation at the same CAS version.
            if (expectedAggregateVersion + 1 != snapshot.Version)
                return Failure;
        }
        else if (current.Version != expectedAggregateVersion || snapshot.Version != expectedAggregateVersion + 1)
        {
            return Failure;
        }

        return WriteState(connection, transaction, current.Version, snapshot)
            ? Success("recovery")
            : Failure;
    }

    private State? LoadState(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
            return null;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT schema_version, state_version, snapshot_json, snapshot_sha256 FROM dca_coordinator_journal WHERE scope_key = $scope;";
        command.Parameters.AddWithValue("$scope", scopeKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Decode(reader, scopeKey) : null;
    }

    private static DcaRecoverySnapshot EmptySnapshot(string scopeKey) => new(
        scopeKey, true, 0, 0, Array.Empty<DcaScopedIntent>(), new Dictionary<Guid, string>(),
        Array.Empty<DcaFillObservation>(), 0m, true, false, false, null, false, null);

    private void Initialize()
    {
        using var connection = Open();
        using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode=WAL;";
            wal.ExecuteScalar();
        }
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS dca_coordinator_journal (
                scope_key TEXT NOT NULL PRIMARY KEY,
                schema_version INTEGER NOT NULL,
                state_version INTEGER NOT NULL,
                snapshot_json TEXT NOT NULL,
                snapshot_sha256 TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=10000; PRAGMA synchronous=FULL;";
        command.ExecuteNonQuery();
        return connection;
    }

    private State? ReadState(SqliteConnection connection, SqliteTransaction transaction, string scopeKey)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT schema_version, state_version, snapshot_json, snapshot_sha256 FROM dca_coordinator_journal WHERE scope_key = $scope;";
        command.Parameters.AddWithValue("$scope", scopeKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Decode(reader, scopeKey) : null;
    }

    private State? Decode(SqliteDataReader reader, string expectedScope)
    {
        if (reader.GetInt32(0) != SchemaVersion)
            return null;
        var version = reader.GetInt64(1);
        var json = reader.GetString(2);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Hash(json)), Encoding.ASCII.GetBytes(reader.GetString(3))))
            return null;
        var snapshot = JsonSerializer.Deserialize<DcaRecoverySnapshot>(json, _jsonOptions);
        if (snapshot is null || snapshot.ScopeKey != expectedScope || snapshot.Version != version)
            return null;
        return new State(version, snapshot);
    }

    private bool WriteState(SqliteConnection connection, SqliteTransaction transaction, long expectedVersion,
        DcaRecoverySnapshot snapshot)
    {
        var json = Serialize(snapshot);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE dca_coordinator_journal
            SET state_version = $version, snapshot_json = $snapshot, snapshot_sha256 = $hash
            WHERE scope_key = $scope AND schema_version = $schema AND state_version = $expected;
            """;
        command.Parameters.AddWithValue("$version", snapshot.Version);
        command.Parameters.AddWithValue("$snapshot", json);
        command.Parameters.AddWithValue("$hash", Hash(json));
        command.Parameters.AddWithValue("$scope", snapshot.ScopeKey);
        command.Parameters.AddWithValue("$schema", SchemaVersion);
        command.Parameters.AddWithValue("$expected", expectedVersion);
        if (command.ExecuteNonQuery() != 1)
            return false;
        transaction.Commit();
        return true;
    }

    private string Serialize(DcaRecoverySnapshot snapshot) => JsonSerializer.Serialize(snapshot, _jsonOptions);

    private static bool IsStructurallyConsistent(DcaRecoverySnapshot snapshot)
    {
        if (snapshot.Intents is null || snapshot.EventFingerprints is null || snapshot.Fills is null ||
            snapshot.Version < 0 || snapshot.Sequence < 0 || snapshot.ExposureQuantity < 0 && !snapshot.Quarantined)
            return false;
        if (snapshot.Intents.Any(x => x.Scope.Key != snapshot.ScopeKey || x.Intent.Id == Guid.Empty ||
                                      x.AggregateVersion > snapshot.Version || x.Sequence > snapshot.Sequence))
            return false;
        if (snapshot.Intents.Select(x => x.Intent.Id).Distinct().Count() != snapshot.Intents.Count ||
            snapshot.Intents.Select(x => x.Intent.IdempotencyKey).Distinct(StringComparer.Ordinal).Count() != snapshot.Intents.Count)
            return false;
        foreach (var intent in snapshot.Intents)
            if (!snapshot.EventFingerprints.TryGetValue(intent.CreationEventId, out var fingerprint) ||
                fingerprint != intent.CommandFingerprint)
                return false;
        if (snapshot.Fills.Select(x => x.VenueFillId).Distinct(StringComparer.Ordinal).Count() != snapshot.Fills.Count)
            return false;
        if (!snapshot.Fills.All(x => x.Scope.Key == snapshot.ScopeKey &&
            snapshot.Intents.Any(i => i.Intent.Id == x.IntentId))) return false;
        var acknowledgements = snapshot.Acknowledgements ?? Array.Empty<DcaAcknowledgementObservation>();
        if (acknowledgements.Select(x => x.EventId).Distinct().Count() != acknowledgements.Count) return false;
        return acknowledgements.All(x => x.Scope is not null && x.Scope.Key == snapshot.ScopeKey && x.Source != DcaObservationSource.WebSocketHint &&
            x.EventId != Guid.Empty && x.Sequence > 0 && x.Sequence <= snapshot.Sequence && x.ExpectedVersion >= 0 &&
            x.ExpectedVersion < snapshot.Version && !string.IsNullOrWhiteSpace(x.EvidenceId) &&
            snapshot.Intents.Any(i => i.Intent.Id == x.IntentId) &&
            snapshot.EventFingerprints.TryGetValue(x.EventId, out var fingerprint) &&
            fingerprint == AcknowledgementFingerprint(x));
    }

    private static string AcknowledgementFingerprint(DcaAcknowledgementObservation acknowledgement)
    {
        var value = new
        {
            Scope = acknowledgement.Scope.Key, acknowledgement.IntentId, acknowledgement.Source,
            acknowledgement.ObservedAtUtc, acknowledgement.EventId, acknowledgement.Sequence,
            acknowledgement.ExpectedVersion, acknowledgement.EvidenceId
        };
        return "ACK|" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        })));
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static DcaJournalResult Success(string operation) => new(true, $"sqlite-{operation}-{Guid.NewGuid():N}");
    private static DcaJournalResult Failure => new(false, string.Empty);
    private sealed record State(long Version, DcaRecoverySnapshot Snapshot);

    private sealed class OrderIntentJsonConverter : JsonConverter<OrderIntent>
    {
        public override OrderIntent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var intent = OrderIntent.Create(
                root.GetProperty("BotId").GetGuid(), root.GetProperty("DealId").GetGuid(),
                root.GetProperty("AccountId").GetGuid(), root.GetProperty("Symbol").GetString()!,
                root.GetProperty("Kind").Deserialize<OrderIntentKind>(options),
                root.GetProperty("RequestedAmount").GetDecimal(),
                root.GetProperty("AmountUnit").Deserialize<RequestedAmountUnit>(options),
                root.GetProperty("CreatedAtUtc").GetDateTimeOffset(),
                root.GetProperty("IdempotencyKey").GetString());
            var id = root.GetProperty("Id").GetGuid();
            if (intent.Id != id)
            {
                var ctor = typeof(OrderIntent).GetConstructor(
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                    binder: null,
                    [typeof(Guid), typeof(Guid), typeof(Guid), typeof(Guid), typeof(string), typeof(OrderIntentKind),
                     typeof(decimal), typeof(RequestedAmountUnit), typeof(DateTimeOffset), typeof(string), typeof(OrderIntentState)],
                    modifiers: null);
                if (ctor is null)
                    throw new JsonException("OrderIntent constructor is unavailable.");
                intent = (OrderIntent)ctor.Invoke([
                    id, root.GetProperty("BotId").GetGuid(), root.GetProperty("DealId").GetGuid(),
                    root.GetProperty("AccountId").GetGuid(), root.GetProperty("Symbol").GetString()!,
                    root.GetProperty("Kind").Deserialize<OrderIntentKind>(options),
                    root.GetProperty("RequestedAmount").GetDecimal(),
                    root.GetProperty("AmountUnit").Deserialize<RequestedAmountUnit>(options),
                    root.GetProperty("CreatedAtUtc").GetDateTimeOffset(),
                    root.GetProperty("IdempotencyKey").GetString()!,
                    root.GetProperty("State").Deserialize<OrderIntentState>(options)]);
            }
            return intent;
        }

        public override void Write(Utf8JsonWriter writer, OrderIntent value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("Id", value.Id);
            writer.WriteString("BotId", value.BotId);
            writer.WriteString("DealId", value.DealId);
            writer.WriteString("AccountId", value.AccountId);
            writer.WriteString("Symbol", value.Symbol);
            writer.WriteNumber("Kind", (int)value.Kind);
            writer.WriteNumber("RequestedAmount", value.RequestedAmount);
            writer.WriteNumber("AmountUnit", (int)value.AmountUnit);
            writer.WriteString("CreatedAtUtc", value.CreatedAtUtc);
            writer.WriteString("IdempotencyKey", value.IdempotencyKey);
            writer.WriteNumber("State", (int)value.State);
            writer.WriteEndObject();
        }
    }
}
