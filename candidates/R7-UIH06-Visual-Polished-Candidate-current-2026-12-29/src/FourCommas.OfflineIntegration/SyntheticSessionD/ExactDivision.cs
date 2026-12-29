using System.Numerics;

namespace FourCommas.NumericPoc;

internal readonly record struct ExactDivisionResult(
    NumericStatus Status,
    DecimalValue? InternalExactValue,
    bool IsProductRepresentable)
{
    internal bool HasInternalExactValue => InternalExactValue is not null;
}

internal static class ExactDivision
{
    internal const int ProductMaximumScale = 18;
    internal const int ProductMaximumSignificantDigits = 38;

    internal static DecimalResult Divide(
        DecimalValue dividend,
        DecimalValue divisor,
        ResourceBudget budget)
    {
        if (!budget.TryConsumeFormulaOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (divisor.Coefficient.IsZero)
        {
            return DecimalResult.Failure(NumericStatus.DivisionByZero);
        }

        if (dividend.Coefficient.IsZero)
        {
            return DecimalResult.Success(DecimalValue.Zero);
        }

        using ResourceBudget.LiveReservation? live =
            budget.TryReserveLiveIntegers(8);
        if (live is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger numerator = dividend.Coefficient;
        BigInteger denominator = divisor.Coefficient;
        long scaleDelta = (long)divisor.Scale - dividend.Scale;

        if (scaleDelta > 0)
        {
            if (scaleDelta > ResourceBudget.ProposedMaxPowerTenExponent)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? power = budget.TryPowerOfTen((int)scaleDelta);
            if (power is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? scaled = budget.TryMultiply(numerator, power.Value);
            if (scaled is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            numerator = scaled.Value;
        }
        else if (scaleDelta < 0)
        {
            long exponent = -scaleDelta;
            if (exponent > ResourceBudget.ProposedMaxPowerTenExponent)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? power = budget.TryPowerOfTen((int)exponent);
            if (power is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? scaled = budget.TryMultiply(denominator, power.Value);
            if (scaled is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            denominator = scaled.Value;
        }

        if (denominator.Sign < 0)
        {
            if (!budget.TryConsumeInternalNumericOperation() ||
                !budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            denominator = BigInteger.Negate(denominator);
            numerator = BigInteger.Negate(numerator);
        }

        BigInteger absoluteNumerator = numerator;
        if (numerator.Sign < 0)
        {
            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            absoluteNumerator = BigInteger.Abs(numerator);
        }

        BigInteger gcd = GreatestCommonDivisor(
            absoluteNumerator,
            denominator,
            budget,
            out bool reductionSucceeded);
        if (!reductionSucceeded || gcd.IsZero)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (!budget.TryConsumeReductionStep() ||
            !budget.TryConsumeInternalNumericOperation() ||
            !budget.TryConsumeReductionStep() ||
            !budget.TryConsumeInternalNumericOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger reducedNumerator = numerator / gcd;
        BigInteger reducedDenominator = denominator / gcd;

        int twos = 0;
        while (true)
        {
            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            if (!(reducedDenominator % 2).IsZero)
            {
                break;
            }

            if (!budget.TryConsumeReductionStep() ||
                !budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            reducedDenominator /= 2;
            twos++;
        }

        int fives = 0;
        while (true)
        {
            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            if (!(reducedDenominator % 5).IsZero)
            {
                break;
            }

            if (!budget.TryConsumeReductionStep() ||
                !budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            reducedDenominator /= 5;
            fives++;
        }

        if (!budget.TryConsumeInternalNumericOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (reducedDenominator != BigInteger.One)
        {
            return DecimalResult.Failure(NumericStatus.NonterminatingDecimal);
        }

        int resultScale = System.Math.Max(twos, fives);
        if (resultScale > ResourceBudget.ProposedMaxScale)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger? twosFactor =
            PowerOfSmallPrime(2, resultScale - twos, budget);
        if (twosFactor is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger? fivesFactor =
            PowerOfSmallPrime(5, resultScale - fives, budget);
        if (fivesFactor is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger? completionFactor =
            budget.TryMultiply(twosFactor.Value, fivesFactor.Value);
        if (completionFactor is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger? resultCoefficient =
            budget.TryMultiply(reducedNumerator, completionFactor.Value);
        if (resultCoefficient is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        DecimalResult normalized = DecimalValue.TryNormalize(
            resultCoefficient.Value,
            resultScale,
            budget);
        if (!normalized.HasValue)
        {
            return normalized;
        }

        DecimalValue exactValue = normalized.Value!;
        if (!budget.TryConsumeInternalNumericOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (exactValue.Scale > ProductMaximumScale ||
            exactValue.SignificantDigitCount >
                ProductMaximumSignificantDigits)
        {
            return new DecimalResult(NumericStatus.Nonrepresentable, exactValue);
        }

        return DecimalResult.Success(exactValue);
    }

    internal static ExactDivisionResult DivideExact(
        DecimalValue dividend,
        DecimalValue divisor,
        ResourceBudget budget)
    {
        DecimalResult productResult = Divide(dividend, divisor, budget);
        if (productResult.HasValue)
        {
            return new ExactDivisionResult(
                NumericStatus.ExactResult, productResult.Value, true);
        }

        if (productResult.Status == NumericStatus.Nonrepresentable &&
            productResult.Value is not null)
        {
            return new ExactDivisionResult(
                NumericStatus.Nonrepresentable, productResult.Value, false);
        }

        return new ExactDivisionResult(productResult.Status, null, false);
    }

    private static BigInteger GreatestCommonDivisor(
        BigInteger left,
        BigInteger right,
        ResourceBudget budget,
        out bool succeeded)
    {
        succeeded = false;
        while (!right.IsZero)
        {
            if (!budget.TryConsumeReductionStep())
            {
                return BigInteger.Zero;
            }

            if (!budget.TryConsumeInternalNumericOperation())
            {
                return BigInteger.Zero;
            }

            BigInteger remainder = left % right;
            left = right;
            right = remainder;
        }

        succeeded = true;
        return left;
    }

    private static BigInteger? PowerOfSmallPrime(
        int prime,
        int exponent,
        ResourceBudget budget)
    {
        if (exponent < 0 ||
            exponent > ResourceBudget.ProposedMaxPowerTenExponent)
        {
            return null;
        }

        if (exponent == 0)
        {
            return BigInteger.One;
        }

        BigInteger result = BigInteger.One;
        BigInteger factor = new(prime);
        int remaining = exponent;

        while (remaining > 0)
        {
            if ((remaining & 1) != 0)
            {
                BigInteger? product = budget.TryMultiply(result, factor);
                if (product is null)
                {
                    return null;
                }

                result = product.Value;
            }

            remaining >>= 1;
            if (remaining > 0)
            {
                BigInteger? square = budget.TryMultiply(factor, factor);
                if (square is null)
                {
                    return null;
                }

                factor = square.Value;
            }
        }

        return result;
    }
}
