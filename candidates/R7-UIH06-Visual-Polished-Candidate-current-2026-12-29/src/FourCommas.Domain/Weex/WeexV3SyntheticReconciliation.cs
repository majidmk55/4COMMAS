using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Weex;

// Offline fixture evidence only. A matching set cannot establish venue completeness.
public sealed record ReconciliationScope(string Account, string Environment, string Symbol, string PositionSide);
public sealed record ReconciliationOrder(ReconciliationScope Scope, string OrderId, string Filled, string Requested, string Status);
public sealed record ReconciliationFill(ReconciliationScope Scope, string OrderId, string TradeId, string Quantity, string Price);
public sealed record ReconciliationReview(bool Matches, string Reason)
{
    public string ReservationState => "HELD";
}

public static class WeexV3SyntheticReconciliation
{
    private static bool Id(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.');

    private static ExactRational Quantity(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 40 ||
            value.Any(c => c != '.' && (c < '0' || c > '9'))) throw new FormatException();
        var result = ExactRational.Parse(value);
        if (result <= ExactRational.Zero) throw new FormatException();
        return result;
    }

    public static ReconciliationReview Review(ReconciliationScope? scope, ReconciliationOrder? order,
        IReadOnlyList<ReconciliationFill>? fills)
    {
        static ReconciliationReview Held(string reason) => new(false, reason);
        if (scope is null || !Id(scope.Account) || scope.Environment != "synthetic" ||
            !Id(scope.Symbol) || scope.PositionSide is not ("LONG" or "SHORT") ||
            order is null || order.Scope != scope || !Id(order.OrderId) || fills is null ||
            fills.Count == 0 || fills.Count > 10000) return Held("scope-or-order");
        if (order.Status is not ("FILLED" or "PARTIALLY_FILLED")) return Held("status");
        try
        {
            var total = ExactRational.Zero;
            var seen = new Dictionary<string, (ExactRational Quantity, ExactRational Price)>(StringComparer.Ordinal);
            foreach (var fill in fills)
            {
                if (fill is null || fill.Scope != scope || fill.OrderId != order.OrderId || !Id(fill.TradeId))
                    return Held("fill-scope");
                var qty = Quantity(fill.Quantity);
                var price = Quantity(fill.Price);
                if (seen.TryGetValue(fill.TradeId, out var prior))
                {
                    if (prior.Quantity != qty || prior.Price != price) return Held("conflicting-trade");
                    continue;
                }
                seen.Add(fill.TradeId, (qty, price));
                total += qty;
            }
            var filled = Quantity(order.Filled);
            var requested = Quantity(order.Requested);
            if (total != filled) return Held("filled-total");
            if (filled > requested || (order.Status == "FILLED" && filled != requested) ||
                (order.Status == "PARTIALLY_FILLED" && filled >= requested)) return Held("status-total");
            return new(true, "synthetic-structural-match-only");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            return Held("quantity");
        }
    }
}
