# P7 implementation and verification record

## R7 O-2 offline averaging continuation, 2026-12-17

The owner approved the bounded FC-D05 synthetic fixture recommended in `R7_RISK_AUTHORIZATION_DISPOSITION.md`. The implementation is isolated to the local `SYNTHETIC` environment and is always `SyntheticOnly` / not production eligible. Fixture assumptions are specified in `R7_O2_SYNTHETIC_FIXTURE_SPEC.md`.

- Added versioned full-plan loss admission (`r7-o2-full-dca-v1`) with exact order quote/price binding, 5% full-plan modeled loss, every fill prefix, bounded-exit and liquidation branches, 24-hour horizon, and 30-second exit/reconciliation bounds.
- Added a complete synthetic commitment reader over active deal plans, Coordinator histories, W5 intents/operations/bindings, committed C receipts and current dispositions. It rejects orphan/mismatched sources, duplicate identities, incomplete or stale snapshots, unsupported drawdown consumption, and stale C capacity revisions. UNKNOWN commitments retain the full planned quote.
- Added Host averaging mutation for the next exact planned order, immutable Coordinator/W5/C identities, deterministic synthetic ACK/fill, per-order B06 fill evidence, exact position/average-price readback and replay of an already-filled request without duplicate events. The API route is mapped only when the offline B/C/D workflow is enabled.
- Recovery validates R7 risk provenance against the immutable plan and reconstructs the versioned C snapshot ID. Multi-order replay preflights all fill evidence, then appends atomic batches per averaging order scope. C remains HELD; there is no exit or release authority.
- Verification command and results: `R7_STAGE_A_TEST_RESULTS/R7_O2_VERIFICATION_20261217.md`. Release build succeeded with 0 warnings/errors. Final locked Release regression passed 106 Domain/Host and 117 Persistence tests (223 total; 0 failed, 0 skipped). The focused Host lifecycle case and seven O-2 unit cases passed. One earlier full run had a single partial-fill test failure; it passed alone and the subsequent full run passed.

This does not close production B05-01/B05-03 or drawdown policy, averaging crash-process recovery, exit orchestration, terminal C disposition, W6/W7 acceptance, W8, or production readiness. No exchange client, external account, credential, network order, deployment, merge or release was added or used.

## Phase III-R3.3 integrated offline completion, 2026-12-15

The isolated R3.3 candidate is `D:\44COMMAS\4Commas.App.R3.3-Isolated-2026-12-15`. It was extracted from the verified R3.2 package with archive SHA-256 `332CC8A3D160EB59F294E003790944BDF2B0F1111FA3655B65553ECF0B14DC38`. R3.3 remains isolated. No canonical merge or production deployment occurred.

- Added `DcaRiskContractV2` with separate planned quote notional, candidate modeled loss, remaining O-2 capacity, margin, reserves, budget and reference price. Unit, currency, scope, revision, freshness, producer, provenance and digest validation are independent. Exact quote-notional conversion is bound to Coordinator base quantity and reference price.
- Added Host-controlled synthetic risk authority that invokes `FiniteRiskEvaluator` and the exact Session D numeric adapter. Its profile and observations are fixed, synthetic-only, and never production eligible.
- Composed the actual local product route through bot configuration, Host risk authority, numeric adapter, DCA Coordinator, durable Coordinator journal, B/W5 intent, C reservation, synthetic acknowledgement/fill, B06 events and settlement. The synthetic sink does not open a socket. Dispatch remains disabled for actual exchanges.
- The B06 service now requires validated Coordinator acknowledgement and fill evidence. A caller-input HTTP fixture route was removed. Missing Coordinator evidence is rejected before reservation or ledger mutation. Test-only C disposition authority does not ship as a Host provider.
- The C receipt remains immutable and `HELD` in the Host flow. Release requires independent complete terminal-position and settlement evidence. No such Host evidence authority is registered, so no release is possible in the current product. The workflow does not claim a financially closed order.
- Fixed Host financial-history scope to use the canonical local account identifier. The actual smoke returned six scoped events and one settlement for the activated synthetic deal. Added a missing-route status handler so default-off API paths return 404 rather than throwing during authenticated component fallback.
- Updated UI copy and candidate label to R3.3. Synthetic activation is explicit and describes its controlled local profile. Production symbol/account status remains unverified. Exchange activity is marked disabled.
- Added `launch-local-host.ps1` support for default-off launch and explicit opt-in synthetic workflow with a separate disposable data root.
- Added product lifecycle readback coverage for C HELD state, settlement and the corrected account boundary. An independent source reviewer confirmed the B06 and risk contract boundary changes. Review findings and dispositions are in the R3.3 audit package.

