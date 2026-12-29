using FourCommas.R4.Synthetic.Tests.Models;
using FourCommas.R4.Synthetic.Tests.Subjects;

namespace FourCommas.R4.Synthetic.Tests.Cases;

/// <summary>
/// Synthetic contract cases only. A passing result says nothing about the
/// unconnected production OrderIntent/order-construction path.
/// </summary>
public sealed class B03T01SymbolProfileGateCases : IContractCase
{
    public string Id => "B03-T01";

    public IReadOnlyList<AssertionResult> Execute()
    {
        const string symbol = "SYNTH-USD";
        const string environment = "SYNTHETIC";

        var cases = new (string Name, SymbolProfileInput Input, string ExpectedReason)[]
        {
            ("missing profile", new(false, false, null, null, false, null, null), "SYMBOL_PROFILE_MISSING"),
            ("invalid profile", new(true, false, symbol, environment, false, null, null), "SYMBOL_PROFILE_INVALID"),
            ("empty symbol", new(true, true, " ", environment, false, null, null), "SYMBOL_PROFILE_SYMBOL_EMPTY"),
            ("symbol mismatch", new(true, true, "OTHER-USD", environment, false, null, null), "SYMBOL_PROFILE_SYMBOL_MISMATCH"),
            ("empty environment", new(true, true, symbol, null, false, null, null), "SYMBOL_PROFILE_ENVIRONMENT_EMPTY"),
            ("environment mismatch", new(true, true, symbol, "OTHER-ENV", false, null, null), "SYMBOL_PROFILE_ENVIRONMENT_MISMATCH")
        };

        var results = new List<AssertionResult>(cases.Length + 1);
        foreach (var testCase in cases)
        {
            var decision = ReferenceSymbolProfileGate.EvaluateForOrder(
                testCase.Input,
                symbol,
                environment);

            // This local token represents only whether the synthetic contract
            // permits a subsequent order-construction step.
            var syntheticOrderToken = decision.CanProceed ? new object() : null;
            var passed = !decision.CanProceed
                && syntheticOrderToken is null
                && decision.ReasonCode == testCase.ExpectedReason;

            results.Add(new AssertionResult(
                testCase.Name,
                passed,
                $"CanProceed=false; order=none; reason={testCase.ExpectedReason}",
                $"CanProceed={decision.CanProceed}; order={(syntheticOrderToken is null ? "none" : "present")}; reason={decision.ReasonCode}",
                "Synthetic reference-model assertion; not a production integration test."));
        }

        var validInput = new SymbolProfileInput(true, true, symbol, environment, true, 3, 0.01m);
        var validDecision = ReferenceSymbolProfileGate.EvaluateForOrder(validInput, symbol, environment);
        results.Add(new AssertionResult(
            "valid synthetic identity control (profile completeness is assumed by fixture)",
            validDecision.CanProceed && validDecision.ReasonCode == "PROFILE_VALID",
            "CanProceed=true; reason=PROFILE_VALID",
            $"CanProceed={validDecision.CanProceed}; reason={validDecision.ReasonCode}",
            "Synthetic identity control only; completeness is stipulated by fixture and is not a production behavior claim."));

        return results;
    }
}
