using System.Numerics;
using FourCommas.NumericPoc;

namespace FourCommas.OfflineIntegration;

// Offline synthetic adapter to the copied Session D proof-of-concept source.
// It is not a qualified engine or an approved production adapter contract.
public static class SyntheticSessionDNumericAdapter
{
    public sealed record Result(string Status, decimal? Value, string? Coefficient, int? Scale);

    public static Result Divide(string? dividend, string? divisor)
    {
        var budget = new ResourceBudget();
        var left = DecimalParser.Parse(dividend, budget);
        if (!left.HasValue) return new(left.Status.ToString(), null, null, null);
        var right = DecimalParser.Parse(divisor, budget);
        if (!right.HasValue) return new(right.Status.ToString(), null, null, null);
        var result = ExactDivision.DivideExact(left.Value!, right.Value!, budget);
        var exact = result.InternalExactValue;
        if (exact is null) return new(result.Status.ToString(), null, null, null);
        var coefficient = exact.Coefficient;
        string coefficientText = coefficient.ToString(System.Globalization.CultureInfo.InvariantCulture);
        BigInteger magnitude = BigInteger.Abs(coefficient);
        if (!result.IsProductRepresentable || exact.Scale > 28 || magnitude > ((BigInteger.One << 96) - 1))
            return new("Nonrepresentable", null, coefficientText, exact.Scale);

        var mask = (BigInteger.One << 32) - 1;
        var value = new decimal(unchecked((int)(uint)(magnitude & mask)),
            unchecked((int)(uint)((magnitude >> 32) & mask)),
            unchecked((int)(uint)((magnitude >> 64) & mask)),
            coefficient.Sign < 0, (byte)exact.Scale);
        return new(result.Status.ToString(), value, coefficientText, exact.Scale);
    }
}
