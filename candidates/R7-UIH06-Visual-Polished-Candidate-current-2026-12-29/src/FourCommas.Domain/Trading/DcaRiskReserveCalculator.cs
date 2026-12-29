namespace FourCommas.Domain.Trading;

public sealed record RiskStressScenario(string ScenarioId, IReadOnlyDictionary<string, string> CostByBot);

public sealed record DcaRiskReserveRequest(string AssignedBudget, bool InputsFreshAndComplete,
    string? RequiredHorizonHours, string? SupportedHorizonHours, IReadOnlyList<RiskStressScenario> Scenarios);

public sealed record DcaRiskReserveResult(bool ReserveKnown, ExactRational? ProtectedFloor,
    ExactRational? StressReserve, IReadOnlyDictionary<string, ExactRational> AttributionByBot,
    ExactRational? DeployableBudget, IReadOnlyList<string> DominantScenarioIds,
    ExactRational AutoAllocation, string? UnknownReason);

/// <summary>Pure internal reserve arithmetic; input freshness/calibration is supplied by an upstream evidence gate.</summary>
public static class DcaRiskReserveCalculator
{
    private static readonly ExactRational TenPercent = ExactRational.Parse("0.1");

    public static DcaRiskReserveResult Calculate(DcaRiskReserveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var budget = Parse(request.AssignedBudget, "P_BUDGET_INVALID");
        if (budget <= ExactRational.Zero)
            throw new DcaCalculationException("P_BUDGET_INVALID", "Assigned budget must be positive.");

        var floor = budget * TenPercent;
        if (!request.InputsFreshAndComplete)
            return Unknown(floor, "RESERVE_INPUTS_STALE_OR_INCOMPLETE");
        if (request.RequiredHorizonHours is null || request.SupportedHorizonHours is null)
            return Unknown(floor, "RESERVE_HORIZON_UNKNOWN");

        var requiredHorizon = Parse(request.RequiredHorizonHours, "RESERVE_HORIZON_INVALID");
        var supportedHorizon = Parse(request.SupportedHorizonHours, "RESERVE_HORIZON_INVALID");
        if (requiredHorizon <= ExactRational.Zero || supportedHorizon <= ExactRational.Zero)
            return Unknown(floor, "RESERVE_HORIZON_INVALID");
        if (supportedHorizon < requiredHorizon)
            return Unknown(floor, "RESERVE_HORIZON_UNSUPPORTED");
        if (request.Scenarios is null || request.Scenarios.Count == 0)
            return Unknown(floor, "RESERVE_SCENARIOS_MISSING");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (request.Scenarios[0].CostByBot is null)
            return Unknown(floor, "RESERVE_BOT_COSTS_MISSING");
        var botNames = request.Scenarios[0].CostByBot.Keys.Order(StringComparer.Ordinal).ToArray();
        if (botNames.Length == 0 || botNames.Any(string.IsNullOrWhiteSpace))
            return Unknown(floor, "RESERVE_BOT_COSTS_MISSING");

        var totals = new List<(string Id, Dictionary<string, ExactRational> Costs, ExactRational Total)>();
        foreach (var scenario in request.Scenarios)
        {
            if (string.IsNullOrWhiteSpace(scenario.ScenarioId) || !ids.Add(scenario.ScenarioId))
                throw new DcaCalculationException("RESERVE_SCENARIO_INVALID", "Scenario identifiers must be nonempty and unique.");
            if (scenario.CostByBot is null || !scenario.CostByBot.Keys.Order(StringComparer.Ordinal).SequenceEqual(botNames, StringComparer.Ordinal))
                return Unknown(floor, "RESERVE_BOT_COSTS_INCOMPLETE");

            var costs = new Dictionary<string, ExactRational>(StringComparer.Ordinal);
            var total = ExactRational.Zero;
            foreach (var bot in botNames)
            {
                var cost = Parse(scenario.CostByBot[bot], "RESERVE_COST_INVALID");
                if (cost < ExactRational.Zero)
                    throw new DcaCalculationException("RESERVE_COST_INVALID", "Future stress costs must be nonnegative cash costs.");
                costs.Add(bot, cost);
                total += cost;
            }
            totals.Add((scenario.ScenarioId, costs, total));
        }

        var maximum = totals.Max(row => row.Total);
        var dominant = totals.Where(row => row.Total == maximum).ToArray();
        var attribution = botNames.ToDictionary(bot => bot,
            bot => dominant.Aggregate(ExactRational.Zero, (sum, scenario) => sum + scenario.Costs[bot]) /
                   ExactRational.FromInteger(dominant.Length), StringComparer.Ordinal);
        var deployable = budget - floor - maximum;
        if (deployable < ExactRational.Zero) deployable = ExactRational.Zero;

        // P5-C statistical and runtime acceptance is still open; this arithmetic never authorizes Auto allocation.
        return new DcaRiskReserveResult(true, floor, maximum, attribution, deployable,
            dominant.Select(row => row.Id).ToArray(), ExactRational.Zero, null);
    }

    private static DcaRiskReserveResult Unknown(ExactRational floor, string reason) =>
        new(false, floor, null, new Dictionary<string, ExactRational>(), null,
            Array.Empty<string>(), ExactRational.Zero, reason);

    private static ExactRational Parse(string value, string errorCode)
    {
        try { return ExactRational.Parse(value); }
        catch (FormatException) { throw new DcaCalculationException(errorCode, "Value must be an invariant-culture decimal string."); }
        catch (ArgumentOutOfRangeException) { throw new DcaCalculationException("DECIMAL_OUT_OF_RANGE", "Value exceeds the exact calculation range."); }
    }
}
