using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class DcaPlanCalculatorTests
{
    [Theory]
    [InlineData(DcaAveragingMode.Position, "99", "97.02", "93.1392")]
    [InlineData(DcaAveragingMode.Order, "98", "94.08", "86.5536")]
    public void Long_price_ladder_uses_mode_specific_successive_gaps(DcaAveragingMode mode, string p1, string p2, string p3)
    {
        var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long, mode,
            DcaSizingMethod.FixedOrderValue, "10", "1", "2", 3, "2"));

        Assert.Equal(new[] { p1, p2, p3 }, plan.Orders.Where(x => !x.IsBase).Select(x => x.Price.ToCanonicalDecimal()));
        Assert.Equal(4, plan.TotalOrderCount);
    }

    [Theory]
    [InlineData(DcaAveragingMode.Position, "10", "20", "40", "80")]
    [InlineData(DcaAveragingMode.Order, "20", "40", "80", "150")]
    public void Fixed_quote_sizes_follow_mode_and_required_notional_is_sum(DcaAveragingMode mode,
        string ao1, string ao2, string ao3, string total)
    {
        var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long, mode,
            DcaSizingMethod.FixedOrderValue, "10", "1", "2", 3, "2"));
        Assert.Equal(new[] { ao1, ao2, ao3 }, plan.Orders.Where(x => !x.IsBase).Select(x => x.QuoteNotional.ToCanonicalDecimal()));
        Assert.Equal(total, plan.RequiredQuoteNotional.ToCanonicalDecimal());
    }

    [Fact]
    public void Short_ladder_remains_gated_and_unrepresentable_prices_are_rejected_without_rounding()
    {
        var request = new DcaPlanRequest("100", PositionSide.Short, DcaAveragingMode.Position,
            DcaSizingMethod.FixedOrderValue, "10", "1", "2", 1, "2");
        var unsupported = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(request));
        Assert.Equal("P_DCA_SHORT_UNVERIFIED", unsupported.Code);

        var extreme = new DcaPlanRequest("0.000000000000000001", PositionSide.Long, DcaAveragingMode.Position,
            DcaSizingMethod.FixedOrderValue, "10", "0.1", "1", 1, "1");
        var precision = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(extreme));
        Assert.Equal("DECIMAL_OUT_OF_RANGE", precision.Code);
    }

    [Fact]
    public void Zero_averaging_orders_do_not_require_averaging_parameters()
    {
        var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long,
            DcaAveragingMode.Position, DcaSizingMethod.FixedCoin, "0.5", null, null, 0, null));

        Assert.Single(plan.Orders);
        Assert.Equal("0.5", plan.RequiredQuoteNotional.ToCanonicalDecimal());
        Assert.Equal("100", plan.TheoreticalAveragePrice.ToCanonicalDecimal());
        Assert.Equal("0", plan.MaxPriceDropFraction.ToCanonicalDecimal());
    }

    [Theory]
    [InlineData("0.09", "P_DCA_DEVIATION_INVALID")]
    [InlineData("20.01", "P_DCA_DEVIATION_INVALID")]
    public void Invalid_deviation_is_rejected(string deviation, string code)
    {
        var request = new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
            DcaSizingMethod.FixedCoin, "1", deviation, "2", 1, "1");
        var error = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(request));
        Assert.Equal(code, error.Code);
    }

    [Theory]
    [InlineData(DcaSizingMethod.FixedCoin, DcaAveragingMode.Position, "0.2,0.2,0.22,0.242", "20,19.8,21.3444,22.5396864", "83.6840864")]
    [InlineData(DcaSizingMethod.FixedCoin, DcaAveragingMode.Order, "0.2,0.22,0.242,0.2662", "20,21.56,22.76736,23.04056832", "87.36792832")]
    [InlineData(DcaSizingMethod.FixedOrderValue, DcaAveragingMode.Position, "1/5", "20,20,22,24.2", "86.2")]
    [InlineData(DcaSizingMethod.FixedOrderValue, DcaAveragingMode.Order, "1/5", "20,22,24.2,26.62", "92.82")]
    public void Quote_budget_sizing_matches_all_four_internal_golden_vectors(DcaSizingMethod sizing,
        DcaAveragingMode mode, string expectedCoinInput, string expectedQuotes, string required)
    {
        var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long, mode, sizing,
            "20", "1", "2", 3, "1.1"));

        Assert.Equal(required, plan.RequiredQuoteNotional.ToCanonicalDecimal());
        Assert.Equal(expectedQuotes.Split(','), plan.Orders.Select(x => x.QuoteNotional.ToCanonicalDecimal()));
        var totalCoin = plan.Orders.Aggregate(ExactRational.Zero, (sum, order) => sum + order.CoinQuantity);
        Assert.Equal(plan.RequiredQuoteNotional, plan.TheoreticalAveragePrice * totalCoin);
        if (sizing == DcaSizingMethod.FixedCoin && expectedCoinInput.Contains(','))
            Assert.Equal(expectedCoinInput.Split(','), plan.Orders.Select(x => x.CoinQuantity.ToCanonicalDecimal()));
        else
            Assert.Equal("20", plan.Orders[0].QuoteNotional.ToCanonicalDecimal());
    }

    [Fact]
    public void Complete_planned_ladder_over_approved_200_usdt_cap_is_rejected()
    {
        var request = new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
            DcaSizingMethod.FixedCoin, "100", "1", "2", 3, "1.1");

        var error = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(request));
        Assert.Equal("P_DEAL_NOTIONAL_CAP", error.Code);
    }

    [Fact]
    public void Explicit_cost_scenario_keeps_fees_and_signed_funding_separate()
    {
        var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long,
            DcaAveragingMode.Position, DcaSizingMethod.FixedCoin, "20", null, null, 0, null));

        var costs = DcaCostCalculator.Calculate(plan, PositionSide.Long, "110", "0.0005", "0.0005", "-0.02");

        Assert.Equal("2", costs.GrossPnl.ToCanonicalDecimal());
        Assert.Equal("0.01", costs.EntryFees.ToCanonicalDecimal());
        Assert.Equal("0.011", costs.ExitFees.ToCanonicalDecimal());
        Assert.Equal("-0.02", costs.FundingCashflow.ToCanonicalDecimal());
        Assert.Equal("1.959", costs.NetPnl.ToCanonicalDecimal());
    }

    [Fact]
    public void Exact_quantizer_supports_explicit_floor_and_ceiling_without_float_rounding()
    {
        var raw = ExactRational.Parse("0.0028839179");
        var step = ExactRational.Parse("0.000001");

        Assert.Equal("0.002883", ExactQuantizer.Quantize(raw, step, QuantizationDirection.Floor).ToCanonicalDecimal());
        Assert.Equal("0.002884", ExactQuantizer.Quantize(raw, step, QuantizationDirection.Ceiling).ToCanonicalDecimal());
    }

    [Fact]
    public void Unit_deviation_multiplier_gives_same_successive_gap_in_both_modes()
    {
        foreach (var mode in Enum.GetValues<DcaAveragingMode>())
        {
            var plan = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long, mode,
                DcaSizingMethod.FixedOrderValue, "1", "1", "1", 3, "1"));
            Assert.Equal(new[] { "100", "99", "98.01", "97.0299" },
                plan.Orders.Select(order => order.Price.ToCanonicalDecimal()));
            Assert.Equal(3, plan.AveragingOrderCount);
            Assert.Equal(4, plan.TotalOrderCount);
        }
    }

    [Fact]
    public void Invalid_count_and_nonpositive_or_overwide_gap_reject_the_entire_plan()
    {
        var countError = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(
            new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
                DcaSizingMethod.FixedOrderValue, "1", "1", "1", 30, "1")));
        Assert.Equal("P_AO_COUNT_INVALID", countError.Code);

        var gapError = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(
            new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Order,
                DcaSizingMethod.FixedOrderValue, "1", "20", "10", 1, "1")));
        Assert.Equal("P_DCA_NONPOSITIVE_PRICE", gapError.Code);

        var amountError = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(
            new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
                DcaSizingMethod.FixedCoin, "0", null, null, 0, null)));
        Assert.Equal("P_DCA_SIZE_INVALID", amountError.Code);
    }

    [Fact]
    public void Stress_reserve_uses_maximum_scenario_and_equal_attribution_across_ties()
    {
        var scenarios = new[]
        {
            new RiskStressScenario("S1", new Dictionary<string, string> { ["A"] = "24", ["B"] = "16" }),
            new RiskStressScenario("S2", new Dictionary<string, string> { ["A"] = "30", ["B"] = "12" }),
            new RiskStressScenario("S3", new Dictionary<string, string> { ["A"] = "20", ["B"] = "22" })
        };
        var result = DcaRiskReserveCalculator.Calculate(new DcaRiskReserveRequest("1000", true, "36", "48", scenarios));

        Assert.True(result.ReserveKnown);
        Assert.Equal("100", result.ProtectedFloor!.Value.ToCanonicalDecimal());
        Assert.Equal("42", result.StressReserve!.Value.ToCanonicalDecimal());
        Assert.Equal("25", result.AttributionByBot["A"].ToCanonicalDecimal());
        Assert.Equal("17", result.AttributionByBot["B"].ToCanonicalDecimal());
        Assert.Equal("858", result.DeployableBudget!.Value.ToCanonicalDecimal());
        Assert.Equal(new[] { "S2", "S3" }, result.DominantScenarioIds);
        Assert.Equal("0", result.AutoAllocation.ToCanonicalDecimal());
    }

    [Theory]
    [InlineData(false, "48", "RESERVE_INPUTS_STALE_OR_INCOMPLETE")]
    [InlineData(true, "24", "RESERVE_HORIZON_UNSUPPORTED")]
    public void Stress_reserve_fails_closed_when_inputs_are_stale_or_horizon_is_short(bool fresh,
        string supportedHours, string reason)
    {
        var scenarios = new[] { new RiskStressScenario("S1", new Dictionary<string, string> { ["A"] = "0" }) };
        var result = DcaRiskReserveCalculator.Calculate(new DcaRiskReserveRequest("1000", fresh, "36", supportedHours, scenarios));

        Assert.False(result.ReserveKnown);
        Assert.Null(result.StressReserve);
        Assert.Null(result.DeployableBudget);
        Assert.Equal(reason, result.UnknownReason);
        Assert.Equal("0", result.AutoAllocation.ToCanonicalDecimal());
    }

    [Theory]
    [InlineData("BTCUSDT", "7.5")]
    [InlineData("ETHUSDT", "2.1")]
    [InlineData("ZECUSDT", "115.4")]
    [InlineData("PEPEUSDT", "1")]
    [InlineData("NVDAUSDT", "1.8")]
    [InlineData("SOLUSDT", "8.5")]
    [InlineData("XRPUSDT", "11")]
    [InlineData("AVAXUSDT", "8.3")]
    [InlineData("SNDKUSDT", "1")]
    [InlineData("MUUSDT", "7.3")]
    public void Owner_reported_symbol_minimums_override_the_generic_floor(string symbol, string minimum)
    {
        var policy = DcaOrderMinimumPolicies.Resolve(symbol);

        Assert.Equal(minimum, policy.MinimumNotional.ToCanonicalDecimal());
        Assert.Equal(OrderMinimumEvidence.OwnerReportedSymbolValue, policy.Evidence);
        Assert.False(policy.VenueVerified);
        Assert.Null(policy.MaximumCalibrationCandidate);
    }

    [Fact]
    public void Unlisted_symbol_uses_ten_usdt_floor_and_fourteen_usdt_calibration_ceiling()
    {
        var policy = DcaOrderMinimumPolicies.Resolve("doge");

        Assert.Equal("DOGEUSDT", policy.Symbol);
        Assert.Equal("10", policy.MinimumNotional.ToCanonicalDecimal());
        Assert.Equal("14", policy.MaximumCalibrationCandidate!.Value.ToCanonicalDecimal());
        Assert.Equal(OrderMinimumEvidence.OwnerDefaultForUnlistedSymbol, policy.Evidence);
        Assert.False(policy.VenueVerified);
    }

    [Fact]
    public void Order_minimums_are_gated_per_symbol_without_automatically_raising_amounts()
    {
        var btcAtMinimum = DcaPlanCalculator.Calculate(new DcaPlanRequest("100", PositionSide.Long,
            DcaAveragingMode.Position, DcaSizingMethod.FixedOrderValue, "7.5", null, null, 0, null, "BTCUSDT"));
        Assert.Equal("7.5", btcAtMinimum.MinimumPolicy!.MinimumNotional.ToCanonicalDecimal());

        var btcBelowMinimum = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(
            new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
                DcaSizingMethod.FixedOrderValue, "7.49", null, null, 0, null, "BTCUSDT")));
        Assert.Equal("P_ORDER_BELOW_MIN_NOTIONAL", btcBelowMinimum.Code);

        var unlistedBelowFloor = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(
            new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
                DcaSizingMethod.FixedOrderValue, "9.99", null, null, 0, null, "DOGEUSDT")));
        Assert.Equal("P_ORDER_BELOW_MIN_NOTIONAL", unlistedBelowFloor.Code);
    }

    [Fact]
    public void Zec_minimums_cannot_bypass_the_whole_deal_cap()
    {
        var error = Assert.Throws<DcaCalculationException>(() => DcaPlanCalculator.Calculate(
            new DcaPlanRequest("100", PositionSide.Long, DcaAveragingMode.Position,
                DcaSizingMethod.FixedOrderValue, "115.4", "1", "1", 1, "1", "ZECUSDT")));

        Assert.Equal("P_DEAL_NOTIONAL_CAP", error.Code);
    }
}
