# Product repository instructions

- This folder contains the local 4COMMAS product implementation; the sibling `4Commas/` folder is the research corpus and remains the authority for product decisions and evidence.
- Preserve the local-only/loopback boundary, Windows per-user secret protection, decimal money/quantity arithmetic, durable intent-before-network invariant, and explicit UNKNOWN states.
- Do not add a WEEX network client, credentials, order dispatch, Sim/Demo/Live action, or auto-allocation implementation to P7. Those are later phase scopes with separate contracts and gates.
- Do not mark a capability as current 3Commas parity or WEEX-supported without a dated official source or reproducible evidence.
- Tests use synthetic data and local SQLite only. Never point tests at a user account or authenticated exchange.
- Use the pinned SDK and locked NuGet dependencies. Record verification commands and their exact results in `docs/P7_IMPLEMENTATION_STATUS.md`.
