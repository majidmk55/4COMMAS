# WEEX E-01–E-09 — Consolidated Evidence Review

**Status:** Research synthesis; not an approved contract, implementation grant, test authorization, or operational permission.
**Research checked:** 2026-12-27 (UTC).
**Scope:** Official WEEX Futures V3 developer documentation and WEEX Help Center guidance, plus current official 3Commas DCA Futures, REST, and MCP materials for E-09. Spot behavior is excluded except where explicitly noted as out of scope.

## Executive conclusion

The reviewed sources establish useful endpoint schemas, fields, formulas, and client-side recovery guidance. They do **not** establish a coherent atomic account snapshot, a complete `W_open` population, a fully qualified order-quantity conversion and precision contract, a complete account-level Cross-margin loss oracle, or a terminal/retry guarantee sufficient for risk admission. The 3Commas REST and MCP DCA schemas also differ in documented amount units and multiplier minimum; that discrepancy is evidence of schema divergence, not proof by itself of a UI defect or runtime incompatibility.

All E-01 through E-09 remain open. No source, test, account, exchange, or trading operation was performed for this report. Preserve `RISK_ADMISSION=FAIL_CLOSED`, `DISPATCH=DISABLED`, `AUTO=DISABLED`, and `ALLOCATION=ZERO`.

## Evidence method and status meanings

- **Documented:** The cited source expressly states the described field or behavior within its declared product and version scope.
- **Partially documented:** Relevant facts exist, but required semantics or guarantees are missing.
- **Unknown / not established:** The reviewed sources do not settle the point. This is not proof that the capability is unsupported.
- **Open:** Project acceptance/closure conditions remain unmet. Finding more documentation does not itself close an issue.
- Official Help Center explanations are vendor-published guidance, but are not automatically equivalent to a versioned REST/API guarantee. WEEX Labs material is supplementary developer material and is not promoted over the canonical V3 endpoint contract.

## Consolidated findings

### E-01 — Coherent whole-account snapshot

**Best-supported finding — PARTIALLY DOCUMENTED / OPEN.** WEEX Futures V3 exposes account and position data. Position responses include `createdMatchSequenceId`, `updatedMatchSequenceId`, `createdTime`, and `updatedTime`. These identifiers describe a position's matching-engine creation/last-update sequence and its timestamps; they are not a common account-wide watermark across balances, positions, ordinary orders, conditional orders, and history. Their existence therefore does not prove that multiple endpoint responses represent one atomic point in time.

**Still unresolved:** common revision/watermark, cross-resource snapshot atomicity, pagination finality, account identity binding, freshness limits, and a defensible reconciliation procedure when resources change during collection.

**Closure evidence:** An official V3 guarantee of cross-resource snapshot consistency, or an owner-approved and independently qualified bounded reconciliation protocol that detects missing, stale, duplicated, and concurrent updates for the complete required account population.

