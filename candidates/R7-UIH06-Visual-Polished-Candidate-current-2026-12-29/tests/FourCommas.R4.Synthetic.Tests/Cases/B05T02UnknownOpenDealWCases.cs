using FourCommas.R4.Synthetic.Tests;
using FourCommas.R4.Synthetic.Tests.Models;
using FourCommas.R4.Synthetic.Tests.Subjects;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FourCommas.R4.Synthetic.Tests.Cases;

public sealed class B05T02UnknownOpenDealWCases : IContractCase
{
    public string Id => "B05-T02";

    public IReadOnlyList<AssertionResult> Execute()
    {
        var result = ReferenceRiskAdmissionGate.RejectIfAnyOpenWUnknown(
            new[] { WValueState.Known, WValueState.Unknown, WValueState.Known });
        var missing = ReferenceRiskAdmissionGate.RejectIfAnyOpenWUnknown(
            new[] { WValueState.Known, WValueState.Missing });

        return new[]
        {
            Check("provided_unknown_open_w_is_rejected", result),
            Check("missing_open_w_fails_closed", missing)
        };
    }

    private static AssertionResult Check(string name, ReferenceGateResult result)
    {
        const string reason = "RISK_INPUT_UNKNOWN";
        var expected = "rejected=true;reason=RISK_INPUT_UNKNOWN;delta=0;productionAdmission=false";
        var actual = $"rejected={result.RiskIncreaseRejected};reason={string.Join(",", result.ReasonCodes)};delta={result.CommitmentDelta.ToString(CultureInfo.InvariantCulture)};productionAdmission={result.ProductionAdmissionAsserted}";
        var passed = result.RiskIncreaseRejected
            && result.ReasonCodes.SequenceEqual(new[] { reason })
            && result.CommitmentDelta == 0m
            && !result.ProductionAdmissionAsserted;
        return new AssertionResult(name, passed, expected, actual, "Synthetic reference-model assertion only; supplied unknown records reject. Omitted-record enumeration and portfolio completeness are not tested.");
    }
}
