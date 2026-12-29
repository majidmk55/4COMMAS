# OPEN1 — Open Issues, Owner Decisions, and Closure Criteria

**Status date:** 2026-12-29 (based on the current `context/OPEN_ISSUES.md` register and the owner-approved policy record dated 2026-12-28, including owner clarifications recorded on 2026-12-29).

**Purpose:** This document explains the current open gates, recorded owner decisions, unresolved matters, and objective closure evidence. `context/OPEN_ISSUES.md` remains the sole canonical open-issues register. This document is a detailed companion, not a second status register. Display numbers below correspond to `open1`; they are not new issue IDs.

## Project-wide owner decisions and operating boundaries

The owner approved the 20-item conservative policy package in `context/00_baseline/OWNER_APPROVED_CONSOLIDATED_POLICY_DECISIONS_2026-12-28_FA.md`. This approves policy direction and fail-closed interim treatment; it does not mean technical implementation, qualification, or operational authorization is complete.

Recorded decisions and constraints:

- The product is a local Windows application with browser access. Public hosting is outside the current scope. Packaging, installation, backup, upgrade, and recovery are excluded from the current version; release readiness remains an owner decision.
- The account and environment must be identified from current evidence. Initial activation requires a complete, fresh, coherent snapshot proving no relevant positions, orders, or conditional orders. Unknown or incomplete data is not proof of an empty account.
- No manual trading or account changes while the bot operates. External changes require reconciliation and stop new risk in the affected scope. No automatic cancellation or position closure authority is implied.
- Isolated/Separated are the product direction only where current venue contracts verify support. Cross is not a risk-acceptance basis until an account-level model is accepted.
- Unknown exposure stops new risk for its symbol only when independence and scope are proven; otherwise it stops new risk account-wide. Manual margin changes and Auto Margin Top-Up are prohibited while operating.
- Owner-stated 50 USDT per Deal and 500 USDT per account are pre-leverage. Maximum leverage is 10x. The 150 USDT per-symbol basis/counting semantics and the 10%-of-capital maximum-loss ceiling scope, denominator, window/reset, and relationship to other gates remain unresolved. Do not silently reconcile these with historical 200-USDT and 5x specifications.
- The owner accepts the existing `W/H_W` analysis as the risk-admission framework; do not redo the analysis or invent parameters. This does not establish current account inputs, complete `W_open`, WEEX semantics, candidate qualification, or a guaranteed real-world maximum loss. O-2 remains closed with `W_candidate <= 0.05 * B - sum(W_open)` and no separate consumed-DD debit.
- For future variable-cost estimates, including funding, use applicable available-data averages within the accepted `W/H_W` framework. Realized ledger entries use actual fee/funding events. Averaging alone is not an adverse-cost bound; data window, method, horizon, sufficiency, and adverse envelope must be in a versioned accepted oracle. Missing or mismatched data remains UNKNOWN/fail-closed.
- The Manager may approve exact code-change scopes. Material/sensitive changes require two independent different-perspective pre-reviews, final scope approval, and independent post-review. Startup/connection authority is conditional on objective readiness being verified and recorded. Testing is deferred until authorized startup and connection; afterward no separate test-batch grant is required. This does not authorize order writes or trading.
- Risk admission remains `FAIL_CLOSED`; `DISPATCH` and `AUTO` remain disabled; allocation remains zero. No startup, credentials, account access, exchange connection, orders, or trading are authorized by this summary.

## Open gates and exact closure conditions

### 01. W6 — OPEN / PARTIAL

**What remains:** W6 is the integrated acceptance gate for one exact final candidate. Historical component evidence cannot be transferred to the current 267-file snapshot. UIH02 enforcement has not run, and UIH06 is not scored. The current Git snapshot has a fresh manifest, but it differs from the older reviewed snapshot (six changed files and one additional source file).

**Closure conditions:** Pin the final candidate by reproducible source and runtime manifests; establish source-to-executable identity; complete UIH02 enforcement evidence on that candidate; satisfy UIH06 scoring criteria for each applicable view/state/viewport; rerun affected regressions on that same final candidate; obtain independent acceptance; update `open1` with report paths, hashes, and disposition. No inherited result counts unless its exact candidate identity matches.

### 02. UIH01 — Historical PASS; current candidate unverified

**What remains:** Prior local synthetic authentication regression evidence is tied to an earlier candidate.