Verification on the pinned .NET SDK `10.0.404` completed with Release test results of 95 Domain and 94 Persistence tests, 189 total, zero failed, and zero skipped. Release Host publishing exited successfully. The final authenticated localhost lifecycle smoke is bound to published Host SHA-256 `5F15E104D3606CF7705BB85787903A62399B205CC12C8BDA3243BDFABCFECE3D` and is in `HOST_API_LIFECYCLE_SMOKE_R3_3.json`. SQLite read-only inspection confirms one bot, one deal, one durable W5 intent, six B06 events, one settlement, one Coordinator journal entry, and one C reservation still `HELD`.

W7 is 9/18 `PASS_SYNTHETIC` and 9/18 `NOT_RUN`. W6 is 0/6 accepted and all six original UIH cases remain `NOT_RUN`. The browser smoke does not meet the W6 egress-containment or approved visual-reference requirements. FC-D11 remains blocked because this host lacks an eligible environment for the two symlink tests. Combined Host process-kill recovery, terminal C disposition, final Schema-owner acceptance, W8, and production readiness remain open. The final candidate verdict is `INTEGRATED_OFFLINE / PARTIAL`, not `FEATURE_COMPLETE_OFFLINE`.

## Phase III-R3.2 isolated execution work, 2026-12-14

This candidate was extracted from the R3.1 essential archive after its SHA-256 matched `F869D86730101C1FE2FA2989B09EE0DADF513E2517CD06DD3C7E9092E58F2135`; all 182 source entries matched the packaged manifest. The R3.1 and canonical trees were not used as writable targets.

- Recovered the owner-pinned Session B `DcaOrderCoordinator` and `SqliteDcaIntentJournal` source into this candidate, unchanged from the frozen pair. Their focused coordinator/journal tests were included; the journal child-process test was corrected to use the parent test configuration. The coordinator is **not composed into Host**: B04-06 leaves the financial meaning and units of its risk fields open, and its SQLite journal is a separate store from W5/B06.
- Copied the Session D numeric proof-of-concept core unchanged into a synthetic adapter, with exact coefficient/scale to `System.Decimal` conversion and rejection of nonterminating, invalid, and nonrepresentable cases. This is a bounded test component, not an approved product numeric adapter or an execution-workflow integration.
- Added a self-declared synthetic risk fixture that invokes `LocalAccountSnapshotAssembler` and `FiniteRiskEvaluator.Admit`, caps age, checks scope/balances, and rejects observed open exposures without an approved loss mapping. The caller supplies the test clock, required margin, stress reserve and scenarios. Those values have no independent authority; the fixture is not registered in Host and must not authorize orders or reservations.
- Bounded existing financial-history UI queries at the database and added scoped keyset history service methods and HTTP endpoints. New additive migration `20261214010000_AddScopedFinancialHistoryIndexes` adds scoped time/identity indexes after the existing four migrations. Disposable SQLite tests verified upgrade from the fourth migration with 600 rows per table, index query plans without a temporary sort, scope filtering, cursor traversal, ties and exact values. Existing global UI queries remain unscoped and are not served by those scoped indexes. Caller-supplied scope filters are not access control; Host authentication and authorized account binding remain open. Keyset traversal requires a stable snapshot for a repeatable concurrent-write view.
- A loopback HTTP smoke against a disposable database returned health 200, both empty scoped page requests 200, missing scope 400, and offset-free cursor timestamp 400. This does not constitute W6 browser or integrated lifecycle acceptance.

Using the pinned SDK `10.0.404`, locked restore succeeded. The final Release solution build exited 0 with zero warnings/errors. The final full suite exited 0 with 84 Domain and 59 Persistence tests passed (143 total; 0 failed and 0 skipped); command arguments, process timing/exit codes, logs, and TRX results are recorded in `D:\44COMMAS\4Commas\context\audits\phase_iii_r3_2_execution_engine_2026-12-14`. Session D's separate F04 synthetic module ran 69 tests with 67 passed and 2 errors due to missing Windows symlink creation privilege; that run exited 1 and does not qualify W8.

