# P8-A calculation implementation status

**Recorded:** 2026-11-19  
**Status:** `PARTIAL — THEORETICAL_LONG_DCA_CALCULATION_IMPLEMENTED; VENUE_AND_RISK_GATES_OPEN`  
**Repository:** local product implementation; no credentials, account data, or exchange requests used.

## Delivered in this slice

- Added a venue-independent exact-rational Long DCA calculator for Position and Order averaging.
- Applied the owner-selected successive-price recurrence: Position mode starts its price and size multipliers from AO2; Order mode starts them from AO1.
- Added Fixed Coin and Fixed Order Value sizing from the quote-currency Amount per trade. Fixed Coin derives Base quantity as quote amount / initial price; Fixed Order Value holds quote notional per order and derives each theoretical quantity from that order's price.
- Enforced the approved 200 USDT planned whole-Deal notional cap; an over-cap ladder is rejected in full.
- Added owner-approved per-symbol order-notional planning floors for the 10 symbols with previously recorded exact values: BTC 7.5, ETH 2.1, ZEC 115.4, PEPE 1, NVDA 1.8, SOL 8.5, XRP 11, AVAX 8.3, SNDK 1, and MU 7.3 USDT. These are owner-reported UI/site values, not WEEX V3 API-verified constraints. Other symbols use a 10 USDT internal floor and 14 USDT maximum calibration candidate. A plan below its applicable floor is rejected in full; its amount is never raised automatically.
- Added a separate arithmetic-only cost scenario that accepts explicit entry/exit fee rates and signed funding cashflow. It reports gross PnL, entry fees, exit fees, funding and net PnL separately. It does not claim these inputs are current WEEX rates or realized ledger data.
- Implemented the approved stress-reserve algebra: preserve the 10% budget floor, take the maximum aggregate cost across scenarios, average per-bot attribution across tied maximum scenarios, and compute deployable budget only when inputs are complete/fresh and the supported horizon covers the required horizon. Unknown inputs leave reserve/deployable unknown; Auto allocation remains zero.
- Added exact floor/ceiling quantization primitives that require an explicit positive increment. They are not connected to a symbol profile; no WEEX precision or price direction is guessed.
- Separated Base order and averaging-order counts. The returned total is one Base plus the requested number of AO orders.
- Added explicit input/range/precision failures. No early rounding is performed.
- Kept exact rational coin quantities and average-price results when their decimal expansions repeat. Symbol-specific quantity conversion and display formatting remain later steps.
- Rejected Short calculations with `P_DCA_SHORT_UNVERIFIED`; no Short mirror is inferred.

## Source check and evidence boundary

On 2026-11-19, the current 3Commas Summary Box article was checked. It says the ladder is geometric from the previous order, defines Position vs Order multiplier start, and counts the initial order in its displayed Max DCA Orders. The 4COMMAS model deliberately retains the owner-approved internal count convention (Base and AO count separately); therefore this implementation does not claim UI field or complete 3Commas parity. The current Setup Guide was also checked and its simplified examples are not used to override the selected Summary Box recurrence. The 3Commas changelog's latest visible entry was dated 2026-11-17.


The ten-symbol thresholds are an **owner-approved internal planning rule** sourced from the previously recorded owner-reported UI/site table; they do not close the WEEX `quantity`/`minOrderSize` contract. The public REST schema exposes per-symbol precision, contract size, base-asset `minOrderSize`, and fee-rate fields, but does not establish the complete conversion between these fields and the owner's displayed USDT minimum. Thus a passing internal notional floor is not sufficient for an executable order.

## Verification

From the product repository, using the pinned local SDK:

```text
dotnet test tests/FourCommas.Domain.Tests/FourCommas.Domain.Tests.csproj --no-restore --verbosity quiet
  Passed: 48, Failed: 0, Skipped: 0

dotnet test FourCommas.sln --no-restore --verbosity quiet
  Domain: 48 passed, 0 failed, 0 skipped
  Persistence: 7 passed, 0 failed, 0 skipped
  Solution total: 55 passed, 0 failed, 0 skipped
```

