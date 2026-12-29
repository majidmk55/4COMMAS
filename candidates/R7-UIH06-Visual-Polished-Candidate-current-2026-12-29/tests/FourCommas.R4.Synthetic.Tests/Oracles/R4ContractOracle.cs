using FourCommas.R4.Synthetic.Tests.Models;

namespace FourCommas.R4.Synthetic.Tests.Oracles;

public static class R4ContractOracle
{
    public static AssertionResult Equal(
        string name,
        string expected,
        string actual,
        string reason) =>
        new(name, string.Equals(expected, actual, StringComparison.Ordinal),
            expected, actual, reason);

    public static AssertionResult IsTrue(
        string name,
        bool actual,
        string reason) =>
        new(name, actual, "true", actual ? "true" : "false", reason);

    public static AssertionResult IsFalse(
        string name,
        bool actual,
        string reason) =>
        new(name, !actual, "false", actual ? "true" : "false", reason);
}