The requested end-to-end synthetic lifecycle remains incomplete. Product API/UI cannot create a durable intent via the coordinator, the actual execution path does not invoke Session D or an authoritative risk source, and B06 remains connected to fixture-generated evidence only. The C synthetic reservation store supports HELD and exposes no authorized release/consume transition. An ACK or synthetic settlement fixture is not authority to invent one. W6 remains six cases NOT_RUN; no full integrated R3.2 W7 case is accepted. Final schema owner acceptance is pending, Session D F01–F07 remain open or conditional, and W8 remains NOT_QUALIFIED.

## Phase III-R3.1 candidate implementation and verification, 2026-12-14

This entry records the isolated candidate `D:\44COMMAS\4Commas.App.R3.1-Isolated-2026-12-13`. It does not update the canonical product tree or claim V1 completion, W6/W7 acceptance, Schema-owner acceptance, W8 qualification, or production readiness.

### Implemented in this candidate

- Added the local product workspace service for bot configuration, exact DCA plan preview, overview, bot/deal/ledger/settlement/recovery read views, and optimistic configuration updates.
- Added local HTTP API routes for workspace reads, bot configuration create/update, and an opt-in synthetic financial integration entry. The UI pages use the same persisted workspace service in-process; they do not call the HTTP API.
- Added Persian RTL Home, bot configuration, bot list/details, deals, ledger, recovery, and settings views. They describe the candidate's actual limited capability and keep risk admission disconnected and real dispatch disabled.
- Added explicit synthetic-mode safeguards: it is Development-only, requires a separate disposable `LocalDataRoot`, and refuses to use the normal per-user application data root. The optional financial integration route is mapped only when `OfflineBcd:Enabled=true`.
- Added `OfflineBcdFinancialIntegrationService` to connect an existing durable synthetic B/C workflow to B06 synthetic acknowledgement/fill events, coverage, settlement, and readback. Its direct persistence tests verify six synthetic event/coverage records, durable settlement, exact replay, and that C remains `HELD`. It does not close or release the reservation. It does not provide authoritative risk admission, Session D execution, or a B coordinator.
- Corrected canonical W5 request/receipt verification to parse the persisted compact `N`-format GUID identities, recreate the canonical payload bytes, and compare the bound receipt digest. Corrected exact rational display and SQLite DateTimeOffset ordering in product reads.

### Verification run

Pinned SDK: `D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe` (10.0.404; solution target `net10.0`). Commands ran from this isolated candidate:

```powershell
& 'D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe' build 'D:\44COMMAS\4Commas.App.R3.1-Isolated-2026-12-13\FourCommas.sln' -c Release --no-restore
```

Result: exit 0, build succeeded, 0 warnings, 0 errors.

```powershell
& 'D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe' test 'D:\44COMMAS\4Commas.App.R3.1-Isolated-2026-12-13\FourCommas.sln' -c Release --no-restore --logger 'console;verbosity=minimal'
```

Result: 56 Domain tests and 41 Persistence/OfflineIntegration tests passed (97 total, 0 failed, 0 skipped). The final run after the API conflict mapping printed both passing summaries; its process exit code was not retained when the outer tool session was interrupted. An earlier full run before that mapping exited 0 with the same counts. The two `OfflineBcdFinancialIntegrationTests` passed. This is component and solution verification; it is not the 18-case W7 end-to-end acceptance run.

A local Host smoke used `http://127.0.0.1:49387` and the separate disposable data root recorded in `D:\44COMMAS\4Commas\context\audits\phase_iii_r3_1_master_product_completion_2026-12-13\HOST_API_SMOKE_R3_1.json`. It verified Host health, persisted bot configuration/version 2, exact quote notional `75` and exact coin quantity `1/1980`, HTTP rendering of the bots and ledger pages, safe rejection of an unknown synthetic intent, backup health, and configuration persistence after a graceful Host restart. Health reported SQLite 3.53.3, dispatch disabled, connector absent, and risk admission disconnected. This was loopback HTTP and server-rendered-page smoke only; no browser containment, interaction, accessibility, or visual acceptance was run. It did not demonstrate successful B06 integration through the Host route.

Synthetic mode was also started without an explicit `LocalDataRoot`; startup failed before database use with `Set LocalDataRoot to a disposable directory before enabling OfflineBcd synthetic workflow.`

### Current boundary and open gates

