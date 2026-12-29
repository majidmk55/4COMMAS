using System;
using System.Globalization;
using System.Numerics;

namespace FourCommas.NumericPoc;

internal enum NumericStatus
{
    ExactResult,
    InvalidInput,
    InputLengthLimit,
    DecimalFormatInvalid,
    DecimalOutOfRange,
    ResourceLimit,
    DivisionByZero,
    NonterminatingDecimal,
    Nonrepresentable
}

internal readonly record struct DecimalResult(NumericStatus Status, DecimalValue? Value)
{
    internal bool HasValue => Status == NumericStatus.ExactResult && Value is not null;

    internal static DecimalResult Success(DecimalValue value) =>
        new(NumericStatus.ExactResult, value);

    internal static DecimalResult Failure(NumericStatus status) =>
        new(status, null);
}

internal readonly record struct ComparisonResult(NumericStatus Status, int? Value)
{
    internal static ComparisonResult Success(int value) =>
        new(NumericStatus.ExactResult, Math.Sign(value));

    internal static ComparisonResult Failure(NumericStatus status) =>
        new(status, null);
}

internal sealed class DecimalValue : IEquatable<DecimalValue>
{
    private DecimalValue(BigInteger coefficient, int scale)
    {
        Coefficient = coefficient;
        Scale = scale;
    }

    internal static DecimalValue Zero { get; } = new(BigInteger.Zero, 0);

    internal BigInteger Coefficient { get; }

    internal int Scale { get; }

    internal int SignificantDigitCount =>
        BigInteger.Abs(Coefficient).ToString(CultureInfo.InvariantCulture).Length;

