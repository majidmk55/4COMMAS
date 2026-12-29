using System.Globalization;
using System.Numerics;

namespace FourCommas.Domain.Trading;

public enum OrderIntentKind
{
    Entry,
    Averaging,
    TakeProfit,
    StopLoss
}

public enum OrderIntentState
{
    Created,
    Durable,
    ReservationBound,
    Submitting,
    Acknowledged,
    Rejected,
    Unknown,
    Reconciled
}

public enum RequestedAmountUnit
{
    QuoteNotional,
    VerifiedBaseQuantity,
    VerifiedContractQuantity
}

public sealed record OrderIntent
{
    private static readonly IReadOnlyDictionary<OrderIntentState, OrderIntentState[]> AllowedTransitions =
        new Dictionary<OrderIntentState, OrderIntentState[]>
        {
            [OrderIntentState.Created] = [OrderIntentState.Durable],
            [OrderIntentState.Durable] = [],
            [OrderIntentState.ReservationBound] = [OrderIntentState.Submitting],
            [OrderIntentState.Submitting] = [OrderIntentState.Acknowledged, OrderIntentState.Rejected, OrderIntentState.Unknown],
            [OrderIntentState.Acknowledged] = [OrderIntentState.Reconciled],
            [OrderIntentState.Unknown] = [OrderIntentState.Reconciled],
            [OrderIntentState.Rejected] = [OrderIntentState.Reconciled],
            [OrderIntentState.Reconciled] = []
        };

    private OrderIntent(
        Guid id,
        Guid botId,
        Guid dealId,
        Guid accountId,
        string symbol,
        OrderIntentKind kind,
        decimal requestedAmount,
        RequestedAmountUnit amountUnit,
        DateTimeOffset createdAtUtc,
        string idempotencyKey,
        OrderIntentState state)
    {
        Id = id;
        BotId = botId;
        DealId = dealId;
        AccountId = accountId;
        Symbol = symbol;
        Kind = kind;
        RequestedAmount = requestedAmount;
        AmountUnit = amountUnit;
        CreatedAtUtc = createdAtUtc;
        IdempotencyKey = idempotencyKey;
        State = state;
    }

    public Guid Id { get; }
    public Guid BotId { get; }
    public Guid DealId { get; }
    public Guid AccountId { get; }
    public string Symbol { get; }
    public OrderIntentKind Kind { get; }
    public decimal RequestedAmount { get; }
    public RequestedAmountUnit AmountUnit { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public string IdempotencyKey { get; }
    public OrderIntentState State { get; private init; }

    public static OrderIntent Create(
        Guid botId,
        Guid dealId,
        Guid accountId,
        string symbol,
        OrderIntentKind kind,
        decimal requestedAmount,
        RequestedAmountUnit amountUnit,
        DateTimeOffset createdAtUtc,
        string? idempotencyKey = null)
    {
        if (botId == Guid.Empty || dealId == Guid.Empty || accountId == Guid.Empty)
        {
            throw new ArgumentException("Bot, Deal and Account identifiers must be non-empty.");
        }

        if (string.IsNullOrWhiteSpace(symbol) || symbol.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException("Symbol must be present and contain no whitespace.", nameof(symbol));
        }

        if (requestedAmount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedAmount), "Requested amount must be positive.");
        }

        if (createdAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("CreatedAt must be UTC.", nameof(createdAtUtc));
        }

        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey;
        return new OrderIntent(
            Guid.NewGuid(), botId, dealId, accountId, symbol.Trim().ToUpperInvariant(), kind,
            requestedAmount, amountUnit, createdAtUtc, key, OrderIntentState.Created);
    }

    public static OrderIntent Rehydrate(
        Guid id,
        Guid botId,
        Guid dealId,
        Guid accountId,
        string symbol,
        OrderIntentKind kind,
        decimal requestedAmount,
        RequestedAmountUnit amountUnit,
        DateTimeOffset createdAtUtc,
        string idempotencyKey,
        OrderIntentState state)
    {
        _ = Create(botId, dealId, accountId, symbol, kind, requestedAmount, amountUnit, createdAtUtc, idempotencyKey);
        if (id == Guid.Empty || !Enum.IsDefined(state))
        {
            throw new ArgumentException("Persisted intent identity or state is invalid.");
        }

        return new OrderIntent(id, botId, dealId, accountId, symbol.Trim().ToUpperInvariant(), kind,
            requestedAmount, amountUnit, createdAtUtc, idempotencyKey, state);
    }

    public OrderIntent TransitionTo(OrderIntentState next)
    {
        if (!AllowedTransitions[State].Contains(next))
        {
            throw new InvalidOperationException($"Transition {State} -> {next} is not allowed.");
        }

        return this with { State = next };
    }

    public OrderIntent BindReservationReceipt(BcReservationReceiptV1 receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (State != OrderIntentState.Durable || !BcReservationReceiptCodec.IsValid(receipt) ||
            AmountUnit != RequestedAmountUnit.QuoteNotional ||
            receipt.Scope.BIntentId != Id || receipt.Scope.ClientOrderId != IdempotencyKey ||
            receipt.Scope.AccountId != AccountId || receipt.Scope.DealId != DealId ||
            !ReceiptAmountMatches(receipt, RequestedAmount))
            throw new InvalidOperationException("Reservation receipt does not bind to this durable quote-notional intent.");

        return this with { State = OrderIntentState.ReservationBound };
    }

    private static bool ReceiptAmountMatches(BcReservationReceiptV1 receipt, decimal amount)
    {
        if (!BigInteger.TryParse(receipt.AmountNumerator, NumberStyles.None, CultureInfo.InvariantCulture, out var numerator) ||
            !BigInteger.TryParse(receipt.AmountDenominator, NumberStyles.None, CultureInfo.InvariantCulture, out var denominator))
            return false;
        var exactAmount = ExactRational.Parse(amount.ToString(CultureInfo.InvariantCulture));
        return exactAmount.Numerator * denominator == numerator * exactAmount.Denominator;
    }
}
