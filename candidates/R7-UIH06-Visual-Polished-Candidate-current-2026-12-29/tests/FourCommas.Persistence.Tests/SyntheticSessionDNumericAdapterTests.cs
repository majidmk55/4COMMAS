using FourCommas.OfflineIntegration;

namespace FourCommas.Persistence.Tests;

public sealed class SyntheticSessionDNumericAdapterTests
{
    [Fact]
    public void Finite_result_is_mapped_exactly()
    {
        var result = SyntheticSessionDNumericAdapter.Divide("1", "8");
        Assert.Equal("ExactResult", result.Status);
        Assert.Equal(0.125m, result.Value);
        Assert.Equal("125", result.Coefficient);
        Assert.Equal(3, result.Scale);
    }

    [Fact]
    public void Nonterminating_result_is_not_rounded()
    {
        var result = SyntheticSessionDNumericAdapter.Divide("1", "3");
        Assert.Equal("NonterminatingDecimal", result.Status);
        Assert.Null(result.Value);
    }

    [Fact]
    public void Invalid_input_is_rejected()
    {
        var result = SyntheticSessionDNumericAdapter.Divide("not-a-number", "1");
        Assert.NotEqual("ExactResult", result.Status);
        Assert.Null(result.Value);
    }

    [Fact]
    public void Exact_value_outside_system_decimal_is_rejected_without_rounding()
    {
        var result = SyntheticSessionDNumericAdapter.Divide("79228162514264337593543950336", "1");
        Assert.Equal("Nonrepresentable", result.Status);
        Assert.Null(result.Value);
        Assert.Equal("79228162514264337593543950336", result.Coefficient);
        Assert.Equal(0, result.Scale);
    }
}
