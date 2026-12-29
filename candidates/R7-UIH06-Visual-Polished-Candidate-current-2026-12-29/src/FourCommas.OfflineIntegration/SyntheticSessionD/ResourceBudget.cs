using System;
using System.Numerics;
using System.Threading;

namespace FourCommas.NumericPoc;

internal sealed class ResourceBudget
{
    internal const int CandidateMaxIntegerBits = 34_000;
    internal const int CandidateMaxFormulaOperations = 360;
    internal const int CandidateMaxReductionSteps = 3_300_000;
    internal const int CandidateMaxLiveIntegers = 64;
    internal const long ProposedMaxInternalNumericOperations =
        (2L * CandidateMaxReductionSteps) +
        (16L * CandidateMaxFormulaOperations) + 3_000L;

    internal const int ProposedMaxScale = 8_968;
    internal const int ProposedMaxPowerTenExponent = 8_968;

    private int _formulaOperations;
    private int _reductionSteps;
    private long _internalNumericOperations;
    private int _liveIntegers;
    private int _peakLiveIntegers;
    private long _maximumAdmittedMagnitudeBits;
    private int _maximumAdmittedScale;
    private readonly object _reservationGrant = new();

    internal int FormulaOperations => _formulaOperations;
    internal int ReductionSteps => _reductionSteps;
    internal long InternalNumericOperations => _internalNumericOperations;
    internal int PeakLiveIntegers => _peakLiveIntegers;
    internal long MaximumAdmittedMagnitudeBits => _maximumAdmittedMagnitudeBits;
    internal int MaximumAdmittedScale => _maximumAdmittedScale;

    internal void RecordAdmittedValue(BigInteger coefficient, int scale)
    {
        long bits = MagnitudeBitLength(coefficient);
        if (bits > _maximumAdmittedMagnitudeBits)
        {
            _maximumAdmittedMagnitudeBits = bits;
        }

        if (scale > _maximumAdmittedScale)
        {
            _maximumAdmittedScale = scale;
        }
    }

    internal bool TryConsumeFormulaOperation()
    {
        if (_formulaOperations >= CandidateMaxFormulaOperations)
        {
            return false;
        }

        _formulaOperations++;
        return true;
    }

    internal bool TryConsumeReductionStep()
    {
        if (_reductionSteps >= CandidateMaxReductionSteps)
        {
            return false;
        }

        _reductionSteps++;
        return true;
    }

    internal bool TryConsumeInternalNumericOperation()
    {
        if (_internalNumericOperations >= ProposedMaxInternalNumericOperations)
        {
            return false;
        }

        _internalNumericOperations++;
        return true;
    }

    internal LiveReservation? TryReserveLiveIntegers(int count)
    {
        if (count <= 0 ||
            count > CandidateMaxLiveIntegers - _liveIntegers)
        {
            return null;
        }

        _liveIntegers += count;
        if (_liveIntegers > _peakLiveIntegers)
        {
            _peakLiveIntegers = _liveIntegers;
        }

        try
        {
            return new LiveReservation(this, count, _reservationGrant);
        }
        catch
        {
            ReleaseLiveIntegers(count);
            throw;
        }
    }

    internal static long MagnitudeBitLength(BigInteger value)
    {
        if (value.IsZero)
        {
            return 0;
        }

        // Call only after the source value has been bounded/admitted.
        return BigInteger.Abs(value).GetBitLength();
    }

    internal bool IsIntegerAdmissible(BigInteger value) =>
        MagnitudeBitLength(value) <= CandidateMaxIntegerBits;

    internal bool CanAdmitProduct(BigInteger left, BigInteger right)
    {
        long leftBits = MagnitudeBitLength(left);
        long rightBits = MagnitudeBitLength(right);

        if (leftBits > CandidateMaxIntegerBits ||
            rightBits > CandidateMaxIntegerBits)
        {
            return false;
        }

        if (leftBits == 0 || rightBits == 0)
        {
            return true;
        }

        if (leftBits > CandidateMaxIntegerBits - rightBits)
        {
            return false;
        }

        return true;
    }

    internal bool CanAdmitSum(BigInteger left, BigInteger right)
    {
        long maximumBits = Math.Max(MagnitudeBitLength(left), MagnitudeBitLength(right));
        return maximumBits < CandidateMaxIntegerBits;
    }

    internal BigInteger? TryMultiply(BigInteger left, BigInteger right)
    {
        if (!CanAdmitProduct(left, right) ||
            !TryConsumeInternalNumericOperation())
        {
            return null;
        }

        using LiveReservation? live = TryReserveLiveIntegers(3);
        if (live is null)
        {
            return null;
        }

        return left * right;
    }

    internal BigInteger? TryPowerOfTen(int exponent)
    {
        if (exponent < 0 || exponent > ProposedMaxPowerTenExponent)
        {
            return null;
        }

        if (exponent == 0)
        {
            return BigInteger.One;
        }

        if (PowerOfTenBitUpperBound(exponent) > CandidateMaxIntegerBits)
        {
            return null;
        }

        BigInteger result = BigInteger.One;
        int resultExponent = 0;
        BigInteger factor = new(10);
        int factorExponent = 1;
        int remaining = exponent;

        while (remaining > 0)
        {
            if ((remaining & 1) != 0)
            {
                int nextExponent = resultExponent + factorExponent;
                BigInteger? product = MultiplyKnownPowersOfTen(
                    result,
                    factor,
                    nextExponent);
                if (product is null)
                {
                    return null;
                }

                result = product.Value;
                resultExponent = nextExponent;
            }

            remaining >>= 1;
            if (remaining > 0)
            {
                int squaredExponent = factorExponent * 2;
                BigInteger? square = MultiplyKnownPowersOfTen(
                    factor,
                    factor,
                    squaredExponent);
                if (square is null)
                {
                    return null;
                }

                factor = square.Value;
                factorExponent = squaredExponent;
            }
        }

        return result;
    }

    private BigInteger? MultiplyKnownPowersOfTen(
        BigInteger left,
        BigInteger right,
        int resultExponent)
    {
        if (resultExponent < 0 ||
            resultExponent > ProposedMaxPowerTenExponent ||
            PowerOfTenBitUpperBound(resultExponent) > CandidateMaxIntegerBits ||
            !CanAdmitProduct(left, right) ||
            !TryConsumeInternalNumericOperation())
        {
            return null;
        }

        using LiveReservation? live = TryReserveLiveIntegers(3);
        if (live is null)
        {
            return null;
        }

        return left * right;
    }

    private static long PowerOfTenBitUpperBound(int exponent)
    {
        if (exponent == 0)
        {
            return 1;
        }

        return ((long)exponent * 3_322 + 999) / 1_000;
    }

    internal sealed class LiveReservation : IDisposable
    {
        private ResourceBudget? _owner;
        private readonly int _count;

        internal LiveReservation(
            ResourceBudget owner,
            int count,
            object reservationGrant)
        {
            if (count <= 0 ||
                count > owner._liveIntegers ||
                !ReferenceEquals(owner._reservationGrant, reservationGrant))
            {
                throw new InvalidOperationException(
                    "Live reservations must be issued by their owning budget.");
            }

            _owner = owner;
            _count = count;
        }

        public void Dispose()
        {
            ResourceBudget? owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null)
            {
                return;
            }

            owner.ReleaseLiveIntegers(_count);
        }
    }

    private void ReleaseLiveIntegers(int count)
    {
        if (count <= 0 || count > _liveIntegers)
        {
            throw new InvalidOperationException("Logical reservation accounting underflow.");
        }

        _liveIntegers -= count;
    }
}