**Closure conditions:** On the pinned final candidate, verify local-only binding, origin/antiforgery behavior, authentication and authorization boundaries, failure behavior, and relevant regressions against the applicable host contract. Preserve logs and source/runtime identity; independent reviewer accepts the evidence. Keep historical PASS labeled historical until then.

### 03. UIH02 — PARTIAL; enforcement NOT_RUN

**What remains:** The old probe established only limited default-off/probe behavior. Its package manifest did not hash every runtime descendant. No elevated token or controlled private peer is currently verified; no firewall state was changed.

**Closure conditions:** Pin the candidate; build a disposable probe; produce and verify a recursive runtime manifest; independently verify default-off behavior. For enforcement, establish the required elevated session, controlled peer IP/port and control attestation, and reviewed reversible procedure; recheck prerequisites immediately before execution. Capture before/after firewall state, probe results, cleanup/rollback, and exact candidate identity. Independent review accepts the result. Without those prerequisites, enforcement stays NOT_RUN.

### 04. UIH03 — Historical PASS; current candidate unverified

**What remains:** Prior seven-event/two-receipt comparison applies to a predecessor.

**Closure conditions:** Re-run the specified event/receipt comparison against the exact pinned final candidate using synthetic/offline fixtures, verify ordering, deduplication, persistence and recovery expectations, record all expected-versus-actual results, and obtain independent acceptance. No exchange writes are needed or authorized for this closure.

### 05. UIH04 — Historical PASS; current candidate unverified

**What remains:** Prior read-error, stale/incomplete-data and restart evidence is candidate-bound to an earlier version.

**Closure conditions:** On the pinned candidate, reproduce the required stale, incomplete, conflicting, read-error, and restart/recovery cases. Verify fail-closed behavior, no unintended writes, visible reason/actionable recovery, and preserved audit evidence. Bind results to source/runtime hashes and obtain independent acceptance.

### 06. UIH05 — Historical PASS; current candidate unverified

**What remains:** Historical specified-navigation results at two widths do not establish current behavior.

**Closure conditions:** Re-run the navigation/accessibility cases on the pinned candidate at the required desktop and narrow viewports. Record page/state, viewport, keyboard route, focus order/visibility, screenshots or equivalent evidence, and pass criteria. Obtain independent acceptance.

### 07. UIH06 — NOT_SCORED

**What remains:** The designated 4COMMAS design document is textual, not a complete visual comparator. Current 3Commas screenshots lack verified current version and view/state/viewport mapping; Deal Detail exit-state references are missing. Existing provisional scores do not establish 95/100.

**Closure conditions:** Obtain a current, authorized comparator with source/version/access date and mapping for every included view, state, and viewport, or record owner-approved exclusions and a replacement rubric. Capture the pinned candidate under controlled viewports and states; score each view using the documented rubric with reproducible measurements and evidence; resolve accessibility/focus criteria; have an independent reviewer confirm scoring. Do not infer parity or a score from the text spec alone.

### 08. W7 — BLOCKED

**What remains:** All 18 assertions are not accepted for current integration; several are NOT_RUN/NOT_BOUND and others are component/inherited evidence. A11 synthetic integration and A12 independent OQ are not authorized. W6 must close first.

**Closure conditions:** Close W6; obtain a separate exact W7/A11 stage grant naming candidate, scope, environment, assertions, prerequisites, stop conditions, and evidence; run each assertion against the pinned integrated target; resolve every NOT_RUN/NOT_BOUND and inherited-only case; verify receipts, recovery and no-write conditions; receive independent acceptance and authorized OQ disposition. No implicit W7 permission follows from a Git push or startup.

### 09. W8 — NOT_QUALIFIED

**What remains:** Independent terminal-flat authority, reservation release, WEEX Futures V3 qualification, independent OQ and release decision remain open.

**Closure conditions:** Close prerequisite stages; establish current official WEEX V3 contracts and any required authorized demo evidence; prove terminal-flat state and reservation release under normal, timeout, restart, and recovery cases; demonstrate complete reconciliation and no duplicate/uncertain writes; complete independent OQ and obtain the owner’s explicit release decision. Until then no venue orders, deployment, or release claim.

### 10. P10-A — PARTIAL (NavMenu transfer)

**What remains:** A prior transfer stopped because the supplied CSS digest was malformed (65 characters) and did not match the current 64-character digest. No product file was transferred. A preimage archive exists, but its creation preceded detection of the malformed condition.

