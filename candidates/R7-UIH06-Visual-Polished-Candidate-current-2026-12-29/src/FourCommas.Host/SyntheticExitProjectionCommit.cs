using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

// A prepared marker precedes each synthetic fill. An applied marker and the
// deal-version increment commit together. Legacy unmarked fills remain held.
internal static class SyntheticExitProjectionCommit
{
    private static Guid Id(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    private static string Payload(DcaExecutionScope scope, Guid intent, Guid fill, decimal quantity, decimal price) =>
        JsonSerializer.Serialize(new { scope = scope.Key, intent, fill,
            quantity = quantity.ToString("G29", CultureInfo.InvariantCulture),
            price = price.ToString("G29", CultureInfo.InvariantCulture) });
    private static Guid Marker(DcaExecutionScope scope, Guid fill, bool applied) =>
        Id($"synthetic-exit-projection-v1|{scope.Key}|{fill:N}|{applied}");

    public static async Task PrepareAsync(IDbContextFactory<TradingDbContext> factory, DcaExecutionScope scope,
        Guid intent, Guid fill, decimal quantity, decimal price, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var id = Marker(scope, fill, false);
        var payload = Payload(scope, intent, fill, quantity, price);
        var existing = await db.DomainEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == id, ct);
        if (existing is not null)
        {
            Verify(existing, scope, payload, false);
            return;
        }
        db.DomainEvents.Add(Row(id, scope, payload, false));
        await db.SaveChangesAsync(ct);
    }

    public static async Task ValidateAsync(IDbContextFactory<TradingDbContext> factory, DcaExecutionScope scope,
        Guid intent, DcaFillObservation fill, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var payload = Payload(scope, intent, fill.EventId, fill.Quantity, fill.Price);
        var prepared = await db.DomainEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == Marker(scope, fill.EventId, false), ct)
            ?? throw new InvalidDataException("Synthetic exit projection preparation is missing.");
        Verify(prepared, scope, payload, false);
        var applied = await db.DomainEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == Marker(scope, fill.EventId, true), ct);
        if (applied is not null) Verify(applied, scope, payload, true);
    }

    public static async Task ApplyAsync(IDbContextFactory<TradingDbContext> factory, DcaExecutionScope scope,
        Guid intent, Guid fill, decimal quantity, decimal price, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var payload = Payload(scope, intent, fill, quantity, price);
        var prepared = await db.DomainEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == Marker(scope, fill, false), ct)
            ?? throw new InvalidDataException("Synthetic exit projection preparation is missing.");
        Verify(prepared, scope, payload, false);
        var appliedId = Marker(scope, fill, true);
        var applied = await db.DomainEvents.AsNoTracking().SingleOrDefaultAsync(x => x.EventId == appliedId, ct);
        if (applied is not null) { Verify(applied, scope, payload, true); return; }
        var deal = await db.Deals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scope.DealId &&
            x.AccountId == scope.AccountId && x.Environment == scope.Environment && x.State == "SyntheticOpen", ct)
            ?? throw new InvalidDataException("Synthetic exit projection scope is unavailable.");
        var updated = await db.Deals.Where(x => x.Id == deal.Id && x.AccountId == scope.AccountId &&
            x.Environment == scope.Environment && x.Version == deal.Version && x.State == "SyntheticOpen")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1)
                .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), ct);
        if (updated != 1) throw new DurableIntentConcurrencyException("Synthetic exit projection changed.");
        db.DomainEvents.Add(Row(appliedId, scope, payload, true));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static DomainEventRow Row(Guid id, DcaExecutionScope scope, string payload, bool applied) => new()
    {
        EventId = id, EventType = applied ? "SyntheticExitProjectionAppliedV1" : "SyntheticExitProjectionPreparedV1",
        AggregateType = "SyntheticExitProjection", AggregateId = scope.DealId,
        PayloadJson = payload, OccurredAtUtc = DateTimeOffset.UtcNow
    };

    private static void Verify(DomainEventRow row, DcaExecutionScope scope, string payload, bool applied)
    {
        if (row.AggregateId != scope.DealId || row.AggregateType != "SyntheticExitProjection" ||
            row.EventType != (applied ? "SyntheticExitProjectionAppliedV1" : "SyntheticExitProjectionPreparedV1") ||
            row.PayloadJson != payload) throw new InvalidDataException("Synthetic exit projection marker conflicts.");
    }
}