**Sources:** [WEEX Futures Account API](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api/account-api); [WEEX private Positions WebSocket channel](https://www.weex.com/api-doc/contract/Websocket/private/Positions-Channel).

### E-02 — `W_open` membership and completeness

**Best-supported finding — EXCHANGE SOURCES DOCUMENTED; PROJECT MAPPING MISSING / OPEN.** Account, position, order, and historical bill/income sources expose different parts of current and past account state. Historical bills can support reconciliation and accounting, but a historical ledger is not, by itself, a complete authoritative membership list of current open exposure. No reviewed source proves which external/manual positions, pending orders, conditional orders, shared commitments, or local reservations must be included exactly once in the project's `W_open`.

**Still unresolved:** authoritative source set, inclusion/exclusion rules, stable identity and deduplication, treatment of partial fills and pending conditional orders, and how account state is reconciled with local Deal/reservation state.

**Closure evidence:** A versioned source-to-commitment map for every in-scope exposure class, plus independently reviewed vectors demonstrating complete enumeration and exactly-once aggregation under fills, cancels, replacements, external activity, and restart/reconciliation.

**Sources:** [WEEX Futures Account API](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api/account-api); [WEEX Futures Trade API](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api/transaction-api).

### E-03 — Futures order quantity dimension and conversion

**Best-supported finding — PARTIALLY DOCUMENTED / OPEN.** The current V3 REST order description requires a positive `quantity`, but the reviewed order-parameter description does not fully define its dimension or the exact conversion/rounding contract. Supplementary WEEX Labs contract definitions describe base-asset quantity and a conversion using `contractVal`; under that source's stated meaning, `Q_base = N_contracts × contractVal`. Treat this as supplementary evidence with its own source date/scope, not as a substitute for an unambiguous canonical REST statement.

**Still unresolved:** V3 request-unit confirmation for each supported contract, exact step/increment and precision semantics, minimum/maximum boundaries, rounding versus rejection, and accepted/rejected vectors. Precision must not be assumed to equal an order step.

**Closure evidence:** Current official V3 contract language or explicit WEEX confirmation establishing the requested unit and conversion for each supported contract, plus exact boundary vectors validated against the project's mapper under separately authorized verification.

**Sources:** [WEEX Futures Trade API](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api/transaction-api); [WEEX Futures Market API](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api/market-api); [WEEX Labs contract API definitions](https://github.com/weex-labs/weex-agent-skills-ai-wars/blob/main/skills/weex-trader-skill/references/contract-api-definitions.md) (supplementary; generated source date reported as 2026-04-17).

### E-04 — Cross margin, tiers, and liquidation inputs

**Best-supported finding — PARTIALLY DOCUMENTED / OPEN.** WEEX publishes risk-limit brackets with notional floor/cap, maximum initial leverage, and `maintMarginRatio`. WEEX explanatory material distinguishes Cross from Isolated and describes shared eligible balance under Cross. WEEX material also describes tier assignment involving long/short exposure within a contract. This supports contract-level tier inputs and general Cross coupling; it does **not** establish a complete account-wide formula for `M_avail`, `M_req`, collateral eligibility, all-symbol aggregation, or the project's conservative loss bound. Phrase any long/short statement as contract/tier scope, not as a complete account formula.

**Still unresolved:** account-level available and required margin equations, collateral/commitment treatment, interaction across symbols and position modes, changing tiers, liquidation/forced-close charges, and an independently reproducible worst-case loss computation.

**Closure evidence:** Current, versioned V3 formulas and source fields sufficient to reconstruct each supported margin mode, or a formally approved and independently qualified conservative method with explicit unknown handling. Risk admission remains fail-closed until then.

**Sources:** [WEEX Futures Market API — risk limits](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api); [WEEX liquidation and risk controls guidance](https://www.weex.com/help/articles/o7bb3lajv0q7rba0sly8bw8r); [WEEX margin-mode guidance](https://www.weex.com/help/articles/djx7a5vjkx7w3wc3g555r3rl).

### E-05 — Fees, funding, and conservative future loss

**Best-supported finding — COMPONENT FORMULAS DOCUMENTED; WORST-CASE MODEL OPEN.** WEEX Help Center material gives a funding payment formula (`funding rate × position value`) and defines position value using face value, lots/contracts, and mark price. It also gives a futures transaction-fee formula using entry price, futures nominal value, quantity, and maker/taker rate. These are useful accounting inputs. They do not bound future funding rates or holding duration, guarantee execution prices, settle partial-close allocation, or define the complete terminal loss under adverse moves, gaps, slippage, liquidation, and recovery.

**Still unresolved:** horizon and scenario envelope, conservative funding/fee assumptions, supported-contract mapping of quantity and nominal value, partial fill/close allocation, exit liquidity/gap model, liquidation cost and terminal-state rules.

**Closure evidence:** A versioned, finite, owner-accepted scenario envelope and calibration record with an exact conservative loss method, including all applicable fees/funding and liquidation/exit paths; then separately authorized candidate-bound qualification.

**Sources:** [WEEX Funding Fees](https://www.weex.com/help/articles/4410862743449); [WEEX Futures trading-fee calculation](https://www.weex.com/help/articles/4415852872601). These are explanatory Help Center sources; verify contract-specific rates and schedule separately.

### E-06 — Order lookup, uncertain outcomes, and recovery

**Best-supported finding — CLIENT RECOVERY GUIDANCE DOCUMENTED; GUARANTEED OUTCOME OPEN.** WEEX's reconnection guidance describes reconnecting/authenticating, resubscribing to private order updates, buffering events, and reconciling open orders, order history, and known-order details through REST. It warns against treating a missing response as proof that an order failed and resending automatically. The V3 Cancel Order endpoint accepts either `orderId` or `origClientOrderId`; this cancellation capability must not be confused with the parameters of an order-lookup endpoint. The reviewed order lookup is keyed by `orderId`.

**Still unresolved:** exactly-once/idempotent placement, exhaustive history and pagination guarantees, definitive terminal-state semantics, replay cursor, and how the client proves that all events around a disconnect have been reconciled. The guidance is a client recovery procedure, not an exchange guarantee of atomic recovery.

**Closure evidence:** Complete V3 order lookup/history schemas and limits, an explicit idempotency/duplicate-submission contract or conservative product behavior for unknown outcomes, and authorized fault/recovery qualification proving that the client never blindly retries or releases reserved exposure while outcome is ambiguous.

**Sources:** [WEEX WebSocket reconnection guidance](https://www.weex.com/help/articles/gzejtn0xv2up6maq8tg131g9); [WEEX V3 Cancel Order](https://www.weex.com/api-doc/contract/Transaction_API/CancelOrder); [WEEX Futures Trade API](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api/transaction-api).

### E-07 — Market-data sequence and depth synchronization

**Best-supported finding — PARTIALLY DOCUMENTED / OPEN.** Futures depth WebSocket messages include `U` and `u`, and REST depth returns `lastUpdateId`. The current public-stream schema describes the depth message field `d` as `CHANGED`; it does not establish a `SNAPSHOT` stream event type. BookTicker's event timestamp is not an order-book sequence. The fields establish identifiers/timestamps, but the reviewed documentation does not fully specify a safe REST-to-WebSocket synchronization algorithm, gap recovery, replay, or freshness SLA.

**Still unresolved:** exact continuity rule between REST depth and stream IDs, treatment of missed/overlapping ranges, resnapshot trigger, reconnect behavior, freshness bounds, and a supported basis for risk decisions when depth is stale or incomplete.

**Closure evidence:** Current official V3 sequence/snapshot protocol and recovery rules, or an owner-approved qualified algorithm demonstrating gap detection and fail-closed behavior with captured evidence. Do not infer continuity merely from having `U`, `u`, or `lastUpdateId`.

**Sources:** [WEEX Futures WebSocket public streams](https://www.weex.com/api-doc/catalog/core-trading-futures/api/ws-streams); [WEEX Futures REST depth](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api).

### E-08 — Exchange-side dead-man / cancel-on-disconnect

**Best-supported finding — UNKNOWN / NOT ESTABLISHED.** The reviewed sources do not establish a WEEX Futures V3 dead-man switch or exchange-side cancel-on-client-disconnect capability. This is not proof of non-support. Client-side reconnection and reconciliation guidance does not establish an exchange-side automatic cancellation guarantee.

**Still unresolved:** whether such a capability exists, which order classes it covers, triggering conditions, timing, exceptions, and whether it is available through the V3 API for the project's account/product scope.

**Closure evidence:** An applicable current official V3 document or written WEEX response establishing support or explicit absence, scope, and semantics. Until then, do not claim the exchange provides this protection; define and qualify product behavior without assuming it.

**Sources:** [WEEX Futures REST documentation](https://www.weex.com/api-doc/catalog/core-trading-futures/api/rest-api); [WEEX reconnection guidance](https://www.weex.com/help/articles/gzejtn0xv2up6maq8tg131g9). The latter is not evidence of a dead-man switch.

### E-09 — 3Commas current DCA Futures behavior and schema parity

**Best-supported finding — DOCUMENTED SCHEMA DIFFERENCE; PARITY OPEN.** The current 3Commas REST `UpsertDcaBot` schema lists derivative `amountPerTradeType` values as `quote`, `$`, and `percents`, with derivative `amountPerTradeMultiplier` from 0.1 to 125. The MCP `Create DCA Bot` schema lists `base`, `quote`, `$`, `contracts`, and `percents`, with multiplier minimum 1 and maximum 125. The current Help Center DCA guide describes amount by quote/base/percentage and DCA averaging modes. These sources document a real schema difference. They do not alone prove that the UI is defective, that REST and MCP target identical deployments/validation paths, or that a user-visible Futures field maps one-to-one to each API enum.

**Still unresolved:** current UI-to-REST-to-MCP field mapping for DCA Futures, which schema is authoritative for each operation/deployment, actual accepted combinations and defaults, leverage presentation and unit semantics, and candidate-specific parity acceptance. Keep DCA Bot and Signal Bot schemas separate; do not use Signal Bot fields to fill a DCA gap. Any statement that Futures UI amounts already include leverage needs a direct current official source and must not be inferred from these schemas.

**Closure evidence:** A dated, versioned crosswalk for the current DCA Futures UI, REST create/update, and MCP tool schema; documented or observed validation behavior for every differing unit/bound; and owner-approved product parity disposition with candidate-bound acceptance evidence. A schema difference alone does not close or fail parity.

**Sources:** [3Commas REST UpsertDcaBot schema](https://trade.3commas.io/docs/rest-api/schemas/upsertdcabot); [3Commas MCP Create DCA Bot schema](https://trade.3commas.io/docs/mcp/tools/create_dca_bot); [3Commas DCA strategy and setup guide](https://help.3commas.io/en/articles/16281102-how-the-dca-bot-works-strategy-setup-guide); [3Commas changelog](https://help.3commas.io/en/articles/16281117-changelog).

## Closure and governance matrix

| ID | Evidence maturity | Required closure evidence | Project disposition |
|---|---|---|---|
| E-01 | Partially documented | Coherent snapshot guarantee or qualified reconciliation protocol | OPEN; account snapshot cannot be assumed atomic |
| E-02 | Exchange sources documented; project mapping missing | Complete `W_open` source/inclusion/dedup contract and evidence | OPEN |
| E-03 | Partially documented | Formal V3 unit/step/conversion contract and boundary vectors | OPEN |
| E-04 | Partially documented | Complete supported-mode margin/liquidation method | OPEN; risk remains fail-closed |
| E-05 | Component formulas documented; terminal loss incomplete | Finite conservative scenario envelope, horizon, calibration, allocations | OPEN |
| E-06 | Recovery guidance documented; guarantees incomplete | Exact lookup/history/idempotency and qualified uncertain-outcome handling | OPEN; blind retry prohibited by product policy |
| E-07 | Sequence fields documented; synchronization incomplete | Official or qualified continuity/recovery protocol | OPEN |
| E-08 | Not established | Current official confirmation of support or absence; product disposition | UNKNOWN / OPEN |
| E-09 | Multiple official schemas document differences | Current UI/API/MCP crosswalk and candidate-bound parity acceptance | OPEN |

## Crosswalk to existing canonical issue IDs

E-01–E-09 are labels used by this evidence review, not canonical issue IDs. The mappings below point to existing entries only; no new issue IDs are created. Where an E-item spans multiple existing requirements, all relevant references are listed.

| Evidence item | Existing canonical reference(s) | Evidence/decision needed to close the mapped requirement |
|---|---|---|
| E-01 coherent account snapshot | **W3 (B04/B05)**; P03 account-snapshot and admission prerequisites in `OPEN_ISSUES.md` | Official V3 common snapshot/watermark guarantee, or an owner-approved bounded collection/reconciliation contract with complete population, freshness, concurrency, pagination and conflict rules, then separately authorized candidate-bound qualification. |
| E-02 `W_open` membership | **W3 (B05)**; P03 risk-admission / open-commitment requirements | Approved complete source and inclusion map for positions, orders, conditionals, local intents/reservations and manual/external exposure; stable identity, exactly-once deduplication and reconciliation evidence. |
| E-03 quantity unit/conversion | **W3 (B04/B05)**; **P02** sizing integration (venue mapping remains excluded from the accepted two-file slice) | Current V3 quantity dimension, contract-value conversion, per-symbol step/min/max and precision/rounding-or-reject rules, with accepted boundary vectors and separately authorized qualification. |
| E-04 Cross margin/tier/liquidation | **W3 (B05)**; P03 available-margin and worst-case-loss prerequisites | Supported-mode account equations and collateral scope, including tier aggregation, fees, funding and liquidation/forced-close effects; authoritative evidence or approved conservative model and qualification. |
| E-05 fees/funding/worst-case loss | **W3 (B05)**; P03 Worst-Case Loss Oracle and `W`/`H_W` requirements | Finite owner-accepted scenario envelope and horizon, documented/calibrated bounds, fee/funding assumptions, partial-fill/close allocation, exit/liquidation costs, and candidate-bound qualification. |
| E-06 order recovery / uncertain receipt | **W3 (B04/B05)**; existing W7 recovery assertions (including W7-09 and W7-16 in the Deferred Verification Register) | Complete lookup/history semantics and limits; defined unknown-outcome behavior, idempotency evidence or conservative no-retry policy, durable receipt/reconciliation rules, then separately authorized recovery qualification. |
| E-07 depth synchronization | **W3 (B04/B05)**; P03 freshness and risk-input prerequisites | Documented REST-to-stream continuity/replay/resnapshot rules or a qualified gap-detection and stale-data rejection method, with exact supported scope and evidence. |
| E-08 dead-man / cancel-on-disconnect | **WEEX C3** in `OPEN_ISSUES.md` | Current applicable official V3 documentation or written WEEX confirmation establishing support or explicit absence, coverage, trigger and timing; otherwise retain `UNKNOWN` and a fail-closed product disposition. |
| E-09 3Commas DCA parity | Existing DCA/3Commas parity requirements under **P8-A** and **W6/UIH06** in the Deferred Verification Register; not a new E issue | Versioned UI-to-REST-to-MCP DCA Futures field crosswalk, resolution of unit/multiplier differences, explicit exclusions/owner parity disposition, and final-candidate-bound visual/functional acceptance. Do not mix Signal Bot evidence into DCA Bot parity. |

**Mapping caution:** The canonical register does not contain standalone `E-01`…`E-09` rows. The crosswalk is a navigation aid, not a status change or assertion that each sub-requirement is fully represented by one canonical row. W3 remains `PARTIAL`; B04/B05 remain `OPEN`; WEEX C3 remains `OPEN`; relevant verification cases remain unrun/deferred as recorded.

## Recommended evidence handling

1. Keep vendor facts, owner decisions, implementation assumptions, and qualification results in separate columns/labels in any future register update.
2. Do not close an issue merely because one additional endpoint, field, formula, or Help Center article is found.
3. Keep all test/runtime requirements in their existing `NOT_RUN` or deferred states until applicable separate authorization and prerequisites are satisfied.
4. Do not infer that explicit owner interest in live operation authorizes credentials, account access, startup, API calls, order placement, or trading.
5. Any future source change or verification requires its own applicable exact grant and candidate identity.

## Proposed product mappings from currently available evidence — DRAFT

**Authority:** Explanatory product-contract proposal only. This section is not an approved P03 contract, venue guarantee, source implementation, test authorization, or dispatch grant. Unknown inputs remain unknown; they are never coerced to zero or silently rounded.

### `W_open` population and identity

Represent each candidate open commitment as a typed record containing: source identity, account/environment scope, symbol, direction, commitment kind, lifecycle status, remaining exposure, explicit unit, and source observation/version/time. Candidate source classes are open positions, unfilled portions of ordinary orders, risk-increasing conditional orders, durable local intents/reservations, and manual/external activity where canonical P03 scope requires it. This list is a proposed mapping and does not itself settle which classes are in scope.

Deduplicate by stable source identity plus account/environment and commitment lifecycle; do not count a filled amount again as an open order remainder. Calculate each `W_j` only through an accepted, versioned loss Oracle, then `W_open = Σ W_j` over the complete eligible population. Bills/income history may reconcile past accounting but is not a complete current-open-membership source by itself.

If any required source/page is absent, scope is unbound, freshness/coherence is unresolved, lifecycle states conflict, or a required `W_j` is not computable, set `W_open = UNKNOWN` and reject admission. Exact Manual/External inclusion, conditional-order treatment, freshness and the full source/dedup contract remain unresolved.

### WEEX order-quantity boundary

Keep sizing values as explicit types (`QuoteAmount`, `BaseAmount`, `ContractCount`, and validated `VenueQuantity`). Do not pass an untyped numeric amount to the venue adapter. Convert only when the exact symbol/contract metadata and V3 endpoint unit semantics are established for that operation. Treat `contractVal` as conversion input only under its documented scope. `quantityPrecision` is not assumed to be an order step.

Reject missing/undefined units, unsupported symbols, missing contract metadata, values outside documented bounds, or conversion requiring undocumented rounding. Do not silently round. Quote/base conversion also requires a valid price input with the required identity and freshness. Exact endpoint dimension, per-symbol step, rounding/rejection behavior, and accepted/rejected boundary vectors remain open.

### Fee and funding accounting inputs

Keep execution fees and funding transfers as distinct components. Use the applicable maker/taker rate and actual executed notional basis for fee accounting; calculate funding from the documented funding rate and position-value basis at applicable settlement events. Do not treat either formula as a complete future-loss bound. Unknown holding horizon, changing rates, partial-close allocation, slippage, liquidity/gap, liquidation or recovery costs must be bounded by an accepted finite Oracle or remain `UNKNOWN`.

The WEEX Help Center formulas are explanatory inputs and must be version/scope checked for each supported contract. They do not define project calibration, scenario horizon, or a guaranteed terminal loss.

### Uncertain order outcome and recovery

Before any separately authorized external write, persist a durable intent and unique operation identity. On timeout, disconnect or missing response, retain `UNKNOWN/PENDING_RECONCILIATION`; do not release the plausible reservation and do not resubmit solely because an acknowledgement was not received. Reconnect, authenticate, resubscribe to private order updates, buffer events, then reconcile open orders, history and details for known order IDs. Resolve only when evidence meets a separately accepted terminal-state rule; otherwise retain `UNKNOWN`.

WEEX's client recovery guidance supports this conservative sequence but does not establish exactly-once placement, exhaustive history, atomic recovery, or a universal idempotency guarantee. Client-ID cancellation support must not be interpreted as client-ID lookup or placement idempotency. Dispatch remains disabled under current project restrictions.

## Final recommendation and owner-decision boundary — DRAFT

### Consolidated recommended resolutions

1. **E-01 snapshot:** Bind every observation to account/environment and observation time/version. Prefer a documented common watermark; otherwise use a qualified reconciliation protocol that detects concurrent change, incomplete pagination, stale data and conflicts. Invalid snapshot means no new risk admission.
2. **E-02 `W_open`:** Enumerate every in-scope open commitment, including order remainder, position, applicable conditional order, local intent/reservation and owner-designated external/manual exposure. Use stable identities and lifecycle-aware deduplication. Never treat missing data as zero.
3. **E-03 quantity:** Keep quote, base, contract count and venue quantity as explicit types. Convert only at a venue adapter with verified symbol/endpoint metadata and explicit step/precision/rounding rules. Reject ambiguity rather than silently round.
4. **E-04 margin mode:** The Owner has stated Isolated as the desired mode for trades. Preserve this as a user decision, not as evidence of implementation or permission to trade. Clarify whether “all” covers bot-created Deals only or all account exposure, and define Combined/Separated, added margin and Auto Margin Top-Up. Do not admit risk under Cross until its account-level model is established and authorized.
5. **E-05 costs:** Keep transaction fees and funding separate. Use applicable contract/account rates and settlement facts; include partial execution, exit, slippage, gap and liquidation costs only through an accepted bounded model. Unknown horizon or cost bound means unknown loss.
6. **E-06 recovery:** Persist intent and operation identity. On an uncertain outcome, retain `UNKNOWN`, hold plausible reservation, reconcile stream/open orders/history/details, and do not blindly retry. Define terminal proof and manual handling before release.
7. **E-07 depth:** Define REST/stream initialization, continuity, gap handling, reconnect, resnapshot and freshness. Exclude stale or discontinuous depth from risk inputs.
8. **E-08 dead-man:** Keep venue capability `UNKNOWN` unless current official evidence establishes support or absence. Do not rely on it. Separately define and qualify host-down behavior and obtain an Owner disposition for residual risk if venue protection remains unavailable or unknown.
9. **E-09 3Commas parity:** Maintain separate DCA UI, REST, MCP and Signal Bot evidence. Resolve schema differences through a versioned crosswalk and candidate-bound parity acceptance; do not infer a UI defect from schema divergence alone.

### Decisions that require the Owner

- Account/snapshot domain and acceptable freshness/conflict policy.
- Which Manual/External exposures and conditional orders count in `W_open`.
- The exact scope of the previously stated Isolated choice, including Combined/Separated and added-margin/top-up treatment.
- Risk policy for fee/funding bounds, scenario envelope, `W_i`, `H_W` and calibration. O-2 remains closed and must not be reopened by this work.
- Manual disposition and reservation-release authority where order outcome cannot be proven.
- Maximum accepted depth age and product behavior when depth is unavailable.
- Residual risk and fallback policy if dead-man support is not established.

Extraction of official vendor facts, endpoint fields, documentation scope, and schema comparisons can proceed without treating those facts as Owner decisions. Any candidate implementation, qualification, account access, startup, exchange access, or trading remains subject to its own applicable authorization and project gates.

### Closure model and next order

Track **contract/policy closure** separately from **candidate-bound technical acceptance**. A written contract does not prove implementation, qualification, release readiness, or operational permission. Recommended dependency order: (1) Isolated scope and account boundary; (2) snapshot and `W_open`; (3) quantity and margin/liquidation for selected symbols; (4) costs and `W/H_W`; (5) recovery and depth freshness; (6) C3 disposition; (7) exact implementation grant, independent review, and separately authorized qualification. Other canonical workstreams, including P02, P11 and W6–W8, remain separate and open according to their existing records.

### Owner-selected conservative policy direction — 2026-12-27

The Owner directed selection of the safest options described in the preceding decision discussion. Record the following as a **policy direction**, not as evidence of implementation or an operational grant:

1. **Account operation:** While the robot is operating, no manual or other-tool trading takes place in the same WEEX account. The robot controls its own trade decisions and instructions; the exchange executes them. This is an operating rule, not proof of technical account exclusivity.
2. **Fresh activation:** Before initial activation, verify that there are no existing positions or open orders, including applicable conditional orders. If emptiness cannot be established, reject activation.
3. **Robot responsibility:** The robot manages its own trades. This does not grant authority to alter unknown orders or positions.
4. **Isolated and Separated:** Isolated is the selected mode direction for robot trades, and Separated is selected for Deal-to-position tracking. If support or identity cannot be verified for the account/symbol, reject another Deal there. The exact handling of a mismatch remains to be defined.
5. **Unknown exposure:** If an unknown order or position appears, stop risk increase for that symbol only when independence is proven. Otherwise stop risk increase across the account. No automatic cancel/close authority is inferred.
6. **Margin changes:** Manual margin additions/removals and Auto Margin Top-Up are not permitted while the robot operates. A detected change requires reconciliation and suspension of affected risk increase.
7. **Snapshot freshness:** Each required source must satisfy its own documented freshness limit. TTL values must be technically justified and accepted; none is invented here.
8. **Incomplete snapshot:** If a required source is missing, stale or conflicting and its impact cannot be isolated, reject new Deals account-wide until reconciliation completes.
7. Use explicit quantity units and convert only with verified symbol/endpoint contract data, bounds, step and rounding/rejection rules. No silent rounding.
8. Keep fees and funding separate. Until horizon, scenarios, bounds and calibration for `W/H_W` are accepted, loss is `UNKNOWN`; preserve the closed O-2 formula unchanged.
9. For timeout or other ambiguous order outcomes, retain `UNKNOWN/PENDING_RECONCILIATION`, hold plausible reservation, and never retry automatically merely because an acknowledgement is missing.
10. Use depth only when freshness and continuity are established; a gap, invalid ordering or stale stream blocks risk increase.
11. Keep WEEX dead-man/cancel-on-disconnect capability `UNKNOWN`; do not rely on it. Define host-down behavior and residual-risk disposition separately.

**Remaining clarification:** the user's account-operation rule forbids other trading while the robot operates, but does not establish technical enforcement. Exact depth freshness policy, exact TTL values, and behavior after a detected manual margin change still require contract detail. The user has not answered whether an unknown order/position may ever be automatically cancelled; no such action is authorized by this record.

**Authorization boundary:** This entry does not authorize source changes, tests, candidate qualification, startup, account or exchange access, dispatch, or trading. Existing fail-closed and deferred states remain in force.

## Source inventory inspected for this synthesis

### Project records

- `AGENTS.md` — project authority and evidence rules supplied in the active conversation.
- `context/OPEN_ISSUES.md` — current canonical issue/status register (read for current governance framing).
- `context/audits/DEFERRED_VERIFICATION_REGISTER_2026-12-25_EN.md` — verification dispositions and candidate-bound limitations.
- `context/audits/w3_contract_reconciliation_2026-12-24/W3_DECISION_EVIDENCE_MATRIX_EN.md` — existing W3 contract/evidence map.
- User-provided correction memo `Pasted text.txt` (attachment `e93116b7-b543-4979-ad6e-030e6df569f5`) — treated as a synthesis lead, not authoritative vendor evidence.

### Vendor documentation

- WEEX Futures V3 Account, Trade, Market, and WebSocket public/private schemas linked inline above.
- WEEX Help Center Funding Fees, trading-fee calculation, liquidation/risk controls, margin-mode, and WebSocket reconnection guidance linked inline above; treated as explanatory guidance where not endpoint contracts.
- WEEX Labs contract API definitions linked inline above; supplementary evidence only, with the source-reported 2026-04-17 generation date explicitly preserved.
- 3Commas current DCA Help Center guide/changelog, REST UpsertDcaBot schema, and MCP Create DCA Bot schema linked inline above.

## Final disposition

This report consolidates the strongest available findings for E-01–E-09. It does **not** declare the nine issues closed, establish venue guarantees beyond cited wording, change canonical project status, authorize implementation or verification, or grant operational authority.

## Owner approval addendum — 2026-12-28

The Owner explicitly approved the 20-item conservative policy package in the active Codex conversation. The authoritative policy record is `context/00_baseline/OWNER_APPROVED_CONSOLIDATED_POLICY_DECISIONS_2026-12-28_FA.md`; it supersedes the earlier statement in this report that the Owner had not answered whether an unknown order/position could ever be automatically cancelled. The approved current policy grants **no automatic cancel/close authority**; any future exception requires a separate explicit grant.

The approval records policy direction and interim fail-closed dispositions. It does not establish current WEEX facts, set unresolved numeric values, approve a candidate, close E-01…E-09 or their mapped canonical issues, or authorize implementation, tests, startup, account/exchange access, order writes, trading, deployment or release. In particular, TTLs, the 150-USDT-per-symbol basis, 10%-loss denominator/window/reset, `B`, `E_floor`, `W/H_W` calibration, WEEX V3 quantity/step semantics and dead-man capability remain unresolved or UNKNOWN. Existing technical statuses and risk controls remain unchanged.

### Cost-estimation clarification — 2026-12-29

The Owner directed that averages of available, applicable market-variable costs, including funding rates, be considered in future estimates. Record realized fees/funding from actual event values; do not replace ledger facts with averages. A mean estimate is not a worst-case bound. Its sampling window, calculation/weighting, holding horizon, data sufficiency and adverse-cost scenario remain open for the versioned P03 loss oracle. If the applicable data are insufficient or mismatched, or adverse cost is unbounded, keep cost/loss `UNKNOWN` and reject dependent risk admission. This clarification does not change current technical status or grant operational authority.

### `W/H_W` analysis-use clarification — 2026-12-29

The Owner clarified that the existing `W/H_W` definition and calibration analysis has already been completed and is usable as the risk-admission framework. Reuse the existing P03 Worst-Case Loss Oracle and W3 analysis; do not repeat the analysis or describe the analysis itself as not yet done. This does not establish that current WEEX inputs, account snapshot/`W_open`, candidate implementation or runtime qualification are complete, and it is not a guarantee of actual maximum loss. B05/W3 remains open for its existing evidence and candidate-bound qualification gaps; unresolved or unsupported inputs remain `UNKNOWN` and fail-closed. Apply the Owner's average-cost direction within the existing framework while recording realized costs from actual events.
