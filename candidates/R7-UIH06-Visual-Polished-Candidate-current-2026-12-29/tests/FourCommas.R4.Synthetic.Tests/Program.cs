using System.Text.Json;
using FourCommas.R4.Synthetic.Tests.Cases;
using FourCommas.R4.Synthetic.Tests.Models;

namespace FourCommas.R4.Synthetic.Tests;

internal static class Program
{
    private static int Main()
    {
        IContractCase[] cases =
        [
            new B03T01SymbolProfileGateCases(),
            new B03T02PrecisionOnlyCases(),
            new B05T01UnknownCandidateWCases(),
            new B05T02UnknownOpenDealWCases(),
            new B05T06IndependentGatesCases()
        ];

        var assertions = cases
            .SelectMany(testCase => testCase.Execute().Select(assertion => assertion with { TestId = testCase.Id }))
            .ToArray();
        var report = new SyntheticRunReport(
            SchemaVersion: "1",
            Scope: "SYNTHETIC_REFERENCE_MODEL_ONLY",
            ProductionConformanceClaimed: false,
            Cases: assertions);

        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true
        }));

        return assertions.All(assertion => assertion.Passed) ? 0 : 1;
    }
}
