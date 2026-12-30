# Owner Parity-Surface Decision — UIH06 Stage 3

**Decision date:** 2026-12-30 UTC  
**Decision status:** `SURFACE_SELECTED_PENDING_COMPARATOR_AND_CAPTURES`  
**Gate status:** `UIH06 = NOT_SCORED`; `W6 = OPEN / PARTIAL`

## Decision

- **Candidate pin:** `R7-UIH06-Visual-Polished-Candidate-current-2026-12-29`; `source-manifest.json` SHA-256 `358987D4D005A3152F8602BB4D24C04E7054F1484F7B41C826851A5F8A09A6E2`, 267 entries.
- **Selected parity surface:** DCA Futures Bot only.
- **Excluded from this UIH06 scope:** Signal Bot and Hybrid surfaces.
- **Included view/state scope:** Deals, Positions, Analytics, Deal Detail, and focus states. Each scored case still needs a named state and viewport.
- **Futures limitation:** Do not assume that standalone indicator DCA for Futures is proven by 3Commas v2 documentation alone.
- **Comparator basis:** `MISSING / UNSET`. Before scoring, provide dated, mapped per-view/state/viewport snapshots, or an explicit Owner-approved exclusion/replacement rubric.
- **Threshold:** at least 95/100 for every included view/state/viewport, using weights `30 / 20 / 15 / 20 / 15`. A missing comparator cannot be scored as zero or removed from the denominator.
- **Venue boundary:** 3Commas DCA Futures UI/product parity is separate from `WEEX_FUTURES_V3` venue and execution contracts.

## What remains open

- UIH06 remains `NOT_SCORED`. The selected surface does not provide missing comparators or candidate-bound authenticated/fixture captures.
- The `/login`-only captures and historical 263-entry screenshots do not bind internal-page visual behavior to the selected 267-entry candidate.
- This decision does not resolve P11's separate `RSK-009` rows, `CAL-018` disposition, or the `MP-005` Max Open Positions documentation conflict.
- W6 remains `OPEN / PARTIAL`. No capture, build, startup, test, or score is authorized by this decision.
- Safety controls remain `RISK_ADMISSION=FAIL_CLOSED`, `DISPATCH=DISABLED`, `AUTO=DISABLED`, `ALLOCATION=ZERO`.

## Record of owner input

The decision text was supplied by the owner in this conversation on 2026-12-30. No owner name or handle was supplied in the signature field; none is inferred here. The selected scope is recorded as an owner-provided decision, while the comparator and capture requirements remain open.

**Owner signature field:** `[NAME / HANDLE NOT PROVIDED IN MESSAGE]`  
**Decision date:** `2026-12-30`
