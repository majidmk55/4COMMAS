using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

internal static class SyntheticExitProjectionReadback
{
    internal static async Task<bool> VerifyAsync(TradingDbContext db, DcaScopedIntent source, CancellationToken ct)
    {
        var i = source.Intent;
        var row = await db.OrderIntents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == i.Id, ct);
        if (row is null || row.BotId != i.BotId || row.DealId != i.DealId ||
            row.AccountId != i.AccountId || row.Symbol != i.Symbol || row.Kind != i.Kind.ToString() ||
            row.RequestedAmount != i.RequestedAmount || row.AmountUnit != i.AmountUnit.ToString() ||
            row.IdempotencyKey != i.IdempotencyKey || row.CreatedAtUtc != i.CreatedAtUtc || row.State != "Durable")
            return false;
        var markers = await db.DomainEvents.AsNoTracking().Where(x => x.AggregateId == i.Id &&
            x.EventType == "CoordinatorIntentProjectedV2").ToListAsync(ct);
        if (markers.Count != 1) return false;
        try
        {
            using var doc = JsonDocument.Parse(markers[0].PayloadJson);
            var root = doc.RootElement;
            var digest = root.GetProperty("Digest").GetString();
            var risk = source.DispatchBinding?.RiskV2;
            var riskPayload = risk is null ? null : JsonSerializer.Serialize(risk);
            return root.GetProperty("SchemaVersion").GetInt32() == 2 &&
                root.GetProperty("ScopeKey").GetString() == source.Scope.Key &&
                !string.IsNullOrWhiteSpace(digest) && digest.Length == 64 &&
                digest.All(Uri.IsHexDigit) &&
                root.GetProperty("RiskDigest").GetString() == risk?.Digest &&
                root.GetProperty("RiskPayloadJson").GetString() == riskPayload &&
                root.GetProperty("SourceVersion").GetInt64() > 0 &&
                root.GetProperty("SourceVersion").GetInt64() <= source.AggregateVersion &&
                source.CreationEventId != Guid.Empty && !string.IsNullOrWhiteSpace(source.CommandFingerprint);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        { return false; }
    }
}
