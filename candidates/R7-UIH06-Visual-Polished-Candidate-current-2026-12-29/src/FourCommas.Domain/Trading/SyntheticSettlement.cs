namespace FourCommas.Domain.Trading;

public abstract record SyntheticSettlementEvent;

public sealed record SyntheticSettlementFill(
    string IntentId,
    bool IsExit,
    ExactRational Quantity,
    ExactRational Price,
    ExactRational? SignedQuoteFee) : SyntheticSettlementEvent;

public sealed record SyntheticSettlementFunding(
    ExactRational SignedQuotePaid) : SyntheticSettlementEvent;

public sealed record SyntheticSettlementClose(
    ExactRational Quantity,
    ExactRational Proceeds,
    ExactRational AllocatedCost,
    ExactRational RealizedGross,
    ExactRational? Fees,
    ExactRational? Funding,
    ExactRational? RealizedNet);

public sealed record SyntheticSettlementCalculation(
    IReadOnlyList<SyntheticSettlementClose> Closes,
    ExactRational RemainingQuantity,
    ExactRational RemainingCost,
    ExactRational? RemainingEntryFees,
    ExactRational? RemainingFunding);

/// <summary>
/// Calculates allocations from ordered, deduplicated evidence in one quote currency.
/// The caller must establish scope, completeness, identity and correction finality first.
/// </summary>
public static class SyntheticSettlement
{
    public static SyntheticSettlementCalculation CalculateVerifiedEvents(
        IReadOnlyList<SyntheticSettlementEvent> events, bool fundingCoverageComplete)
    {
        ArgumentNullException.ThrowIfNull(events);
        var zero = ExactRational.Zero;
        var quantity = zero;
        var cost = zero;
        ExactRational? entryFees = zero;
        ExactRational? funding = fundingCoverageComplete ? zero : null;
        string? exitIntent = null;
        var closes = new List<SyntheticSettlementClose>();

        foreach (var item in events)
        {
            if (item is SyntheticSettlementFunding fundingEvent)
            {
                if (quantity == zero || fundingEvent.SignedQuotePaid.Denominator.Sign <= 0)
                    throw new ArgumentException("Funding requires an open position and an exact amount.");
                funding += fundingEvent.SignedQuotePaid;
                continue;
            }

            if (item is not SyntheticSettlementFill fill ||
                string.IsNullOrWhiteSpace(fill.IntentId) ||
                fill.Quantity.Denominator.Sign <= 0 || fill.Quantity <= zero ||
                fill.Price.Denominator.Sign <= 0 || fill.Price <= zero ||
                (fill.SignedQuoteFee is { } fee && fee.Denominator.Sign <= 0))
                throw new ArgumentException("Invalid synthetic fill evidence.");

            var value = fill.Quantity * fill.Price;
            if (!fill.IsExit)
            {
                if (exitIntent is not null)
                    throw new ArgumentException("An opening fill cannot follow the exit.");
                quantity += fill.Quantity;
                cost += value;
                entryFees += fill.SignedQuoteFee;
                continue;
            }

            exitIntent ??= fill.IntentId;
            if (exitIntent != fill.IntentId || fill.Quantity > quantity)
                throw new ArgumentException("The exit must use one intent and cannot exceed residual exposure.");

            var share = fill.Quantity / quantity;
            var allocatedCost = cost * share;
            var allocatedEntryFees = entryFees * share;
            var allocatedFunding = funding * share;
            var fees = allocatedEntryFees + fill.SignedQuoteFee;
            var gross = value - allocatedCost;
            closes.Add(new(fill.Quantity, value, allocatedCost, gross, fees, allocatedFunding,
                gross - fees - allocatedFunding));
            quantity -= fill.Quantity;
            cost -= allocatedCost;
            entryFees -= allocatedEntryFees;
            funding -= allocatedFunding;
        }

        return new(closes.AsReadOnly(), quantity, cost, entryFees, funding);
    }
}
