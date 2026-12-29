using FourCommas.R4.Synthetic.Tests;
using FourCommas.R4.Synthetic.Tests.Models;
using FourCommas.R4.Synthetic.Tests.Subjects;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FourCommas.R4.Synthetic.Tests.Cases;

public sealed class B05T06IndependentGatesCases : IContractCase
{
    public string Id => "B05-T06";

    public IReadOnlyList<AssertionResult> Execute()
    {
        var cases = new[]
        {
            SingleGate("notional", PredicateState.Fail),
            SingleGate("w_dd", PredicateState.Unknown),
            SingleGate("w_dd", PredicateState.Fail),
            SingleGate("margin", PredicateState.Fail),
            SingleGate("equity_floor", PredicateState.Fail),
            SingleGate("equity_floor", PredicateState.Unknown)
        };

        var allPass = ReferenceRiskAdmissionGate.EvaluateIndependentPredicates(new[]
        {
            new GatePredicate("notional", PredicateState.Pass),
            new GatePredicate("w_dd", PredicateState.Pass),
            new GatePredicate("margin", PredicateState.Pass),
            new GatePredicate("equity_floor", PredicateState.Pass)
        });

        return cases.Append(CheckNoAdmissionAssertion(allPass)).ToArray();
    }

    private static AssertionResult SingleGate(string failingName, PredicateState failingState)
    {
        var predicates = new[]
        {
            new GatePredicate("notional", failingName == "notional" ? failingState : PredicateState.Pass),
            new GatePredicate("w_dd", failingName == "w_dd" ? failingState : PredicateState.Pass),
            new GatePredicate("margin", failingName == "margin" ? failingState : PredicateState.Pass),
            new GatePredicate("equity_floor", failingName == "equity_floor" ? failingState : PredicateState.Pass)
        };
        var result = ReferenceRiskAdmissionGate.EvaluateIndependentPredicates(predicates);
        var reasonPrefix = failingState == PredicateState.Fail ? "RISK_GATE_FAIL:" : "RISK_GATE_UNKNOWN:";
        var expectedReason = reasonPrefix + failingName;
        var expected = $"rejected=true;reason={expectedReason};delta=0;productionAdmission=false";
        var actual = $"rejected={result.RiskIncreaseRejected};reason={string.Join(",", result.ReasonCodes)};delta={result.CommitmentDelta.ToString(CultureInfo.InvariantCulture)};productionAdmission={result.ProductionAdmissionAsserted}";
        var passed = result.RiskIncreaseRejected
            && result.ReasonCodes.SequenceEqual(new[] { expectedReason })
            && result.CommitmentDelta == 0m
            && !result.ProductionAdmissionAsserted;
        return new AssertionResult($"{failingName}_{failingState}_blocks_independently", passed, expected, actual, "Predicate-table behavior only; no W/margin/equity formula is evaluated.");
    }

    private static AssertionResult CheckNoAdmissionAssertion(ReferenceGateResult result)
    {
        const string expectedDisposition = "NO_ASSERTION_INCONCLUSIVE";
        var expected = $"disposition={expectedDisposition};productionAdmission=false";
        var actual = $"disposition={result.Disposition};productionAdmission={result.ProductionAdmissionAsserted}";
        var passed = result.Disposition == expectedDisposition && !result.ProductionAdmissionAsserted;
        return new AssertionResult("all_predicates_pass_does_not_assert_admission", passed, expected, actual, "All-pass synthetic predicates are inconclusive for actual admission.");
    }
}
