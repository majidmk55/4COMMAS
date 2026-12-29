using System.Globalization;
using System.Numerics;

namespace FourCommas.Domain.Trading;

public enum DcaAveragingMode { Position, Order }
public enum DcaSizingMethod { FixedCoin, FixedOrderValue }

public sealed record DcaPlanRequest(
    string InitialPrice,
    PositionSide Side,
    DcaAveragingMode AveragingMode,
    DcaSizingMethod SizingMethod,
    string BaseQuoteAmount,
    string? PriceDeviationPercent,
    string? PriceDeviationMultiplier,
    int AveragingOrderCount,
    string? VolumeMultiplier,
    string? Symbol = null);

public sealed record DcaPlannedOrder(int Index, bool IsBase, ExactRational Price,
    ExactRational? PriceGapPercent, ExactRational CoinQuantity, ExactRational QuoteNotional);

public sealed record DcaPlan(IReadOnlyList<DcaPlannedOrder> Orders, int AveragingOrderCount,
    int TotalOrderCount, ExactRational RequiredQuoteNotional, ExactRational TheoreticalAveragePrice,
    ExactRational MaxPriceDropFraction, DcaOrderMinimumPolicy? MinimumPolicy = null);

public sealed record DcaCostBreakdown(ExactRational GrossPnl, ExactRational EntryFees,
    ExactRational ExitFees, ExactRational FundingCashflow, ExactRational NetPnl);

public enum QuantizationDirection { Floor, Ceiling }

/// <summary>Exact increment arithmetic. Callers must supply a verified, field-specific increment.</summary>
public static class ExactQuantizer
{
    public static ExactRational Quantize(ExactRational value, ExactRational increment, QuantizationDirection direction)
    {
        if (!Enum.IsDefined(direction))
            throw new DcaCalculationException("P_DCA_ENUM_INVALID", "Quantization direction is invalid.");
        if (value < ExactRational.Zero || increment <= ExactRational.Zero)
            throw new DcaCalculationException("P_DCA_QUANTIZATION_INVALID", "Value must be nonnegative and increment must be positive.");

        var numerator = value.Numerator * increment.Denominator;
        var denominator = value.Denominator * increment.Numerator;
        var steps = BigInteger.DivRem(numerator, denominator, out var remainder);
        if (direction == QuantizationDirection.Ceiling && !remainder.IsZero) steps++;
        return increment * ExactRational.FromInteger(steps);
    }
}

public sealed class DcaCalculationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Arithmetic-only cost scenario over theoretical fills; it is not a fee quote or realized ledger result.</summary>
public static class DcaCostCalculator
{
    public static DcaCostBreakdown Calculate(DcaPlan plan, PositionSide side, string exitPrice,
        string entryFeeRate, string exitFeeRate, string signedFundingCashflow)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!Enum.IsDefined(side)) throw new DcaCalculationException("P_DCA_ENUM_INVALID", "Position side is invalid.");
        if (side == PositionSide.Short)
            throw new DcaCalculationException("P_DCA_SHORT_UNVERIFIED", "Short DCA cost scenarios are gated until the Short plan is verified.");

        ExactRational exit;
        ExactRational entryRate;
        ExactRational exitRate;
        ExactRational funding;
        try
        {
            exit = ExactRational.Parse(exitPrice);
            entryRate = ExactRational.Parse(entryFeeRate);
            exitRate = ExactRational.Parse(exitFeeRate);
            funding = ExactRational.Parse(signedFundingCashflow);
        }
        catch (FormatException)
        {
            throw new DcaCalculationException("DECIMAL_FORMAT_INVALID", "Cost scenario inputs must be invariant-culture decimal strings.");
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new DcaCalculationException("DECIMAL_OUT_OF_RANGE", "A cost scenario input exceeds the exact calculation range.");
        }
        var zero = ExactRational.Zero;
        if (exit <= zero || entryRate < zero || exitRate < zero || entryRate >= ExactRational.FromInteger(1) || exitRate >= ExactRational.FromInteger(1))
            throw new DcaCalculationException("P_DCA_COST_INPUT_INVALID", "Exit price must be positive and fee rates must be in [0,1).");

        var quantity = plan.Orders.Aggregate(zero, (sum, order) => sum + order.CoinQuantity);
        var exitNotional = quantity * exit;
        var entryFees = plan.RequiredQuoteNotional * entryRate;
        var exitFees = exitNotional * exitRate;
        var grossPnl = exitNotional - plan.RequiredQuoteNotional;
        var netPnl = grossPnl - entryFees - exitFees + funding;
        return new DcaCostBreakdown(grossPnl, entryFees, exitFees, funding, netPnl);
    }
}