This is a bounded local configuration and synthetic-evidence product slice. The supported UI/API does not perform risk admission, bot start/stop/copy, order placement, fill processing from an actual lifecycle, exit management, or operational recovery commands. The synthetic financial route requires a pre-existing durable intent and caller-supplied synthetic data; its successful path has direct service/persistence tests, but no approved coordinator creates that state through the UI/API. Settlement in this fixture is synthetic evidence only and leaves C held; it is not financial close or authority to release funds.

W7's 18-case integrated acceptance is not complete. R2's 10 PASS_SYNTHETIC, 6 PARTIAL, and 2 BLOCKED are predecessor results and do not transfer as R3.1 acceptance. Current component evidence and remaining W7 gates are in `D:\44COMMAS\4Commas\context\audits\phase_iii_r3_1_master_product_completion_2026-12-13\W7_ACCEPTANCE_R3_1.csv`. W6 UIH01-UIH06 remain NOT_RUN because approved browser containment and visual references/rubric were not established. Session A source remains unrecovered; these are new bounded UI surfaces.

Four existing migrations remain in the candidate lineage. The Host smoke applied the candidate schema on an isolated database, created a backup, and survived restart. Existing-state preservation, full migration-integrity/restore matrix, and final schema-owner technical acceptance remain open. Session D F01-F07 are not closed by this product work. W8 remains NOT_QUALIFIED; final operational qualification, OQ authorization, and production release remain separate gates.

The historical R2 and W7 sections below are retained as prior records; their results are not evidence of R3.1 acceptance.

## Phase III-R2 authorized candidate update, 2026-12-13

The R2 owner directive supersedes the earlier preparation-only boundary for the named isolated work. This update records work in `D:\44COMMAS\4Commas.App.R2-Integrated-2026-12-13`; canonical `D:\44COMMAS\4Commas.App` and all donor trees remain untouched. Candidate initialization began from the verified P7/W7 tree. The effective source allowlist contains 52 authorized paths (42 proposed plus 10 technically necessary W5 paths). The excluded P7 direct-receipt migration is not in the candidate; the candidate uses the single W5/B06 chain listed below.

The approved M1/M2 `FinancialContracts.cs` identity (SHA-256 `59ACD6CA53499C3D830CC684714E30E67313FA7281D066D274B284AC6D65A7CD`) is integrated. The P7 `OrderIntent` durable-state gate remains in place. The offline workflow now validates the exact D result and B intent, persists the W5 operation before making a synthetic C reservation, associates C evidence with the durable W5 request digest, and binds through the normalized W5 receipt store. Retries for an existing operation use the read-only receipt lookup; an absent receipt remains UNKNOWN and never triggers a new C mutation. No release or real dispatch capability was added. The Host composes W5 recovery and the B06 `IFinancialEventStore`, stays loopback-only, and leaves offline B/C/D disabled unless explicitly enabled.

Candidate verification used the portable .NET SDK 10.0.404 matching `global.json` and the existing 10.0.15 package lock. `dotnet restore FourCommas.sln --locked-mode` succeeded. The Release solution build succeeded with 0 warnings and 0 errors. The full candidate test run passed 56 Domain tests and 39 Persistence/OfflineIntegration tests (95 total, 0 failed, 0 skipped). Candidate-specific restart probes used disposable SQLite only: W5 UNKNOWN→C commit→recovery survived separate processes, produced one normalized binding and one lookup, replayed as `AlreadyRecovered`, recorded one synthetic capacity mutation and zero dispatches; B06 conflict and incomplete-history cases blocked settlement, completed history enabled settlement, correction lineage and invalid-parent evidence persisted, and migration/backup restore preserved UNKNOWN and the receipt binding with integrity `ok` and zero FK violations.

The final published Host (DLL SHA-256 `88E80665A62959FE7267A0A5ACF63D9141F01E5E9F4C526FB17F1DB9023611BC`) launched on loopback using isolated `LocalDataRoot` values. `/health` and `/offline-bcd/status` returned HTTP 200 in explicit synthetic mode (port 49741) and default-off mode (port 49740); health reported SQLite 3.53.3, the B06 ledger composition registered, and dispatch disabled. Default-off startup reported `enabled=false` and did not create the C database. These direct local HTTP checks are not browser acceptance.

