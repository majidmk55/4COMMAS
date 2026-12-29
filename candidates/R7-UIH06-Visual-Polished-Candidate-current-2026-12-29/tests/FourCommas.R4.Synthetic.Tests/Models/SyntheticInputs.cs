namespace FourCommas.R4.Synthetic.Tests.Models;

public interface IContractCase
{
    string Id { get; }

    IReadOnlyList<AssertionResult> Execute();
}

public sealed record AssertionResult(
    string Name,
    bool Passed,
    string Expected,
    string Actual,
    string Reason)
{
    public string? TestId { get; init; }
}

public sealed record SyntheticRunReport(
    string SchemaVersion,
    string Scope,
    bool ProductionConformanceClaimed,
    IReadOnlyList<AssertionResult> Cases);

public sealed record SymbolProfileInput(
    bool Exists,
    bool IsValid,
    string? Symbol,
    string? Environment,
    bool StepKnown,
    int? QuantityPrecision,
    decimal? QuantityStep);

public sealed record SymbolProfileDecision(
    bool CanProceed,
    string ReasonCode,
    decimal? ExplicitStep = null);
