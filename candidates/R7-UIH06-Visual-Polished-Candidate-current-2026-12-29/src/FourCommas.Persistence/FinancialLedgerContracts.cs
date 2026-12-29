using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FourCommas.Domain.Trading;

namespace FourCommas.Persistence;

public enum FinancialCorrectionTreatment { None, Unresolved, AdditiveAdjustment, ReplaceParent }
public enum FinancialEventAppendDisposition { Added, ExactReplay, Conflict }
public enum FinancialHistoryCoverageDisposition { Added, ExactReplay, Conflict }
public enum FinancialSettlementDisposition { Created, ExactReplay, Blocked, Conflict }

/// <summary>Persistence envelope; the wrapped FinancialEvent remains the domain authority.</summary>
public sealed record FinancialEventEvidenceV1(FinancialEvent Event, string SourceSystemId,
    string NativeSourceId, string? DealScope, long? DealRevision,
    bool EvidenceComplete, FinancialCorrectionTreatment CorrectionTreatment,
    string? CorrectionAuthorizationReference, IReadOnlyList<string> EvidenceReferences);

/// <summary>Complete local coverage evidence. It is not an issuer-wide atomic watermark.</summary>
public sealed record FinancialHistoryCoverageV1(Guid CoverageId, FinancialEventSource Source,
    string SourceSystemId, string AccountScope, Guid DealId, string Environment, string? DealScope,
    DateTimeOffset IntervalStartUtc, DateTimeOffset IntervalEndUtc, string SourceRevision,
    string ResponseDigest, int PageCount, int TotalReturnedCount, int FinalPageReturnedCount,
    int MaximumPageSize, bool Saturated, bool PaginationAmbiguous,
    bool ExhaustiveRetrievalVerified, string? ExhaustionContractReference,
    bool SequenceAuthorityDefined, long? FirstSequence, long? LastSequence, long SequenceGapCount,
    bool RecordsComplete, DateTimeOffset ObservedAtUtc, string ContractVersion);

public sealed record FinancialSettlementRequestV1(string SettlementIdentity, int Revision,
    string AccountScope, Guid DealId, string Environment, string? DealScope, DateTimeOffset HistoryStartUtc,
    DateTimeOffset HistoryEndUtc, IReadOnlyList<FinancialEventSource> RequiredSources,
    string SourceContractRevision, DateTimeOffset RequestedAtUtc);

public sealed record FinancialEventAppendResult(FinancialEventAppendDisposition Disposition,
    Guid? EventId, string? ConflictCode);
public sealed record FinancialHistoryCoverageResult(FinancialHistoryCoverageDisposition Disposition,
    Guid CoverageId, string CoverageDigest, string? ConflictCode);
public sealed record FinancialSettlementResult(FinancialSettlementDisposition Disposition,
    Guid? ReceiptId, string? ReceiptDigest, IReadOnlyDictionary<string, string> Totals,
    IReadOnlyList<string> Reasons);
public sealed record FinancialSettlementReceipt(string SettlementIdentity, int Revision,
    string ReceiptDigest, string InputEventDigest, string CoverageDigest,
    IReadOnlyDictionary<string, string> Totals, DateTimeOffset CreatedAtUtc);

public interface IFinancialEventStore
{
    Task<FinancialEventAppendResult> AppendEventAsync(FinancialEventEvidenceV1 input,
        CancellationToken cancellationToken = default);
    /// <summary>Atomically appends or replays one order's complete immutable fill set.</summary>
    Task<IReadOnlyList<FinancialEventAppendResult>> AppendFillBatchAtomicallyAsync(
        IReadOnlyList<FinancialEventEvidenceV1> inputs, CancellationToken cancellationToken = default);
    Task<FinancialHistoryCoverageResult> RecordHistoryCoverageAsync(FinancialHistoryCoverageV1 input,
        CancellationToken cancellationToken = default);
    Task<FinancialSettlementResult> CreateSettlementAsync(FinancialSettlementRequestV1 request,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Reads an immutable historical settlement revision and validates the receipt and linked evidence.
    /// This overload does not compare the receipt with the current event or coverage sets. Use the
    /// request-bound overload when the caller must verify a settlement against current scoped evidence.
    /// </summary>
    Task<FinancialSettlementReceipt?> ReadSettlementAsync(string settlementIdentity, int revision,
        CancellationToken cancellationToken = default);
    Task<FinancialSettlementReceipt?> ReadSettlementAsync(FinancialSettlementRequestV1 expectedRequest,
        CancellationToken cancellationToken = default);
}

/// <summary>Test-only seam; production default performs no injected action.</summary>
public interface IB06PersistenceFaultInjector
{
    ValueTask AfterFinancialEventInsertedAsync(CancellationToken cancellationToken = default);
    ValueTask AfterSettlementReceiptInsertedAsync(CancellationToken cancellationToken = default);
}

public sealed class FinancialLedgerContractException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class FinancialCanonicalJson
{
    public static string Canonicalize(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false, SkipValidation = false }))
            Write(document.RootElement, writer);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string Digest(string canonicalJson) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson))).ToLowerInvariant();

    private static void Write(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) Write(item, writer);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: writer.WriteStringValue(element.GetString()); break;
            case JsonValueKind.Number: writer.WriteRawValue(element.GetRawText(), skipInputValidation: false); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new JsonException("Unsupported JSON token in canonical evidence.");
        }
    }
}
