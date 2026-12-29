using System.Globalization;
using FourCommas.R4.Synthetic.Tests.Models;
using FourCommas.R4.Synthetic.Tests.Subjects;

namespace FourCommas.R4.Synthetic.Tests.Cases;

/// <summary>
/// Verifies the synthetic contract that precision digits alone do not provide
/// a quantity increment. It does not test a production metadata parser.
/// </summary>
public sealed class B03T02PrecisionOnlyCases : IContractCase
{
    public string Id => "B03-T02";

    public IReadOnlyList<AssertionResult> Execute()
    {
        const string symbol = "SYNTH-USD";
        const string environment = "SYNTHETIC";
        var results = new List<AssertionResult>();

        var precisionOnly = new SymbolProfileInput(
            true,
            true,
            symbol,
            environment,
            false,
            3,
            null);
        var unknownDecision = ReferenceSymbolProfileGate.EvaluateForStep(
            precisionOnly,
            symbol,
            environment);

        results.Add(new AssertionResult(
            "precision-only profile stays disabled",
            !unknownDecision.CanProceed
                && unknownDecision.ReasonCode == "SYMBOL_STEP_UNKNOWN"
                && unknownDecision.ExplicitStep is null,
            "CanProceed=false; reason=SYMBOL_STEP_UNKNOWN; explicitStep=null; inferredStep=none",
            $"CanProceed={unknownDecision.CanProceed}; reason={unknownDecision.ReasonCode}; explicitStep={unknownDecision.ExplicitStep?.ToString(CultureInfo.InvariantCulture) ?? "null"}; inferredStep=none",
            "Synthetic reference-model only; precision=3 must not be treated as a step of 0.001."));

        var explicitStep = new SymbolProfileInput(
            true,
            true,
            symbol,
            environment,
            true,
            3,
            0.005m);
        var explicitDecision = ReferenceSymbolProfileGate.EvaluateForStep(
            explicitStep,
            symbol,
            environment);

        results.Add(new AssertionResult(
            "explicit increment control",
            explicitDecision.CanProceed
                && explicitDecision.ReasonCode == "EXPLICIT_STEP_VALID"
                && explicitDecision.ExplicitStep == 0.005m,
            "CanProceed=true; reason=EXPLICIT_STEP_VALID; explicitStep=0.005",
            $"CanProceed={explicitDecision.CanProceed}; reason={explicitDecision.ReasonCode}; explicitStep={explicitDecision.ExplicitStep?.ToString(CultureInfo.InvariantCulture) ?? "null"}",
            "Synthetic control only; 0.005 is a fixture value, not WEEX metadata or a venue claim."));

        var invalidStep = new SymbolProfileInput(
            true,
            true,
            symbol,
            environment,
            true,
            3,
            0m);
        var invalidDecision = ReferenceSymbolProfileGate.EvaluateForStep(
            invalidStep,
            symbol,
            environment);

        results.Add(new AssertionResult(
            "zero explicit increment is rejected",
            !invalidDecision.CanProceed && invalidDecision.ReasonCode == "SYMBOL_STEP_INVALID",
            "CanProceed=false; reason=SYMBOL_STEP_INVALID",
            $"CanProceed={invalidDecision.CanProceed}; reason={invalidDecision.ReasonCode}",
            "Synthetic negative case only; no real symbol profile is consulted."));

        return results;
    }
}
