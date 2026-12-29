using System.Numerics;

namespace FourCommas.NumericPoc;

internal static class DecimalParser
{
    internal const int MaximumRawAsciiCharacters = 40;
    internal const int MaximumSignificantDigits = 38;
    internal const int MaximumFractionalDigits = 18;

    internal static DecimalResult Parse(string? raw, ResourceBudget budget)
    {
        if (raw is null)
        {
            return DecimalResult.Failure(NumericStatus.InvalidInput);
        }

        if (raw.Length > MaximumRawAsciiCharacters)
        {
            return DecimalResult.Failure(NumericStatus.InputLengthLimit);
        }

        if (raw.Length == 0)
        {
            return DecimalResult.Failure(NumericStatus.DecimalFormatInvalid);
        }

        int index = 0;
        bool negative = raw[index] == '-';
        if (negative)
        {
            index++;
        }

        if (index >= raw.Length)
        {
            return DecimalResult.Failure(NumericStatus.DecimalFormatInvalid);
        }

        if (raw[index] == '0')
        {
            index++;
            if (index < raw.Length && IsAsciiDigit(raw[index]))
            {
                return DecimalResult.Failure(NumericStatus.DecimalFormatInvalid);
            }
        }
        else if (raw[index] >= '1' && raw[index] <= '9')
        {
            index++;
            while (index < raw.Length && IsAsciiDigit(raw[index]))
            {
                index++;
            }
        }
        else
        {
            return DecimalResult.Failure(NumericStatus.DecimalFormatInvalid);
        }

        int fractionalStart = -1;
        int fractionalDigits = 0;
        if (index < raw.Length && raw[index] == '.')
        {
            index++;
            fractionalStart = index;
            while (index < raw.Length && IsAsciiDigit(raw[index]))
            {
                index++;
            }

            fractionalDigits = index - fractionalStart;
            if (fractionalDigits == 0)
            {
                return DecimalResult.Failure(NumericStatus.DecimalFormatInvalid);
            }
        }

        if (index != raw.Length)
        {
            return DecimalResult.Failure(NumericStatus.DecimalFormatInvalid);
        }

        using ResourceBudget.LiveReservation? live =
            budget.TryReserveLiveIntegers(1);
        if (live is null)
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        BigInteger coefficient = BigInteger.Zero;
        for (int i = 0; i < raw.Length; i++)
        {
            char character = raw[i];
            if (character == '-' || character == '.')
            {
                continue;
            }

            if (!budget.TryConsumeInternalNumericOperation() ||
                !budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            coefficient = (coefficient * 10) + (character - '0');
        }

        if (negative)
        {
            if (!budget.TryConsumeInternalNumericOperation())
            {
                return DecimalResult.Failure(NumericStatus.ResourceLimit);
            }

            coefficient = BigInteger.Negate(coefficient);
        }

        DecimalResult normalized =
            DecimalValue.TryNormalize(coefficient, fractionalDigits, budget);
        if (!normalized.HasValue)
        {
            return normalized;
        }

        DecimalValue value = normalized.Value!;
        if (!budget.TryConsumeInternalNumericOperation())
        {
            return DecimalResult.Failure(NumericStatus.ResourceLimit);
        }

        if (value.Scale > MaximumFractionalDigits ||
            value.SignificantDigitCount > MaximumSignificantDigits)
        {
            return DecimalResult.Failure(NumericStatus.DecimalOutOfRange);
        }

        return DecimalResult.Success(value);
    }

    private static bool IsAsciiDigit(char value) =>
        value >= '0' && value <= '9';
}
