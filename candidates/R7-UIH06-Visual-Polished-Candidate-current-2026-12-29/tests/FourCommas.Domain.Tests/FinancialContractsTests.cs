using FourCommas.Domain.Trading;

namespace FourCommas.Domain.Tests;

public sealed class FinancialContractsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Financial_values_require_compatible_dimension_currency_and_provenance()
    {
        var source = Evidence("account-r7", "b"u8.ToArray());
        var risk = FinancialValue.Create("4.5", FinancialDimension.ModeledWorstCaseLoss, "USDT", source);
        var allowance = FinancialValue.Create("4.5", FinancialDimension.RemainingRiskAllowance, "USDT", source);
        Assert.Equal(4.5m, risk.ToDecimalExact());
        Assert.Throws<FinancialContractException>(() => risk.RequireCompatible(allowance));
        Assert.Throws<FinancialContractException>(() => risk.RequireCompatible(
            FinancialValue.Create("4.5", FinancialDimension.ModeledWorstCaseLoss, "USD", source)));
        Assert.Throws<FinancialContractException>(() => risk.RequireCompatible(
            FinancialValue.Create("4.5", FinancialDimension.ModeledWorstCaseLoss, "USDT", source with { CalculationRevision = "calc-v2" })));
        Assert.Throws<FinancialContractException>(() => risk.RequireCompatible(
            FinancialValue.Create("4.5", FinancialDimension.ModeledWorstCaseLoss, "USDT", source with { CanonicalDigest = new string('0', 64) })));
        Assert.Throws<FinancialContractException>(() => FinancialValue.Create("1", FinancialDimension.BaseQuantity, "BTC",
            source with { ProducerId = "" }));
        Assert.Throws<FinancialContractException>(() => FinancialValue.Create("1", FinancialDimension.BaseQuantity, "BTC",
            source with { ArithmeticStatus = ArithmeticStatus.Unsupported }));
        Assert.Throws<FinancialContractException>(() => FinancialValue.Create("1", FinancialDimension.BaseQuantity, "BTC",
            source with { Validity = EvidenceValidity.Unknown }));
        Assert.Throws<FinancialContractException>(() => FinancialValue.Create("0.0000000000000000001",
            FinancialDimension.QuoteNotional, "USDT", source).ToDecimalExact());
        Assert.Throws<FinancialContractException>(() => FinancialValue.Create("1/0",
            FinancialDimension.QuoteNotional, "USDT", source));
        Assert.Throws<FinancialContractException>(() => B04LegacyFieldAdapter.Adapt(
            new LegacyFinancialField("RequiredRiskNotional", "10", null, null, null),
            FinancialDimension.ModeledWorstCaseLoss, "USDT"));
        var adapted = B04LegacyFieldAdapter.Adapt(new LegacyFinancialField("PlannedNotional", "10",
            FinancialDimension.QuoteNotional, "USDT", source), FinancialDimension.QuoteNotional, "USDT");
        Assert.Equal(10m, adapted.ToDecimalExact());
    }

    [Fact]
    public void Risk_profile_is_finite_complete_exact_and_synthetic_only()
    {
        var profile = Profile();
        var result = FiniteRiskEvaluator.Evaluate(profile, ExactRational.Parse("1000"),
            [Scenario("normal", adverse: "20", gap: "5", fees: "5")], []);
        Assert.Equal(ExactRational.Parse("30"), result.WorstCaseLoss);
        Assert.False(result.ProductionEligible);
        Assert.Equal(RiskAdmissionStatus.SyntheticOnly, result.Status);
        var signedFunding = FiniteRiskEvaluator.Evaluate(profile, ExactRational.Parse("1000"),
            [Scenario("normal", adverse: "10", funding: "-3")], []);
        Assert.Equal(ExactRational.Parse("7"), signedFunding.WorstCaseLoss);
        Assert.Throws<FinancialContractException>(() => FiniteRiskEvaluator.Evaluate(
            profile with { TerminalHorizonHours = null }, ExactRational.Parse("1000"), [], []));
        Assert.Throws<FinancialContractException>(() => FiniteRiskEvaluator.Evaluate(
            profile with { RequiredScenarioIds = ["normal", "stress"] }, ExactRational.Parse("1000"),
            [Scenario("normal")], []));
        Assert.Throws<FinancialContractException>(() => FiniteRiskEvaluator.Evaluate(
            profile with { CalibrationProvenance = "" }, ExactRational.Parse("1000"), [], []));
        Assert.Throws<FinancialContractException>(() => FiniteRiskEvaluator.Evaluate(
            profile with { OpenExposurePopulationComplete = false }, ExactRational.Parse("1000"), [], []));
        Assert.Throws<FinancialContractException>(() => FiniteRiskEvaluator.Evaluate(profile, ExactRational.Parse("1000"),
            [Scenario("normal", duplicateComponentIdentity: true)], []));
        Assert.Throws<FinancialContractException>(() => FiniteRiskEvaluator.Evaluate(profile, ExactRational.Parse("1000"),
            [Scenario("normal"), Scenario("unapproved-extra")], []));
    }

    [Fact]
    public void Financial_settlement_requires_bound_receipt_complete_history_and_reconciled_recovery()
    {
        var intentId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var recovery = FinancialOperationRecovery.Create(intentId, operationId, 1, Digest("request"),
            "acct-1", "demo", FinancialRecoveryState.Unknown, Now);
        Assert.Equal(FinancialRecoveryState.Unknown, recovery.State);
        recovery = recovery with { State = FinancialRecoveryState.Reconciled };
        var receipt = FinancialReceiptReference.Create(intentId, operationId, "receipt-1", 1,
            Digest("request"), Digest("receipt"), "acct-1", "demo");
        var evidence = FinancialSettlementEvidence.Create("acct-1",
            Guid.Parse("d92f17f8-0ed0-4e8c-89e9-75ed99287007"), 2,
            ["fill-2", "fill-1"], Digest("ledger"), ExactRational.Parse("3.5"),
            "USDT", receipt, recovery.State, true, true, Now);
        Assert.Equal(new[] { "fill-1", "fill-2" }, evidence.EconomicEventIdentities);
        Assert.Throws<FinancialContractException>(() => FinancialSettlementEvidence.Create("acct-1",
            evidence.DealId, 2, ["fill-1"], Digest("ledger"), ExactRational.Zero, "USDT", receipt,
            FinancialRecoveryState.Unknown, true, true, Now));
        Assert.Throws<FinancialContractException>(() => FinancialSettlementEvidence.Create("other-account",
            evidence.DealId, 2, ["fill-1"], Digest("ledger"), ExactRational.Zero, "USDT", receipt,
            FinancialRecoveryState.Reconciled, true, true, Now));
        Assert.Throws<FinancialContractException>(() => FinancialSettlementEvidence.Create("acct-1",
            evidence.DealId, 2, ["fill-1"], Digest("ledger"), ExactRational.Zero, "USDT", receipt,
            FinancialRecoveryState.Reconciled, false, true, Now));
    }

    [Fact]
    public void O2_boundary_is_exact_and_open_risk_identity_is_unique()
    {
        var profile = Profile();
        var boundary = Admit(profile, "100", "5", "4", "USDT", [], Capacity(profile, stress: "90"));
        Assert.Equal(RiskAdmissionStatus.SyntheticOnly, boundary.Status);
        Assert.Equal(ExactRational.Zero, boundary.UsableBudget);
        var over = Admit(profile, "100", "4.0000000000000000001", "1", "USDT",
            [new OpenRiskItem("open-1", ExactRational.FromInteger(1))], Capacity(profile));
        Assert.Equal(RiskAdmissionStatus.Rejected, over.Status);
        Assert.Throws<FinancialContractException>(() => Admit(profile, "100", "0", "2", "USDT",
            [new OpenRiskItem("open-1", ExactRational.FromInteger(1)), new OpenRiskItem("open-1", ExactRational.FromInteger(1))], Capacity(profile)));
        Assert.Equal(ExactRational.Parse("10"), FiniteRiskEvaluator.ProtectedBudgetFloor(ExactRational.Parse("100")));
        Assert.Equal(RiskAdmissionStatus.Rejected, Admit(profile, "100", "0", "200.01", "USDT", []).Status);
        Assert.Throws<FinancialContractException>(() => Admit(profile with { Revision = 0 },
            "100", "0", "1", "USDT", [], Capacity(profile)));
        Assert.Throws<FinancialContractException>(() => Admit(profile, "100", "0", "1", "USD", [], Capacity(profile)));
        Assert.Equal(RiskAdmissionStatus.Inconclusive, Admit(profile, "100", "1", "1", "USDT", []).Status);
        Assert.Equal(RiskAdmissionStatus.Rejected, Admit(profile, "100", "1", "1", "USDT", [], Capacity(profile, stress: "90.01")).Status);
        Assert.Equal(RiskAdmissionStatus.Rejected, Admit(profile, "100", "1", "1", "USDT", [], Capacity(profile, availableMargin: "4", requiredMargin: "5")).Status);
        Assert.Equal(RiskAdmissionStatus.Inconclusive, Admit(profile, "100", "1", "1", "USDT", [], Capacity(profile, complete: false)).Status);
        Assert.Throws<FinancialContractException>(() => Admit(profile, "100", "1", "1", "USDT", [],
            Capacity(profile) with { AccountScope = "other-account" }));
    }

    [Fact]
    public void Local_snapshot_requires_all_sources_consistent_scope_and_stable_digest()
    {
        var fixture = Snapshot();
        var first = LocalAccountSnapshotAssembler.Assemble(fixture, Now, TimeSpan.FromMinutes(5));
        var replay = LocalAccountSnapshotAssembler.Assemble(fixture, Now, TimeSpan.FromMinutes(5));
        Assert.Equal(first.CanonicalDigest, replay.CanonicalDigest);
        Assert.Equal(SnapshotCoherence.SyntheticCoherent, first.Coherence);
        Assert.False(first.ProductionEligible);
        Assert.Equal(ExactRational.Parse("4"), first.CrossMarginCommitment);
        var changedRevision = LocalAccountSnapshotAssembler.Assemble(fixture with
        {
            Sources = fixture.Sources.Select(s => s.Family == AccountSourceFamily.Balance
                ? s with { SourceRevision = "rev-new" } : s).ToArray()
        }, Now, TimeSpan.FromMinutes(5));
        Assert.NotEqual(first.CanonicalDigest, changedRevision.CanonicalDigest);
        Assert.Equal(ExactRational.Parse("4"), first.CrossMarginCommitment);
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Where(s => s.Family != AccountSourceFamily.ManualExposure).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Select(s => s with { ObservedAtUtc = Now.AddMinutes(1) }).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Reconnected = true }, Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Select(s => s with { AccountScope = "other-account" }).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Select(s => s with { Environment = "production" }).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Select(s => s.Family == AccountSourceFamily.Positions
                ? s with { Instrument = "ETHUSDT" } : s).ToArray() }, Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Select(s => s.Family == AccountSourceFamily.ManualExposure
                ? s with { ExposureIds = [] } : s).ToArray() }, Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(fixture, Now,
            TimeSpan.FromSeconds(1)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Facts = fixture.Facts!.Where(f => f.SourceFamily != AccountSourceFamily.CrossMargin).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Facts = fixture.Facts!.Select(f => f.Identity == "available" ? f with { CurrencyOrAsset = "USDC" } : f).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Facts = fixture.Facts!.Select(f => f.Identity == "available" ? f with { Dimension = FinancialDimension.TradingFee } : f).ToArray() },
            Now, TimeSpan.FromMinutes(5)));
        Assert.Throws<FinancialContractException>(() => LocalAccountSnapshotAssembler.Assemble(
            fixture with { Sources = fixture.Sources.Select(s => s.Family == AccountSourceFamily.Orders
                ? s with { OrderIds = ["same", "same"] } : s).ToArray() }, Now, TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Ledger_is_idempotent_fail_closed_on_conflicts_and_unproven_history()
    {
        var dealId = Guid.Parse("d92f17f8-0ed0-4e8c-89e9-75ed99287007");
        var ledger = new FinancialEventLedger();
        var entry = LedgerEvent("trade-1", FinancialEventSource.Fills, "12", "USDT");
        Assert.Equal(LedgerAppendStatus.Added, ledger.Append(entry));
        Assert.Equal(LedgerAppendStatus.ExactReplay, ledger.Append(entry));
        Assert.Equal(LedgerAppendStatus.Conflict, ledger.Append(entry with { Amount = ExactRational.Parse("13") }));
        Assert.Equal(SettlementReadiness.Blocked, ledger.Assess("acct-1", dealId, "demo", new HistoryProof(false, false, 100, 100),
            [FinancialEventSource.Account, FinancialEventSource.Orders, FinancialEventSource.Fills,
             FinancialEventSource.Position, FinancialEventSource.Costs, FinancialEventSource.History]));
        Assert.Equal(SettlementReadiness.Blocked, ledger.Assess("acct-1", dealId, "demo", new HistoryProof(true, false, 10, 10),
            [FinancialEventSource.Account, FinancialEventSource.Orders, FinancialEventSource.Fills,
             FinancialEventSource.Position, FinancialEventSource.Costs, FinancialEventSource.History]));
        Assert.Equal(SettlementReadiness.Blocked, ledger.Assess("acct-1", dealId, "demo", new HistoryProof(true, false, 10, 100),
            [FinancialEventSource.Fills]));
        Assert.Equal(LedgerAppendStatus.Conflict, ledger.Append(LedgerEvent("correction-1", FinancialEventSource.Fills,
            "8", "USDT") with { CorrectionOf = "missing-parent" }));
        var originalReceipt = ledger.Events.Single(e => e.EventIdentity == "trade-1");
        var readyLedger = new FinancialEventLedger();
        Assert.Equal(LedgerAppendStatus.Added, readyLedger.Append(entry));
        Assert.Equal(LedgerAppendStatus.Added, readyLedger.Append(LedgerEvent("correction-1", FinancialEventSource.Fills,
            "8", "USDT") with { CorrectionOf = "trade-1" }));
        Assert.Equal(originalReceipt, readyLedger.Events.Single(e => e.EventIdentity == "trade-1"));
        foreach (var source in Enum.GetValues<FinancialEventSource>().Where(source => source != FinancialEventSource.Fills))
            Assert.Equal(LedgerAppendStatus.Added, readyLedger.Append(LedgerEvent($"source-{source}", source, "0", "USDT")));
        var all = Enum.GetValues<FinancialEventSource>().ToArray();
        Assert.Equal(SettlementReadiness.ReadySyntheticOnly, readyLedger.Assess("acct-1", dealId, "demo",
            new HistoryProof(true, false, 10, 100), all));
        Assert.Equal(SettlementReadiness.Blocked, readyLedger.Assess("other-account", dealId, "demo",
            new HistoryProof(true, false, 10, 100), all));
        var otherDeal = Guid.NewGuid();
        var foreignLedger = new FinancialEventLedger();
        foreach (var source in all)
            Assert.Equal(LedgerAppendStatus.Added, foreignLedger.Append(LedgerEvent($"other-deal-{source}", source, "0", "USDT", otherDeal)));
        Assert.Equal(SettlementReadiness.Blocked, foreignLedger.Assess("acct-1", dealId, "demo",
            new HistoryProof(true, false, 10, 100), all));
        var invalidPayload = LedgerEvent("bad-payload", FinancialEventSource.Fills, "1", "USDT") with { PayloadDigest = Digest("different") };
        Assert.Throws<FinancialContractException>(() => new FinancialEventLedger().Append(invalidPayload));
        var delayedObservation = LedgerEvent("delayed-observation", FinancialEventSource.Fills, "1", "USDT") with
        {
            SourceObservedAtUtc = Now.AddMinutes(1)
        };
        Assert.Equal(LedgerAppendStatus.Added, new FinancialEventLedger().Append(delayedObservation));
        var partial = ExactPartialCloseAccounting.Calculate(ExactRational.Parse("2"), ExactRational.Parse("0.5"),
            ExactRational.Parse("100"), ExactRational.Parse("110"), PositionSide.Long);
        Assert.Equal(ExactRational.Parse("1.5"), partial.ClosedQuantity);
        Assert.Equal(ExactRational.Parse("15"), partial.RealizedPnl);
        Assert.Throws<FinancialContractException>(() => ExactPartialCloseAccounting.Calculate(ExactRational.Parse("2"),
            ExactRational.Parse("2"), ExactRational.Parse("100"), ExactRational.Parse("110"), PositionSide.Long));
    }

    private static FinancialEvidence Evidence(string id, byte[] payload) => new("synthetic-fixture", "calc-v1",
        "acct-1", "demo", id, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant(),
        ArithmeticStatus.Exact, EvidenceValidity.Synthetic, "fixture-producer", 1, Now);

    private static RiskProfile Profile() => new("synthetic-profile", 1, "acct-1", "demo", "BTCUSDT",
        ["normal"], 24, true, true, true, true, "fixture:calibration-v1", Digest("risk-input"), true,
        ExitDelayBoundSeconds: 30, ReconciliationDelayBoundSeconds: 30, ProfileDigest: Digest("risk-profile"));

    private static RiskCapacityEvidence Capacity(RiskProfile profile, string stress = "0", string availableMargin = "10",
        string requiredMargin = "10", bool complete = true) => new(profile.AccountScope, profile.Environment,
        profile.Revision, "snapshot-1", Digest("capacity-snapshot"), complete, "USDT",
        ExactRational.Parse(stress), ExactRational.Parse(availableMargin), ExactRational.Parse(requiredMargin));

    private static RiskEvaluation Admit(RiskProfile profile, string budget, string candidateLoss, string notional,
        string currency, IReadOnlyList<OpenRiskItem> openRisk, RiskCapacityEvidence? capacity = null) =>
        FiniteRiskEvaluator.Admit(profile, ExactRational.Parse(budget), ExactRational.Parse(notional), currency,
            [Scenario("normal", adverse: candidateLoss)], openRisk, capacity);

    private static string Digest(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static RiskScenarioInput Scenario(string id, string adverse = "0", string slippage = "0", string gap = "0",
        string fees = "0", string funding = "0", string liquidation = "0", string margin = "0",
        bool duplicateComponentIdentity = false)
    {
        var costs = new[]
        {
            new RiskCostComponent("price", RiskCostCategory.AdversePriceLoss, ExactRational.Parse(adverse), "USDT", "fixture:price"),
            new RiskCostComponent(duplicateComponentIdentity ? "price" : "slippage", RiskCostCategory.Slippage, ExactRational.Parse(slippage), "USDT", "fixture:slippage"),
            new RiskCostComponent("gap", RiskCostCategory.ResidualGap, ExactRational.Parse(gap), "USDT", "fixture:gap"),
            new RiskCostComponent("fees", RiskCostCategory.TradingFees, ExactRational.Parse(fees), "USDT", "fixture:fees"),
            new RiskCostComponent("funding", RiskCostCategory.Funding, ExactRational.Parse(funding), "USDT", "fixture:funding"),
            new RiskCostComponent("liquidation", RiskCostCategory.LiquidationCost, ExactRational.Parse(liquidation), "USDT", "fixture:liquidation"),
            new RiskCostComponent("margin", RiskCostCategory.MaintenanceMarginShortfall, ExactRational.Parse(margin), "USDT", "fixture:margin")
        };
        return new RiskScenarioInput(id, costs, Digest($"path-{id}"));
    }

    private static AccountSnapshotFixture Snapshot()
    {
        var families = Enum.GetValues<AccountSourceFamily>();
        var facts = new[]
        {
            new AccountSnapshotFact(AccountSourceFamily.Balance, "total", FinancialDimension.AccountBalance,
                ExactRational.Parse("120"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Balance, "available", FinancialDimension.AvailableBalance,
                ExactRational.Parse("100"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Balance, "reserved", FinancialDimension.ReservedCapital,
                ExactRational.Parse("10"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.CrossMargin, "cross-1", FinancialDimension.CrossMarginCommitment,
                ExactRational.Parse("4"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Fees, "fee-window-1", FinancialDimension.TradingFee,
                ExactRational.Zero, "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Funding, "funding-window-1", FinancialDimension.Funding,
                ExactRational.Parse("-1"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.Positions, "pos-1", FinancialDimension.BaseQuantity,
                ExactRational.Parse("0.125"), "BTC"),
            new AccountSnapshotFact(AccountSourceFamily.Orders, "order-1", FinancialDimension.QuoteNotional,
                ExactRational.Parse("25"), "USDT"),
            new AccountSnapshotFact(AccountSourceFamily.ManualExposure, "manual-1", FinancialDimension.BaseQuantity,
                ExactRational.Parse("0.25"), "BTC"),
            new AccountSnapshotFact(AccountSourceFamily.ExternalExposure, "external-1", FinancialDimension.BaseQuantity,
                ExactRational.Parse("0.5"), "BTC")
        };
        return new AccountSnapshotFixture("acct-1", "demo", "USDT", "BTCUSDT", true,
            families.Select((family, index) => new AccountSourceObservation(family, $"r{index}", $"rev{index}",
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"digest{index}"))).ToLowerInvariant(),
                "acct-1", "demo", Now.AddSeconds(-index), 0,
                family is AccountSourceFamily.ManualExposure or AccountSourceFamily.ExternalExposure ? 1 : 0,
                family == AccountSourceFamily.Positions ? ["pos-1"] : [],
                family == AccountSourceFamily.Orders ? ["order-1"] : [],
                Instrument: family is AccountSourceFamily.Positions or AccountSourceFamily.Orders or
                    AccountSourceFamily.ConditionalOrders or AccountSourceFamily.TrailingOrders ? "BTCUSDT" : null,
                ExposureIds: family == AccountSourceFamily.ManualExposure ? ["manual-1"] :
                    family == AccountSourceFamily.ExternalExposure ? ["external-1"] : [])).ToArray(), Facts: facts);
    }

    private static FinancialEvent LedgerEvent(string id, FinancialEventSource source, string amount, string currency, Guid? dealId = null)
    {
        var category = source == FinancialEventSource.Fills ? FinancialEventCategory.Fill : FinancialEventCategory.Adjustment;
        var payload = $"{{\"amount\":\"{amount}\",\"currency\":\"{currency}\",\"id\":\"{id}\"}}";
        return new FinancialEvent(source, "acct-1", dealId ?? Guid.Parse("d92f17f8-0ed0-4e8c-89e9-75ed99287007"),
            "demo", category, id, "source-rev-1", $"observation-{id}", payload, FinancialContractDigests.Digest(payload),
            FinancialDimension.RealizedPnl, ExactRational.Parse(amount), currency, Now.AddSeconds(-1), Now, null,
            AttributionStatus.Resolved, "contract-v1");
    }
}
