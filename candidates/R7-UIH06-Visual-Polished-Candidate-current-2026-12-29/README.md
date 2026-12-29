# 4COMMAS Local Futures DCA Application

This is the separate product implementation repository for the planned local, non-public Windows application. The browser UI and backend are hosted on the same PC and bind only to loopback. Product behavior targets the latest verifiable official 3Commas DCA Futures behavior; WEEX Futures V3 is the sole planned execution venue.

## P7 foundation status

The local implementation scope of P7-A through P7-E is complete for the current foundation boundary. Build, unit/integration tests, and loopback host smoke checks are recorded in [`docs/P7_IMPLEMENTATION_STATUS.md`](docs/P7_IMPLEMENTATION_STATUS.md). P7 provides the local host, typed lifecycle foundation, SQLite journal, durable-before-network intent contract, per-user secret-store adapter, DPAPI protected local backups with retention, and deterministic test harness.

This is **not** a trade-ready bot. P7 intentionally contains no WEEX HTTP/WebSocket connector, credential onboarding, order dispatcher, DCA ladder/execution loop, backtest/Auto allocation, or claim of 3Commas/WEEX parity. Those belong to later plans and retain their own evidence, runtime, release, and owner-authorization gates. No exchange API key, authenticated request, Sim/Demo/Live order, or account write was used in P7.

## R3.3-R6 integrated offline recovery

The R6 isolated successor adds startup reconciliation across Deal, Coordinator, W5, C, B06, and settlement evidence. Eligible synthetic execution resumes at a verified boundary. UNKNOWN remains held and blocks activation. Settlement replay recomputes receipt and linked-evidence digests, exact financial contributions, totals, scope, and current scoped evidence. R6 evidence and remaining gates are recorded in [`docs/P7_IMPLEMENTATION_STATUS.md`](docs/P7_IMPLEMENTATION_STATUS.md) and `evidence/R6_*`.

The final R6 verification passed 100 Domain tests and 100 Persistence tests, 200 total with no failures or skips. The Release solution build succeeded with no warnings or errors. The real Host process crash matrix passed 11 boundaries with 8 recoveries, 2 UNKNOWN holds, and 1 already-completed operation. These results establish bounded offline synthetic behavior. B04/B05 risk contracts, B06 production history semantics, W5 owner and schema decisions, C terminal disposition, W6/W7 acceptance, W8 operational qualification, and production readiness remain open.

## Build and verify

The SDK and NuGet dependencies are pinned. From this directory, on Windows:

```powershell
dotnet restore FourCommas.sln --locked-mode
dotnet build FourCommas.sln --no-restore
dotnet test FourCommas.sln --no-build --no-restore
```

For the local development host, launch the built `FourCommas.Host.dll` with `ASPNETCORE_ENVIRONMENT=Development` and a per-run `LocalDataRoot`; the host listens on `http://127.0.0.1:49321`. Set `LocalHost__Port` only to a port in `49152..65535`; invalid values fail startup. Production mode requires HTTPS and a valid configured server certificate. The local SDK installation under `.dotnet/` is a development tool, ignored by Git, and is not a product dependency.

## Security and operation boundaries

- Loopback only; never expose the host through LAN, a tunnel, or public hosting by default.
- Windows Credential Manager is the backend-only credential-storage adapter; credentials are never placed in browser code, logs, database records, or backups. P7 tests use synthetic fixtures only.
- SQLite is stored under the current user's local application data. Schema migrations run on startup; the loaded native SQLite library must be at least 3.51.3. Backups use SQLite's online backup API, DPAPI `CurrentUser`, same-PC storage, and 24-hour/daily/monthly retention.
- A future ambiguous order result must be reconciled before the same intent/scope is retried. This is an intent-level invariant, not a system-wide stop policy.
- `/health` reports local foundation and backup state only; it does not assert exchange connectivity, market freshness, reconcile completion, readiness to trade, or profitability.