The R2 result is **INTEGRATED_OFFLINE / PARTIAL**. The latest authoritative Session A UI handoff source was unavailable in the verified inputs, so no UI was reconstructed and W6 UIH01–UIH06 remain NOT_RUN. The candidate Host still has no product API or frontend workflow that connects risk admission, configuration, DCA calculation, order/fill lifecycle, B06 ledger and settlement end to end. W7 has 10 PASS_SYNTHETIC, 6 PARTIAL and 2 BLOCKED cases; see the full 18-case matrix. Risk admission, actual product UI flow, frontend reconciliation, and full lifecycle acceptance remain open. The owner's separate schema acceptance remains pending. W8 remains NOT_QUALIFIED; final OQ and release are not authorized. The Host made no exchange/account/order call; a package vulnerability inventory contacted nuget.org and reported no vulnerable packages.

## W7 successor work, 2026-12-12

This section records the synthetic offline B/C/D successor slice in `D:\44COMMAS\4Commas.App.W7-Isolated-2026-12-12`. The canonical `D:\44COMMAS\4Commas.App` source tree was not edited. This is not a W7 closure or trading-readiness claim.

Candidate source manifest: `verification/W7_SUCCESSOR_SOURCE_MANIFEST.csv` (generated after the source and status record were finalized).

Implemented in the isolated successor:

- Added the synthetic v1 B/C reservation receipt codec and strict digest/scope/amount validation to the Domain project.
- Added additive migration `20261208000000_BindReservationReceipt`: existing intents receive `Version=1`; receipt fields remain nullable for existing unbound rows. SQLite insert/update triggers enforce the receipt metadata as all-null or all-present. The initial migration remains unchanged.
- Added intent Version as an EF concurrency token and a transactional receipt bind/recovery read to `IDurableIntentStore`. Binding checks the receipt codec/digest, mapped intent scope, exact quote-notional amount, expected Version and `Durable` state; it changes state to `ReservationBound`, increments Version, and appends the binding event in the same B-local transaction. Exact same JSON/digest replay is read-only. Conflicts and stale versions leave the row unchanged.
- Added the `ReservationBound` state gate; callers cannot claim it through a generic transition, and direct `Durable -> Submitting` is not allowed. Existing UNKNOWN transitions remain reconciliation-only.
- Added an independent synthetic C SQLite reservation store with WAL/FULL, immediate transactions, capacity versions, same-operation/same-digest receipt recovery, and changed-digest conflict rejection. There is deliberately no release API.
- Added a strict synthetic D-result v1 JSON validator for exact rational fields and input-digest binding. It is not wired to or qualified against the neighboring NumericPoc executable; that repository explicitly prohibits its execution and product integration.
- Added an offline workflow joining validated synthetic D output, a C commit, and the exact C receipt bound to target B persistence. If B binding fails after C commits, the hold is retained; a same-request retry recovers the original C receipt. Dispatch remains disabled.
- Added Host `OfflineBcd:Enabled` opt-in DI and read-only `GET /offline-bcd/status`. Default configuration leaves the workflow unregistered and does not initialize C's database.
- Added synthetic SQLite tests for B receipt binding/replay/stale version/migration/triggers and D→C→B flow, independent B/C reopen, changed-digest retention, recovery after B-bind failure, invalid D rejection, disabled workflow, and UNKNOWN hold retention.

Verification on 2026-12-12, all in this isolated successor and using local temporary SQLite:

```text
dotnet restore .\FourCommas.sln --use-lock-file --configfile %TEMP%\4com-dev-nuget.config -> success (six projects; generated/updated affected lockfiles)
dotnet restore .\FourCommas.sln --locked-mode --configfile %TEMP%\4com-dev-nuget.config -> success (six projects)
dotnet build .\FourCommas.sln --no-restore -m:1 -v:minimal -> 0 warnings, 0 errors
dotnet test .\FourCommas.sln --no-build --no-restore -m:1 -v:minimal -> 50 Domain + 18 Persistence passed, 0 failed (68 total)
```

The focused tests exercise the additive migration from empty and populated pre-change schemas, a two-writer B Version 1 race, exact receipt replay, rejection cases, and all-or-none receipt-field triggers. SQLite triggers enforce the all-or-none receipt metadata invariant. Development Host probes against disposable `%TEMP%` roots returned HTTP 200 from loopback: default-off status was `enabled:false`, with no C database created; explicit opt-in returned `enabled:true, mode=synthetic-offline`, initialized the separate C database, and left dispatch disabled. Both instances applied the B migration and produced encrypted local backups.

