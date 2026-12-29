using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Weex;

// Synthetic-only position equation. Completeness and effect are fixture assertions,
// never evidence of a venue snapshot or authorization to release a reservation.
public sealed record SyntheticPositionEvidence(ReconciliationScope Scope, string Before,
    string After, string Effect, bool PagesComplete);

public static class SyntheticPositionReview
{
    private static ExactRational Nonnegative(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 40 ||
            value.Any(c => c != '.' && (c < '0' || c > '9'))) throw new FormatException();
        var result = ExactRational.Parse(value);
        if (result < ExactRational.Zero) throw new FormatException();
        return result;
    }

    public static ReconciliationReview Review(ReconciliationScope? scope, ReconciliationOrder? order,
        IReadOnlyList<ReconciliationFill>? fills, SyntheticPositionEvidence? position)
    {
        static ReconciliationReview Held(string reason) => new(false, reason);
        if (position is null || position.Scope != scope || !position.PagesComplete)
            return Held("position-scope-or-incomplete");
        var structural = WeexV3SyntheticReconciliation.Review(scope, order, fills);
        if (!structural.Matches || order is null) return structural;
        if (position.Effect is not ("INCREASE" or "DECREASE")) return Held("position-effect");
        try
        {
            var before = Nonnegative(position.Before);
            var after = Nonnegative(position.After);
            var filled = Nonnegative(order.Filled);
            var expected = position.Effect == "INCREASE" ? before + filled : before - filled;
            if (expected < ExactRational.Zero || expected != after) return Held("position-delta");
            return new(true, "synthetic-position-equation-only");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            return Held("position-quantity");
        }
    }
}
