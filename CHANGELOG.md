# Changelog

## [0.8.0] - Unreleased

- Both Windows packages include the .NET 10 LTS runtime. No separate .NET installation is needed.
- Windows x64 packages now use a standalone Go bridge for regular NKN. Optional paid Tuna remains a separate component.
- The installer uses a smaller H.264 decoder package and solid LZMA2 compression. Screen sharing still uses Windows Media Foundation to encode.
- **Compatibility:** live 0.7.1 ↔ 0.8.0 sessions were not tested. The in-place upgrade from 0.7.1 remains a separate release check. See the [candidate notes](docs/releases/0.8.0.md).

## [0.7.1] - 2026-11-22

[Release notes and downloads](https://github.com/resu12/nLink/releases/tag/v0.7.1) · [Validation record](docs/ReleaseRunbook.md#published-071-2026-11-22)

Changes since the published 0.7.0 hotfix revision 2:

- **File transfer:** Helper and Helpee can drop one local file from Windows Explorer into chat instead of using the file picker. The same session permission and receiver approval are required.
- Incoming offers now have **Save as…** to choose a destination without overwriting existing files. **Accept** still saves to Downloads, and canceling the picker leaves the offer pending.
- **File-offer reliability:** A retry of the same NKN offer can recover a lost reply without prompting twice. A delayed reply cannot answer a replacement offer, and a failed **Decline** reply to an older peer no longer blocks the next file.
- **File-transfer recovery:** Canceling a file no longer leaves a stale Tuna fallback hint that can cause an offer in the opposite direction to be declined. An established fallback still applies. If a data channel fills or is replaced, a delayed completion cannot finish the next offer, and cleanup cannot disable the replacement channel.
- **Tuna handoff:** Turning off Tuna and canceling a file no longer leaves the return transfer waiting on the old file’s pause. When enabling Tuna mid-session, a waiting file gets one handoff only after its own channel is released, the matching handshake is acknowledged, and the file-transfer coordinator confirms the route. A late ACK from an older attempt cannot switch the new file.
- **Tuna with files in both directions:** Re-enabling Tuna can reconnect the session even when one file has fallen back to regular NKN and the reverse transfer is unfinished. Neither file changes route or loses its user pause. If the handshake and bridge recovery both hold a file channel, it reopens only after both finish. A second request to reopen it cannot release it early or put it back on hold, and the other file does not inherit the pause.
- **Tuna retries:** A fallback retry applies only to the file authorized by the file-transfer coordinator. An offer without a file ID cannot start a retry for the reverse transfer. If the paying listener is replaced after a probe starts but before it is sent, the old probe is discarded rather than sent through the replacement. The next probe must receive its own matching acknowledgment.
- **Tuna retry confirmation:** The final acknowledgment checks the coordinator’s current receipt for the exact file and direction at the point of sending, including on replay. If the receipt is invalidated after the first acknowledgment, pending replay copies are not sent. The reverse file’s route and both files’ user pauses are unchanged.
- **Tuna commit confirmation:** After fallback, nLink matches the peer’s offer to the local coordinator commit even when the offer numbers differ or the commit happens before the initiator starts waiting for a reply. Each copy is checked again before the sidecar write starts. A canceled or expired copy is not written; a duplicate received while a reply is pending triggers a retry only if no copy was written and the same commit is still current.
- **Session UI:** Both peers now show “Tuna is ready” only after the transport confirms the session connection. Neither a delayed notification nor a file’s old Tuna route can restore “ready” after switch-off, even if the file is resumed. The tooltip distinguishes a ready session from a file using regular NKN, does not label local transfers as NKN, and does not claim a route or payer after disconnect. File routes and user pauses are unchanged.
- **Tuna and wallet:** A funded payer can unlock Tuna in an approved session without reconnecting. Only the selected, permitted lanes are offered; stale answers and retries cannot reactivate a withdrawn offer. Wallet changes in another instance invalidate stale unlock results. Concurrent streams share the listener’s byte cap, and bridge shutdown has a time limit.
- **Connection reliability:** A heartbeat received while the watchdog waits for the session lock prevents a false disconnect. A silent peer still times out.
- **Diagnostics:** Refresh the timestamped session snapshot before copying it. Saved screen-share test results are labeled separately. Exported log tails hide receive directories even when their names contain commas or semicolons, and multi-event reports retain the original event labels in order.
- **Tests and tooling:** Added Windows regressions for receiving files into deep folders, including when a file already exists; the receiver itself is unchanged. The evidence writer now handles long temporary paths, and the analyzer scans startup-isolation evidence only when needed.
- **Beta Readiness:** [Case 10323 remains unpassed](docs/ReleaseRunbook.md#071-beta-readiness-decision-2026-11-19). Its unresolved risk is accepted for 0.7.1 only.

## [0.7.0 hotfix revision 2] - 2026-11-17

### Fixed

- Unlocking Tuna in an idle approved session now uses the existing session handshake for screen-only and combined file/screen permissions, without requiring a transfer or screen-sharing session to start first. File-only preparation and coordinator-owned file route activation remain separate.
- Idle Tuna can re-establish after a completed or canceled transfer. Delayed stops, first-send failures, stale answers and queued ACKs are fenced to the current session and unlock attempt without granting file-route authority.
- Stale handshake failures no longer clear a retained approved session's envelope or keys. Response receipt and timeout handling are serialized without bypassing authentication, expiry or replay checks.
- Listener startup, readiness, cap-stop and delayed telemetry effects are bound to the current listener/session lifetime so retired callbacks cannot overwrite a successor's state or accounting. FileTransferCoordinator remains the file-route authority.
- Locking or disabling Tuna closes the current usage record once, preserving observed payments and completed summaries. An accounting-write failure is reported without blocking the authorized stop or claiming a durable save. Rejected incoming streams remain diagnostic-only and do not make a healthy listener ineligible for lock/disable.
- The session Tuna icon retains its session-state color during active or paused file transfers instead of being overridden by the transfer-specific route presentation.
- Pending wallet unlocks are invalidated when the wallet is locked, unlinked or replaced; a late validation/save cannot restore the previous wallet's unlock. Canceled or timed-out wallet verification terminates and reaps its child process.
- Helper address, Copy/Share actions and QR output stay unavailable until the full verified helper address is ready; “Preparing helper address…” replaces the briefly visible short address.
- Options -> Wallet feedback stays below the scrollable content, so validation results remain visible without scrolling back to the top.
- The screen-sharing recovery-keyframe regression safely polls bitmap width across concurrent bitmap replacement/disposal without changing its assertion or timeout.

### Release identity

- [Published as `v0.7.0-hotfix.2`](https://github.com/resu12/nLink/releases/tag/v0.7.0-hotfix.2) from `36557e07` with CI #108’s portable, installer and checksums under a release-specific unsigned exception. The app version remains `0.7.0`; the original release and hotfix 1 are unchanged.
- The [earlier local review record](docs/releases/0.7.0-hotfix.2.md) covers different bytes (`ba507366`), including its 172 passing focused regressions. Those results are not a new live or installer-upgrade qualification.

## [0.7.0 hotfix revision 1] - 2026-11-15

### Fixed

- Screen-sharing encoder startup no longer waits for the sink-writer input-buffer probe before using the persistent software transform. This addresses the observed blank Helpee preview and missing Helper display caused by a blocked probe finalization; existing encode failure handling and sink-writer fallback remain intact.

### Release identity

- [Published as `v0.7.0-hotfix.1`](https://github.com/resu12/nLink/releases/tag/v0.7.0-hotfix.1) from `d235dcf1`, using CI #103's exact portable, installer and checksums under an explicit unsigned-artifact exception. App version remains `0.7.0`; the original release and downloads are unchanged.
- [Hotfix release notes](docs/releases/0.7.0-hotfix.1.md) distinguish retained local regressions, final-portable observations and isolated same-version installer validation. Public downloads were verified against their own checksum file.

## [0.7.0] - 2026-11-15

### Added

- Experimental NKN Tuna acceleration research artifacts, sidecar tooling, and opt-in manual benchmark coverage.
- Options -> Wallet includes a visible `Tuna (experimental)` section for local wallet status, balance validation, address copy, session unlock, spending caps, and unlinking.
- Safe `wallet-status` validation mode in the Tuna sidecar unlocks a linked wallet for one balance check and exits without starting a paid listener or spending NKN.
- Phase 3 benchmark artifacts and acceptance gates compare current NKN and Tuna for file, screen, and reconnect behavior.
- Route-aware file-transfer protocol guardrails, hard-priority lifecycle/liveness handling, controlled V6 fallback support, and paid Tuna route gate tooling.

### Changed

- Release version sources and packaging defaults now resolve to `0.7.0`.
- Released from `3a031df8` with the exact portable, installer and checksums validated in CI #102. Historical correctness and performance results retain their original source/payload scope.
- Packaging now rejects stale bridge manifests whose `appVersion` does not match `VERSION`, so bridge bundles must be regenerated after version bumps.
- Tuna remains default-off and explicitly opt-in through advanced Options or developer controls; a linked or funded wallet does not change runtime transport behavior by itself.
- Diagnostics copy/export redaction now covers Tuna wallet paths, wallet addresses, password-like fields, seeds, and private-key material.
- File transfer route selection is explicit: regular NKN uses V4, active file Tuna uses V4, controlled post-Tuna fallback uses one-shot V6, and diagnostic regular-NKN V6 requires unsafe developer/test opt-in.
- Obsolete V5 data frames and legacy active `file_tuna_v6` route tokens are rejected instead of treated as release-compatible paths.

### Fixed

- Tuna negotiation is bound to the approved, verified nLink session and silently falls back to the current NKN transport on address, session, nonce, version, expiry, lane, or sidecar mismatches.
- Sidecar and benchmark failure handling was tightened so disconnects and listener shutdowns mark acceleration unavailable without ending the approved nLink session.
- Active file Tuna uses V4. Disabling Tuna during a live transfer moves that same transfer to controlled V6 fallback over regular NKN; explicit reactivation can return it to Tuna V4. After successful final fallback completion, the next transfer resolves from current transport state rather than stale fallback state.
- File-transfer progress presentation uses peer-comparable accepted progress and bounded smoothing, rather than locally queued bytes or predicted future delivery.
- Tuna startup status and fish pulsing share the connection-state presentation; an attempt is not displayed as proof of active delivery.
- Listener retries no longer supersede an in-flight Tuna lane start. The October 15 seven-scenario GUI gate on `cf8ea296` passed helper-to-helpee payer handoff, repeated Tuna/fallback activation, and a subsequent Tuna transfer with strict delivery, integrity, and coordinator-route proof.

### Packaging

- Windows installer and portable release assets for `0.7.0` are [published](https://github.com/resu12/nLink/releases/tag/v0.7.0) with `SHA256SUMS.txt`; public downloads and SHA-256 checksums were verified.
- The Tuna sidecar verifier is bundled under `tuna/win-x64/` so Options -> Wallet validation works in packaged builds while runtime acceleration remains default-off.
- Public Windows artifacts are unsigned for this release as an accepted exception.

## [0.6.2] - 2026-05-01

### Added

- Final `0.6.2` release notes under `docs/releases/`.
- V4-only file-transfer pause and resume controls for active inbound and outbound transfers, with cancel still available while paused.
- Session verification derivation and approval UI using a compact emoji sequence plus fallback code so helper and helpee can compare the same handshake-derived value before allowing a session.
- File-transfer operator docs, soak tooling, and stabilization gates for V4 transfer validation.
- Receiver-confirmed file-transfer progress so the sender UI reflects accepted transfer progress instead of only locally queued bytes.
- Advanced Diagnostics screen-share presets for Balanced, High quality, and High performance.

### Changed

- Release version sources and packaging defaults now resolve to `0.6.2`.
- README and release-facing documentation now reflect `0.6.2` as the current release.
- File-transfer protocol and tests now focus on the V4 path after removing legacy V1/V2/V3 transfer frames and pull-session tests.
- Received files now default to the Windows Downloads folder and automatically receive a numbered suffix when the original file name already exists.
- Completed file-transfer pills can open the destination folder, and longer transfer status messages are displayed without being clipped.
- Helper and helpee session verification presentation was tightened and made more compact and uniform.
- Helper first-run and request screens keep a stable width while the helper address loads.
- Diagnostics now labels the release transport as `NKN internet transport`.

### Fixed

- Help-request accept/decline handling was hardened so stale or closed peers during the approval phase recover to the correct starting state.
- Helper request admission and NKN bridge startup paths now reject or recover from stale pending requests more reliably.
- Helpee chat entry and send behavior during screen sharing was restored.
- The Windows taskbar/app icon is applied instead of the blank default app icon.
- Transient NKN bridge bulk sends are retried to improve file-transfer delivery without changing the stable production fanout defaults.
- V4 file-transfer repair delivery and receiver-side progress behavior were tightened while preserving mixed-transfer pacing defaults.
- High quality screen-share preset delivery now aligns with the transport pipeline FPS cap.

### Packaging

- Windows installer and portable release assets for `0.6.2` are prepared together with `SHA256SUMS.txt`.
- Public Windows artifacts are unsigned for this release as an accepted exception.

## [0.6.0] - 2026-04-26

### Added

- Final `0.6.0` release notes under `docs/releases/`.
- H.264 screenshare transport as the default screen-sharing path, replacing the legacy JPEG frame-update model for normal screen sharing.
- Helper-side cursor overlay telemetry so cursor motion can remain smooth even when video frames briefly hold.
- Screenshare operator and Diagnostics evidence for H.264 visual integrity, cursor delivery, WGC GPU scaling, CPU cadence, packaging size, and WGC teardown state.
- Explicit helper address regeneration for privacy resets while keeping the normal helper address stable across restarts.
- Packaging cleanup and size-reporting tools, including download-size versus installed-size packaging modes.

### Changed

- Release version sources and packaging defaults now resolve to `0.6.0`.
- README and release-facing documentation now reflect `0.6.0` as the current release.
- Screenshare capture now uses upstream raw-capture cadence, WGC GPU scaling, and same-size direct preprocessing to lower helpee CPU cost without reducing the normal quality target.
- Helper screenshare presentation now uses high-quality interpolation for meaningful upscaling and downscaling.
- Diagnostics was reorganized around support-first connection, identity, and screen-share health details, with noisier counters moved into advanced diagnostics or copied reports.
- Default packaging is optimized again for smaller download artifacts while keeping installed-size optimization available as an explicit build option.

### Fixed

- H.264 recovery, keyframe/IDR motion handling, reference-chain quarantine, and helper visual gating reduce broken text bands and corrupted inter-frame artifacts during scrolling and fast motion.
- Helper-side cursor overlay reduces captured-cursor tail and improves perceived cursor fluency.
- Helper reduced/catch-up recovery and visible-progress accounting were tightened so healthy periods can return to normal screenshare mode more reliably.
- Win10 Windows Graphics Capture teardown now closes WGC lifecycle objects on the owning apartment to prevent the yellow capture border from lingering after sharing stops.
- Helper closure and remote-end paths were hardened so helpee sharing stops immediately and late capture frames or queued restarts cannot revive sharing.
- Failed/no-session screenshare soaks are classified as setup failures instead of being mistaken for quality evidence.

### Packaging

- Windows installer and portable release assets for `0.6.0` are prepared together with `SHA256SUMS.txt`.

## [0.5.3] - 2026-03-25

### Added

- Final `0.5.3` release notes under `docs/releases/`.
- Helper-ID-first direct request flow with helper-side incoming help request acceptance.
- Helpee QR import menu with both file import and camera scan actions.

### Changed

- Release version sources and packaging defaults now resolve to `0.5.3`.
- README and release-facing documentation now reflect `0.5.3` as the current release.
- Helper and helpee connection flow now centers on sharing a helper address and sending a direct help request instead of a manual invite-return handoff.
- Chat input now sends on `Enter` and inserts a new line with `Shift+Enter`.
- Chat shell sizing was stabilized for chat-only and screen-sharing layouts, and the side-by-side screen-sharing chat pane was narrowed to leave more room for the shared screen.
- Helper waiting/share layout was tightened so the helper address card no longer grows wider or leaves unnecessary footer space as content loads.
- NKN file transfer now starts with a more conservative V3 startup profile to reduce repair churn on slower links.

### Fixed

- Repeated-session helper and helpee lifecycle handling after reject, timeout, remote end, and local end now returns to the correct waiting screens more reliably.
- Helpee `Request help` recovery was fixed after reject/end flows and when the authoritative local NKN address is temporarily suppressed during invite preparation.
- Stale chat text, peer-ended notices, and other previous-session presentation state no longer persist into new sessions as often.
- Late duplicate NKN handshake failures no longer invalidate the active approved helpee session and disable chat/share controls after several sessions.
- Helper passive approval-timeout recovery was hardened to return to `Waiting for help requests…` instead of leaving the helper on a blank `Connection failed` shell.

### Packaging

- Windows installer and portable release assets for `0.5.3` are prepared together with `SHA256SUMS.txt`.

## [0.5.2] - 2026-03-23

### Changed

- Release version sources and packaging defaults now resolve to `0.5.2`.
- Improved native file transfer with metadata-first startup and newer V3 streaming for updated peers
- Better transfer throughput with larger chunks, larger healthy in-flight windows, and reduced control chatter
- Reduced inbound file-transfer head-of-line blocking
- Fixed helper identity bootstrap so helper-bound invites match the real connected helper again
- Added safer recovery for unreadable protected per-process seed storage
- Added startup cleanup for stale identity.instance-* identity files from dead processes
- Removed helper recent-address history
- File size cap is 1 GiB

## [0.5.1] - 2026-03-13

### Added

- Final `0.5.1` release notes under `docs/releases/`.
- Persistence diagnostics and warning reporting for secret-store, identity-store, and diagnostics-export failures.
- Explicit diagnostics privacy messaging that redaction is best-effort and should be reviewed before sharing.

### Changed

- README and release-facing documentation now reflect `0.5.1` as the current release.
- Release version sources and packaging defaults now resolve to `0.5.1`.
- Chat now uses the session-secure transport envelope path.
- Protected secret storage is now the intended seed-storage path across supported desktop platforms; plaintext fallback is no longer part of the normal release model.
- The local .NET <-> bridge hot path now uses a framed binary stdio protocol instead of JSON `payloadBase64` for hot send/receive traffic.
- Privileged session actions now route through a stricter internal authorization boundary.

### Fixed

- File transfer was hardened for transport-aware pause/resume, reconnect handling, NKN bulk dispatch behavior, and mixed-session recovery after the initial `0.5.0` rollout.
- Helpee invite preparation no longer stays stuck in `TransportInitializing` when protected seed loading fails during startup.
- Runtime and transport responsibilities were split into narrower internal components to reduce audit and regression risk.

### Packaging

- Installer and portable naming defaults now target `0.5.1` release assets.

## [0.5.0] - 2026-03-10

### Added

- Final `0.5.0` release notes under `docs/releases/`.
- Native in-session single-file transfer for helper and helpee, protected by the dedicated `Transfer files` capability.
- File-transfer diagnostics, runtime summary fields, and troubleshooting logs for transfer state and failure reasons.

### Changed

- README and release-facing documentation now reflect `0.5.0` as the current release.
- File transfer now uses the authenticated active session model instead of the previous external-tool handoff.
- Installer references now point to `%LOCALAPPDATA%\Programs\nLink`.

### Fixed

- File transfer is now session-bound, capability-gated, and protected with end-to-end encrypted payload handling on both DevLocal and NKN transports.
- Receiver-side file save flow now uses temp-first assembly, whole-file integrity verification, safe finalize, and overwrite-blocked defaults.
- File-transfer UI now shows accept/decline, progress, cancel, success, and failure states inside the shared session/chat pane.
- NKN file-transfer handling was hardened for chunk ordering, replay-window sizing, transport-aware payload budgeting, and large-file reliability.
- Diagnostics and logs now expose actionable file-transfer failure details without logging file contents.

### Packaging

- Windows installer and portable release assets for `0.5.0` are prepared together with `SHA256SUMS.txt`.

## [0.4.5] - 2026-03-08

### Added

- Final `0.4.5` release notes under `docs/releases/`.
- Screen-share metrics for capture/send/render timing, pacing, drops, stale-frame detection, and byte accounting.
- Release diagnostics for invite-security posture, risky overrides, and transport hardening counters.
- Helper-side share action for the helper address, alongside copy.

### Changed

- README, screenshots, and release-facing documentation now reflect `0.4.5` as the current release.
- `0.4.5` is now documented as the cumulative release since `0.4.2`.
- Screen sharing now preserves more readable UI text by default and reacts to transport pressure before wasting bandwidth.
- Helper/helpee waiting flows were simplified around sharing a helper address first and a helper-bound invite second.
- Release-default invite flow now uses helper-bound issued-secret invites instead of the older shared-secret default.

### Fixed

- Screen-share pacing, payload sizing, and viewer apply timing are tighter and better instrumented.
- Screen-share send/receive paths now discard stale work more aggressively under unstable links and after display mapping changes.
- Screen-share soak and performance coverage now include capture-to-render timing and resize/display-change recovery budgets.
- Post-handshake transport protection and replay resistance now cover remote control, lifecycle traffic, and screen share, not just chat.
- Plaintext local NKN seed storage was removed from the normal Windows path in favor of protected local storage.
- Release hardening now includes stronger queue bounds, overflow diagnostics, and release-mode guardrails for security-relevant overrides.

### Packaging

- Windows installer and portable release assets for `0.4.5` are prepared together with `SHA256SUMS.txt`.

## [0.4.1] - 2026-03-07

### Added

- Final `0.4.1` release notes under `docs/releases/`.

### Changed

- README, screenshots, and release-facing documentation now reflect `0.4.1` as the current release.
- `0.4.1` is documented as a stabilization release for the remote-control, session-state, and installer hardening work built on `0.4.0`.

### Fixed

- Remote-control request/mapping recovery, disconnect cleanup, helper/helpee stale-state presentation, and bridge shutdown/packaging regressions.

### Packaging

- Windows installer and portable release assets for `0.4.1` are verified together with `SHA256SUMS.txt`.

## [0.3.1] - 2026-03-03

### Added

- Final `0.3.1` release notes under `docs/releases/`.

### Changed

- README and release runbook now reflect `0.3.1` as the current release.
- `0.3.1` is documented as a stabilization release for the bounded screensharing pipeline introduced in `0.3.0`.

### Packaging

- Versioned release examples and installer references now point to `0.3.1`.

## [0.3.0] - 2026-03-03

### Added

- Final `0.3.0` release notes under `docs/releases/`.
- Manual screenshare soak harness and release-facing screenshare validation docs.

### Changed

- README and release docs now reflect `0.3.0` as the current release.
- Session shell and header copy were tightened so screenshare state reads more clearly across helper and helpee flows.
- Screenshare delivery is now paced and bounded for stability over the existing bridge/message transport.

### Fixed

- Screenshare start/stop, disconnect, chat coexistence, and end-session cleanup regressions across helper and helpee flows.
- Helper and helpee status presentation now avoids duplicate transient status chrome and incorrect failure copy for remote-ended sessions.
- GUI/input timing and screenshare viewer state transitions were hardened with deterministic waits and regression coverage.

### CI

- Added a short Release performance gate for bounded screenshare pressure handling.
- Release validation now covers screenshare coexistence, packaging verification, and GUI smoke regressions.

### Packaging

- Windows installer and portable release assets for `0.3.0` are verified together with `SHA256SUMS.txt`.

## [0.2.0] - 2026-03-03

### Added

- Release validation checklist for build, install, upgrade, UI sanity, and tag readiness.
- Final `0.2.0` release notes draft under `docs/releases/`.

### Changed

- Session header and chat connection pill copy now use consistent `Connecting…` and `Reconnecting…` text.
- README now calls out the `0.2.0` release scope and current installer path.

### Fixed

- Windows screen-capture lifecycle smoke test no longer relies on fixed delays to detect settled logging.
- GUI smoke SendKeys input path no longer relies on fixed sleeps for text replacement or Enter send timing.

### CI

- CI builds installer and portable artifacts, verifies release assets, and uploads packaging diagnostics.
- CI adds a silent Windows installer install/uninstall smoke job.

### Packaging

- Release assets are verified against `VERSION`, including the portable ZIP, installer EXE, and `SHA256SUMS.txt`.
- Packaging diagnostics are uploaded even when installer packaging fails.
