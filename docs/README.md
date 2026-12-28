# nLink Docs

Start with the [Windows Quick Start](../README.md#quick-start) and [0.7.1 downloads](https://github.com/resu12/nLink/releases/tag/v0.7.1). See [what changed](../CHANGELOG.md#071---2026-11-22), [known issues](KnownIssues.md), and the [published artifact and validation record](ReleaseRunbook.md#published-071-2026-11-22).

## Current Operator Guides

- [`docs/test-lanes.md`](test-lanes.md): stable test lane matrix after the Track C project split.
- [`docs/supportability.md`](supportability.md): support evidence checklist for bug reports, diagnostics, hang reports, logs, and screenshare evidence.
- [`docs/screenshare-implementation.md`](screenshare-implementation.md): current H.264 screen-share capture, transport, decode, recovery, and diagnostics design.
- [`docs/screenshare-operability.md`](screenshare-operability.md): screenshare-specific operator model and `ScreenShare-Ops.ps1` entry point.
- [`docs/file-transfer-implementation.md`](file-transfer-implementation.md): current route-aware single-file transfer protocol, V4 regular/Tuna routes, controlled V6 fallback, lifecycle safety, and diagnostics design.
- [`docs/file-transfer-operability.md`](file-transfer-operability.md): start here for file transfer/Tuna usage, support capture, operator triage, and the distinction between correctness and performance.
- [`docs/nkn-tuna-implementation.md`](nkn-tuna-implementation.md): NKN Tuna wallet, sidecar, session binding, runtime unlock, caps, and fallback design.
- [`docs/file-transfer-soak.md`](file-transfer-soak.md): targeted local/live commands and the strict seven-scenario Phase 5 release gate.
- [`docs/file-transfer-stabilization-protocol.md`](file-transfer-stabilization-protocol.md): coordinator-authority invariants and bounded remediation rules.
- [`docs/screenshare-soak.md`](screenshare-soak.md): technical reference for local screenshare soak output and retained Track B evidence.
- [`docs/screenshare-stabilization-protocol.md`](screenshare-stabilization-protocol.md): promotion rules for planned screenshare runtime behavior changes.

## Release And Validation

- [0.8.0 candidate notes](releases/0.8.0.md) and [Go bridge migration](bridge-go-migration-0.8.0.md): compact Windows packaging, verification, live compatibility scope and rollback. Not yet released.
- [Published hotfix-1 notes](releases/0.7.0-hotfix.1.md) and [original 0.7.0 notes](releases/0.7.0.md).
- [Published hotfix-2 record](ReleaseRunbook.md#published-070-hotfix-revision-2-2026-11-17) and [historical hotfix-2 review notes](releases/0.7.0-hotfix.2.md).
- [Screenshot gallery and provenance](images/README.md): the image used in the README, additional UI views, and privacy edits.
- [`docs/ReleaseRunbook.md`](ReleaseRunbook.md): canonical release process, published package provenance, and historical candidate evidence.
- [`docs/build-test-lock-avoidance.md`](build-test-lock-avoidance.md): Windows-safe build/test command shapes for avoiding generated-output locks during repeated manual runs.
- [`docs/release/rc-validation-checklist.md`](release/rc-validation-checklist.md): active RC validation checklist.
- [`docs/release/rc-guardrails.md`](release/rc-guardrails.md): RC guardrail workflow rules.
- [`docs/BETA_HARDENING_EXTRAS.md`](BETA_HARDENING_EXTRAS.md): optional Windows hardening extras.
- [`docs/RELEASE_NOTES_TEMPLATE.md`](RELEASE_NOTES_TEMPLATE.md): release notes template.

## Product And QA References

- [`docs/KnownIssues.md`](KnownIssues.md): current support and limitation notes.
- [`docs/BetaUxGate.md`](BetaUxGate.md): UX invariants for beta/release readiness.
- [`docs/FIRST-RUN-PERFORMANCE.md`](FIRST-RUN-PERFORMANCE.md): first-run performance expectations.
- [`docs/SessionUxContract.md`](SessionUxContract.md): session UI contract.
- [Security audit and app-layer contract](security/audit-report.md): retained security findings, trust boundaries and dependency review; not a new audit of the latest build.

## Historical And Experimental References

- `docs/releases/**`: published release records plus explicitly marked candidate drafts. Old release notes are not current operating instructions.
- [Historical archive](archive/README.md): file-transfer investigations and design notes, retained evidence summaries, and superseded screenshots. These are separated from current operator guidance; their original outcomes and limitations remain unchanged.
- [`docs/tuna-poc-runbook.md`](tuna-poc-runbook.md): standalone synthetic benchmark, not authenticated nLink payload or release qualification.
- `docs/images/**`: UI screenshots and provenance. Older captures are in [the image archive](archive/images/).
