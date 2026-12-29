using FourCommas.R4.Synthetic.Tests;
using FourCommas.R4.Synthetic.Tests.Models;
using FourCommas.R4.Synthetic.Tests.Subjects;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FourCommas.R4.Synthetic.Tests.Cases;

public sealed class B05T01UnknownCandidateWCases : IContractCase
{
    public string Id => "B05-T01";

    public IReadOnlyList<AssertionResult> Execute()
    {
        var unknown = ReferenceRiskAdmissionGate.RejectUnknownCandidateW(WValueState.Unknown);
        var missing = ReferenceRiskAdmissionGate.RejectUnknownCandidateW(WValueState.Missing);
        var invalid = ReferenceRiskAdmissionGate.RejectUnknownCandidateW(WValueState.Invalid);

        return new[]
        {
            Check("unknown_candidate_w_rejects", unknown, rejected: true, "RISK_INPUT_UNKNOWN"),
            Check("missing_candidate_w_rejects", missing, rejected: true, "RISK_INPUT_UNKNOWN"),
            Check("invalid_candidate_w_rejects", invalid, rejected: true, "RISK_INPUT_UNKNOWN")
        };
    }

    private static AssertionResult Check(string name, ReferenceGateResult result, bool rejected, string reason)
    {
        var expected = $"rejected={rejected};reason={reason};delta=0;productionAdmission=false";
        var actual = $"rejected={result.RiskIncreaseRejected};reason={string.Join(",", result.ReasonCodes)};delta={result.CommitmentDelta.ToString(CultureInfo.InvariantCulture)};productionAdmission={result.ProductionAdmissionAsserted}";
        var passed = result.RiskIncreaseRejected == rejected
            && result.ReasonCodes.SequenceEqual(new[] { reason })
            && result.CommitmentDelta == 0m
            && !result.ProductionAdmissionAsserted;
        return new AssertionResult(name, passed, expected, actual, "Synthetic reference-model assertion only; not production behavior.");
    }
}