/// <summary>Venue-independent theoretical DCA calculation. No rounding, symbol conversion, or order intent is produced.</summary>
public static class DcaPlanCalculator
{
    private static readonly ExactRational Hundred = ExactRational.FromInteger(100);
    private static readonly ExactRational One = ExactRational.FromInteger(1);
    private static readonly ExactRational DealNotionalCap = ExactRational.FromInteger(200);

    public static DcaPlan Calculate(DcaPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Side) || !Enum.IsDefined(request.AveragingMode) || !Enum.IsDefined(request.SizingMethod))
            throw Error("P_DCA_ENUM_INVALID", "Side, averaging mode or sizing method is invalid.");
        if (request.Side == PositionSide.Short)
            throw Error("P_DCA_SHORT_UNVERIFIED", "Short price ladder behavior is not verified; no plan was produced.");
        if (request.AveragingOrderCount is < 0 or > 29)
            throw Error("P_AO_COUNT_INVALID", "Averaging order count must be between 0 and 29.");

        var initialPrice = Parse(request.InitialPrice, "P_DCA_SIZE_INVALID");
        var baseAmount = Parse(request.BaseQuoteAmount, "P_DCA_SIZE_INVALID");
        if (initialPrice <= ExactRational.Zero || baseAmount <= ExactRational.Zero)
            throw Error("P_DCA_SIZE_INVALID", "Initial price and base amount must be positive.");

        var deviation = ExactRational.Zero;
        var deviationMultiplier = One;
        var volumeMultiplier = One;
        if (request.AveragingOrderCount > 0)
        {
            deviation = Parse(request.PriceDeviationPercent, "P_DCA_DEVIATION_REQUIRED") / Hundred;
            deviationMultiplier = Parse(request.PriceDeviationMultiplier, "P_DCA_DEVIATION_MULTIPLIER_REQUIRED");
            volumeMultiplier = Parse(request.VolumeMultiplier, "P_DCA_VOLUME_MULTIPLIER_REQUIRED");
            if (deviation < ExactRational.Parse("0.001") || deviation > ExactRational.Parse("0.2"))
                throw Error("P_DCA_DEVIATION_INVALID", "Price deviation must be within 0.1%..20%.");
            if (deviationMultiplier < ExactRational.Parse("0.1") || deviationMultiplier > ExactRational.Parse("10"))
                throw Error("P_DCA_DEVIATION_MULTIPLIER_INVALID", "Price deviation multiplier must be within 0.1..10.");
            if (volumeMultiplier < ExactRational.Parse("0.1") || volumeMultiplier > ExactRational.Parse("10"))
                throw Error("P_DCA_VOLUME_MULTIPLIER_INVALID", "Volume multiplier must be within 0.1..10.");
        }

        var orders = new List<DcaPlannedOrder>(request.AveragingOrderCount + 1);
        // Amount per trade is a quote-currency budget in both averaging methods.
        // Fixed Coin derives the Base coin amount from that quote budget and P0.
        var baseCoin = baseAmount / initialPrice;
        var baseQuote = baseAmount;
        ValidateCanonical(initialPrice);
        ValidateCanonical(baseCoin);
        ValidateCanonical(baseQuote);
        orders.Add(new DcaPlannedOrder(0, true, initialPrice, null, baseCoin, baseQuote));

        var previousPrice = initialPrice;
        for (var ao = 1; ao <= request.AveragingOrderCount; ao++)
        {
            var stepPower = request.AveragingMode == DcaAveragingMode.Position ? ao - 1 : ao;
            var sizePower = request.AveragingMode == DcaAveragingMode.Position ? ao - 1 : ao;
            var gap = deviation * Pow(deviationMultiplier, stepPower);
            if (gap >= One)
                throw Error("P_DCA_NONPOSITIVE_PRICE", $"AO{ao} price gap is at least 100%; the entire ladder is rejected.");

            var price = previousPrice * (One - gap);
            if (price <= ExactRational.Zero)
                throw Error("P_DCA_NONPOSITIVE_PRICE", $"AO{ao} produces a nonpositive price; the entire ladder is rejected.");
            var sizeFactor = Pow(volumeMultiplier, sizePower);
            var coin = request.SizingMethod == DcaSizingMethod.FixedCoin
                ? baseCoin * sizeFactor
                : (baseAmount * sizeFactor) / price;
            var quote = request.SizingMethod == DcaSizingMethod.FixedCoin
                ? coin * price
                : baseAmount * sizeFactor;

            ValidateCanonical(price);
            // Fixed-order-value sizing can produce a repeating rational coin quantity.
            // Keep it exact here; venue quantity-step conversion belongs to the adapter gate.
            ValidateCanonical(quote);
            orders.Add(new DcaPlannedOrder(ao, false, price, gap * Hundred, coin, quote));
            previousPrice = price;
        }
        var requiredQuote = orders.Aggregate(ExactRational.Zero, (sum, order) => sum + order.QuoteNotional);
        if (requiredQuote > DealNotionalCap)
            throw Error("P_DEAL_NOTIONAL_CAP", "The complete planned deal exceeds the historical 200 quote-notional limit; current capital and currency requirements remain unverified.");
        var totalCoin = orders.Aggregate(ExactRational.Zero, (sum, order) => sum + order.CoinQuantity);
        var average = requiredQuote / totalCoin;
        var coverage = (initialPrice - orders[^1].Price) / initialPrice;
        ValidateCanonical(requiredQuote);
        ValidateCanonical(coverage);
        var minimumPolicy = request.Symbol is null ? null : DcaOrderMinimumPolicies.Resolve(request.Symbol);
        if (minimumPolicy is not null && orders.Any(order => order.QuoteNotional < minimumPolicy.MinimumNotional))
            throw Error("P_ORDER_BELOW_MIN_NOTIONAL", $"At least one planned order is below the internal {minimumPolicy.MinimumNotional.ToCanonicalDecimal()} USDT minimum for {minimumPolicy.Symbol}; the budget/order amount will not be raised automatically.");
        return new DcaPlan(orders, request.AveragingOrderCount, request.AveragingOrderCount + 1,
            requiredQuote, average, coverage, minimumPolicy);
    }

    private static ExactRational Pow(ExactRational value, int exponent)
    {
        var result = One;
        for (var i = 0; i < exponent; i++) result *= value;
        return result;
    }

    private static ExactRational Parse(string? value, string missingCode)
    {
        if (string.IsNullOrWhiteSpace(value)) throw Error(missingCode, "A required numeric field is missing.");
        try { return ExactRational.Parse(value); }
        catch (FormatException) { throw Error("DECIMAL_FORMAT_INVALID", "Numeric input must be an invariant-culture decimal string."); }
        catch (ArgumentOutOfRangeException) { throw Error("DECIMAL_OUT_OF_RANGE", "Numeric input exceeds the supported exact calculation range."); }
    }

    private static void ValidateCanonical(ExactRational value)
    {
        try { _ = value.ToCanonicalDecimal(); }
        catch (InvalidOperationException) { throw Error("DECIMAL_OUT_OF_RANGE", "Exact result exceeds 38 significant digits or 18 fractional places; it was not rounded."); }
    }

    private static DcaCalculationException Error(string code, string message) => new(code, message);
}