W7 remains **PARTIAL / NOT CLOSED**. This run covers a connected synthetic backend slice, but does not execute the real D CLI, integrate a UI, or establish W6 browser acceptance. W3 B04/B05 risk/evidence/freshness rules and W4 ledger/settlement boundaries remain unresolved in the research handoff; broader W1 completion also remains open. Those are phase dependencies and prevent representing W7 as fully complete. Donor 7/7 checks are not target evidence. No external connector, credential, order dispatch, release, or real account data was used.

**Recorded:** 2026-11-18  
**Status:** `IMPLEMENTATION_COMPLETE_FOR_P7_FOUNDATION / LOCAL_VERIFICATION_PASS / TARGET_PC_RELEASE_GATES_OPEN`  
**Repository boundary:** product code only; the sibling `4Commas/` tree remains the research/evidence authority.

## Scope delivered

| Workstream | Delivered | Evidence and boundary |
|---|---|---|
| P7-A — reproducible local host | .NET 10 Blazor Web App, pinned SDK/package versions, IPv4 loopback listener, configured port validation, HTTPS-only production listener, singleton process lock, per-user app-data locations, isolated DPAPI-protected data-protection key ring | `global.json`, `FourCommas.sln`, `src/FourCommas.Host/Program.cs`; build and local HTTP smoke recorded below. This does not constitute signed installer/release. |
| P7-B — domain contracts | versionable Bot and Deal storage rows, Deal lifecycle states, explicit capability states, typed strategy snapshot, Position/Order/Fill/Ledger observations with explicit units and UTC timestamps, typed order intent, unique client idempotency key, constrained intent transitions, append-only domain-event row | `src/FourCommas.Domain/Trading/`, `src/FourCommas.Persistence/Entities/`; tests cover allowed/forbidden intent transitions and typed-record validation. These are normalized internal records only; ownership, venue mapping, fee/funding reconciliation and accounting calculations remain gated, with no venue behavior inferred here. |
| P7-C — local data and recovery | EF Core SQLite migrations, WAL + `synchronous=FULL`, foreign keys, native SQLite version check, transactionally durable intent and audit event before any future network call, encrypted same-PC DPAPI snapshot, restore to a new file only, integrity check, rolling/daily/monthly retention, backup health state | `src/FourCommas.Persistence/`; tests cover migration, uniqueness, atomic intent/event write, backup/restore, retention, and backup-health gating. Target-PC RPO≤5m/RTO≤30m measurement and crash/power-loss recovery remain release verification, not claimed from unit tests. |
| P7-D — host security foundation | Windows Credential Manager adapter registered backend-only with environment-separated targets; `Put/Get/Remove` lifecycle operations; current-user DPAPI for local key-ring and backup protection; production HTTPS requirement; loopback-only bind; no secret-bearing fields in the host health response; credential lifecycle runbook | `src/FourCommas.Persistence/Security/`, `docs/CREDENTIAL_LIFECYCLE.md`. A Windows-only test writes random synthetic canaries into two isolated targets and removes them in `finally`. No real credential, user key rotation/revocation, or exchange scope verification was performed. Certificate provisioning/pinning, full canary scan across a trading stack, and audit-chain HMAC remain later gated work. |
| P7-E — deterministic test foundation | xUnit projects, synthetic fixed-time fixtures, test-only in-memory deterministic order simulator with idempotency conflict checks, real temporary SQLite, Windows DPAPI backup/restore and Credential Manager canary tests, pure retention policy test; tests report pass/fail in normal test output | `tests/FourCommas.Domain.Tests/`, `tests/FourCommas.Persistence.Tests/`. The simulator never opens a socket and is not registered in the product host. No live exchange or account data is used. WEEX contract tests and P8 engine execution simulations remain future work. |

P7 establishes the local foundation and the durable-before-network contract. It does not implement the user-facing trading workflows or any order dispatch. No blanket future order disable is implied; later valid order paths may be built once their own product, venue, recovery, and release gates pass.

## Environment and versions

- .NET SDK pinned to `10.0.404`; target framework `net10.0`.
- EF Core SQLite and Design `10.0.15`; xUnit `2.9.3`; Visual Studio runner `3.1.4`.
- Runtime SQLite reported by local host health: `3.53.3`; startup rejects versions below project minimum `3.51.3`.
- Listener binds only IPv4 `127.0.0.1`; default port `49321`, optional configured port restricted to `49152..65535`, and invalid values fail startup without fallback.
- Host data is kept under `%LOCALAPPDATA%\4Commas` in normal mode; tests and smoke checks used disposable per-run roots under the OS temporary directory.
- Development HTTP is limited to loopback because no valid persisted local developer certificate was available in this environment. Production mode requires HTTPS and refuses to start without a configured certificate. No trust-store modification was made.