    internal static DecimalResult TryNormalize(
        BigInteger coefficient,
        int scale,
        ResourceBudget budget)
    {
        if (scale < 0 || scale > ResourceBudget.ProposedMaxScale ||
            !budget.IsIntegerAdmissible(coefficient))
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (coefficient.IsZero)
        {
            budget.RecordAdmittedValue(coefficient, 0);
            return DecimalResult.Success(Zero);
        }

        using ResourceBudget.LiveReservation? live =
            budget.TryReserveLiveIntegers(2);
        if (live is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger normalizedCoefficient = coefficient;
        int normalizedScale = scale;

        while (normalizedScale > 0)
        {
            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            if (!(normalizedCoefficient % 10).IsZero)
            {
                break;
            }

            if (!budget.TryConsumeReductionStep() ||
                !budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            normalizedCoefficient /= 10;
            normalizedScale--;
        }

        budget.RecordAdmittedValue(normalizedCoefficient, normalizedScale);
        return DecimalResult.Success(
            new DecimalValue(normalizedCoefficient, normalizedScale));
    }

    internal static DecimalResult TryAdd(
        DecimalValue left,
        DecimalValue right,
        ResourceBudget budget) =>
        TryAddCore(left, right, subtractRight: false, budget);

    internal static DecimalResult TrySubtract(
        DecimalValue left,
        DecimalValue right,
        ResourceBudget budget) =>
        TryAddCore(left, right, subtractRight: true, budget);

    private static DecimalResult TryAddCore(
        DecimalValue left,
        DecimalValue right,
        bool subtractRight,
        ResourceBudget budget)
    {
        if (!budget.TryConsumeFormulaOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (right.Coefficient.IsZero)
        {
            return DecimalResult.Success(left);
        }

        if (left.Coefficient.IsZero)
        {
            if (!subtractRight)
            {
                return DecimalResult.Success(right);
            }

            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            return subtractRight
                ? DecimalResult.Success(new DecimalValue(
                    BigInteger.Negate(right.Coefficient),
                    right.Scale))
                : DecimalResult.Success(right);
        }

        using ResourceBudget.LiveReservation? live =
            budget.TryReserveLiveIntegers(6);
        if (live is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        int commonScale = Math.Max(left.Scale, right.Scale);
        long leftDelta = (long)commonScale - left.Scale;
        long rightDelta = (long)commonScale - right.Scale;
        if (leftDelta > ResourceBudget.ProposedMaxPowerTenExponent ||
            rightDelta > ResourceBudget.ProposedMaxPowerTenExponent)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger leftCoefficient = left.Coefficient;
        BigInteger rightCoefficient = right.Coefficient;
        if (subtractRight)
        {
            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            rightCoefficient = BigInteger.Negate(rightCoefficient);
        }

        if (leftDelta > 0)
        {
            BigInteger? power = budget.TryPowerOfTen((int)leftDelta);
            if (power is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? aligned = budget.TryMultiply(leftCoefficient, power.Value);
            if (aligned is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            leftCoefficient = aligned.Value;
        }

        if (rightDelta > 0)
        {
            BigInteger? power = budget.TryPowerOfTen((int)rightDelta);
            if (power is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? aligned = budget.TryMultiply(rightCoefficient, power.Value);
            if (aligned is null)
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            rightCoefficient = aligned.Value;
        }

        if (!budget.CanAdmitSum(leftCoefficient, rightCoefficient))
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (!budget.TryConsumeInternalNumericOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger sum = leftCoefficient + rightCoefficient;
        return TryNormalize(sum, commonScale, budget);
    }

    internal static DecimalResult TryMultiply(
        DecimalValue left,
        DecimalValue right,
        ResourceBudget budget)
    {
        if (!budget.TryConsumeFormulaOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        long scale = (long)left.Scale + right.Scale;
        if (scale > ResourceBudget.ProposedMaxScale)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (left.Coefficient.IsZero || right.Coefficient.IsZero)
        {
            return DecimalResult.Success(Zero);
        }

        using ResourceBudget.LiveReservation? live =
            budget.TryReserveLiveIntegers(3);
        if (live is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger? product =
            budget.TryMultiply(left.Coefficient, right.Coefficient);
        if (product is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        return TryNormalize(product.Value, (int)scale, budget);
    }

    internal static ComparisonResult TryCompare(
        DecimalValue left,
        DecimalValue right,
        ResourceBudget budget)
    {
        if (!budget.TryConsumeFormulaOperation())
        {
            return ComparisonResult.Failure(NumericStatus.ResourceLimit);
        }

        if (left.Coefficient.Sign != right.Coefficient.Sign)
        {
            return ComparisonResult.Success(
                left.Coefficient.Sign.CompareTo(right.Coefficient.Sign));
        }

        if (left.Coefficient.IsZero)
        {
            return ComparisonResult.Success(0);
        }

        using ResourceBudget.LiveReservation? live =
            budget.TryReserveLiveIntegers(5);
        if (live is null)
        {
            return ComparisonResult.Failure(NumericStatus.ResourceLimit);
        }

        int commonScale = Math.Max(left.Scale, right.Scale);
        long leftDelta = (long)commonScale - left.Scale;
        long rightDelta = (long)commonScale - right.Scale;
        if (leftDelta > ResourceBudget.ProposedMaxPowerTenExponent ||
            rightDelta > ResourceBudget.ProposedMaxPowerTenExponent)
        {
            return ComparisonResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger leftCoefficient = left.Coefficient;
        BigInteger rightCoefficient = right.Coefficient;

        if (leftDelta > 0)
        {
            BigInteger? power = budget.TryPowerOfTen((int)leftDelta);
            if (power is null)
            {
                return ComparisonResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? aligned = budget.TryMultiply(leftCoefficient, power.Value);
            if (aligned is null)
            {
                return ComparisonResult.Failure(NumericStatus.ResourceLimit);
            }

            leftCoefficient = aligned.Value;
        }

        if (rightDelta > 0)
        {
            BigInteger? power = budget.TryPowerOfTen((int)rightDelta);
            if (power is null)
            {
                return ComparisonResult.Failure(NumericStatus.ResourceLimit);
            }

            BigInteger? aligned = budget.TryMultiply(rightCoefficient, power.Value);
            if (aligned is null)
            {
                return ComparisonResult.Failure(NumericStatus.ResourceLimit);
            }

            rightCoefficient = aligned.Value;
        }

        if (!budget.TryConsumeInternalNumericOperation())
        {
            return ComparisonResult.Failure(NumericStatus.ResourceLimit);
        }

        return ComparisonResult.Success(leftCoefficient.CompareTo(rightCoefficient));
    }

    public bool Equals(DecimalValue? other) =>
        other is not null &&
        Coefficient.Equals(other.Coefficient) &&
        Scale == other.Scale;

    public override bool Equals(object? obj) =>
        obj is DecimalValue other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Coefficient, Scale);
}