The fixtures are synthetic and local. They cover both ladder modes, the unit-multiplier recurrence, all four averaging/sizing combinations, quote-based Fixed Coin sizing, all ten exact owner-reported symbol floors, 10/14 USDT unlisted-symbol fallback, whole-plan under-minimum rejection and the 200 USDT cap, explicit fee/funding arithmetic, stress-reserve maximum/tie attribution and fail-closed horizon cases, explicit-increment floor/ceiling, Short gate, exact-precision rejection, no-AO behavior, count/amount/gap rejection, and deviation bounds. No exchange or authenticated-account test was run.

## Remaining P8-A work

P8-A is **not complete**. The existing approved plan also calls for complete P2 vector coverage, costs, capital/risk presentation, and rounding/conversion boundaries. Still required:

1. Import the remaining current-oracle P2 vectors and independently reconcile stale historical P2-C/P2-CAP tables before treating them as goldens. The code's formulas are covered locally, but the old tables include superseded price ladders and arithmetic inconsistencies.
2. Connect fresh per-symbol fee/funding histories, the calibrated P5-C RiskStressProfile, estimated/verified margin, and available margin as separate typed values. The reserve formula is implemented, but upstream coverage, freshness thresholds, estimator calibration, Cross margin calculations and Auto acceptance remain open; the pure function is not an executable reserve by itself.
3. Add symbol-profile-based conversion/precision only after current WEEX V3 units, tick/step, minimum size/notional and applicable account mode are verified per symbol.
4. Add rounding and post-quantization exposure revalidation against a versioned symbol profile. Do not infer rounding direction or turn the theoretical plan directly into an order.
5. Keep Short, fee/funding inputs as real estimates, contract conversion and venue-specific liquidation math `UNKNOWN` until their sources and fixtures are verified. Apply the owner minimum table only as an internal feasibility gate until its meaning is reconciled with current Futures V3 API fields.

P8-B through P8-F are untouched. No DCA deal lifecycle, exchange adapter, order dispatch, exit execution, reconciliation, recovery, or multi-bot scheduler is implemented by this report.

## Current official references checked

- [3Commas DCA Bot Summary Box](https://help.3commas.io/en/articles/16666593-understanding-the-dca-bot-summary-box), checked 2026-11-19; current page, geometric successive-price coverage and multiplier start rules.
- [3Commas DCA Bot Setup Guide](https://help.3commas.io/en/articles/16281102-how-the-dca-bot-works-strategy-setup-guide), checked 2026-11-19; page marked updated 2026-11-18.
- [3Commas Changelog](https://help.3commas.io/en/articles/16281117-changelog), checked 2026-11-19; latest visible entry 2026-11-17.
- [WEEX Futures V3 Changelog](https://www.weex.com/api-doc/products/futures/changelog), checked 2026-11-19; latest visible entry 2026-10-27.
- [WEEX Futures REST API schema](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api), checked 2026-11-19; `GET /capi/v3/market/exchangeInfo` schema and contract `POST /capi/v3/order` schema reviewed. Schema fields do not by themselves establish the complete 4COMMAS quote-to-contract conversion.
- Internal decisions/contracts: sibling `4Commas/context/spec/04_CALCULATIONS_DRAFT_2026-11-08_FA.md`, `context/00_baseline/3COMMAS_DCA_DEFINITIVE_BASELINE_2026-11-07_FA.md`, and `context/00_baseline/PRODUCT_DELIVERY_PLANS_2026-11-07_FA.md`.
- Owner-reported symbol minimum table: sibling `4Commas/context/weex/verification/WEEX_OWNER_LINKS_AND_SPOT_FUTURES_SCOPE_2026-11-10_FA.md`, §3-b; precedence and 10/14 fallback recorded in `context/OPEN_ISSUES.md`, §2.1 (owner update 2026-11-19).
