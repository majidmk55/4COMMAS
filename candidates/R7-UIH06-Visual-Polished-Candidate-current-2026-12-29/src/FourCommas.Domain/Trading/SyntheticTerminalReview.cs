using System.Security.Cryptography;
using System.Text.Json;

namespace FourCommas.Domain.Trading;

// Structural review only. These records carry no authenticated issuer authority.
public sealed record TerminalScope(string Account, string Environment, string Deal,
    string Instrument, string Side, string Reservation);
public sealed record TerminalPosition(TerminalScope Scope, string IssuerLabel, DateTimeOffset ObservedAt,
    long Sequence, string Quantity);
public sealed record TerminalOrders(TerminalScope Scope, string IssuerLabel, DateTimeOffset ObservedAt,
    long Sequence, bool Complete, string[] Outstanding, string[] Unknown);
public sealed record TerminalReceipt(TerminalScope Scope, string Identity);
public sealed record TerminalReservation(TerminalScope Scope, string Identity);
public sealed record TerminalBinding(TerminalScope Scope, string PositionDigest, string OrdersDigest,
    string ReceiptDigest, string ReservationDigest);
public sealed record TerminalEvidence(TerminalPosition? Position, TerminalOrders? Orders, long JournalWatermark,
    TerminalReceipt? Receipt, TerminalReservation? Reservation, TerminalBinding? Binding);
public sealed record TerminalReview(bool StructurallyEligible, string Reason)
{
    public string ReservationState => "HELD";
}

public static class SyntheticTerminalReview
{
    // Fixture-only freshness window. No caller override or release operation exists.
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);
    public static string Digest<T>(T record) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record))).ToLowerInvariant();

    public static TerminalReview Validate(TerminalEvidence? evidence, TerminalScope? scope, DateTimeOffset now)
    {
        static TerminalReview Held(string reason) => new(false, reason);
        static bool Fresh(DateTimeOffset observed, DateTimeOffset now) =>
            observed <= now && now - observed <= MaxAge;
        if (scope is null || string.IsNullOrWhiteSpace(scope.Account) || scope.Environment != "synthetic" ||
            string.IsNullOrWhiteSpace(scope.Deal) || string.IsNullOrWhiteSpace(scope.Instrument) ||
            scope.Side is not ("long" or "short") || string.IsNullOrWhiteSpace(scope.Reservation))
            return Held("scope");
        if (evidence is not { Position: { } p, Orders: { } o, Receipt: { } r, Reservation: { } v, Binding: { } b })
            return Held("missing");
        if (p.Scope != scope || o.Scope != scope || r.Scope != scope || v.Scope != scope || b.Scope != scope ||
            v.Identity != scope.Reservation || string.IsNullOrWhiteSpace(r.Identity))
            return Held("binding-scope");
        if (string.IsNullOrWhiteSpace(p.IssuerLabel) || p.IssuerLabel != o.IssuerLabel)
            return Held("issuer-label");
        if (!Fresh(p.ObservedAt, now) || !Fresh(o.ObservedAt, now))
            return Held("freshness");
        if (p.Sequence <= 0 || p.Sequence != o.Sequence || p.Sequence != evidence.JournalWatermark)
            return Held("watermark");
        if (p.Quantity != "0") return Held("position");
        if (!o.Complete || o.Outstanding is not { Length: 0 } || o.Unknown is not { Length: 0 })
            return Held("orders");
        if (b.PositionDigest != Digest(p) || b.OrdersDigest != Digest(o) ||
            b.ReceiptDigest != Digest(r) || b.ReservationDigest != Digest(v))
            return Held("digest");
        // Labels and hashes are untrusted. Eligibility means structural review only.
        return new(true, "structural-review-only");
    }
}
