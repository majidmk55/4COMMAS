using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

/// <summary>Test-only fake. It never opens a socket and never talks to an exchange.</summary>
internal sealed class DeterministicOrderSimulator
{
    private readonly ConcurrentDictionary<string, (string RequestHash, SimulatedOrderResult Result)> accepted = new(StringComparer.Ordinal);
    public int AcceptedCount => accepted.Count;

    public Task<SimulatedOrderResult> SubmitAsync(OrderIntent intent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestFingerprint = string.Join('|', intent.BotId.ToString("N"), intent.DealId.ToString("N"),
            intent.AccountId.ToString("N"), intent.Symbol, intent.Kind.ToString(),
            intent.RequestedAmount.ToString(CultureInfo.InvariantCulture), intent.AmountUnit.ToString());
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestFingerprint)));
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(intent.IdempotencyKey));
        var id = Convert.ToHexString(digest.AsSpan(0, 8));
        var result = new SimulatedOrderResult($"SIM-{id}", OrderRecordStatus.Filled, intent.RequestedAmount, intent.AmountUnit);
        var acceptedEntry = accepted.GetOrAdd(intent.IdempotencyKey, _ => (requestHash, result));
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(acceptedEntry.RequestHash), Convert.FromHexString(requestHash)))
            throw new InvalidOperationException("Synthetic idempotency key was reused for a different request.");
        return Task.FromResult(acceptedEntry.Result);
    }
}

internal sealed record SimulatedOrderResult(string VenueOrderId, OrderRecordStatus Status,
    decimal FilledAmount, RequestedAmountUnit AmountUnit);
