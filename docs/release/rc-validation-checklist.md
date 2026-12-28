# RC Validation Checklist

This is a sign-off template; an unchecked box is not a test result. Use the previous supported public installer as the upgrade baseline and record results for the selected artifacts. Neither a successful local build nor green CI proves live GUI or upgrade behavior. See the [published 0.7.1 record](../ReleaseRunbook.md#published-071-2026-11-22) for its upgrade baseline, actual outcomes, and release-specific decisions; they do not carry forward.

## Build & Packaging

- [ ] CI is green for smoke, reliability, `go_release` (including the published v0.7.1 upgrade/uninstall) and clean `installer_smoke`.
- [ ] `tools\Test-Lanes.ps1 -Lane Smoke -Configuration Release` passes, or the CI smoke lane passed from the same commit.
- [ ] Any changed domain has its ownership lane green: `Core`, `Gui`, `ScreenShare`, `RemoteControl`, or `Contracts`.
- [ ] `artifacts/releases/<version>/` contains `nLink-Portable-win-x64-<version>.zip`.
- [ ] `artifacts/releases/<version>/` contains `nLink-Setup-win-x64-<version>.exe`.
- [ ] `artifacts/releases/<version>/` contains `SHA256SUMS.txt`.
- [ ] Final packaged runtime/bridge/sidecar hashes match the qualified payload, or that final payload has its own runtime qualification. A later rebuild does not inherit exact-binary GUI proof merely because source is unchanged.
- [ ] Candidate asset/provenance paths are identified explicitly; stale default release-folder contents are not uploaded accidentally.

## Install / Uninstall

- [ ] Silent install smoke passed in CI.
- [ ] Manual installer launch works on Windows.
- [ ] Uninstall removes the installed `nLink.exe`.

## Upgrade

- [ ] Previous supported public installer -> current RC in-place upgrade was tested.
- [ ] Settings or local runtime data were preserved where applicable.
- [ ] Preservation scope is recorded (synthetic fixtures versus real user settings), without overclaiming migration coverage.

## UI Sanity

- [ ] Confirm Go ↔ Go authenticated chat, screen sharing before a file transfer (Helper frame updates and clean stop), and a file transfer with matching hashes and terminal states. Bind evidence to the selected package.
- **0.8.0 only:** live v0.7.1 ↔ 0.8.0 compatibility was skipped in both role arrangements, not passed. The installer upgrade and offline reference checks remain required.

- [ ] Session header status text is never empty.
- [ ] Connection pill text matches the allowed set.

## Security Gates

- [ ] Release shell is clean of `NLINK_UNSAFE_DEVELOPER_MODE`, `NLINK_TRANSPORT=DEVLOCAL`, `NLINK_NKN_*`, `NLINK_FILETRANSFER_*`, `NLINK_SCREENSHARE_UNSAFE_*`, `NLINK_NKN_NODE_PATH`, `NLINK_NKN_BRIDGE_PATH`, `NLINK_DOWNLOAD_URL`, and `NLINK_REPO_URL` override env vars before packaging.
- [ ] Diagnostics from the packaged app show no unexpected `security_relevant_overrides`; any `release_override_suppressed` evidence is investigated before sign-off.
- [ ] File transfer is validated as shipped scope only: single-file, explicit accept/decline, route-aware, session-envelope protected, and source/session validated.
- [ ] Live NKN file-transfer soak passed on the packaged app with route `regular_nkn_v4_fast`, protocol `4`, integrity OK, and no `filetransfer_data_session_overflow`, `filetransfer_message_rejected`, bridge stdout protocol-violation, or regular-NKN bridge bulk send/clear failure events.
- [ ] Full seven-scenario Phase 5 route correctness passed with strict campaign preflights before installer creation: regular NKN 64 MiB uses coordinator-published `regular_nkn_v4_fast` protocol `4`; active Tuna 64 MiB proves authenticated payload delivery on `file_tuna_v4` protocol `4`; live switch-off from each side ends on `post_tuna_fallback_v6` protocol `6`; helper-to-helpee payer handoff proves `file_tuna_v4,post_tuna_fallback_v6,file_tuna_v4,post_tuna_fallback_v6` with authenticated delivery in both Tuna phases; the 256 MiB route cycle proves `regular_nkn_v4_fast,file_tuna_v4,post_tuna_fallback_v6,file_tuna_v4,post_tuna_fallback_v6` with authenticated Tuna payload delivery at both activations; the second transfer after live reactivation selects `file_tuna_v4` protocol `4`. All scenarios require actual delivery, SHA/integrity OK, terminal GUI completion, hard failures `0`, no active `file_tuna_v6`, and strict coordinator route proof. SHA OK or fallback completion alone does not prove the second Tuna activation.
- [ ] Live validation used a rebuilt portable package, explicit escalation outside a restricted sandbox, and passing preflights; no failed preflight was bypassed.
- [ ] The separate performance verdict, warnings, and measurement contamination are recorded without relabeling failures as passes. Existing Phase 5 policy separates performance from release correctness; numeric baselines and limits remain unchanged, and no Tuna or fallback throughput is guaranteed. Bridge tuning requires a separate decision.
- [ ] Any `post_completion_late_frame_ignored_count` evidence is reviewed as benign authenticated NKN late delivery after successful terminal completion, not as a protocol reject.
- [ ] Any `post_terminal_late_sender_frame_*` evidence after declined, canceled, or failed transfers is treated as a protocol/integrity gate failure.
- [ ] Packaged app uses bundled `bridge/win-x64/nkn-bridge.exe` without overrides. Only the Go bridge ships; no Node executable, script or shipped `node_modules`.
- [ ] Verify Go 1.25.14, the SDK tree and module checksums, source commit, the v2 manifest, `bridge-dependencies.json` and `THIRD-PARTY-NOTICES.txt`. Match the app pin and packaged image to the same run's `go-bridge-results/BRIDGE-SHA256.txt`.
- [ ] Compact FFmpeg DLLs and notices match the pins. Stock/compact decoder replay matches all seven frame hashes. Provide matching source and notices.
- [ ] Offline Node reference only: verify pinned Node archive SHA-256, `package-lock.json`, clean `npm ci --ignore-scripts --no-audit --no-fund` and no shipped `node_modules`. Do not package the reference runtime.
- [ ] Release evidence confirms file-transfer queue limits (`512` frames / `32 MiB`) and bridge binary caps (`64 KiB` payload, `196,606` body bytes before allocation).
- [ ] Unsigned public Windows artifacts are recorded as an accepted release exception if Authenticode signature status is not `Valid`.

## Determinism

- [ ] No `Thread.Sleep` or fixed `Task.Delay` remains in tests, except inside bounded wait helpers.
- [ ] GUI harness has no fixed `Start-Sleep` for SendKeys timing.

## Tag Readiness

- [ ] `VERSION` matches the intended tag.
- [ ] Release notes are ready under `docs/releases/<version>.md`.
- [ ] Candidate/draft wording is changed to published wording only when publication is actually approved; changelog release date is not invented in advance.
- [ ] Support guidance still points to `docs/supportability.md` and Diagnostics / Hang Report capture.
