# Owner Selection Sign-Off — Stage 2 Risk Policy REV4

- **Decision date:** 2026-12-29
- **Owner decision:** `APPROVED — RATIFY UNSET / FAIL_CLOSED` for all five REV4 Section 4.A rows
- **Owner signature:** Owner approval and signature were explicitly confirmed in the conversation. The message did not include a personal name or initials; none are inferred.
- **Bound REV4 draft:** User-provided `Stage 2 Risk Policy & Oracle Contract Draft — REV4 (Unsigned, Not Closed)`
- **Bound draft SHA-256:** `0FFC2213AB0AD416ED28E103927129B4FB8330990AD69C4B032499D4738EBEF8`

## Ratified selections

| REV4 row | Decision |
|---|---|
| 1 — 10% loss ceiling denominator and formula | `RATIFY UNSET / FAIL_CLOSED` |
| 2 — 10% loss ceiling breach action | `RATIFY UNSET / FAIL_CLOSED` |
| 3a — 150 USDT/symbol over-cap admission/rejection action | `RATIFY UNSET / FAIL_CLOSED` |
| 3b — exact 50/500 basis alignment with policy text | `RATIFY UNSET / FAIL_CLOSED` |
| 4 — 10× policy ceiling vs. baseline 5× and `RSK-009@L197` | `RATIFY UNSET / FAIL_CLOSED` |

## Effect and boundaries

This records the Owner's explicit decision to defer all five items while retaining fail-closed behavior. It does not choose an executable formula, breach action, cap admission rule, 50/500 basis interpretation, or leverage reconciliation. It does not waive the technical prerequisites listed in REV4 Section 4.C, authorize P02 edits, authorize Sim/Demo execution or live trading, mark tests as passed, or close P11/P3-F/P11-F/W6/W7/A11/W8/WEEX C3.

Previously confirmed directions remain unchanged. `B`, `E_floor`, `HWM`, per-source `TTL`s, the 10% protected-floor formula, and prospective P03 oracle parameters remain `UNSET / FAIL_CLOSED`. Technical conversion, exposure deduplication, terminal-state evidence, and code gaps remain open and unwaived.

Current controls remain `RISK_ADMISSION=FAIL_CLOSED`, `DISPATCH=DISABLED`, `AUTO=DISABLED`, and `ALLOCATION=ZERO`.