**Closure conditions:** A new exact grant must state the valid CSS SHA-256, exact target path, selected preimage archive (or exact new archive path), allowed change, and rollback. Verify the target preimage immediately before transfer; transfer only the granted file; verify postimage hash and independent review. Record the sequencing deviation. Do not infer permission from the earlier incomplete grant.

### 11. P8-B / S4-003 — PARTIAL

**What remains:** `NOT_APPLICABLE` is narrowly limited to the alleged other-local-user exposure under the reviewed default configuration/threat model. Service-enforced backup-root validation and equivalent ACL/reparse checks remain absent for broader/custom-root cases. Process termination can leave plaintext scratch until cleanup; this is not secure erase.

**Closure conditions:** Either keep the narrow disposition and its threat-model boundary explicitly documented, or obtain an exact scope/grant for broader hardening. For hardening, validate backup-root containment in the service, enforce the required ACL and reparse protections, handle termination cleanup and residual plaintext explicitly, and independently review adversarial path cases. Do not claim universal cross-user or reparse-point protection without evidence.

### 12. P02 normalized sizing and Deal integration — PARTIAL

**What remains:** Calculator preview/save and Bot configuration persistence exist in the current R7 source, but no non-synthetic Deal creation path carrying normalized typed amount units and immutable `input_revision` was identified. The calculator implements a historical 200-USDT cap, not later owner limits; per-symbol/portfolio aggregation is absent. The 150-USDT-per-symbol basis is unresolved. Runtime verification is deferred.

**Closure conditions:** Reconcile policy/spec conflicts without guessing: document the exact pre-leverage basis and counting semantics for 50-USDT Deal, 150-USDT symbol and 500-USDT account limits; define how 10x leverage and the 10%-loss ceiling interact, including denominator/window/reset; align versioned specs and calculator inputs. Implement the authorized normalized sizing contract through the non-synthetic Deal flow, persist an immutable typed snapshot and `input_revision`, enforce aggregation/limits atomically, and fail closed on stale/incomplete inputs. Pin exact files/preimages and obtain required reviews. Then run the authorized golden, boundary, concurrency, persistence, and integration cases after startup/connection prerequisites. Close only when all required cases pass and evidence is independently accepted.

### 13. WEEX C3 — OPEN

**What remains:** Current cited evidence does not establish whether WEEX Futures V3 offers exchange-side dead-man/cancel-on-disconnect. Local reconnect behavior is not proof of an exchange guarantee.

**Closure conditions:** Check current official WEEX Futures V3 documentation/changelog and record URL, access date, version/effective date, endpoint/field, and exact supporting passage. If official documentation is silent, keep UNKNOWN or obtain an authorized, scoped official response/controlled test evidence. Record supported behavior or explicitly accepted absence/limitation in the venue contract. No implementation may rely on the facility while unknown.

### 14. P10-A Backend — PARTIAL

**What remains:** Historical R4 review was conditional (13/15 acceptance IDs pass, BR-12 partial, BR-04 not run). Cross-profile DPAPI/cross-session evidence, native SQLite interruption proof, and real volume exhaustion evidence were absent in the latest located report.

**Closure conditions:** Pin the exact current candidate and executable; map every backend acceptance ID to source and candidate-bound evidence; run authorized cross-profile/interactive-session, in-flight SQLite interruption/recovery, and controlled storage exhaustion cases in a disposable environment. Verify integrity, fail-closed behavior, recovery, logs and cleanup. Resolve BR-12 and BR-04 and receive independent review. Do not treat synthetic/historical results as current runtime qualification.

### 15. P10-B / P10-D Visual — PARTIAL

**What remains:** P10-B-R3 is conditional. P10-D-R2 built, but Windows Sandbox failed before guest launch; R2 browser assertions, runtime trace and score do not exist. R7 captures do not establish current 3Commas parity.

**Closure conditions:** Reconcile the current local-web scope and the applicable official 3Commas version/source; provide mapped references for included states and viewports; pin the candidate; complete browser assertions and runtime trace in an authorized environment; score against the accepted rubric; resolve all conditional findings; obtain independent review. Do not use unavailable Sandbox results as passes.

### 16. P11 — PARTIAL

**What remains:** Acceptance counts conflict: 96 rows/95 unique IDs, duplicate `RSK-009` definitions, `CAL-018` outside declared ranges, declared total 94 including EVD-001 versus narrative 91. Cases remain NOT_RUN; stage/environment mapping is UNKNOWN.