## Verification record

The following commands ran successfully from the product repository using its pinned local SDK:

```text
dotnet restore FourCommas.sln --locked-mode  -> success
dotnet build FourCommas.sln --no-restore     -> 0 warnings, 0 errors
dotnet test FourCommas.sln --no-build --no-restore -> 22 passed, 0 failed, 0 skipped
```

The 22 tests comprise 15 domain/host tests and 7 persistence tests. They cover intent transitions/validation, typed domain observation validation, deterministic synthetic adapter replay and payload-conflict rejection, default/custom/invalid host port validation, database migration and SQLite settings, duplicate idempotency rejection, atomic persistence of intent plus event, DPAPI-encrypted backup and verified restore to a separate file, retention selection, backup-health state transitions, and (on Windows) isolated Credential Manager canaries with cleanup.

The host smoke check was performed on this Windows machine in Development using a disposable `LocalDataRoot`: `/health` returned HTTP 200 with database `sqlite`, version `3.53.3`, a successful encrypted backup, zero backup failures, and explicit `tradingConnector=not-installed` / `orderDispatch=not-in-this-phase`; the browser root returned HTTP 200 HTML. The app listened on IPv4 loopback only. The same data root was then reused for a second host startup: schema initialization completed, health returned HTTP 200, and a second encrypted backup was created. Inspection initially found SQLite sidecars next to the transient plaintext snapshot; cleanup was fixed, tests and build were rerun, and final smoke reported zero transient snapshot artifacts. This verifies a local graceful restart and startup path, not target-PC power-loss acceptance or trading readiness.

## Open gates transferred forward

1. **Target-machine recovery proof:** measure RPO≤5 minutes and RTO≤30 minutes, power-loss/restart reconciliation, disk-full behavior and restore verification on the supported user PC; retain versioned evidence before any order-capable release.
2. **Security acceptance:** execute full-stack synthetic canary scans, WEEX permission/scope verification, the staged rotate-then-revoke runbook, HTTPS/certificate validation, clean log/export checks, and tamper-evident audit verification. The storage adapter test does not imply these cases passed.
3. **Model completion at feature phases:** implement and verify full Position/Order/Fill/Ledger behavior with current 3Commas product evidence and official WEEX Futures V3 contract evidence. Unknown semantics stay gated per capability and symbol.
4. **Later product scope:** DCA calculations, deal engine, WEEX connector, order handling, reconciliation, backtest/Auto, packaging/signing, and eventual Live release are not P7 outputs.

The requirements and these carry-forward gates are tracked in the research corpus, especially `context/00_baseline/PRODUCT_DELIVERY_PLANS_2026-11-07_FA.md`, `context/spec/11_HOST_RUNTIME_AND_SECURITY_CONTRACT_DRAFT_2026-11-14_FA.md`, and the current plan status board. P7 closure does not close those later gates.

## Version-source record

