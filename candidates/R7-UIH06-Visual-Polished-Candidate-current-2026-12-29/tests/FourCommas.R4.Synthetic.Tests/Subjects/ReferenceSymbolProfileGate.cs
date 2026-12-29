using FourCommas.R4.Synthetic.Tests.Models;

namespace FourCommas.R4.Synthetic.Tests.Subjects;

/// <summary>
/// Contract-only reference gate for deterministic synthetic tests.
/// It is deliberately not wired to the 4Commas product or a WEEX adapter.
/// </summary>
public static class ReferenceSymbolProfileGate
{
    public static SymbolProfileDecision EvaluateForOrder(
        SymbolProfileInput input,
        string expectedSymbol,
        string expectedEnvironment)
    {
        var identity = ValidateIdentity(input, expectedSymbol, expectedEnvironment);
        return identity ?? new SymbolProfileDecision(true, "PROFILE_VALID");
    }

    public static SymbolProfileDecision EvaluateForStep(
        SymbolProfileInput input,
        string expectedSymbol,
        string expectedEnvironment)
    {
        var identity = ValidateIdentity(input, expectedSymbol, expectedEnvironment);
        if (identity is not null)
        {
            return identity;
        }

        // Precision digits are intentionally not converted into an increment.
        if (!input.StepKnown || input.QuantityStep is null)
        {
            return new SymbolProfileDecision(false, "SYMBOL_STEP_UNKNOWN");
        }

        if (input.QuantityStep.Value <= 0m)
        {
            return new SymbolProfileDecision(false, "SYMBOL_STEP_INVALID");
        }

        return new SymbolProfileDecision(true, "EXPLICIT_STEP_VALID", input.QuantityStep);
    }

    private static SymbolProfileDecision? ValidateIdentity(
        SymbolProfileInput input,
        string expectedSymbol,
        string expectedEnvironment)
    {
        if (!input.Exists)
        {
            return new SymbolProfileDecision(false, "SYMBOL_PROFILE_MISSING");
        }

        if (!input.IsValid)
        {
            return new SymbolProfileDecision(false, "SYMBOL_PROFILE_INVALID");
        }

        if (string.IsNullOrWhiteSpace(input.Symbol))
        {
            return new SymbolProfileDecision(false, "SYMBOL_PROFILE_SYMBOL_EMPTY");
        }

        if (!string.Equals(input.Symbol, expectedSymbol, StringComparison.Ordinal))
        {
            return new SymbolProfileDecision(false, "SYMBOL_PROFILE_SYMBOL_MISMATCH");
        }

        if (string.IsNullOrWhiteSpace(input.Environment))
        {
            return new SymbolProfileDecision(false, "SYMBOL_PROFILE_ENVIRONMENT_EMPTY");
        }

        if (!string.Equals(input.Environment, expectedEnvironment, StringComparison.Ordinal))
        {
            return new SymbolProfileDecision(false, "SYMBOL_PROFILE_ENVIRONMENT_MISMATCH");
        }

        return null;
    }
}
