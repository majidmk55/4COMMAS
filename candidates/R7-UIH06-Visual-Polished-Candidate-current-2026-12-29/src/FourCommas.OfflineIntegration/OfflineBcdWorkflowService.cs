using System.Security.Cryptography;
using System.Text;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;

namespace FourCommas.OfflineIntegration;

public sealed record OfflineBcdStatus(bool Enabled, string Mode, string Dispatch, string Recovery,
    string LastOutcome);

/// <summary>Local synthetic B/C/D workflow. It only creates a C hold after a W5 durable prepare.</summary>
public sealed class OfflineBcdWorkflowService(IDurableIntentStore bStore,
    SqliteSyntheticCReservationStore cStore, IntentReceiptRecoveryService recoveryService, bool enabled)
{
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private volatile string lastOutcome = "not-started";

    public OfflineBcdStatus Snapshot() => new(enabled, enabled ? "synthetic-offline" : "disabled",
        "disabled", "same-operation-same-digest-only", lastOutcome);

    public async Task<BcReservationReceiptV1> ReserveAndBindAsync(Guid intentId, long expectedBVersion,
        BcReservationReceiptRequestV1 request, string dResultJson, string canonicalDInput,
        CancellationToken cancellationToken = default, Action<string>? syntheticCommitObserver = null)
    {
        if (!enabled) throw new InvalidOperationException("Offline B/C/D workflow is disabled.");
        ArgumentNullException.ThrowIfNull(request);
        if (intentId == Guid.Empty || request.Scope.BIntentId != intentId || request.OperationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(canonicalDInput) || canonicalDInput.Length > 16_384)
            throw new InvalidDataException("B/C/D workflow identity or canonical D input is invalid.");

        var inputDigest = OfflineDResultAdapter.ComputeInputDigest(canonicalDInput);
        var dResult = OfflineDResultAdapter.Validate(dResultJson, inputDigest);
        var decisionDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dResultJson))).ToLowerInvariant();
        if (request.AmountNumerator != dResult.AmountNumerator || request.AmountDenominator != dResult.AmountDenominator ||
            request.DecisionDigest != decisionDigest || request.Scope.Environment != "SYNTHETIC" ||
            request.Scope.AccountId == Guid.Empty || request.Scope.DealId == Guid.Empty ||
            request.Scope.DealGeneration < 1 || request.Scope.StrategyRevision < 1 ||
            request.PolicyRevision < 1 || request.ConfigurationRevision < 1)
            throw new InvalidDataException("D output and synthetic C request scope do not match.");

        try
        {
            // Validate every C contract field before W5 is mutated, without persisting or reserving anything.
            _ = BcReservationReceiptCodec.Create(request, Guid.NewGuid(), Guid.NewGuid(), request.CapacityVersionBefore + 1);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Synthetic C reservation request failed receipt-contract validation.", ex);
        }

        var intent = await bStore.FindByIdempotencyKeyAsync(request.Scope.ClientOrderId, cancellationToken);
        if (intent is null || intent.Id != intentId || intent.AccountId != request.Scope.AccountId ||
            intent.DealId != request.Scope.DealId || intent.State != OrderIntentState.Durable)
            throw new InvalidDataException("C request does not match an existing durable B quote intent.");
        if (intent.AmountUnit != RequestedAmountUnit.QuoteNotional ||
            !TryAmountMatches(intent.RequestedAmount, request.AmountNumerator, request.AmountDenominator))
            throw new InvalidDataException("D amount does not match the durable B quote-notional intent.");

        var operationRequest = CreateOperationRequest(intentId, request, dResultJson, canonicalDInput, inputDigest);
        await operationGate.WaitAsync(cancellationToken);
        try
        {
            var existing = await bStore.FindOperationAsync(intentId, cancellationToken);
            if (existing is not null)
            {
                // This call checks that a retry carries the exact immutable request. Existing operations
                // never enter the C mutation path, including operations still in Prepared state.
                await bStore.PrepareOperationAsync(intentId, expectedBVersion, operationRequest, cancellationToken);
                return await RecoverExistingAsync(intentId, operationRequest, cancellationToken);
            }

            try
            {
                await bStore.PrepareOperationAsync(intentId, expectedBVersion, operationRequest, cancellationToken);
                syntheticCommitObserver?.Invoke("after-w5-operation-prepared");
            }
            catch
            {
                // A concurrent prepare may have won. Re-read and recover only; never assume this call owns C.
                var raced = await bStore.FindOperationAsync(intentId, CancellationToken.None);
                if (raced is null) throw;
                await bStore.PrepareOperationAsync(intentId, expectedBVersion, operationRequest, CancellationToken.None);
                return await RecoverExistingAsync(intentId, operationRequest, CancellationToken.None);
            }

            var cCommitted = false;
            try
            {
                await cStore.ReserveOrRecoverAsync(request, operationRequest, cancellationToken);
                cCommitted = true;
                syntheticCommitObserver?.Invoke("after-c-reservation-persisted");
                var recovery = await recoveryService.RecoverAsync(intentId, cancellationToken);
                if (recovery.Outcome == ReceiptRecoveryOutcome.UnknownRetained)
                {
                    lastOutcome = "unknown-retained-no-receipt";
                    throw new InvalidOperationException("C receipt is not available for read-only recovery. Operation remains UNKNOWN; no retry will create another reservation.");
                }

                var cReceipt = await cStore.FindCommittedReceiptAsync(request.OperationId, operationRequest.RequestDigest, cancellationToken)
                    ?? throw new InvalidDataException("W5 binding completed without a matching synthetic C receipt.");
                lastOutcome = recovery.Outcome == ReceiptRecoveryOutcome.Recovered ? "receipt-bound" : "receipt-recovered";
                return cReceipt;
            }
            catch (Exception ex)
            {
                await MarkUnknownBestEffortAsync(intentId);
                if (cCommitted)
                {
                    lastOutcome = "C-committed-B-unbound-hold-retained";
                    throw new InvalidOperationException("C committed the reservation but B binding did not complete. The hold is retained; retries are lookup-only for this exact operation and digest.", ex);
                }
                throw;
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    private async Task<BcReservationReceiptV1> RecoverExistingAsync(Guid intentId,
        DurableOperationRequest request, CancellationToken cancellationToken)
    {
        var recovery = await recoveryService.RecoverAsync(intentId, cancellationToken);
        if (recovery.Outcome == ReceiptRecoveryOutcome.UnknownRetained)
        {
            lastOutcome = "unknown-retained-no-receipt";
            throw new InvalidOperationException("No matching committed C receipt exists. Operation remains UNKNOWN; retries are lookup-only.");
        }

        var receipt = await cStore.FindCommittedReceiptAsync(request.OperationId, request.RequestDigest, cancellationToken)
            ?? throw new InvalidDataException("Normalized W5 binding has no matching synthetic C receipt evidence.");
        lastOutcome = recovery.Outcome == ReceiptRecoveryOutcome.Recovered ? "receipt-recovered" : "receipt-recovered";
        return receipt;
    }

    private async Task MarkUnknownBestEffortAsync(Guid intentId)
    {
        try
        {
            var operation = await bStore.FindOperationAsync(intentId, CancellationToken.None);
            if (operation?.State == "Prepared")
                await bStore.MarkOperationUnknownAsync(intentId, operation.IntentVersion, CancellationToken.None);
        }
        catch (DurableOperationConflictException)
        {
            // The operation may already be reconciled; recovery must inspect persisted state on retry.
        }
        catch (DurableIntentConcurrencyException)
        {
            // Preserve the original failure. A later read-only recovery observes the current durable version.
        }
        catch
        {
            // Preserve the original failure; inability to persist UNKNOWN is reported by the durable store's own state.
        }
    }

    private static DurableOperationRequest CreateOperationRequest(Guid intentId,
        BcReservationReceiptRequestV1 request, string dResultJson, string canonicalDInput, string inputDigest)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["c_request_digest"] = BcReservationReceiptCodec.ComputeRequestDigest(request),
            ["d_input_digest"] = inputDigest,
            ["d_result_json"] = dResultJson,
            ["canonical_d_input"] = canonicalDInput
        };
        return DurableOperationRequest.Create(intentId, request.OperationId, 1,
            request.Scope.AccountId.ToString("D"),
            $"SYNTHETIC:{request.Scope.Environment}:{request.Scope.DealId:D}:{request.Scope.DealGeneration}:{request.Scope.StrategyRevision}",
            fields);
    }

    private static bool TryAmountMatches(decimal expected, string numeratorText, string denominatorText)
    {
        if (!System.Numerics.BigInteger.TryParse(numeratorText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var numerator) ||
            !System.Numerics.BigInteger.TryParse(denominatorText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var denominator) || denominator <= 0)
            return false;
        var exact = FourCommas.Domain.Trading.ExactRational.Parse(expected.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return exact.Numerator * denominator == numerator * exact.Denominator;
    }
}
