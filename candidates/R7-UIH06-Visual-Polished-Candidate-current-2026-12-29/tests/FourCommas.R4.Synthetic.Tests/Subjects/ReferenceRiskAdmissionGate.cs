using System;
using System.Collections.Generic;
using System.Linq;

namespace FourCommas.R4.Synthetic.Tests.Subjects;

/// <summary>
/// Test-only reference behavior for synthetic fixtures. This is not production risk logic,
/// a WEEX adapter, or an admission authorization.
/// </summary>
public enum WValueState
{
    Known,
    Unknown,
    Missing,
    Invalid
}

public enum PredicateState
{
    Pass,
    Fail,
    Unknown
}

public sealed record GatePredicate(string Name, PredicateState State);

public sealed record ReferenceGateResult(
    bool RiskIncreaseRejected,
    IReadOnlyList<string> ReasonCodes,
    decimal CommitmentDelta,
    string Disposition,
    bool ProductionAdmissionAsserted);

/// <summary>
/// A minimal reference oracle for the five approved offline cases.
/// It intentionally consumes already-classified synthetic states and never computes W,
/// margin, equity, exchange units, or the unresolved O-2 policy.
/// </summary>
public static class ReferenceRiskAdmissionGate
{
    public static ReferenceGateResult RejectUnknownCandidateW(WValueState candidateW)
    {
        if (candidateW == WValueState.Known)
        {
            return NoSyntheticBlocker();
        }

        return Reject("RISK_INPUT_UNKNOWN");
    }

    public static ReferenceGateResult RejectIfAnyOpenWUnknown(IEnumerable<WValueState> openDealWValues)
    {
        ArgumentNullException.ThrowIfNull(openDealWValues);

        return openDealWValues.Any(state => state != WValueState.Known)
            ? Reject("RISK_INPUT_UNKNOWN")
            : NoSyntheticBlocker();
    }

    public static ReferenceGateResult EvaluateIndependentPredicates(IEnumerable<GatePredicate> predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        var items = predicates.ToArray();

        if (items.Length == 0)
        {
            return new ReferenceGateResult(
                RiskIncreaseRejected: true,
                ReasonCodes: new[] { "RISK_GATE_SET_UNKNOWN" },
                CommitmentDelta: 0m,
                Disposition: "INCONCLUSIVE_NO_ADMISSION_ASSERTION",
                ProductionAdmissionAsserted: false);
        }

        var reasons = new List<string>();
        foreach (var item in items)
        {
            if (item.State == PredicateState.Fail)
            {
                reasons.Add($"RISK_GATE_FAIL:{item.Name}");
            }
            else if (item.State == PredicateState.Unknown)
            {
                reasons.Add($"RISK_GATE_UNKNOWN:{item.Name}");
            }
        }

        return reasons.Count > 0
            ? new ReferenceGateResult(
                RiskIncreaseRejected: true,
                ReasonCodes: reasons,
                CommitmentDelta: 0m,
                Disposition: "RISK_INCREASE_REJECTED",
                ProductionAdmissionAsserted: false)
            : new ReferenceGateResult(
                RiskIncreaseRejected: false,
                ReasonCodes: Array.Empty<string>(),
                CommitmentDelta: 0m,
                Disposition: "NO_ASSERTION_INCONCLUSIVE",
                ProductionAdmissionAsserted: false);
    }

    private static ReferenceGateResult Reject(string reason) =>
        new(
            RiskIncreaseRejected: true,
            ReasonCodes: new[] { reason },
            CommitmentDelta: 0m,
            Disposition: "RISK_INCREASE_REJECTED",
            ProductionAdmissionAsserted: false);

    private static ReferenceGateResult NoSyntheticBlocker() =>
        new(
            RiskIncreaseRejected: false,
            ReasonCodes: Array.Empty<string>(),
            CommitmentDelta: 0m,
            Disposition: "NO_ASSERTION_INCONCLUSIVE",
            ProductionAdmissionAsserted: false);
}
