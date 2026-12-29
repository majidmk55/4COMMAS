using System.Globalization;

namespace FourCommas.Domain.Trading;

public sealed record DcaAveragingProgress(ExactRational Quantity, ExactRational AverageEntryPrice,
    DcaPlannedOrder? NextOrder)
{
    public bool CanTrigger(ExactRational observedPrice) =>
        NextOrder is not null && observedPrice > ExactRational.Zero && observedPrice <= NextOrder.Price;

    public static DcaAveragingProgress? FromSnapshot(DcaPlan plan, DcaRecoverySnapshot snapshot)
    {
        if (!snapshot.Complete || !snapshot.ExposureKnown || snapshot.Quarantined ||
            snapshot.Intents.Count == 0 || snapshot.ExposureQuantity <= 0 ||
            snapshot.Intents.Any(x => x.Intent.Kind is not (OrderIntentKind.Entry or OrderIntentKind.Averaging)))
            return null;

        var orders = snapshot.Intents.OrderBy(x => x.LadderIndex).ToArray();
        if (orders.Length > plan.Orders.Count || orders[0].Intent.Kind != OrderIntentKind.Entry)
            return null;

        var quantity = ExactRational.Zero;
        var cost = ExactRational.Zero;
        var fillEvents = new HashSet<Guid>();
        var venueFills = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < orders.Length; index++)
        {
            var order = orders[index];
            if (order.LadderIndex != index || index > 0 && order.Intent.Kind != OrderIntentKind.Averaging)
                return null;

            var filled = ExactRational.Zero;
            foreach (var fill in snapshot.Fills.Where(x => x.IntentId == order.Intent.Id))
            {
                if (fill.Scope != order.Scope || fill.Quantity <= 0 || fill.Price <= 0 ||
                    fill.EventId == Guid.Empty || !fillEvents.Add(fill.EventId) ||
                    !snapshot.EventFingerprints.ContainsKey(fill.EventId) ||
                    string.IsNullOrWhiteSpace(fill.VenueFillId) || !venueFills.Add(fill.VenueFillId) ||
                    fill.QuantityUnit != RequestedAmountUnit.VerifiedBaseQuantity)
                    return null;
                var fillQuantity = Exact(fill.Quantity);
                filled += fillQuantity;
                cost += fillQuantity * Exact(fill.Price);
            }

            if (filled != Exact(order.ExecutedQuantity) || filled > Exact(order.Intent.RequestedAmount) ||
                (order.State == DcaCoordinatedOrderState.Filled && filled != Exact(order.Intent.RequestedAmount)))
                return null;
            quantity += filled;
        }

        if (quantity != Exact(snapshot.ExposureQuantity) || quantity <= ExactRational.Zero ||
            snapshot.Fills.Any(fill => !orders.Any(order => order.Intent.Id == fill.IntentId)))
            return null;

        var canContinue = !snapshot.BotStopped && !snapshot.LadderExhausted &&
            orders.Length < plan.Orders.Count &&
            orders.All(order => order.State == DcaCoordinatedOrderState.Filled);
        return new DcaAveragingProgress(quantity, cost / quantity,
            canContinue ? plan.Orders[orders.Length] : null);
    }

    private static ExactRational Exact(decimal value) =>
        ExactRational.Parse(value.ToString(CultureInfo.InvariantCulture));
}
