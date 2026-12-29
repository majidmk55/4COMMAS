using FourCommas.Domain.Trading;
using Xunit;

namespace FourCommas.Domain.Tests;

public sealed class SyntheticLongExitTriggerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);

    [Theory]
    [InlineData(110, 111, 110, 90, SyntheticExitTriggerStatus.TakeProfit)]
    [InlineData(109, 110, 110, 90, SyntheticExitTriggerStatus.None)]
    [InlineData(89, 90, 110, 90, SyntheticExitTriggerStatus.StopLoss)]
    [InlineData(90, 91, 110, 90, SyntheticExitTriggerStatus.None)]
    [InlineData(100, 100, 95, 105, SyntheticExitTriggerStatus.StopLoss)]
    public void Uses_paired_sides_and_stop_priority(int bid, int ask, int tp, int sl, SyntheticExitTriggerStatus expected)
    {
        Assert.Equal(expected, SyntheticLongExitTrigger.Evaluate(bid, ask, Now, 2, 1, Now,
            TimeSpan.FromSeconds(5), tp, sl).Status);
    }

    [Fact]
    public void Rejects_bad_quotes_and_ambiguous_sequence()
    {
        SyntheticExitTriggerStatus Evaluate(decimal? bid, decimal? ask, DateTimeOffset? at, long sequence = 2,
            TimeSpan? age = null) => SyntheticLongExitTrigger.Evaluate(bid, ask, at, sequence, 1, Now,
                age ?? TimeSpan.FromSeconds(5), 110, 90).Status;
        Assert.Equal(SyntheticExitTriggerStatus.None, Evaluate(100, 101, Now.AddSeconds(-5)));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(100, 101, Now.AddSeconds(-6)));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(100, 101, Now.AddTicks(1)));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(null, 101, Now));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(100, null, Now));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(100, 101, null));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(102, 101, Now));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(0, 101, Now));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidQuote, Evaluate(100, 101, Now, age: TimeSpan.FromTicks(-1)));
        Assert.Equal(SyntheticExitTriggerStatus.AmbiguousOrder, Evaluate(100, 101, Now, 1));
        Assert.Equal(SyntheticExitTriggerStatus.AmbiguousOrder, Evaluate(100, 101, Now, 0 + 1));
        Assert.Equal(SyntheticExitTriggerStatus.InvalidLevels,
            SyntheticLongExitTrigger.Evaluate(100, 101, Now, 2, 1, Now, TimeSpan.Zero, null, null).Status);
    }
}
