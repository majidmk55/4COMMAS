using FourCommas.Persistence.Entities;

namespace FourCommas.Persistence;

/// <summary>Looks up an already committed receipt by the original operation and digest; it never dispatches or resends.</summary>
public sealed class IntentReceiptRecoveryService(IDurableIntentStore store, IReservationReceiptLookup receiptLookup)
{
    public async Task<ReceiptRecoveryResult> RecoverAsync(Guid intentId, CancellationToken cancellationToken = default)
    {
        var operation = await store.FindOperationAsync(intentId, cancellationToken)
            ?? throw new KeyNotFoundException("No durable operation exists for recovery.");
        var existing = await store.FindReceiptBindingAsync(intentId, cancellationToken);
        if (existing is not null) return new ReceiptRecoveryResult(ReceiptRecoveryOutcome.AlreadyRecovered, existing.IntentVersion, existing.ReceiptId);

        // The lookup contract is idempotent and read-only. Absence or disagreement never triggers a resend.
        var receipt = await receiptLookup.LoadReceiptAsync(operation.OperationId, operation.RequestDigest, cancellationToken);
        if (receipt is null)
        {
            var version = operation.State == "Unknown"
                ? operation.IntentVersion
                : await store.MarkOperationUnknownAsync(intentId, operation.IntentVersion, cancellationToken);
            return new ReceiptRecoveryResult(ReceiptRecoveryOutcome.UnknownRetained, version, null);
        }
        receipt.Validate();
        if (receipt.OperationId != operation.OperationId || receipt.IntentId != intentId || receipt.ContractVersion != operation.ContractVersion || receipt.RequestDigest != operation.RequestDigest)
            throw new InvalidReceiptContractException("Recovered receipt does not match the exact durable operation identity and version.");
        if (receipt.AccountScope != operation.AccountScope || receipt.ExecutionScope != operation.ExecutionScope)
            throw new InvalidReceiptContractException("Recovered receipt scope does not match the durable operation scope.");

        try
        {
            var binding = await store.BindReceiptAsync(intentId, operation.IntentVersion, receipt, cancellationToken);
            return new ReceiptRecoveryResult(binding.WasReplay ? ReceiptRecoveryOutcome.AlreadyRecovered : ReceiptRecoveryOutcome.Recovered,
                binding.IntentVersion, binding.ReceiptId);
        }
        catch (DurableIntentConcurrencyException)
        {
            var raced = await store.FindReceiptBindingAsync(intentId, cancellationToken);
            if (raced is not null && raced.OperationId == operation.OperationId && raced.RequestDigest == operation.RequestDigest && raced.ReceiptDigest == receipt.ReceiptDigest)
                return new ReceiptRecoveryResult(ReceiptRecoveryOutcome.AlreadyRecovered, raced.IntentVersion, raced.ReceiptId);
            throw;
        }
    }
}
