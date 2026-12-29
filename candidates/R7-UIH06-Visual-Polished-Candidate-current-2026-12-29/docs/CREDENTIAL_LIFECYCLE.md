# Credential lifecycle runbook (local Windows user)

**Scope:** operational procedure for a later order-capable build. P7 only implements and tests the Windows Credential Manager storage boundary; the app currently has no credential UI, exchange connector, or API traffic. This runbook is not evidence that any key exists or that a key was changed.

## Rotate a WEEX key safely

1. In the WEEX account console, create a replacement API key with the minimum permissions required for the later approved feature. Do not enable withdrawal permission. Bind the approved fixed egress IP before enabling any Production profile. Record only the key label, environment, scope checklist, owner, and time in the audit record; never copy the secret into that record.
2. Keep the existing local credential and venue key active while the new key is staged. Enter the replacement only through the future local backend credential UI; it must never pass through a browser local-storage field, query string, log, crash report, or ordinary export.
3. Verify the staged profile using the later contract-approved read-only connection and the exact environment/origin. If it fails, remove only the staged local record and retain the old profile; do not fall back across Simulation/Production environments.
4. After the replacement has passed the required verification and a change window is approved, revoke the old key in the WEEX account console. Then remove the old local Credential Manager target. Never revoke the prior key merely because a local write returned success.
5. Confirm the old target is absent, the selected environment points only to the new profile, and audit/diagnostic output contains no secret. Reconcile all account state before any later engine resume.

## Revoke / suspected exposure

Revoke the affected key in WEEX immediately through its account console, remove its matching local environment/name target, and mark that profile unavailable. Keep unrelated account profiles and symbols isolated; the current P7 host has no trading path to stop or resume. If credential exposure is suspected, preserve only redacted diagnostic evidence and follow the account provider's incident process. Never include the exposed key in a support message or project artifact.

## P7 verification boundary

`WindowsCredentialManagerSecretStoreTests` writes unique synthetic random canaries to `development` and `simulation`, verifies separation, and removes both in `finally`. It does not use or persist an actual exchange credential. Production key rotation, WEEX scope checks, fixed-IP proof, TLS verification, and an end-to-end redaction scan remain gated before a connector can be enabled.