/// <summary>Exact rational intermediate prevents binary floating-point and early rounding.</summary>
public readonly record struct ExactRational : IComparable<ExactRational>
{
    public BigInteger Numerator { get; }
    public BigInteger Denominator { get; }
    public static ExactRational Zero => FromInteger(0);

    private ExactRational(BigInteger numerator, BigInteger denominator)
    {
        if (denominator.IsZero) throw new DivideByZeroException();
        if (denominator.Sign < 0) { numerator = -numerator; denominator = -denominator; }
        var gcd = BigInteger.GreatestCommonDivisor(BigInteger.Abs(numerator), denominator);
        Numerator = numerator / gcd;
        Denominator = denominator / gcd;
    }

    public static ExactRational FromInteger(BigInteger value) => new(value, BigInteger.One);

    public static ExactRational Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Contains('e') || text.Contains('E')) throw new FormatException();
        var negative = text[0] == '-';
        if (negative || text[0] == '+') text = text[1..];
        var parts = text.Split('.');
        if (parts.Length > 2 || parts.Any(part => part.Length == 0) || parts.Any(part => part.Any(ch => ch is < '0' or > '9')))
            throw new FormatException();
        var scale = parts.Length == 2 ? parts[1].Length : 0;
        if (scale > 256) throw new ArgumentOutOfRangeException(nameof(text));
        var digits = string.Concat(parts);
        var numerator = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        if (negative) numerator = -numerator;
        return new ExactRational(numerator, BigInteger.Pow(10, scale));
    }

    public string ToCanonicalDecimal()
    {
        var denominator = Denominator;
        var twos = 0;
        var fives = 0;
        while (denominator % 2 == 0) { denominator /= 2; twos++; }
        while (denominator % 5 == 0) { denominator /= 5; fives++; }
        if (denominator != BigInteger.One) throw new InvalidOperationException("Repeating decimal.");
        var scale = Math.Max(twos, fives);
        if (scale > 18) throw new InvalidOperationException("Scale exceeds canonical bound.");
        var coefficient = BigInteger.Abs(Numerator) * BigInteger.Pow(2, scale - twos) * BigInteger.Pow(5, scale - fives);
        var significantDigits = coefficient.IsZero ? 1 : coefficient.ToString(CultureInfo.InvariantCulture).TrimEnd('0').Length;
        if (significantDigits > 38) throw new InvalidOperationException("Precision exceeds canonical bound.");
        var digits = coefficient.ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        var whole = scale == 0 ? digits : digits[..^scale];
        var fraction = scale == 0 ? string.Empty : digits[^scale..].TrimEnd('0');
        var sign = Numerator.Sign < 0 ? "-" : string.Empty;
        return fraction.Length == 0 ? sign + whole : $"{sign}{whole}.{fraction}";
    }

    public int CompareTo(ExactRational other) => (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);
    public static ExactRational operator +(ExactRational a, ExactRational b) => new(a.Numerator * b.Denominator + b.Numerator * a.Denominator, a.Denominator * b.Denominator);
    public static ExactRational operator -(ExactRational a, ExactRational b) => new(a.Numerator * b.Denominator - b.Numerator * a.Denominator, a.Denominator * b.Denominator);
    public static ExactRational operator *(ExactRational a, ExactRational b) => new(a.Numerator * b.Numerator, a.Denominator * b.Denominator);
    public static ExactRational operator /(ExactRational a, ExactRational b) => new(a.Numerator * b.Denominator, a.Denominator * b.Numerator);
    public static bool operator <(ExactRational a, ExactRational b) => a.CompareTo(b) < 0;
    public static bool operator >(ExactRational a, ExactRational b) => a.CompareTo(b) > 0;
    public static bool operator <=(ExactRational a, ExactRational b) => a.CompareTo(b) <= 0;
    public static bool operator >=(ExactRational a, ExactRational b) => a.CompareTo(b) >= 0;
}