**Closure conditions:** Select a governing revision with owner/source authority; reconcile every ID and count, explicitly resolve duplicate/conflicting definitions and out-of-range IDs, map each case to stage/environment and evidence, and disposition every legacy requirement as retained/deferred/superseded with dated references. Do not invent IDs or attribute inferred definitions to the owner. Then obtain approval for the corrected acceptance register and execute only under applicable grants.

### 17. G00 — PARTIAL

**What remains:** F96-01–05 definition identity matches owner-provided R9.5 Annex E07, but G00 remains draft/not ready for approval. MV-101–147 are NOT_RUN; exclusion/resource policy, process containment/deadline and harness authority remain open.

**Closure conditions:** Complete and approve exclusion/resource policies; define containment, deadlines, cleanup and failure outcomes; identify exact harness/candidate and authorized environment; map all MV cases to evidence and pass/fail criteria; execute the authorized cases; resolve failures and independently review results. Definition identity closure alone does not close G00.

### 18. W3 / P03 / B04-B05 — PARTIAL / OPEN

**What remains:** W3 Package A has source/static acceptance for its bounded scope, but verification and whole-account/venue contract gates remain open. B04/B05 require trusted whole-account snapshot identity, coverage, coherence and freshness; complete `W_open`; finite calibrated W and H_W inputs; WEEX quantity/conversion, Cross, liquidation, fee/funding and receipt semantics; and production reconciliation/release authority. A04 is PROPOSED_NOT_RUN. Owner policy direction is recorded but not implemented/qualified.

**Closure conditions:** Reuse the accepted `W/H_W` framework; do not redo analysis or invent calibration parameters. Establish each required account/source identity, coverage, completeness, consistency, ordering and per-source freshness input; formally specify how uncertainty blocks risk; define and evidence complete `W_open`; resolve exact quantity units/step/conversion and Cross/liquidation/fee/funding/receipt semantics against current official V3 sources or authorized evidence. Apply the owner’s variable-cost averaging only through a versioned oracle with data window/method/horizon/sufficiency and adverse envelope, while recording actual fees/funding from events. Resolve the 150-USDT symbol basis and 10%-loss denominator/scope/window against other gates. Implement atomic reservation/admission with fail-closed behavior; execute authorized synthetic cases and later authorized runtime verification; obtain independent acceptance. No risk admission opens until every mandatory input and gate is verified.

## Cross-cutting closure and evidence rules

1. Every closure binds to the exact candidate source manifest, executable/runtime manifest, relevant configuration, and preimages/postimages.
2. Separate documented vendor facts, owner decisions, proposals, assumptions, and test evidence. Check current official 3Commas and WEEX V3 sources at the start of version-sensitive phases and record access/version details.
3. A historical PASS, source completion, static acceptance, successful build, or Git publication does not by itself establish current runtime qualification.
4. Close a gate only when its explicit criteria pass, evidence is reproducible and candidate-bound, required independent review accepts it, and `context/OPEN_ISSUES.md` is updated with references and a dated changelog entry.
5. Keep `RISK_ADMISSION = FAIL_CLOSED`, `DISPATCH = DISABLED`, `AUTO = DISABLED`, and `ALLOCATION = ZERO` until their separate prerequisites are met. Do not infer authority for credentials, account/exchange access, firewall changes, order writes, cancellation, position closure, deployment, or release.

## Source references

- Canonical open-item register: `context/OPEN_ISSUES.md`
- Owner-approved policy record: `context/00_baseline/OWNER_APPROVED_CONSOLIDATED_POLICY_DECISIONS_2026-12-28_FA.md`
- Candidate archival snapshot: `candidates/R7-UIH06-Visual-Polished-Candidate-current-2026-12-29/`
- Candidate source manifest SHA-256: `e1af60557b0ed16118b28da4e9a37612f80b446ef9191a39cbbd1ef5909c6433`
- W6/UIH06 capture disposition: `context/audits/r7_w6_uih06_visual_polished_review_2026-12-21/DESIGNATION_CAPTURE_ADDENDUM.md`
- P03 worst-case loss oracle: `context/spec/P03_WORST_CASE_LOSS_ORACLE_2026-11-21_FA.md`
- W3 decision closure: `context/audits/w3_w4_decisions_2026-12-08/W3_W4_DECISION_CLOSURE_EN.md`