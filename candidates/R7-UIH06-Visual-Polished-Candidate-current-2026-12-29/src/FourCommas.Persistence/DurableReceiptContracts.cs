using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FourCommas.Persistence;

public sealed record DurableOperationRequest(
    Guid IntentId,
    Guid OperationId,
    int ContractVersion,
    string AccountScope,
    string ExecutionScope,
    IReadOnlyDictionary<string, string> Fields,
    string RequestDigest)
{
    public static DurableOperationRequest Create(
        Guid intentId, Guid operationId, int contractVersion, string accountScope, string executionScope,
        IReadOnlyDictionary<string, string> fields)
    {
        var copy = SortFields(fields);
        var request = new DurableOperationRequest(intentId, operationId, contractVersion, accountScope, executionScope, copy, string.Empty);
        return request with { RequestDigest = Digest(request.CanonicalJson()) };
    }

    public string CanonicalJson() => JsonSerializer.Serialize(new CanonicalRequest(
        ContractVersion, OperationId.ToString("N"), IntentId.ToString("N"), AccountScope, ExecutionScope,
        SortFields(Fields)));

    public void Validate()
    {
        if (IntentId == Guid.Empty || OperationId == Guid.Empty || ContractVersion != 1 ||
            string.IsNullOrWhiteSpace(AccountScope) || string.IsNullOrWhiteSpace(ExecutionScope) ||
            Fields.Count == 0 || Fields.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Value is null) ||
            !IsDigest(RequestDigest) || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(RequestDigest), Convert.FromHexString(Digest(CanonicalJson()))))
        {
            throw new InvalidReceiptContractException("Operation request is malformed or its canonical SHA-256 digest does not match.");
        }
    }

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit) && value == value.ToLowerInvariant();
    internal static SortedDictionary<string, string> SortFields(IEnumerable<KeyValuePair<string, string>> fields)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in fields) sorted.Add(field.Key, field.Value);
        return sorted;
    }

    private sealed record CanonicalRequest(
        [property: JsonPropertyOrder(0)] int ContractVersion,
        [property: JsonPropertyOrder(1)] string OperationId,
        [property: JsonPropertyOrder(2)] string IntentId,
        [property: JsonPropertyOrder(3)] string AccountScope,
        [property: JsonPropertyOrder(4)] string ExecutionScope,
        [property: JsonPropertyOrder(5)] SortedDictionary<string, string> Fields);
}

public sealed record ReservationReceiptV1(
    Guid OperationId,
    Guid IntentId,
    int ContractVersion,
    string ReceiptId,
    string RequestDigest,
    string AccountScope,
    string ExecutionScope,
    string RecoveryState,
    IReadOnlyList<string> EvidenceReferences,
    IReadOnlyDictionary<string, string> Fields,
    string ReceiptDigest)
{
    public static ReservationReceiptV1 Create(
        Guid operationId, Guid intentId, int contractVersion, string receiptId, string requestDigest,
        string accountScope, string executionScope, string recoveryState,
        IReadOnlyList<string> evidenceReferences, IReadOnlyDictionary<string, string> fields)
    {
        var receipt = new ReservationReceiptV1(operationId, intentId, contractVersion, receiptId, requestDigest,
            accountScope, executionScope, recoveryState, evidenceReferences.Order(StringComparer.Ordinal).ToArray(),
            DurableOperationRequest.SortFields(fields), string.Empty);
        return receipt with { ReceiptDigest = DurableOperationRequest.Digest(receipt.CanonicalJson()) };
    }

    public string CanonicalJson() => JsonSerializer.Serialize(new CanonicalReceipt(
        ContractVersion, OperationId.ToString("N"), IntentId.ToString("N"), ReceiptId, RequestDigest, AccountScope, ExecutionScope,
        RecoveryState, EvidenceReferences.Order(StringComparer.Ordinal).ToArray(),
        DurableOperationRequest.SortFields(Fields)));

    public string EvidenceReferencesJson() => JsonSerializer.Serialize(EvidenceReferences.Order(StringComparer.Ordinal).ToArray());

    public void Validate()
    {
        if (OperationId == Guid.Empty || IntentId == Guid.Empty || ContractVersion != 1 ||
            string.IsNullOrWhiteSpace(ReceiptId) || !DurableOperationRequest.IsDigest(RequestDigest) || string.IsNullOrWhiteSpace(AccountScope) ||
            string.IsNullOrWhiteSpace(ExecutionScope) || RecoveryState is not ("Committed" or "Recovered") ||
            EvidenceReferences.Any(string.IsNullOrWhiteSpace) || Fields.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Value is null) ||
            !DurableOperationRequest.IsDigest(ReceiptDigest) || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(ReceiptDigest), Convert.FromHexString(DurableOperationRequest.Digest(CanonicalJson()))))
        {
            throw new InvalidReceiptContractException("Receipt is malformed or its canonical SHA-256 digest does not match.");
        }
    }

    private sealed record CanonicalReceipt(
        [property: JsonPropertyOrder(0)] int ContractVersion,
        [property: JsonPropertyOrder(1)] string OperationId,
        [property: JsonPropertyOrder(2)] string IntentId,
        [property: JsonPropertyOrder(3)] string ReceiptId,
        [property: JsonPropertyOrder(4)] string RequestDigest,
        [property: JsonPropertyOrder(5)] string AccountScope,
        [property: JsonPropertyOrder(6)] string ExecutionScope,
        [property: JsonPropertyOrder(7)] string RecoveryState,
        [property: JsonPropertyOrder(8)] string[] EvidenceReferences,
        [property: JsonPropertyOrder(9)] SortedDictionary<string, string> Fields);
}

public sealed record DurableOperationRowView(
    Guid IntentId, Guid OperationId, int ContractVersion, string RequestDigest,
    string AccountScope, string ExecutionScope, string RequestPayloadJson, string State,
    long IntentVersion, DateTimeOffset PreparedAtUtc);

public sealed record DurableReceiptBinding(
    Guid IntentId, Guid OperationId, int ContractVersion, string ReceiptId,
    string RequestDigest, string ReceiptDigest, string AccountScope, string ExecutionScope,
    long IntentVersion, string RecoveryState, string BindingState,
    string EvidenceReferencesJson, string ReceiptPayloadJson, DateTimeOffset BoundAtUtc,
    bool WasReplay);

public sealed record ReceiptRecoveryResult(ReceiptRecoveryOutcome Outcome, long IntentVersion, string? ReceiptId);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReceiptRecoveryOutcome { Recovered, AlreadyRecovered, UnknownRetained }

public interface IReservationReceiptLookup
{
    Task<ReservationReceiptV1?> LoadReceiptAsync(Guid operationId, string requestDigest, CancellationToken cancellationToken = default);
}

public sealed class InvalidReceiptContractException(string message) : InvalidOperationException(message);
public sealed class DurableOperationConflictException(string message) : InvalidOperationException(message);
public sealed class DurableIntentConcurrencyException(string message, Exception? inner = null) : InvalidOperationException(message, inner);