- [.NET 10 download page](https://dotnet.microsoft.com/en-us/download/dotnet/10.0), checked 2026-11-18: SDK `10.0.404` selected/pinned.
- [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy), checked 2026-11-18: .NET 10 is LTS, supported through November 2028; installed runtime patch reported locally as `10.0.15`.
- SQLite minimum `3.51.3` is a project decision based on the current vulnerability/patch policy documented in P7 architecture contracts; actual loaded build reported `3.53.3` by the local endpoint.
- [3Commas changelog](https://help.3commas.io/en/articles/16281117-changelog), checked 2026-11-18: latest visible entry is 2026-11-17 (onboarding/bot selection/plan display and OAuth security improvements). [Current DCA setup guide](https://help.3commas.io/en/articles/16281102-how-the-dca-bot-works-strategy-setup-guide) showed “Updated yesterday.” P7 does not implement DCA behavior; the current reference is retained for the next product-feature phase.
- [WEEX Futures V3 changelog](https://www.weex.com/api-doc/products/futures/changelog), checked 2026-11-18: latest visible entry is 2026-10-27 and describes BBO `priceMatch` modes constrained to LIMIT/GTC; the page also records the Simulation origin change on 2026-10-15. P7 contains no WEEX client, so no request, venue claim or parity result follows from this source check.

## Phase III R3.3-R6 recovery verification addendum, 2026-12-16

R6 adds authenticated Host startup reconciliation across deal, Coordinator, W5, C, B06, and settlement evidence. Eligible synthetic work resumes from a verified boundary. UNKNOWN operations preserve their identity and remain held with activation disabled. The implementation and evidence remain bounded to the isolated local synthetic workflow.

The final real Host process crash matrix is `evidence/R6_ProcessCrashMatrix_FINAL.json`, executed 2026-12-16T12:06:43.4529885+00:00 with SDK 10.0.404. It covers 11 process termination and restart boundaries. Eight scenarios automatically recovered idempotently, two UNKNOWN scenarios remained held with zero financial events, and one was already completed. Evidence captures Coordinator intent/fill IDs and digest, exact quantity and price, C reservation identity and total, six unique B06 event identities and payload digests, settlement receipt identity/digests/totals, and repeated-restart stability. A read-only cross-store preflight now holds B06-only and mismatched records and detects orphan W5/C/B06 records before repair writes. It also checks the current C disposition before replay. C remains HELD because no independent terminal-flat disposition authority is registered. Five marker security probes passed, including disabled-by-default Release behavior, create-new collision, unauthorized absolute root, path traversal, and junction root.

The final full regression command is:

```powershell
& 'D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe' test .\FourCommas.sln --configuration Release --no-restore --logger "console;verbosity=minimal"
```

The final Release solution build command is:

```powershell
& 'D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe' build .\FourCommas.sln --configuration Release --no-restore
```

The build succeeded with 0 warnings and 0 errors. Output is preserved in `evidence/R6_ReleaseBuild.log`. The regression result: FourCommas.Domain.Tests passed 100/100. FourCommas.Persistence.Tests passed 100/100. Total 200 passed, 0 failed, 0 skipped. The final regression set includes preflight tests proving B06-only evidence, orphan W5 records, and a mismatched UNKNOWN C disposition are quarantined before additional recovery effects, plus six settlement replay tests. Settlement replay now revalidates the stored canonical receipt digest, linked event and coverage digests, event contributions, exact totals, scopes, and request binding. The request-bound readback used by offline B06 recovery also compares the immutable receipt with the current scoped event and coverage set. The identity-only `ReadSettlementAsync(string, int)` overload is documented as an immutable historical read. The six cases cover valid replay, altered receipt digest, a rewritten receipt with a forged event digest, altered contribution data, a newly added scoped event, and superseded coverage. The exact final run output is preserved in `evidence/R6_FinalRegression.log`, and the focused results are summarized in `evidence/R6_SettlementIntegrityReplay.json`.

Browser observation recorded in `evidence/R6_UI_ResponsiveProbe.json` found a 390x844 mobile viewport with document/body width 375, mobile recovery cards visible, and the desktop table hidden. At 1440x900, the document/body width was 1440, the desktop table was visible, and recovery cards were hidden. The authenticated Home view distinguished Host UNKNOWN count 1 from W5 UNKNOWN count 0. Bot Details showed activation blocked with its control disabled. This observation did not alter the authoritative W6 matrix, which remains 6/6 NOT_RUN because prohibited-egress proof and approved visual references are missing. No screenshot was retained.

The R6 result remains `INTEGRATED_OFFLINE / PARTIAL`. W6 and remaining W7 cases, B04/B05 risk contracts, B06 production history/finality/correction/fee/funding semantics, W5 owner/schema decisions, terminal C disposition, operational qualification, and production readiness remain open. No live venue connection, credential, real order, external transaction, deployment, or canonical merge was used or authorized.

## Current-version scope correction — 2026-12-27

The Owner's current-version direction excludes backup, upgrade, and recovery features. The Host no longer starts the automatic database-backup worker; `/health` reports backup as disabled by current-version scope and does not imply that a backup exists or succeeded. The backup implementation and its prior candidate-bound evidence remain unchanged as historical work; this correction creates, deletes, or restores no backup artifact. P8-B and SEC-007 remain open/not qualified. Startup-time SQLite migration remains a separate persistent-data behavior and is not changed or authorized by this correction. No build, test, application startup, database migration, account access, or exchange operation was performed for this correction; runtime verification remains deferred.
