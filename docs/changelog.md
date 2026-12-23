---
vault-doctor: skip
---

# Changelog

Notable versions; see `git log` for the full history. Commit messages in this project do
not follow conventional-commit syntax — versions are split into **Features**, **Fixes**,
**Security**, and **Refactors / infrastructure** by reading the message text.

> The middle of the history (v1.45 → v3.10.24) is not yet curated here — see `git log` for
> that range. The section below covers the recent v3.10 reliability arc; the v1.44 section
> and earlier follow it.

## v3.20.65 � Transfer startup and shutdown reliability (2026-12-23)

- Concurrent uploads coordinate directory creation to prevent false rejections and partial cleanup.
- Jobs waiting for their first source listing can queue once per idle recovery sweep on a busy site.
- Idle connection and release monitors can stop after the desktop dispatcher stops processing callbacks.
- See the [deployment review](releases/v3.20.65-deployment.md) for validation, rollout and remaining risks.

## v3.20.63 — Faster outage recovery, phone alerts (2026-12-22)

- Long outage holds end when the site's port reopens (opt-in TCP probes). Readable ntfy alerts
  with approval notices and `alerts.test`; the portable backup includes the wishlist.

## v3.20.51 — World Monitor, Discord and Streems tabs removed (2026-12-08)

- The three embedded-website tabs are gone from the dashboard, and with them the WebView2
  dependency. AI Agent is now tab 14.

## v3.20.47 — Problems list no longer reports settled conditions (2026-12-03)

- An IRC-only site is not reported as "FTP unavailable": its FTP is off on purpose.
- "Frozen decision still pending" entries are listed for seven days after the rejection, then
  drop off. The freeze itself is untouched and keeps blocking the change.

## v3.20.46 — Overview command deck (2026-12-03)

- The Overview opens with a dark command deck in every theme: an overall SYSTEM STATUS
  readout (NOMINAL / DEGRADED / ALERT / STANDBY), a large UTC clock with uptime, and seven lit
  annunciator tiles — servers, IRC, races, downloading, queued, completed, problems. It
  replaces the four stat cards.
- Overall status follows connectivity only (FTP sites and IRC). Open problems have their own
  tile, so a standing list of advisories does not hold the status at DEGRADED.
- Tiles for work in flight or needing attention pulse, and a slow light sweep crosses the
  deck; both stay still when Windows animation effects are off.

## v3.20.45 — IRC-only servers (2026-12-03)

- New per-server switch "IRC only (no FTP logins)" (`servers[].ftpEnabled: false`). The site
  makes no FTP connections — no mount, races, downloads, indexing or retries — while its IRC
  connection and announces keep running. Switching it on disconnects FTP without dropping IRC.
- IRC-only and disabled servers no longer count against the "connected servers" total or lamp.
- SITE INVITE needs an FTP login, so an IRC-only site cannot re-invite itself to
  invite-only channels.

## v3.20.44 — Light theme refresh (2026-12-03)

- Light is now the default theme for new installs, and an unrecognised theme name falls back
  to it. Existing settings are left alone.
- Indicator lamps: a SERVERS / DOWNLOADS / RACES / IRC / HEALTH strip in the status bar, a
  health lamp beside the logo, and lamps on stat cards, server rows, mount cards and race cards.
- Work in flight (downloads, races, live rates, CPU and pool meters) is drawn in a separate
  "live" colour. Red now means brand, selection or failure only.
- Motion: breathing lamps, a moving highlight on active progress bars, animated hover and
  selection on buttons, tabs and the sidebar, and a short fade when switching screens. All of it
  stays still when Windows animation effects are turned off.
- CPU, connection and pool meters are LED-segment bars in every theme; panels, cards, chips and
  toolbars have rounded corners in Light and Dark.
- Fixes: text boxes were padded twice (10px taller than the buttons and lists beside them);
  the Settings server list clipped its headers and rows; the selected sidebar tab made all of
  its page's text semi-bold; toolbar buttons stretched to the toolbar height; the wishlist
  Status column cut off "Completed"; the cast button's tooltip never appeared.
- `--screenshots` now also writes `binding-errors.txt` and a mid-animation Downloads frame.

## v3.20.27 — November 23, 2026

Site statistics now receive their full command timeout after borrowing a connection.

## v3.20.26 — CPSV cancellation and quarantine diagnostics (2026-11-16)

- Reject already-cancelled CPSV operations before marking an unused control
  session unsafe. Existing pending replies and in-flight cancellation still
  require quarantine.
- Retain the originating operation, last recorded protocol phase and caller
  cancellation status with pending sequences, including native download lanes,
  relay transfers and media streaming. Quarantine logs preserve the original
  fault and add this context without storing paths or remote reply text.
- Verify a cancelled native LIST sends no commands and returns the same healthy
  session without replacement logins; exercise diagnostics during blocked
  native data reads and TLS setup.
- See [release notes](releases/v3.20.26.md) for scope and remaining remote failures.

## v3.20.25 — release polling and request-fill boundaries (2026-11-13)

- Ignore calendar `MMDD` containers during release polling, preventing false
  release notifications and automatic races while preserving other short names.
- Keep ordinary queued races separate from request fills; admission deferrals
  retain pending requests without spending transfer-failure attempts.
- Restrict request-fill receivers to their explicit destinations, including
  duplicate announces and older persisted work with extra participants.
- Require the existing request parent before creating its release/subdirectories;
  never recreate a vanished server-owned request directory.
- See [release notes](releases/v3.20.25.md) for scope and operational limits.

## v3.20.24 — wait for recovering source pools (2026-11-12)

- Keep queued and fresh races waiting for an announced source during startup,
  including the interval before its pool factory is registered.
- Respect factory-owned login holds and wait for actual source-pool recovery
  after a hold expires, without spending request retries on inconclusive probes.
- Allow healthy announced alternatives, preserve intentional disconnect and
  configuration behavior, and retain destination, cleanup and expiry policies.
- See [release notes](releases/v3.20.24.md) for scope and verification context.

## v3.20.23 — fullscreen and FTP session recovery (2026-11-12)

- Prevent fullscreen close callbacks from attaching the video view twice; close
  the fullscreen window before disposing its dashboard player.
- Stop automatic source searches between commands instead of cancelling healthy
  FTP commands when another source wins or the traversal budget expires.
- Preserve relay sessions after a proven clean directory refusal before transfer
  commands begin, retaining quarantine for ambiguous failures.
- See [release notes](releases/v3.20.23.md) for scope and operational limits.

## v3.20.22 — fixed route chain (2026-11-11)

- Spread routes are ranked by measured speed by default; a new setting ranks
  them by a fixed site order instead (next hop first, skipping ahead lower,
  backwards last). It never forbids a route. See [release notes](releases/v3.20.22.md).

## v3.20.21 — race queue controls (2026-11-11)

- Spread tab: CLEAR QUEUE removes every race that has not started; STOP ALL also
  stops the running ones. A race you stop leaves the list instead of staying as
  a STOPPED card. See [release notes](releases/v3.20.21.md).

## v3.20.20 — request filler that fills (2026-11-11)

- The auto request filler detected requests but never filled one: fills sat in
  the ordinary race queue until they expired, targeted a section directory, and
  were never marked filled. It now opens a request on the sitebot's announce or
  the requests directory, takes the first exact source, races into
  `<requests>/REQUEST-<release>/<release>` at the front of the queue, and sends
  the filled command when the upload is complete. A fill starts only while the
  site's own request directory exists. See [release notes](releases/v3.20.20.md).

## v3.20.19 — growing download sources (2026-11-11)

- Stop retrying an obsolete FTP file size on every download lane. Refresh the
  inventory and wait without consuming retries only when the same source file
  is confirmed larger; unproven growth retains bounded failure handling.
- Drain peer readers and clear unconfirmed staging before replanning, preserving
  cancellation, native session quarantine and final-file completion checks.
- Add regression and native FTPS coverage for growth, persistence, recovery and
  peer cleanup. See [release notes](releases/v3.20.19.md).

## v3.20.18 — FTP recovery, TLS roles and metadata resilience (2026-11-10)

- Direct FXP assigns opposite TLS roles and resets reused sessions, preventing
  both peers from attempting the TLS client handshake. Role negotiation requires
  confirmation; unsafe replies cannot authorize further data commands or fallback.
- Disconnected standard listings retain their transport cause and discard unsafe
  scan sessions, including failures outside the IOException family.
- Source discovery and relocation probe matching dated mapping paths, with
  culture-independent UTC date folders.
- Metadata filters skip non-video releases and empty thresholds. Provider failures
  receive a shared one-minute retry delay; caller cancellation does not trigger fallback.
- Native smoke covers PWD stale-session recovery, genuine outages/reconnects and
  real GnuTLS listing disconnect/recovery. See [release notes](releases/v3.20.18.md).

## v3.20.17 — idle-login probes (2026-11-09)

- Use PWD keepalives and verify a second pooled session before declaring an outage.
- Distinguish races denied by every site's rules from missing section mappings.

## v3.20.16 — explicit dated section folders (2026-11-09)

- Support `{MMDD}` in configured section paths. See [release notes](releases/v3.20.16.md).

## v3.20.15 — recover spread participants safely (2026-11-09)

- Recovered server pools acquire per-site progress before becoming available to a
  running spread job, preventing missing-key failures when scheduling transfers.
- Existing progress survives pool replacement, and newly discovered sources keep
  their source role. Unexpected race failures retain diagnostic exception context.
- UI and completion readers snapshot participant collections while recovery adds sites.
- See [release notes](releases/v3.20.15.md) for the fix and its operational limits.

## v3.20.14 — preserve extraction fallback capacity (2026-11-06)

- External archive fallback retains a known unpacked-size reservation and the same
  disk-space recovery threshold instead of downgrading both to compressed size.
- Regression tests cover capacity lost before fallback and disk-full recovery after
  fallback starts. See [release notes](releases/v3.20.14.md).

## v3.19.5 — accurate retry and race-completion diagnostics (2026-11-02)

- Configuration refreshes distinguish scheduled retry deferrals from genuine mount failures and stop calling existing unavailable sites new servers.
- Race completion history includes sites that both supply and receive files, correcting false partial outcomes for initially incomplete sources. Historical records are retained.
- See [release notes](releases/v3.19.5.md) and [deployment evidence](releases/v3.19.5-deployment.md).

## v3.19.3 — defer scans and race starts during login holds (2026-10-30)

- Scans honor login-admission deadlines for empty pools, retain usable authenticated sessions,
  and preserve genuine post-borrow failures. This resolves the outage-driven warning flood.
- Held races and pool recovery wait for admission without repeatedly consuming race slots;
  queued requests remain durable and resume when eligible. See [release notes](releases/v3.19.3.md).

## v3.19.1 — persisted AI settings, login-hold scheduling and release gates (2026-10-29)

- AI commits hash the exact saved settings representation, preserving default-section omission
  and hook formatting. Proven v3.19.0 pending commits recover their audit evidence automatically.
- FXP scheduling waits for held endpoints' admission deadlines without burning file retries
  or blocking unrelated routes. Clean peers remain reusable before protocol starts.
- IRC alert regression teardown awaits the final asynchronous save, resolving the CI cleanup race.
- Releases require successful CI for the exact pushed source; CI and release builds compile
  the native smoke harness and test the release guard. See [release notes](releases/v3.19.1.md).

## v3.19.0 — data stewardship, least-privilege automation, crash-loop safe mode (2026-10-29)

- Verified DPAPI-protected copies of the control token and channel keys (originals kept for older
  builds); per-entry FiSH store validation and quarantine; Argon2id/AES-GCM portable backup.
- The existing control token keeps full access unchanged; opt-in scoped tokens with asynchronous
  local approval; append-only bounded call ledger with redacted arguments.
- Crash-loop safe mode that still updates and ends on its own; 24 h update probation that never
  blocks a newer hotfix; restart flags preserved.
- Review: 15 findings fixed before release (one partly: manual downgrades with non-default opt-ins),
  including a single bad /key entry wiping the FiSH store at the next start.
  See the [release notes](releases/v3.19.0.md).

## v3.18.1 — log-sweep fixes: zipscript markers, persisted relay routes (2026-10-29)

- The release monitor no longer reports zipscript status links (`[incomplete]-X`, `(no-sfv)-X`,
  `[no-nfo]-X`) as new releases. They were 62 of 309 detected releases in the retained logs, each
  a duplicate notification, feed row, auto-race attempt and wishlist pass.
- A route whose direct FXP failed stays on Relay across restarts (6 h TTL unchanged). Before,
  every restart re-probed siteb->sited and paid two fresh logins: 10 failed probes in 2 days.
- The native smoke harness compiles again; v3.18.0's certificate API change had broken it.
  See the [release notes](releases/v3.18.1.md).

## v3.18.0 — certificate decisions, flight recorder, Problems panel, statistics, release dossier (2026-10-29)

- A changed certificate parks only that server behind a local decision window; trust can't be
  accepted or bypassed via MCP, edits or restores; an unreadable pin store fails closed.
- Flight-recorder logging: saved levels kept, bounded redacted incident capsules, log console.
- Read-only Problems panel with previewed, click-only fixes; statistics page; per-release dossier
  with a side-effect-free "what would happen now" dry run; durable ops journal.
- Review: 14 findings fixed before release, including a parked server making races spin every 50 ms.
  See the [release notes](releases/v3.18.0.md).

## v3.17.1 — CLEAR DONE clears immediately again (2026-10-28)

- Spread tab CLEAR DONE removes finished race cards at once, like DISMISS. v3.17.0 routed it
  through the 10-second bulk Undo slot, so cards stayed on screen, closing the dashboard during the
  countdown dropped the clear, and another pending removal refused it. Race history is unchanged.
  See the [release notes](releases/v3.17.1.md).

## v3.17.0 — waiting reasons, IRC mentions and search, feed views, bulk Undo, collection gaps (2026-10-28)

- Read-only reasons, constraints and ETAs for queued races, parked downloads and offline sites
  (no "check now" bypass of login or health gates).
- Throttled, local-only IRC mention/PM notices and badges (sitebot and announce lines excluded);
  bounded background regex search over channel logs and DPAPI PM history.
- Saved feed views with unread counts; mute-in-feed only hides rows.
- Bulk actions with a 10-second Undo; explicit TMDB collection gaps with normal wishlist adds.
- Review: 13 findings fixed before release, including bulk queue removal acting on deselected rows.
  See the [release notes](releases/v3.17.0.md).

## v3.16.0 — CAM floor, nuke watch, hooks, SFV repair, Plex Watchlist (2026-10-28)

- Wishlist movies no longer grab CAM/TS/TC copies by default (items stay open); on-demand TMDB
  release dates.
- Passive nuke watch on recently owned releases (on); automatic PROPER/REPACK fixes are opt-in.
- Opt-in post-event scripts (hand-edited only; never via MCP or the agent) and webhooks; opt-in
  targeted SFV re-fetch; opt-in read-only Plex Watchlist import.
- Review: 19 findings fixed before release. The worst would have redacted every "64" (x264, H264)
  out of all nightly agent and AI Setup requests. See the [release notes](releases/v3.16.0.md).

## v3.15.2 — source discovery after merged announcements (2026-10-28)

- Prevent pathless or stale source hints from bypassing the configured directory
  search when a race starts or resumes; keep owned destination paths pinned.
- Add loopback regressions through actual race startup, including assertions that
  discovery does not write or erase remote content.
- See the [release notes](releases/v3.15.2.md) for details.

## v3.15.1 — remount scheduling and timed-setting ownership (2026-10-28)

- Honor account admission holds and deferred probes when scheduling failed mounts;
  prevent rapid retry loops and negative retry-delay messages.
- Relinquish timed-setting ownership on successful later edits, including rapid
  away-and-back changes between timer ticks.
- Isolate native smoke state and verify the default login budget over real FTPS.
- See the [release notes](releases/v3.15.1.md) for details.

## v3.15.0 — alert router, config history, agent accountability, library import (2026-10-28)

- One alert router behind the tray, with opt-in history, coalescing, quiet hours, a local digest and
  private push targets (all off; only severity, kind and server name leave the PC).
- Config saves carry attribution, and timed changes revert across restarts. Version history and labelled
  experiments are opt-in.
- The nightly agent declares expected effects and its outcomes are scored. No-op proposals and rule
  changes that fail a local replay are rejected; auto-revert is opt-in.
- Opt-in, dry-run-first library import into Plex-style paths with verified, never-overwriting moves.
- Review: 27 of 28 findings fixed before release, including the agent's replay gate, which over-rejected
  proposals, and run-voiding typed fields. See the [release notes](releases/v3.15.0.md).

## v3.14.0 — site health, login budget, race controls, series monitor (2026-10-28)

- Site health (on): a retry ladder that persists across restarts, one outage/recovery notice, a per-account
  login budget (8 per 5 min, ghost slot reserved) and learned announce-silence alerts.
- Race Reset, queued site edits, confirmed owned cleanup, Re-race, and own-account nuke alerts.
- Opt-in wanted decision windows, index sweeps and per-show series monitoring with season plans.
- Review fixes: the idle race-login lane no longer storms the source site with logins; no local state
  file can hold logins, races or IRC joins; a bare 421/450 is not a two-hour BNC hold; truncated nuke
  names never hold races. See the [release notes](releases/v3.14.0.md).

## v3.13.0 — size-aware race queue, scored quality, sitebot events (2026-10-28)

- Race queue uses highest-response-ratio ordering with ageing and merges duplicate announces'
  source hints (both on); synthetic replay median wait 2,469 s → 687 s.
- Opt-in scored quality profiles with floor, cutoff, upgrades and pending-copy dedupe.
- Typed events from trusted sitebots feed queue sizing, verified race outcomes and a new
  `spread.report` MCP tool; decision consumers stay opt-in. See the [release notes](releases/v3.13.0.md).

## v3.12.0 — feature-gap review, Phase A defects (2026-10-28)

- **Security:** one outbound redactor for every AI request (structural plus a final value scan,
  fail-closed). The control-API token and FiSH channel keys no longer reach the model; the token
  can be regenerated from the MCP settings panel.
- IRC announces feed the wishlist (excluded categories no longer blind it); relocated releases
  are recovered; Default quality is honoured; `TV`/`Movies` category paths without double nesting.
- Races resume after a stall or the absolute cap, behind fresh releases. Owned partials are wiped
  before the 12 h auto-nuke, but only with positive evidence that they are incomplete. Unknown
  winners no longer drive agent changes.
- An authentication circuit breaker stops retrying rejected passwords. Settings edits apply live
  unless the connection, mount, TLS or pool sizing changed. Overview refreshes again.
  See the [release notes](releases/v3.12.0.md).

## v3.11.32 — SITE DISKFREE verdict owned by the mount (2026-10-26)

- Stop re-sending `SITE DISKFREE` every 30s to servers that answer `500`
  (1,278 sends in 7.2h, 54% of all 5xx replies, each borrowing a main-pool login).
- Stop a single borrow timeout from disabling drive free-space reporting for
  the life of the mount. See the [release notes](releases/v3.11.32.md).

## v3.11.30 — deferred TLS cleanup and accurate timeout diagnostics (2026-10-26)

- Reclaim native TLS resources after a timed-out read eventually drains, while
  preserving the lock that prevents teardown during native I/O. Reject new
  operations once disposal starts and allow only one teardown owner.
- Attribute transfer setup failures only to connections that were not acquired;
  use the effective account capacity and avoid speculative ghost-login advice.
  See the [release notes](releases/v3.11.30.md).

## v3.11.29 — TLS read failure recovery (2026-10-23)

- Report native GnuTLS read failures as transport `IOException`s, preserving the
  original exception and marking the failed session unusable. Search retries and
  spread scan quarantine can now recognize the read-side failure already
  documented in v3.11.28's remaining risks.
- Cover synchronous/asynchronous reads and the search retry boundary with
  regression tests while preserving caller cancellation and unrelated errors.
  See the [release notes](releases/v3.11.29.md).

## v3.11.28 — honest transport failures and download-lane stalls (2026-10-23)

- Report a GnuTLS send on a dead connection as an `IOException` naming the
  GnuTLS error (e.g. `GNUTLS_E_PUSH_ERROR (-53)`), and mark the session
  unusable. FluentFTP.GnuTLS 1.0.38 surfaced it as
  `ArgumentOutOfRangeException: sourceIndex ('-53')` and left the session
  flagged usable.
- Stop counting local waits as network stalls in multi-stream downloads: time
  blocked in a disk write no longer trips the 90s "No data" watcher, and writes
  slower than 10s are logged as disk saturation.
- A lane re-borrowing a busy main pool now backs off instead of failing, so it
  is no longer retired with "The operation was canceled". A stalled open is
  reported as `Could not open <file> within 90s`. See the
  [release notes](releases/v3.11.28.md).

## v3.11.27 — direct FXP completion validation (2026-10-22)

- Require successful completion replies from both servers before crediting a
  direct FXP transfer. Server failures remain failures, with conservative
  connection quarantine, and timeouts cannot mark a direct route successful.
- Preserve cancellation and the shared completion deadline. Relay's separate
  byte-count checks and known glftpd completion behavior remain in place.
- Add regressions for completion rejection, reply draining, timeout and
  cancellation. See the [release notes](releases/v3.11.27.md).

## v3.11.25 — pool initialization, duplicate-source safety and updater status (2026-10-21)

- Preserve pool capacity and login accounting when initialization overlaps a
  borrow, cancellation or disposal during a remount.
- Exclude unverified duplicate copies from onward transfers and SFV reads;
  preserve duplicate suppression when the source grows.
- Keep native updater termination while reporting the actual install outcome.
  See the [release notes](releases/v3.11.25.md) for behavior and validation scope.

## v3.11.23 — cancellation and source-discovery evidence (2026-10-20)

- Preserve caller cancellation across account-login permit waits. A finished
  race's background borrow no longer creates a false login-cap cooldown or
  spends the ghost-connection recovery budget. Interrupted native probes still
  enter deferred quarantine.
- Require a complete negative source sweep before reporting a release absent.
  Failed probes and missing/disposed pools keep discovery inconclusive, with
  accurate counts and the existing five-minute retry suppression.
- Add pool cancellation and loopback discovery regressions. See the
  [release notes](releases/v3.11.23.md) for causes and validation scope.

## v3.11.21 — reliable search deadlines and tray recovery (2026-10-19)

- Preserve the timeout/partial-result status when a listing completes before
  deadline cancellation reaches the linked traversal token. The regression
  explicitly reproduces the callback ordering behind the intermittent failure.
- Contain the known Windows tray-tooltip update rejection and preserve the latest
  text for shell recreation, without suppressing unrelated exceptions.
- Document release worktrees outside OneDrive and retain the standard signed
  release pipeline. See the [release notes](releases/v3.11.21.md) and
  [deployment report](releases/v3.11.21-deployment.md).

## v3.11.20 — release-directory rule covers music and game names (2026-10-16)

- 3.11.19 recognised a release only by a digit plus `.`/`_` separators. After it was
  deployed, siteb still listed 632 hyphen-only music and digit-less game releases in
  11 minutes. The rule is now: a `-GROUP` tag with a letter, and three or more
  `.`/`_`/`-` tokens. Replaying 20,714 production release names, it recognises 99.7%
  and keeps all 20 category folders as containers.
- See the [release notes](releases/v3.11.20.md) and the [deployment report](releases/v3.11.20-deployment.md).

## v3.11.19 — search crawls stop listing inside releases (2026-10-16)

- The search index and live search no longer list inside scene release directories. They
  still index the release, but skip its Sample, Subs and CD1 folders. siteb's index,
  which listed every release one at a time over its only main-pool login and never finished
  (12,096 `/recent/flac` listings in four hours), now needs one listing per category.
- Categories, boxsets, date directories and names with spaces are still descended into.
  Race scans, FXP copies and deletes are unchanged.
- See the [release notes](releases/v3.11.19.md).

## v3.11.17 — recovery probes under FTP pool contention (2026-10-16)

- Source relocation uses an available main or spread connection instead of waiting
  repeatedly on a busy main pool. An unavailable connection or failed probe cannot
  establish that the remote release is missing; damaged sessions are quarantined.
- SITE NUKES can borrow the spread connection after a bounded main-pool wait.
  Borrow deadlines defer polling without opening the remote-command breaker;
  actual command failures and deadlines still retain their existing cooldown.
- Add loopback and native FTPS regressions for occupied pools and incomplete
  relocation evidence. Give the existing UDP tracker test enough retry time
  under full-suite scheduling pressure without changing its protocol assertions.
- See the [release notes](releases/v3.11.17.md) and
  [deployment report](releases/v3.11.17-deployment.md) for validation and risks.

## v3.11.11 — industrial terminal UI and source recovery lifecycle (2026-10-15)

- Redesign Cyberpunk with graphite surfaces, monospace type, restrained mint/lime
  accents, square inputs and buttons, compact navigation and quieter effects.
- Reorganize the dashboard around compact connection/throughput panels, a complete
  health strip and an operations journal. Tighten race/download rows and settings
  forms, retaining existing actions and bindings at normal and minimum sizes.
- Track and drain source-relocation work when a race exits. Pending borrows stop,
  active FTP commands finish, and late results cannot change the retired race.
- Propagate that lifetime through alternate-source searches without cancelling
  commands already on the wire. Preserve normal search cancellation and deadlines.
- Add behavioral regressions for occupied pools, duplicate migration requests,
  late search results and search traversal shutdown. See the
  [release report](releases/v3.11.11.md) for the log audit and validation results.

## v3.11.8 — watched archive recovery after restart (2026-10-14)

- Register persisted skipped archives with the live recovery ledger, so newly
  arriving or resized volumes clear stale duplicate/retry state after a restart.
  Unchanged and unreadable archives stay parked.
- Add regressions through the actual persisted-skip and watcher paths, including
  new-volume arrival, file growth and periodic-sweep registration. See the
  [release report](releases/v3.11.8.md) for validation and deployment results.

## v3.11.7 — statistics refresh contention and release verification (2026-10-14)

- Treat a statistics refresh's connection-borrow deadline as a normal skip,
  preserving the last statistics and retrying later. Command and listing failures
  still log warnings and quarantine affected connections.
- Add loopback regressions for an occupied pool, recovery after the lease returns,
  and genuine command timeout/transport failures.
- Audit production logs and validate the recent pool-remount, missing-drive and
  updater-backup fixes. See the [release report](releases/v3.11.7.md) for build,
  regression, smoke, signed deployment and production-health evidence.

## v3.11.1 — STREAM MATRIX UI for multi-stream downloads (2026-10-14)

- **Features**
  - Cyberpunk **STREAM MATRIX** live view on the Downloads tab: a segment grid coloured by the lane that fetched each block, with write heads and resumed bytes shown; a lane table; and a 60 s throughput sparkline. Fed by a read-only transfer snapshot.
  - Neon lane chips on download rows.
  - A dedicated Settings → **STREAMS & UPLINKS** tab holding every multi-stream option, the global speed limit, Slow mode, and uplinks with usage bars against each allowance and a reset.
- **Fixes** (Codex UI review)
  - The ETA no longer overflows during a stall, which used to freeze the matrix.
  - A late progress report no longer resurrects a finished download's matrix.
  - The uplink table stays readable at the Settings window's minimum width.
- Also ships the project-review fixes already on master (`0796c63`: transfers, mounts, AI settings).

## v3.11.0 — MCP automation + multi-stream / multi-network downloads (2026-10-14)

- **MCP automation** — local MCP server for Claude Code, Claude Desktop and Codex over the authenticated loopback control API; see the [release notes](releases/v3.11.0.md) and `docs/mcp.md`.

### Multi-stream / multi-network downloads

Inspired by [plexo](https://github.com/anmolkapil/plexo). Downloads only. FXP racing is untouched, apart from lending its idle login (below).

- **Features**
  - FTP release downloads run over a work-stealing multi-lane engine. Lane 1 is the main connection. Lane 2 is the site's race login, borrowed only while the site has no active, starting or queued race, and handed back within about a second (CPSV sites). Lanes mostly take whole RAR volumes, so they finish on clean 226s; files are split only at the tail.
  - Downloads can combine several internet connections, e.g. Ethernet plus a phone tether. CPSV data sockets bind to the chosen uplink. No ticked uplink means the default route only, so nothing changes until you opt in.
  - Staged `.gdpart` files with validated resume: FTP uses SIZE+MDTM and HTTP uses ETag/Last-Modified, so a resume never splices two versions together. Files take their final name only once the server confirms EOF.
  - Pacing: one app-wide total limit, Slow mode (tray), per-server and per-network limits. Data allowances per network per day, week or month; when every selected network is over its allowance, downloads park instead of failing.
  - HTTP update downloads use ranged multi-connection lanes, with the old single GET as fallback. Torrents get the speed caps.
  - Settings: a Networks & streams group on Performance (replaced by a dedicated tab in v3.11.1).
- **Fixes**
  - Connection pool: a borrower waiting at capacity is woken when a connection is discarded. Before, it could wait forever for a connection that would never come back.
- Plan: `docs/superpowers/plans/2026-10-14-multistream-downloads.md`. Reviewed cross-model with Codex over 4 rounds.
- **Behavior change:** the global download speed limit is now shared across all servers. It used to apply to each server separately.

## v3.10.155 — verify growing-source recovery and production health (2026-10-13)

- Add regressions through scan-result processing, transfer selection and progress accounting for a source file that grows after an earlier delivery. A smaller destination must become eligible for transfer again and regain ownership only at the full observed size.
- Review retained logs, validate the build and native/UI smoke tests, and verify the signed release and installed application. No new application defect was established; application behavior is unchanged apart from the release version.
- See the [release report](releases/v3.10.155.md) for findings, validation and remaining external service/storage conditions.

## v3.10.154 — verify source relocation over native FTPS (2026-10-12)

- Add native FTPS regression coverage for source relocation, including a move while the old directory remains present and fallback probing over a reused connection.
- Audit production logs and recovery, rerun regression and runtime smoke tests, and verify the signed release and installed application. This is a validation release; no new application defect was established by the retained logs.
- See the [release report](releases/v3.10.154.md) for evidence and remaining external service/storage conditions.

## v3.10.153 — follow a mid-race source relocation immediately (2026-10-10)

- When a source moves a release mid-race (`/incoming/x` → `/recent/x`), probe the watch-path location first and reuse one connection for the probe, instead of 15 sequential section-dir probes. Measured cost before the fix: 17–19 seconds per relocation.
- A 550 while the old directory still lists (cross-filesystem move in progress) now follows the release when it already exists at the new location, instead of being called transient and failing every remaining file until the next scan.
- See the [release report](releases/v3.10.153.md).

## v3.10.152 — refresh restarted directory listings on open handles (2026-10-09)

- Reload a directory handle's listing when Windows restarts enumeration. Previously the handle retained its first snapshot even after the shared cache was invalidated, so deleted files could remain visible and newly created files could stay absent until the handle closed.
- Preserve the snapshot for paged continuations so a change between pages does not skip or duplicate entries.
- See the [release report](releases/v3.10.152.md) for reproduction, regression and smoke tests, deployment verification, and remaining external conditions.

## v3.10.151 — reject stale cache writes and clarify AI audit output (2026-10-09)

- Reject directory listings fetched before a later invalidation, classify malformed AI proposals accurately, and provide an explicit heading when the model returns no brief.
- See the [release report](releases/v3.10.151.md).

## v3.10.150 — preserve search results after an FTP root listing failure (2026-10-08)

- Preserve the FTP root `/` during search-index refresh and retain cached entries when its listing fails. The previous recovery logic handled named subdirectories but missed the root, allowing a single transient root failure to empty the cache.
- See the [release report](releases/v3.10.150.md) for log findings, regression and smoke tests, deployment verification, and remaining external conditions.

## v3.10.149 — Relay deadline attribution; search index survives transport failures (2026-10-08)

- Report the deadline that actually cancelled an FXP transfer. A Relay reaching its independent total-duration limit could previously be reported as having made no progress for 180 seconds, even while bytes were flowing.
- Share the Relay duration calculation between enforcement and diagnostics, preserving existing timeout values, progress re-arming, cancellation and retry behavior.
- Search-index crawl no longer publishes a degraded index or hammers a failing pool. On 2026-10-07 a burst of machine-wide ephemeral-port exhaustion (WSAEADDRINUSE 10048) failed 1151 sited listings in one crawl: the hourly index dropped ~1100 entries for an hour, and the crawl's repeated borrows re-logged in until sited's 6-login cap answered 530, tripping a 90s BNC cooldown that broke one NewReleaseMonitor poll and the ConnectionMonitor keepalive. The crawl now aborts after 5 consecutive listing failures and keeps the previous index; sporadic failures carry the previous index's entries under the failed directory forward.
- See the [release report](releases/v3.10.149.md) for log findings, validation, deployment and remaining external conditions.

## v3.10.148 — Relay transfer ceiling measures inactivity, not wall time (2026-10-07)

- The 180s per-transfer ceiling was a wall clock, so Relay volumes larger than ~180s at the route's speed could never finish: all 13 "FXP transfer timed out" warnings on 2026-10-04..06 were siteb -> sited relays still streaming at ~2.4 MB/s (one at 496.9 of 500 MB), each re-sent from zero. Relay progress now re-arms the ceiling, so it fires only after 180s with no bytes; total duration stays bounded by FxpTransfer's 20x relay deadline. Server-to-server modes keep the wall-clock ceiling.
- The timeout warning now reads "no progress for 180s" when that is what fired.
- Widened timer margins in two ceiling re-arm tests that flaked under release-build load.
- See the [release report](releases/v3.10.148.md).

## v3.10.147 — validate every Relay completion and preserve cancellation (2026-10-06)

- Reject a Relay that ends below a known source size even when the FTP completion replies report success. Previously only the failed-reply path checked the size, allowing a short file to acquire ownership and delivery credit.
- Preserve caller cancellation while reading completion replies; a full byte count no longer turns cancellation into transfer success. Keep measured bytes available when completion fails.
- See the [release report](releases/v3.10.147.md) for log findings, regression and smoke tests, deployment verification, and external service/storage risks.

## v3.10.146 — a truncated Relay transfer is no longer counted as delivered (2026-10-06)

- Relay mode counted any source-data EOF as full delivery and forgave a failed completion reply whenever at least one byte moved. On 2026-10-05 a 400,000,000-byte volume was logged `FXP complete` after 81,821,696 bytes, inflating delivered counts, speed statistics and telemetry until a later rescan re-raced it. Completion-reply forgiveness now requires the relayed byte count to reach the listed source size; a short relay is a failed transfer and is retried normally.
- See the [release report](releases/v3.10.146.md).

## v3.10.145 — require review for upload roles and report unknown win rates (2026-10-05)

- Treat missing winner observations as unavailable, not losses, in race and section activity digests; report destination file ownership separately.
- Require explicit review for AI `downloadOnly` changes, preventing unsupported autonomous changes to upload eligibility.
- See the [release report](releases/v3.10.145.md) for the persisted configuration incident exposed by restart, recovery, validation and deployment.

## v3.10.144 — reliable race admission, final counts and metadata completion (2026-10-05)

- Keep race requests represented while moving from the queue into active work, and reserve capacity and duplicate identity during startup.
- Reconcile final delivery counts before history and telemetry are recorded; completed races could previously report one file short of their actual delivery.
- Stop torrent metadata progress reporting when the fetch completes, removing an artificial five-minute wait after successful screening.
- See the [release report](releases/v3.10.144.md) for root causes, regression and smoke tests, deployment verification and remaining external conditions.

## v3.10.143 — persist the spread race queue across restarts (2026-10-03)

- Save queued and in-flight races, restore interrupted work with age/resume limits, and retain queued requests while their pools are unavailable.
- See the [release report](releases/v3.10.143.md). Version 3.10.144 closes gaps during concurrent admission.

## v3.10.142 — intended exits are not crashes; full FXP ceiling for queued files (2026-10-02)

- Record an intended exit (`EXITING:` in `.running`) before teardown starts: in `OnExit`, on Windows restart/logoff (`OnSessionEnding`) and on tray Exit. The watchdog no longer relaunches GlDrive into a shutting-down OS or after the user quits, and the next start no longer warns or shows a "did not complete" balloon.
- Re-arm the per-transfer FXP ceiling when the protocol starts, so time spent queued for server gates and the pool borrow no longer eats a file's 180-second budget.
- See the [release report](releases/v3.10.142.md) for deployment evidence and the October 2 build, regression, runtime smoke, package-integrity and production-health revalidation.

## v3.10.141 — distinguish CPSV data-channel stalls from cancellation (2026-10-01)

- Report the data connection or TLS handshake's own deadline as a transport failure. Preserve genuine caller cancellation, let downloads use their retry path, and let failed direct FXP probes fall back to relay.
- Record the actual transport cause in transfer logs and telemetry instead of attributing a ten-second setup stall to the 180-second transfer ceiling.
- See the [release report](releases/v3.10.141.md) for the original deployment and the October 1 build, regression, runtime, package-integrity and production-health revalidation.

## v3.10.140 — enforce AI change targets and audit actual values (2026-09-30)

- Resolve server IDs, array indexes and validator aliases against real configuration fields for stale-value checks and frozen settings.
- Record actual before/after values when applying clamped changes; permit a safe single concurrent race, validate request-filler subfields, and reject malformed server paths and null skiplist appends.
- Report rejected undo accurately and block list inverses that could overwrite a neighboring rule; preserve the original audit entry for manual recovery.
- See the [release report](releases/v3.10.140.md) for findings, validation, deployment and external conditions.

## v3.10.139 — align AI proposals with validators (2026-09-30)

- Recognize real configuration field names and camelCase proposal objects, support section trigger patches, reject no-effect mutations and explain rejected changes in the next AI prompt.
- Released from `ceaf6a2`; v3.10.140 completes stale-value, freeze-path and applied-value handling.

## v3.10.138 — attribute FXP transfer deadlines and release their tracking (2026-09-29)

- A transfer that hits its per-transfer ceiling while the race continues is now logged as a timeout (file, route, elapsed, bytes moved), poisons its mid-command sessions and counts against the file/route retry limit. It was previously reported as "FXP job cancelled mid-transfer" and never counted.
- The active-transfer entry is released on every exit path. A thrown transfer used to leave a phantom that stalled the race's end-of-job drain for 60 s, masked stale-slot detection and showed a transfer on the dashboard that no longer existed.
- Cancelled and timed-out transfers now write a telemetry row (`abortReason: "cancelled"`). Aborted rows are excluded from the AI digest's throughput matrix.
- See the [release report](releases/v3.10.138.md).

## v3.10.137 — recover nuke polling and exclude unavailable search entries (2026-09-28)

- Nuke polling skips disconnected mounts, bounds the entire operation, quarantines interrupted protocol sessions and retries after a circuit-breaker cooldown. Shutdown cancels polling and overlapping runs are suppressed.
- Cached, live and SITE SEARCH results exclude explicit `[NUKED]-` status entries while preserving real titles and group names containing NUKED.
- Read-only screenshot rendering leaves production transfer-speed history unchanged.
- See the [release report](releases/v3.10.137.md) for log findings, tests, deployment and remaining external conditions.

## v3.10.136 — park archives until extraction space is available (2026-09-25)

- Check available output space before automatic extraction, park disk-full failures without consuming retries, and recheck parked paths during the watch sweep. See the [release report](releases/v3.10.136.md).

## v3.10.135 — reject removal announces and complete multipart readiness (2026-09-25)

- Reject explicit IRC deletion/nuke event labels before custom or built-in new-release matching, deduplication and learning. Loose section/name rules previously queued races for releases that had just been deleted.
- Extend extraction readiness and retry fingerprints to modern `.partNN.rar` sets; detect missing classic volumes across `.r99`/`.s00`, and accept valid SFV entries separated by spaces or tabs. All RAR inputs pass the shared sampler.
- See the [release report](releases/v3.10.135.md) for validation, deployment and remaining dependency/storage conditions.

## v3.10.134 — wait for known missing archive volumes (2026-09-24)

- Reject quiet-but-incomplete classic RAR sets when gaps or SFV declarations prove volumes are missing. This prevents incomplete input from being incorrectly recorded as corrupt. Version 3.10.135 extends coverage to modern multipart naming and the classic numbering boundary.

## v3.10.133 — recover BNC account stats (2026-09-24)

- Stats fallback uses the shared CPSV-aware listing operation on the same borrowed connection, including its failure quarantine. Command or data-channel exceptions no longer become a six-hour no-access cache entry.
- Native refusal/recovery and clean-miss regressions pass, as does a read-only probe against the live BNC. Includes v3.10.132's sole-receiver correction. See the [release report](releases/v3.10.133.md).

## v3.10.132 — handle an already populated sole receiver (2026-09-24)

- Discovery of a release on the sole receiving site now completes as a no-op when all peers are download-only. Previously the earlier two-site minimum check reported a configuration failure before reaching the existing already-present handling. Other missing or restricted destinations remain failures.
- Six new regression cases and a native FTPS reproduction cover the correction. See the [release report](releases/v3.10.132.md) for validation, deployment and remaining external issues.

## v3.10.131 — keep the watchdog outside its launcher's job (2026-09-23)

- Spawn the watchdog with job breakaway where permitted so terminating an automation session cannot kill both app and watchdog. See the [release report](releases/v3.10.131.md).

## v3.10.130 — keep server status directories out of search (2026-09-23)

- Cached and live search skip bracketed zipscript completion/progress directories before indexing or listing them. This removes recurring `550 Bad directory components` failures and prevents those markers aborting live search before later releases are visited. Real COMPLETE release names and bracket-prefixed releases remain searchable.
- Release build, 1,379 regression tests, 24 native FTPS/WinFsp checks, 15 WPF renders and eight baseline API checks passed. SITEC and T: remain unavailable external dependencies. See the [release report](releases/v3.10.130.md).

## v3.10.129 — one AI self-tuning run per daily slot (2026-09-22)

- The agent's missed-run check asked "has it been 23 hours?" instead of "did a scheduled slot pass without a run?". Any reschedule (clock sync, resume, restart) in the hour before 04:00 read yesterday's 04:04 run as missed, caught up, and then ran the 04:00 slot again minutes later — two LLM calls, two change budgets and two `DryRunsRemaining` decrements (2026-09-13, 09-14, 09-22). A late catch-up was likewise followed by the regular slot five hours later (09-20/21). Scheduling is now slot-based: a run within 12 hours before a slot serves it.
- 1,377 regression tests, the Release build and 22 native FTPS/WinFsp checks passed; three mutants of the new schedule were all killed. See the [release report](releases/v3.10.129.md).

## v3.10.128 — preserve useful diagnostic history (2026-09-22)

- Move routine race scan, successful FiSH decryption, and stats polling diagnostics to Debug. Scan details alone accounted for over 80% of Information events in the reviewed log. Transfer outcomes and failure diagnostics keep their existing visibility.
- Stop logging raw account-stat and LIST trailer response bodies. Parsing and dashboard behavior are unchanged.
- All 1,374 regression tests, the Release build, 22 native FTPS/WinFsp checks and 15 WPF renders passed. SITEC's unreachable FTP endpoint and the absent T: download drive remain external issues. See the [release report](releases/v3.10.128.md).

## v3.10.127 — stale race listings no longer revoke completed transfers (2026-09-21)

- A destination LIST snapshotted before a transfer completed, but applied after it, made the ownership prune treat the just-delivered file as deleted; the race re-selected it and re-sent it into a dupe-skip (55 times on 2026-09-21, every one matching this ordering). Completions now stamp an ownership epoch that each listing captures before it runs, and a listing can no longer revoke — by absence or by a partial mid-upload size — ownership confirmed after it started.
- 3 new regression tests (1,374 total), 4/4 compiling mutants caught. See the [release report](releases/v3.10.127.md).

## v3.10.126 — preserve healthy FTPS sessions (2026-09-21)

- Disable FluentFTP's transaction-count session recycling alongside its automatic reconnect policy. Healthy sessions no longer fail at the default TLS transaction limit, interrupt CPSV sequences, or churn pooled logins.
- A native regression reproduced the production exception before the fix, then passed 800 commands on one session without re-login. All 1,371 regression tests and 22 native FTPS/WinFsp assertions passed. See the [release report](releases/v3.10.126.md).

## v3.10.125 — pool-owned reconnects (prerelease, 2026-09-18)

- Prevent FluentFTP from logging in outside the shared login gate. Version 3.10.126 completes this change by also disabling transaction-count recycling.

## v3.10.124 — check download destination before FTP access (2026-09-18)

- Check for an absent destination drive before listing the remote release. A network outage can no longer consume the retry budget of a download that should be parked waiting for its drive.
- Two lifecycle regressions cover fresh and exhausted retry budgets, repeated checks after restart, and persisted queue state. All 1,368 tests, the Release build and native FTPS/WinFsp smoke checks passed. See the [release report](releases/v3.10.124.md).

## v3.10.123 — transport outage backoff (2026-09-17)

- Classify DNS and unreachable network/host failures separately, back off connection creation, and suppress misleading ghost-session advice and repeated stack traces during transport outages.
- Added 22 regression cases; the v3.10.124 full regression run includes these checks.

## v3.10.122 — complete auto-race skip attribution (2026-09-16)

- The "No viable destination" auto-race skip now names sites dropped earlier for a missing section mapping or a rules/metadata denial. Every tv-sports skip had blamed only the download-only source, while the fixable cause (sited has no [tv-sports] section) was never logged.
- 1,344 regression tests (four new, wiring mutation caught) and the Release build passed. See the [release report](releases/v3.10.122.md).

## v3.10.121 — startup evidence and scan cancellation (2026-09-16)

- Do not infer an unexpected exit from heartbeat age after planned downtime. Preserve previous running-marker evidence and report it after logging initialization; describe unknown exit causes accurately.
- Propagate spread-scan shutdown cancellation without attempting another pool or recording it as contention. Internal deadlines still allow fallback.
- All 1,340 regression tests, Release build, native FTPS/WinFsp smoke and 15 WPF renders passed. See the [release report](releases/v3.10.121.md) for deployment evidence and remaining external failures.

## v3.10.119 — FiSH diagnostic privacy (2026-09-15)

- Removed secret-key fragments from successful/failed message decryption and both DH1080 exchange completion logs. Eight-character keys were previously fully reconstructable from the supposed mask.
- Nine behavioral regressions cover rendered and structured diagnostics; 1,324 tests, the Release build, native FTPS/WinFsp smoke and WPF render checks passed. See [release report](releases/v3.10.119.md) for evidence and remaining external failures.

## v3.10.117 — notification polling recovery (2026-09-14)

- Internal data-channel cancellation no longer permanently stops notification polling. Only requested shutdown ends the loop.
- Notification listings use the shared FTP operations so unclean failures quarantine connections with a cause, while clean rejections remain reusable.
- Incomplete category polls preserve snapshots and successful categories, report the failed path and server, and activate the existing retry backoff. Six recovery regression cases and three native notification smoke assertions added. See [release report](releases/v3.10.117.md).

## v3.10.116 — attributed poisoned discards (2026-09-11)

- Every poisoned connection now carries the reason it was poisoned (`PooledConnection.Poison(reason)`), and the pool prints it on the quarantine line: `poisoned-discard: scan LIST /x: data-channel deadline` instead of a bare `poisoned-discard` for all 28 poison sites alike. A structural test rejects any new bare `Poisoned = true` in production code.
- A deadline inside a scan LIST (data TCP connect, data TLS) no longer reports as "main pool exhausted": it spent a login, so it is wrapped as `ScanListingFailedException`, logged with its cause, and classified as a fault rather than contention.
- A failed `ABOR` after a Relay dupe-skip (the only way a dupe-skip spends the source login; 3 of 248 on 2026-09-10/11) is now logged at Information with the exception type. See [release report](releases/v3.10.116.md).

## v3.10.115 — connection health verification (2026-09-11)

- Reject negative or incomplete FTP NOOP replies, verify reconnect health before reporting recovery, and propagate shutdown cancellation without false connection-loss events.
- Include server and failure reason in connection-monitor diagnostics. Add 11 regression cases and a native FTPS rejection/recovery smoke test. See [release report](releases/v3.10.115.md) for validation and remaining remote-server failures.
- Preserve significant trailing zero bytes in DH1080 public keys. Twelve deterministic cases cover a crypto failure exposed by CI, including both ECB/CBC message round-trips and standard/FiSH wire formats.

## v3.10 — AI self-tuning revival, extractor & auto-update reliability (2026-07)

### Features
- **v3.10.53** — `NeverSource`, the mirror of `DownloadOnly`. `DownloadOnly` bars a site
  from being a DESTINATION; there was no way to say the opposite — "seed this site, never
  leech from it". A site can enter the source role by three independent routes, so the flag
  is enforced in all three or it leaks in through the side door: Phase 1 discovery (the site
  simply has the release — its path is still recorded so it can receive, it just isn't
  counted as a source), `FindBestTransfer`'s per-file route scoring (with a `neverSource=`
  counter in the skip summary so a stalled race says why instead of only "0 candidates"),
  and `SpreadManager`'s mid-race alternate-source failover. Editable per site in the server
  dialog.
- **v3.10.52** — a loopback control API and a per-race detail expander. Starting or
  inspecting a race previously required the WPF Dashboard, and driving the tray icon
  through UI Automation is unreliable (the notification-area flyout breaks the element
  tree between calls), so there was no scriptable way to re-run a race that had failed.
  `ControlApi` binds **only** `http://127.0.0.1:{port}/`, requires
  `Authorization: Bearer <token>` compared in fixed time, additionally refuses any request
  whose remote endpoint is not loopback, and is **off by default** with the token minted on
  first enable and never logged. Endpoints: `GET /status`, `GET /sections`, `GET /races`,
  `GET /races/{id}` (full detail), `GET /history?limit=N`, `POST /races {section,release}`,
  `POST /races/{id}/stop`. The same `SpreadJob.GetDetail()` snapshot backs a new expander on
  each card in the Spread tab: every file with its owners, who's still missing it, what's in
  flight and to where, per-route failure counts, plus per-site resolved path, backoff state,
  MKD/dirscript denials and credit denials. The snapshot copies several dictionaries under
  the job's locks, so it is taken **only while a card is expanded** rather than every tick
  for every card.

### Security
- **v3.10.60** — a caller could erase the log. `POST /races` had no length validation, so a
  2,000,000-character `section` was accepted (`202`), started a real race, and was written
  to `gldrive-{date}.log` as a single 2,000,172-byte line. The log rolls at 10 MB keeping 3
  files, so about five such calls erase every trace of what the app was doing — the same
  evidence-destruction that already cost this project a day of history twice (v3.10.47,
  v3.10.54), except with a caller holding the pen. `section` and `release` are now bounded
  (128 / 512 chars) *before* they reach either the race engine or the logger, and the
  ordering is pinned by test. Request bodies are capped at 64 KB and refused with `413`
  rather than parsed truncated and blamed on the caller's JSON — `ReadBodyAsync` used an
  unbounded `ReadToEndAsync`, and a 20 MB body took the app from 238 MB to 585 MB resident.
  Found by driving the live API against the running app, not by reading code.
- **v3.10.58** — the IRC trace redacted exactly one command. `IrcClient` special-cased
  `PASS`, so `JOIN #chan <key>` wrote the FiSH channel key — the key deliberately kept
  DPAPI-encrypted in `fish-keys-{serverId}.json` — as cleartext into the log, and the
  inbound trace had no redaction at all while the server echoes the key back in `MODE` and
  `324 RPL_CHANNELMODEIS`. Enabling Verbose to diagnose an IRC fault would have dumped every
  channel key and services password to disk. `IrcLineRedactor` now keys on *which parameter
  of a command is a credential* rather than a list of commands observed to leak — the same
  enumeration-vs-defining-property mistake that left the zipscript sidecar filter broken for
  a month (v3.10.44). Separately, `GET /sections` returned `perServer` as the whole
  `SpreadSite.Sections` map, handing every site's real remote directory layout to anything
  holding the token; it returns keys only, which is all the endpoint's stated purpose needs.
  Both found by mapping subsystem surfaces for a feature, not from any symptom.

### Fixes
- **v3.10.113** — hotfix for a v3.10.111 regression that first ran live inside v3.10.112:
  `CompleteDataSequence` validated the completion reply BEFORE clearing the pending mark, so
  glftpd's `426 Data Connection: Success.` after every fully relayed STOR (and the legitimate 426
  to a dupe-skip ABOR) quarantined a healthy login per successful file — 12 of 12 relays and 10 of
  12 dupe-skips in the first race, vs 8 of 1,536 and 1 of 91 on .110. A consumed reply now always
  clears the mark; validation is per caller (RETR receivers strict, STOR senders and ABOR lenient).
  8 new tests, 5/5 mutants caught.
- **v3.10.112** — a final negative reply to a CPSV data command (`LIST 550`, `RETR 550`,
  `STOR 425`) no longer quarantines the connection. The "owes a reply" mark set before the
  data command was only cleared by a successful completion read, so a clean rejection —
  no transfer began, no `226` will follow, channel in sync — still cost a login on return
  to the pool. Every hourly search-index build discarded two connections this way (39 of
  102 poisoned-discards on 2026-09-09), and three `RETR 550` replies from a source that had
  just moved a release (09-08 03:02) cost six logins against a 4-login cap, cascading into
  ghost-kills, a 90 s BNC cooldown and four `Pool exhausted` transfer errors. The shared
  `RejectDataCommand` helper clears the mark for final 4xx/5xx (not 421, not a stale
  non-negative code); Relay RETR rejection attributes `Neither`; `FtpOperations` and the
  spread scan exempt clean rejections from poison-on-failure; the index crawl isolates a
  failed subdirectory and reports the first failure at Information. 20 new tests, 7/7 mutants caught.
- **v3.10.110** — a rejected Relay RETR now preserves the unused destination login.
  Both CPSV sockets were open, but STOR had not been sent; marking both connections
  poisoned and leaving the destination's pending-sequence marker set discarded a
  healthy login twice on September 9. The rejection clears only the destination
  marker and attributes the failure to the source. Transport exceptions retain the
  conservative cleanup of both connections. Seven regression cases cover rejected
  and accepted replies, source quarantine, and command ordering.
- **v3.10.109** — a rejected STOR in Relay mode (glftpd `425 Can't build data connection`,
  about 1% of relay transfers on 2026-09-06..08, 42 events) attributed the fault to BOTH
  connections and discarded a healthy destination login per event. The rejection is the final
  reply on the destination's control channel — the identical in-sync state the 553 dupe-skip
  branch already returns to the pool 200+ times a day — so only the entangled source (an
  accepted RETR streaming into a socket we close) is poisoned now. Each event previously cost a
  20 s quarantined login slot plus a reconnect against a 4-login account cap.
- **v3.10.108** — source relocation is detected from the first successful empty listing
  after a source previously supplied files, instead of waiting for several in-flight RETRs
  to fail on the stale path. While the same-site relocation probe resolves
  `/incoming` → `/recent`, that source is excluded from transfer scoring. A separate
  setup-failure policy now preserves a successfully borrowed peer when the other endpoint's
  pool is exhausted before any TYPE/PASV/CPSV/STOR/RETR command begins; expected pool/gate
  pressure remains visible in pool diagnostics without a duplicate transfer warning. This
  prevents the September 8 cascade where three stale-path 550s emptied both pools, new
  sessions hit the BNC login cap, and four pre-transfer failures poisoned the healthy peer.
- **v3.10.106** — every FTP connection teardown leaked its native GnuTLS session and
  certificate credentials. `FtpConnectionPool.NeutralizeGnuTls` detached the GnuTLS wrapper
  from FluentFTP's socket stream (the v3.5.1 crash guard) and then dropped it, so neither
  `gnutls_deinit` nor `gnutls_certificate_free_credentials` ever ran; each credentials object
  holds a parsed copy of the whole Windows trust store, about 2.3 MB per connection. Production
  reached 911 MB private / 1,040 MB working set after 51 h and 293 connections with a 100 MB
  managed heap. The wrapper is now returned by `NeutralizeGnuTls` and disposed on the deferred
  teardown path (after the 20 s recv-drain window, serialized by `SerializedGnuTlsStream`) in
  the quarantine funnel and both disconnect paths.
- **v3.10.105** — ghost-kill logins are rate-limited per account. `FtpConnectionPool` fired at
  most one `!user` kill per "pressure episode", but an episode ended on the next successful
  connect and a kill guarantees that connect succeeds, so under sustained pressure the guard
  re-armed within seconds: seven `!user` logins in 20 s on 2026-09-04, each one severing the
  account's live sessions and failing the in-flight FXP transfer whose failure had triggered it.
  `FtpClientFactory.KillGhosts` now consults a `GhostKillThrottle` (60 s minimum interval, shared
  by every pool for the account) before touching the network and reports whether it killed.
- **v3.10.104** — the privileged rollback cleanup waits 10 seconds for the old SYSTEM updater's
  rollback window to close, then retries locked files for up to 30 seconds. The first live
  v3.10.103 pass removed 1,122 files but found 34 runtime files still mapped by the exiting
  updater; a retry after that process exited removed all 34. This bounded retry closes that final
  update/cleanup race while retaining the fixed-root and fixed-action security constraints.
- **v3.10.103** — privileged auto-updates no longer strand a complete `.old` rollback tree
  under Program Files. The normal user process could enumerate those SYSTEM-owned backups but
  could not delete them, leaving 1,156 files after v3.10.102. The installer now registers a
  second no-trigger, fixed-action SYSTEM task whose only action is the installed executable's
  headless `--cleanup-old-updates` mode. Normal startup requests it only when direct cleanup
  leaves files behind, after the updater's rollback window has closed; its cleanup root is
  pinned to `AppContext.BaseDirectory` and cannot be supplied by a caller.
- **v3.10.102** — duplicate launches are rejected before they can spawn a watchdog,
  register restart handling, or touch the primary instance's `.running` / `.updating`
  lifecycle markers. Previously the blocked process claimed and then deleted the primary's
  crash marker during `OnExit`, silently disabling watchdog recovery; a production process
  stopped at 09:53 with no crash event or restart and remained down until manually relaunched
  seven hours later. The primary now acquires its per-user mutex in `Program.Main`, hands that
  guard to `App`, deletes its owned marker before releasing the mutex on shutdown, and leaves a
  reliable early-rejection audit line through the rolling log's shared-write mode. Regression
  coverage pins startup ordering, marker ownership, shutdown handoff, mutex exclusion, and the
  isolated screenshot path.
- **v3.10.101** — `RaceHistoryStore` now requires an explicit persistence path.
  Summary tests previously used its parameterless production default, so running the
  Release suite locally overwrote `%AppData%\\GlDrive\\race-history.json` with synthetic
  entries. Production now passes its AppData path explicitly and tests use unique temporary
  files, making it impossible for a future test constructor call to target live history by
  accident.
- **v3.10.100** — spread races now follow a source release when glftpd moves it
  between section trees (for example, `/incoming/tv-hd` to `/recent/tv-hd`) while
  the race is active. The migration handler probes the source site's other configured
  section/watch paths before discarding its ownership, forces an immediate rescan at
  the relocated path, and builds each `RETR` path from that source's current release
  directory instead of the first observed file path. This prevents healthy releases
  from stalling at `0/N` and being wiped from destinations after a source-side `550`.
- **v3.10.99** — spread race accounting now keeps the SFV member count as a lower
  bound instead of replacing the full discovered-file count, so ancillary files such
  as NFOs and samples can no longer produce impossible live/history values like
  `13 delivered of 11 total`. Queued duplicate races that discover the release is
  already present on every candidate site now terminate as idempotent completions
  rather than polluting history and failure metrics as `config` failures.
- **v3.10.97** — screenshot rendering now disables all Windows Credential Manager access before
  config/view-model construction and gives Settings an explicit demo-only state, preventing
  production API keys, passwords, certificate counts, or user paths from appearing in generated
  documentation images or being modified by the isolated renderer. Invite-only IRC
  recovery now targets the nick the IRC server actually accepted
  after a nickname collision, rather than continuing to ask `SITE INVITE` for the stale primary
  nick. Per-channel standing retries are also coalesced into one in-flight site command: a site
  with three channels previously sent three concurrent commands every 30 minutes even though one
  command invites every channel, creating an avoidable flood-protection risk. Production evidence
  was a simultaneous network interruption followed by successful FTP command replies but nine
  hours outside four channels; the new resolver and single-flight gate have focused regression
  coverage.
- **v3.10.95** — unattended updates now relaunch in the signed-in user's session. The SYSTEM
  applicator could replace and verify every file successfully but its `explorer.exe` launch stayed
  in session 0, leaving GlDrive stopped. The user-session watchdog now preserves the updater's
  HMAC marker, waits for an explicit ProgramData completion signal written after install or
  rollback, then owns the relaunch. Regression coverage prevents the tray callback from replacing
  the signed marker with the plain timestamp that previously made the watchdog exit early.
- **v3.10.93** — the unattended SYSTEM updater now crosses its privilege boundary correctly and
  leaves an auditable task trace. A SYSTEM process cannot resolve or decrypt the interactive
  user's CurrentUser-DPAPI authorization marker, so task mode now relies on its fixed action,
  pinned install directory, strictly-newer-version check, RSA publisher signature, and two
  locked-archive hash verifications; interactive elevation keeps HMAC authorization. The task
  also consumes its hand-off before calling the intentionally non-returning applicator—its old
  `finally` could never execute after `Process.Kill`—and records acceptance/rejection reasons in
  ProgramData. Both failures were reproduced against the real installed SYSTEM task.
- **v3.10.91** — unattended updater modes now dispatch in `Program.Main` before WPF is
  initialized. The SYSTEM scheduled task runs in a non-interactive session; routing its fixed
  `--apply-update-task` action through `App.OnStartup` allowed the process to exit before the
  signed hand-off was consumed, leaving the old version installed. Both scheduled-task and
  interactive updater modes are now headless, with source-order regression coverage.
- **v3.10.90** — updater HMAC key creation is now synchronized and atomically published.
  Fresh CI profiles exposed a race where parallel callers both observed a missing DPAPI key,
  generated different values, and overwrote the same file; an authorization written with the
  losing value then failed validation immediately. Concurrent cold-start coverage now requires
  every caller and the persisted file to converge on one key, with no temporary files left behind.
- **v3.10.83** — release builds are warning-free and now fail on any future compiler
  warning. Four WPF dispatcher operations explicitly declare their intentional
  fire-and-forget lifecycle, the startup mount-failure notification contains its own tray
  exception boundary, extraction progress no longer redundantly remarshal from an async UI
  handler that already resumes on the dispatcher, and the PM history store no longer keeps
  a write-only `_savePending` flag. Screenshot smoke testing also found and fixed the
  Cyberpunk theme replacing the application's templated ComboBox style with a setters-only
  style, which fell back to unreadable native white fields. A regression guard now requires
  any theme-level implicit ComboBox override to carry its own template. The production-log
  sweep confirmed that the remaining warnings are external availability/configuration
  conditions rather than application exceptions. CI now uses the Node 24-based
  `actions/checkout@v7` and `actions/setup-dotnet@v6`, eliminating the runner's Node 20
  deprecation fallback.
- **v3.10.81** — aggregate spread-scan logging now preserves the distinction between
  login contention and genuine faults. Previously, an all-contention scan batch first
  logged each deferral correctly at information level and then contradicted itself with
  `ALL scans failed` at warning level; the next cycle normally succeeded. Duplicate
  announces discovered after a release already exists on every candidate site are also
  recorded as informational no-work outcomes instead of failed-race warnings. Real pool,
  I/O, transport, and policy failures retain warning-level evidence.
- **v3.10.80** — telemetry JSONL files are now created as UTF-8 without a BOM, so their
  first row is valid JSON for raw-byte readers as well as `StreamReader`. The digester now
  counts and warns about malformed rows instead of silently dropping evidence at Debug.
- **v3.10.79** — spread ownership now requires an exact file-size match and ignores
  destination files while their transfer is in flight. A relay reset could leave a
  same-named truncated file; filename-only ownership then suppressed the retry and held
  the race for the full 10-minute completion-marker wait. Later full-size observations
  also revoke any smaller copy provisionally seen first. Startup mount failures that are
  queued for recovery are logged as warnings rather than false application errors, and
  unchanged steady-state remount summaries are informational while the opening, changed,
  and hourly failures retain warning-level stack evidence.
- **v3.10.78** — auto-race destination preflight now uses the live spread-pool registry,
  not configuration eligibility alone. A configured server whose FTP endpoint had been
  unreachable for eleven days still counted as a viable receiver, so 128 impossible jobs
  started over three days and later blamed the remaining site's affiliation filter. A
  disconnected destination is now reported as such and skipped before consuming a race
  slot; the check fails open during the ambiguous all-disconnected startup window.
- **v3.10.77** — auto-race now performs the same destination-role preflight as the
  race engine before starting a job. A download-only source paired with an affil-blocked
  destination previously produced hundreds of guaranteed `No viable destinations`
  failures; it is now recorded as an informational skip without consuming a race slot or
  adding a failed history row. Windows notification-area failures are also contained at
  the H.NotifyIcon boundary, so a transient Explorer/notification glitch can no longer
  surface as an unhandled UI exception.
- **v3.10.75** — connection creation now obeys the account login gate's effective
  ceiling instead of the pool's larger nominal size. With the production shape
  (`pool max=3`, `priority limit=1`), checking out the sole FXP connection used to
  trigger a doomed second login, wait 30 seconds, and arm login-cap backoff; the pool
  now waits for the live connection to return. The AI agent also preflights the known
  retired `openai/gpt-oss-120b:free` slug to its working replacement, avoiding one 404
  on every restart, and provider error logging now retains only the actionable error
  code/message rather than durable account/request identifiers. The screenshot renderer
  now runs without a watchdog or shared crash-marker lifecycle; previously its clean exit
  deleted the `.running` marker belonging to the live production instance and disabled
  crash recovery until the next normal restart.
- **v3.10.74** — a transient spread-pool handshake failure no longer disables FXP racing
  for that server until the application restarts. Production v3.10.73 showed the main FTP
  mount recovering on its second attempt while the independently initialized spread pool
  timed out once and was then permanently absent from `/status` and auto-race eligibility.
  Failed initializations now retain their factory and enter a single-flight background
  recovery loop using the existing 30-second exponential backoff capped at 5 minutes.
  Recovery is serialized against concurrent initialization, stale attempts cannot publish
  after unmount or configuration replacement, and unmount/shutdown cancels and drains the
  retry. Repeated failures log compact summaries instead of duplicate stack traces.
- **v3.10.61** — three give-up paths that never expired, all the same shape: a decision made
  once and never revisited, on a resource that was still perfectly healthy. **IRC
  invite-only joins:** `#chan1` is `+i`, so GlDrive can only enter when the site's announce bot
  sends an `INVITE`. On 2026-08-12 that bot was absent; GlDrive retried three times over
  ~30 s, gave up, and then sat *out* of the channel for 8 h 21 m on a live connection until a
  human invited it by hand — `AutoJoinChannelsAsync` runs only on connect, so "gave up" meant
  gave up for the lifetime of the connection. There is now a standing retry backing off
  5/15/30 minutes and staying there, and it re-issues `SITE INVITE` rather than only
  re-sending `JOIN`, which can never succeed on a `+i` channel by itself. **Invisible
  diagnostics:** every outcome of the invite path went only to the in-app system tab, so
  grepping the log for `SITE INVITE` returned zero hits whether or not it had run and absence
  proved nothing; it now logs. **Silent PM loss:** `SendMessage` bare-returned on a
  disconnected client, so the message was never sent, never echoed locally (the `AddMessage`
  calls sit below that guard) and never logged — a PM simply evaporated. It now returns
  `false` and says so. **Update suppression:** a granted UAC prompt now clears
  `.update-declined`; the auto-install prompt fires around 05:00 when nobody is at the
  machine, gets declined, and the 24 h suppression then also blocked every *later* release,
  so a successful manual tray install still left the next version needing another manual one.
- **v3.10.60** — `POST /races/{id}/stop` answered `200 {"stopped": id}` for a race that never
  existed, because `StopJob` is fire-and-forget with no existence check, while
  `GET /races/{id}` correctly `404`'d the same id. The two endpoints disagreed about reality
  and a script could not tell a real stop from a no-op. Stop now verifies the race exists and
  reports an unknown id the same way the read endpoint does.
- **v3.10.59** — the control API's error responses were inconsistent: the loopback/token
  gate rejections and the router's 404/405 stayed close to a `{error, code, path}` shape
  while every endpoint handler already used the richer `{error, code, detail, path}`
  envelope from `ControlRequest.ErrorAsync`, and the unhandled-exception catch-all in
  `ControlApi.Handle` emitted only `{error}` — no `code`, no `path`, nothing to correlate a
  500 against the request that caused it. The catch-all now uses the same four-field
  envelope as everything else. Two fields that used to be their own top-level property
  folded into `detail` in the process: the 404's `id` (which race wasn't found) and the
  409's `connected` server list, now a comma-joined string rather than an array. The API
  has never been enabled on any machine, so nothing consumes today's shape — this is the
  last release where changing it is free. Also de-duplicated the `JsonSerializerOptions`
  block that had drifted into a byte-for-byte copy in both `ControlApi.cs` and
  `ControlRequest.cs`; there is now exactly one definition (`ControlRequest.Json`).
- **v3.10.51** — the directory scan raided the FXP pool and starved every transfer it was
  scanning for. `ScanSites` falls back to the dedicated spread pool when the main pool's
  borrow times out — but that fallback was unconditional, and a scan re-runs every ~2s
  while an FXP borrow waits up to 30s, so on a login-capped account the scan won the
  permit race every single time. sited (`loginCap` 4 = main pool 1 + spread pool 3, zero
  headroom) spent 2026-08-09 emitting **1,393 "main pool exhausted … falling back to
  spread pool", 2,779 FXP borrow timeouts and 1,464 "scan FAILED (both pools
  unavailable)" — against ONE FXP transfer error and TWO MKD failures in the entire day.**
  Both endpoints were healthy; the engine was starving itself. Every destination
  eventually exhausted its `_destRetryAt` backoff ladder and was dropped for the race, so
  releases got an empty directory created on the dest and then `SITE WIPE`d: **321 races,
  4 delivered any files.** `CandidatePredicates.ScanMayBorrowSpreadPool` now lets a scan
  take a spread permit only while one would remain for a transfer — scans are best-effort,
  transfers are the point. The original recovery case (main pool genuinely dead, not
  merely busy) still bypasses the guard. A deliberate yield logs at INF, not the WRN that
  produced 1,464 lines/day of noise. Same fault line as v3.10.43, which fixed the scan
  deadlocking against itself and already observed it "stealing transfer slots".
- **v3.10.50** — the account login gate reserved logins in only ONE direction, so the
  spread pool could take every usable login and leave a site permanently unmountable.
  `ServerLoginGate` capped non-priority (main mount pool) callers at `limit − reserved`
  so FXP always had a permit, but priority callers waited on the *total* semaphore with
  no sub-cap of their own — the exact inverse of the v3.7.2 bug where the main pool
  squatted the permits FXP needed. On 2026-08-07 SITEC ran at `usable=3, fxpReserved=2`
  with three live spread logins while its mount retried **226 times**. Priority callers
  now hold a mirror sub-cap of `limit − 1`, so one login is always obtainable by the
  mount. Found alongside it: `TightenTo` computed each sub-cap as `max(0, limit − reserved)`,
  so tightening a reserved gate to 1 drove **both** sub-caps to zero and deadlocked every
  caller — a tighten meant to protect the account instead closed it. Both sub-caps now
  keep at least one obtainable permit.
- **v3.10.50** — v3.10.49's forever-retry wrote two full stack traces per attempt (an ERR
  from `MountService.Mount` and a WRN from `ServerManager.RemountLoop`). With two sites
  down that was **7,244 of 16,084 lines — 45% of the day's log** — restating a condition
  whose first occurrence had already said everything useful, and re-running the v3.10.47
  failure where volume rolls the log and evicts the history needed for the *next*
  diagnosis. `MountService` now logs its failure at Debug (every caller logs it, and only
  the caller knows whether this is attempt 1 or 226), and `RemountLoop` throttles via
  `MountFailureLogPolicy`: full detail on the first 3 attempts, every 12th after that
  (one per hour at the 5-min cap), and always when the error message *changes* — that
  transition being the genuinely diagnostic moment. ERR volume for a down site drops from
  ~200/day to 1.
- **v3.10.49** — a server whose mount failed at startup was never retried, so one bad
  moment cost the whole process its FTP stack. `ServerManager.MountAll` caught the
  failure, logged an error and moved on; `MountServer`'s own catch disposed the
  `MountService` — and the `ConnectionMonitor` that would have reconnected lives *inside*
  that service. On 2026-08-06 the box resumed from sleep at 09:04 and GlDrive started at
  09:07 before the network was up: all three servers failed inside 200 ms with
  `SocketException 10065 (unreachable host)` / `11001 (No such host is known)`, and the
  app then did **zero FTP work for the following 10 hours** — no spread scan, no pool, no
  remount. IRC recovered by itself over the same window (398 failures, 31 successful
  reconnects), and that asymmetry is what localized the fault: IRC has a reconnect loop,
  mounting had none. Failed mounts are now queued and retried on a capped exponential
  backoff (30s → 60s → 120s → 240s → pinned at 5 min, `MountRetryPolicy`) until they
  succeed or the server stops being eligible — the cap keeps a BNC clear of its ~2 h
  rate-limit cooldown. The retry never gives up permanently: an unreachable network is
  precisely the condition that resolves on its own.
- **v3.10.49** — the watchdog asserted `[FTL] ... crashed` from the mere absence of a
  clean-exit marker, and its restart was unobservable. On 2026-08-05 07:39:13 it logged
  `Process 10176 crashed — unknown (no matching event log entry found)` **41 seconds
  before** Kernel-Power logged `The system is entering sleep`, with no 1026/1000 event
  anywhere — an OS sleep, not a crash. It now reports an unidentified exit as a `WRN`
  naming the actual evidence, and reserves `FTL` for exits with a real event-log
  signature. The restart also moved out of the shared bare `catch {}` into its own block
  that logs the new PID on success and an `ERR` on failure — previously a restart that
  never happened was indistinguishable from one that did.

- **v3.10.48** — the FXP borrow-timeout warning asserted one fixed cause for every timeout:
  "pool exhausted, server may have ghost connections (try `!username` login to kill them)".
  It fired 197 times on 2026-08-04, 194 of them `siteb -> SITEC`, and the lines printed
  right beside it said something else entirely — `created=2, max=3`, `server entering 20s
  login-cap backoff`, `Account login cap reached`. `created=2` of `max=3` is not an exhausted
  pool and a login-cap stall is not a ghost session; acting on the advice kills the operator's
  own live logins and leaves the real contention untouched. The handler's own comment already
  said "Congestion (no login permit free), NOT corruption" one line below the message claiming
  the opposite. The cause is now read off the pool's counters and separates the four states
  that lead a reader somewhere different — cooldown (clears on a timer), empty pool (the only
  case where ghost sessions are plausible, and where `!username` is still suggested), at
  capacity (concurrency pressure, nothing broken), and login cap (another pool on the same
  account holds the permits). Only the starved side is named, and every verdict carries the
  numbers it was derived from. Same shape as v3.10.45(b) and v3.10.46: *a verdict asserting a
  cause its own counters contradict.* 506 → 521 tests.
- **v3.10.47** — **the whole `[tv-hd]` category had been unraceable for five weeks**: 375 of
  377 races on 2026-08-03 died with "Release not found on any server" while every sibling
  section on the same pool succeeded. Nothing was wrong with the release names or the section
  paths the message told you to check. A section blacklist is a *destination* rule, but
  `SpreadManager` dropped a blacklisted site from the race participant list outright — and
  Phase 1 only probes participants, so the one site actually holding the release was never
  asked. The offending entry was itself fallout from v3.10.44: siteb had refused an
  `.imdbinfoname` sidecar GlDrive should never have offered, that got recorded as a permanent
  section-wide upload denial, and while .44 removed the cause it left the entry — whose
  14-day TTL every repeat failure refreshed, so it renewed itself for 5+ weeks
  (`failureCount` 46). Three changes, each keyed on the property that defines the class:
  a blacklisted site stays a race participant (destination exclusion still happens in
  SpreadJob's Phase 2, which also handles fill-only); denials naming a **leading-dot** file
  are never recorded and are scrubbed at load; and `IsSectionStructurallyFeasible` counts a
  blacklisted site toward eligibility while still requiring one site able to receive.
  Also: races that die "All destinations denied this release" are now parked like their
  fill-only sibling instead of re-firing on every announce (333/day), and the auto-race log
  line names *which* servers raced and which were excluded rather than a bare count — the
  missing detail that made 431 unique failures unreadable and produced a wrong root-cause
  note in v3.10.46.
- **v3.10.47** — auto-update was wedged on 3.10.45 the same way v3.10.41 was supposed to have
  fixed. The persisted 24h decline marker works, but the skip chain tests the in-memory
  `_autoInstallAttemptedTag` latch *before* it, and a declined UAC prompt is swallowed inside
  `LaunchUpdater` (it returns normally), so the latch is never cleared and suppresses that
  version for the life of the process — a flag with no expiry sitting in front of the
  expiry that was built for it. The latch is now handed back to the persisted marker, once
  per version per process, and only when the marker is actually readable. Separately, a
  declined prompt left `.update-attempt` on disk, so the next start counted a failed
  *install* that never happened; three of those permanently block auto-install **and** the
  tray menu the decline warning points you to. Cleared on the declined branch only — the
  generic launch-failure branch keeps it, because there it is the only brake on re-downloading
  ~150 MB every poll.
- **v3.10.47** — log noise no longer destroys the diagnostics. A destination that
  deterministically refuses MKD is an expected, already-classified outcome, but every one
  logged a full 7-frame stack at Warning: 902 of the day's 937 "FXP transfer failed"
  warnings, 1.5 MB, 14% of the file. That pushed the log past its 10 MB cap and rolled it
  mid-day, and because retention counted *files* rather than days the extra roll evicted a
  whole day of history — the record is destroyed exactly when something goes wrong. The
  denial now logs one line at Debug (level only; classification and control flow are
  unchanged), retention is expressed as a real time limit, and the file-count cap is only a
  disk-blowout stop. The shared `IsExpectedReleaseScopedDenial` predicate is now the single
  definition used by both the fast-skip gate and the logging gate, so they cannot drift
  apart the way the two dest gates did in v3.10.45.
- **v3.10.35** — revive the AI self-tuning loop, dead ~a week. OpenRouter retired the
  `openai/gpt-oss-120b:free` slug; the 404 body names its successor (`use this slug
  instead: …`), now parsed, retried, and cached for the process. Also: HTTP 402 was
  misread as "out of credits" when it means `max_tokens` too large (the balance covered
  27229 of a flat 32000 request) — now retried inside the quoted budget minus 10% headroom.
  A stuck loop now escalates to ERR at 5 consecutive failures instead of staying invisible
  at INF.
- **v3.10.36** — key the healed-model cache by the slug it replaced, so switching models in
  Settings isn't overridden by a heal learned for the previous one.
- **v3.10.37** — classify truncated-payload (`unpacked file size does not match header`)
  and CRC (`UnRAR.exe failed (exit 3)` / `(exit 11)`) extract failures as permanent, so the
  watch folder stops re-reading two hopeless archives five times per restart. Exit 6 (open
  error) stays transient.
- **v3.10.38** — stop the auto-update busy gate from starving updates indefinitely. The
  spread-idle gate is sampled once every 3h; a box that races nonstop is never idle, so an
  update could defer forever. Now forces the install after 12h and logs the elapsed hold.
  (Manual tray update bypasses the gate entirely.)
- **v3.10.39** — persist the 12h deferral clock to `%AppData%\GlDrive\.update-deferred`; it
  lived in a field, so every restart reset it and the deadline never fired on a box that
  restarts within 12h.
- **v3.10.40** — relax the update gate to block only on **in-flight FXP transfers**, not on
  any active spread job (a queued/scanning job loses nothing on restart, so those windows
  are now installable). Plus visible escalation: a still-stuck hold logs ERR + raises a tray
  notification at 6h, before the forced install interrupts a transfer.
- **v3.10.42** — a stale "release dir confirmed" scan result no longer re-admits a dest that
  cannot create the dir, forever. `_destDirConfirmed` exists so a *fill-only* site (denied
  MKD but able to receive into a dir another racer created) isn't locked out — but it was
  add-only and never revoked, so it overrode the MKD-denial gate permanently. On 2026-07-27
  siteb was confirmed for one MLB release at 07:35 (scan saw 34 files), the dir was
  removed site-side by 07:37 (every later scan: 0 files), and the race then re-attempted
  `MKD /incoming/tv-sports/MLB…` — denied `550 Not allowed to make directories here` — **278
  times in 29 minutes**, 98% of that day's FXP transfer failures on a single release. The
  fast-skip handler logged "dropped for this release" but recorded nothing, so nothing
  actually dropped. The dir-confirmed override is now bounded by the dest's own denials on
  that path (`MaxMkdDenialsWithDirConfirmed = 3`): the genuine fill-only case still costs
  zero denials and is unaffected, while a stale confirmation is abandoned after 3 and logged
  once. Same family as the v3.10.33/.41 loops — a decision that isn't recorded is no decision
  — inverted: a *confirmation* that is never invalidated is a permanent exemption.
- **v3.10.44** — the spread engine kept trying to race glftpd's *hidden* per-site metadata.
  `IsZipscriptArtifact` filtered the imdb sidecars it had happened to observe by suffix
  (`.imdb.html`, `.imdb.nfo`) but missed the dot-prefixed family entirely, so `.imdbinfoname`
  and `.imdb` were admitted into `_fileInfos` as real release content — **86 doomed transfer
  attempts in one day**. Both endpoints had already proved these are site-local state that is
  regenerated per site and must never move: the source answers `RETR 550 No such file or
  directory` (it never had the file), and the destination answers `STOR 553 .imdb: path-filter
  denied permission. (Filename deny)` (it actively refuses it). Beyond the wasted slots, each
  phantom entry inflates the expected file total, holding a race short of 100%. The filter now
  keys on a **leading** dot rather than an enumerated name list — scene naming is dot-separated
  but always puts a basename before the first dot, so a leading dot only ever means a hidden
  site file. Also demoted the `main pool exhausted … falling back to spread pool` line from
  WRN to INF: on a busy destination the main pool is *legitimately* saturated, the fallback
  recovers in ~13ms and loses nothing, yet it emitted ~1700 warnings/day — the noise that let
  v3.10.42 and v3.10.43 hide behind a clean 0-ERR record. The real failure (both pools
  unavailable) stays at WRN. **Meta-lesson: a filter written as a list of the cases you have
  seen will keep missing the ones you haven't — find the property that defines the class.**
- **v3.10.43** — the spread scanner deadlocked against its own connection pool on every
  cycle. `ScanDirectoryRecursive` held its borrowed connection across the recursive call, so
  walking a release of depth N pinned N+1 connections at once — but the account login gate
  (`LoginCap − LoginHeadroom`) leaves the main pool only ~2 usable logins. Any release with a
  subdirectory therefore could not converge: the parent could not release until the child
  borrowed, and the child could not borrow because the parents held every slot. Hold-and-wait,
  so it failed *deterministically*, not intermittently — the tell was that the site with files
  to walk (siteb, 16 files) timed out at ~21s on **every** scan while an empty dest (SITEC,
  0 files, nothing to recurse into) returned instantly. Each occurrence burned the full 20s
  borrow timeout, then re-ran the entire scan on the FXP *spread* pool, stealing transfer
  slots from live races: **2176 pool-exhausted fallbacks, 73 total scan failures, and a
  matching crop of `FXP borrow timeout … pool exhausted` in one day — with zero ERR lines**.
  The borrow is now scoped to the LIST alone and subdirectories are walked after it is
  returned, capping concurrent connections per scan at exactly 1 for any depth. **Meta-lesson:
  a bug can run at 100% duty cycle and still show up only as WRN volume — the severity of a
  log line reflects what the author expected, not what is actually broken.**
- **v3.10.41** — a declined UAC elevation prompt no longer disables auto-install forever.
  v3.10.33 made the decline persistent to kill a restart nag loop, but persistent meant
  *permanent* for that release tag, and the skip logged nothing — so one dismissed prompt
  silently stranded this box on 3.10.39 through **18 polls across 51h** while v3.10.40 sat
  published. `.update-declined` now carries a timestamp and expires after 24h (declining
  again just re-stamps it, so the nag loop stays dead); legacy tag-only markers count as
  expired so an already-stranded install self-heals on the first poll. Every auto-install
  skip now logs its reason — the silence is what hid this, since "Update available" with no
  follow-up was indistinguishable from a healthy deferral. Note the v3.10.38/.39 forced-install
  deadline was correct all along; it simply never ran, because this guard short-circuited
  upstream of it.
- **v3.10.33 / v3.10.34** — earlier passes on the same failure loops: three self-perpetuating
  log-error loops (extractor, AI loop, UAC re-prompt), then trade-login starvation and
  denied-race reporting.

### Security / infrastructure
- Update packages are downloaded only from an allowlisted GitHub host set, verified by
  SHA-256 against a signed `checksums.sha256`, and applied under an HMAC-authorized,
  manifest-sealed elevation handoff (see `UpdateChecker` / `UpdateMarkerHmac`).

## v1.44 — GnuTLS stabilization, spread engine maturity, security fixes

### Security
- **v1.44.55** — ghost-kill TLS validation, media server FTP path-injection fix
- **v1.44.7** — TOFU cert-change rejection, FTP path sanitization, loopback-only torrent ports
- **v1.36.0** — efficiency pass, path sanitization, security hardening
- **v1.32.0** — 12 findings from a security review

### Features
- **v1.44.52** — spread auto-detects glftpd dated directories for 0DAY/MP3 sections
- **v1.44.49** — watchdog logs the crash reason from Windows Event Log before restart
- **v1.44.40** — completion sweep for races + IRC announce trace logging
- **v1.44.35** — chain mode for spread (one route per release at a time)
- **v1.44.33** — auto-reinitialize dead spread pools before race start
- **v1.44.30** — SSCN encryption for FXP control channel
- **v1.44.23** — watchdog subprocess replaces unreliable `RegisterApplicationRestart`
- **v1.44.20** — race history tab with skiplist evaluation trace popup
- **v1.44.0**  — AI-powered rule setup via OpenRouter API (auto-infer sections + skiplist)

### Fixes (highlights)
- **v1.44.53 / v1.44.46 / v1.44.12 / v1.44.11 / v1.44.5** — GnuTLS native-crash family. `NeutralizeGnuTls` before disposal, try/catch around disposal, fix stale temp-zip lock during update
- **v1.44.51** — watchdog crash: avoid `ConfigManager` in the watchdog path (it depends on System.Text.Json)
- **v1.44.45** — pool exhaustion: reduce main pool to 2 when spread is active
- **v1.44.44** — enforce SFV-first transfer order (block data files until SFV is delivered)
- **v1.44.43** — races never completing: reinitialize pools on completion sweep, count borrow timeouts
- **v1.44.41** — IRC announces not detected: built-in verbose glftpd pattern
- **v1.44.39** — torrent streaming stuck on metadata: bind DHT/listen to 0.0.0.0
- **v1.44.32** — duplicate FXP transfers, TVMaze null episode deserialization
- **v1.44.31** — fail fast when pool fully exhausted instead of hanging 30 s
- **v1.44.28** — Streems tab locking up app: serialize WebView2 initialization
- **v1.44.24** — poison FTP connections after *all* failed FXP transfers, not just unhandled exceptions
- **v1.44.13** — discard poisoned GnuTLS connections instead of returning to pool
- **v1.44.8**  — DH1080 key exchange crash that disconnects from IRC

## v1.43 — IRC FiSH hardening, site rules parser

- **v1.43.8** — PreDB refresh always runs (don't require tab active)
- **v1.43.6** — SITE RULES parser: handle Nuke rules and Disallowed Groups
- **v1.43.4** — fix FiSH PM mode mismatch: DH1080 uses CBC, auto-detect peer mode
- **v1.43.2** — Enable/Disable buttons for servers in Settings
- **v1.43.1** — FXP tries CpsvPasv first, falls back to Relay for BNC-to-direct
- **v1.43.0** — auto-race: pass all servers with known source, auto-discover paths

## v1.42 — Spread engine correctness + parallel startup

- **v1.42.9** — force CpsvPasv mode, discard poisoned connections after failure
- **v1.42.7** — remove duplicate TYPE I causing FXP response desync
- **v1.42.6** — spread scan uses main server pools instead of dead spread pools
- **v1.42.5** — 15 s borrow timeout, detailed scan logging
- **v1.42.1** — parallel server mounting off UI thread (fix startup lag/lockup)
- **v1.42.0** — auto-discover release paths across servers for spread races

## v1.41 — Auto-race activity, fuzzy section matching

- **v1.41.4** — case-insensitive sections, catch crashed jobs, logging
- **v1.41.3** — fuzzy section matching for notifications/PreDB in right-click Race
- **v1.41.2** — multi-select server deletion in Settings with confirmation
- **v1.41.0** — Auto-Race Activity log to Spread tab

## v1.40 — Player RAR + WebView2 stability

- **v1.40.9** — group IRC channels by server in sidebar
- **v1.40.8** — RAR playback: download with progress UI, extract locally, play file
- **v1.40.7** — player RAR streaming for BNC servers uses CPSV for data connections
- **v1.40.5** — Streems/Discord login: allow cross-origin navigation for OAuth
- **v1.40.3** — library playback: FromPath for VLC, RAR extraction, file validation
- **v1.40.1** — VLC init error handling, FTP stream timeouts, better errors
- **v1.40.0** — multi-download status display, search multi-select

## v1.39 — Dashboard UX, threading overhaul, IRC robustness

- **v1.39.9** — Downloads UI overhaul: multi-select, clear buttons, context menu, status colors
- **v1.39.8** — total used/free disk across all servers in status bar
- **v1.39.6** — threading and I/O performance overhaul
- **v1.39.5** — FiSH for channels with bare `[key]` format (no `cbc:/ecb:` prefix)
- **v1.39.4** — decouple IRC from FTP: start IRC even when FTP mount fails
- **v1.39.0** — IRC stability overhaul, PreDB improvements, FTPRush XML import fixes

## v1.38 — Folder cleaner

- **v1.38.0** — Folder Cleaner added to Extractor (scan and delete leftover archives)

## v1.37 — Extractor persistence, TOFU auto-accept, site imports

- **v1.37.5** — archive deletion: filter multi-part volumes, add retry
- **v1.37.4/3/2** — FTPRush XML + JSON import with skiplists, TLS, auto-detect
- **v1.37.1** — overhaul extractor: persist all settings, auto-start watchers, fix delete
- **v1.37.0** — auto-accept TLS certs (true TOFU), per-server "Clear Certificate" button

## v1.36 — Efficiency / security pass, site importers

- **v1.36.9** — fix startup deadlock: cert prompt blocking UI thread via Dispatcher.Invoke
- **v1.36.3** — Import Sites from FTPRush and FlashFXP
- **v1.36.2** — Torrents-CSV search backend
- **v1.36.0** — efficiency overhaul, path sanitization, security hardening

## v1.35 — IRC announce detection, auto-updater fixes

- **v1.35.10** — SITE DISKFREE lockup: 5 s timeout, delay first query
- **v1.35.3** — auto-update hash verification failing on filename mismatch
- **v1.35.2** — detect site rules via SITE RULES for auto-configuring spreader
- **v1.35.1** — auto-detect IRC announce patterns from channel logs
- **v1.35.0** — IRC announce detection for auto-racing

## v1.34 — Spread engine feature expansion

- **v1.34.2** — auto-detect sections from server + default skiplist rules
- **v1.34.0** — major spread engine feature expansion

## v1.33 — Spread engine performance

- **v1.33.0** — spread engine performance overhaul

## v1.32 — Update resilience + security review

- **v1.32.3** — 5 s unmount timeout + force-exit fallback
- **v1.32.2** — update loop: stop re-downloading same version repeatedly
- **v1.32.1** — updater not restarting app after update
- **v1.32.0** — all 12 findings from security review

## v1.31 — FXP spread engine introduction

- **v1.31.7** — persist extraction watch folders to disk
- **v1.31.6** — Spread tab lockup on tab switching, resilient refresh
- **v1.31.5** — app lockup during update download and extraction
- **v1.31.3** — live transfers, race from notifications, affils
- **v1.31.2** — Browse tab perf, per-site skiplist, Spread setup guide
- **v1.31.0** — FXP spread engine with race jobs, dual-pane browser, skiplist

## v1.30 — Watch-folder auto-extract

- **v1.30.1** — delete-after-extract cleanup for RAR volume sets
- **v1.30.0** — watch folder auto-extract for drives and network paths

## v1.29 — Multi-format extractor

- **v1.29.2** — RAR multi-volume: total set size, modern `.partNN` naming
- **v1.29.0** — multi-format archive extractor with drag-drop and queue

## v1.28 — Remote glftpd installer

- **v1.28.0** — glftpd remote installer panel via SSH

## v1.27 — Torrent backends

- **v1.27.0** — replace broken 1337x scraper with apibay + SolidTorrents APIs

## v1.26 — Cast + DHT + torrent plumbing

- **v1.26.8** — UI freeze on pause/stop: move VLC calls off UI thread
- **v1.26.3** — Cast To context menu for Chromecast / DLNA / UPnP devices
- **v1.26.0** — enable DHT, listen endpoints, port forwarding for torrent peer discovery

## v1.25 — Upcoming tab, torrent search, IRC hyperlinks

- **v1.25.5** — memory leaks, deadlocks, hot-path inefficiencies
- **v1.25.1** — Upcoming tab includes streaming releases (Netflix, Amazon, etc.)
- **v1.25.0** — clickable release names in IRC, search FTP and download on click

## v1.24 — PreDB polish, parallel RAR playback

- **v1.24.3** — PreDB auto-refresh always runs, merge new releases, countdown bar
- **v1.24.2/1** — play first `.rar` immediately, download remaining volumes in background
- **v1.24.0** — parallel download + extract, library shows RAR files

## v1.23 — First streaming-from-RAR wins

- **v1.23.2** — start VLC playback as soon as first RAR volume downloads
- **v1.23.0** — fix data connection refused: CPSV for RAR downloads, throttle monitor

## v1.22 — Connection pool resilience

- **v1.22.4** — full download retry with connection resilience
- **v1.22.2** — pool: wait for existing conn when server refuses new ones
- **v1.22.1** — show active FTP connections per server in dashboard status bar
- **v1.22.0** — background RAR download + extract with live progress

## v1.21 — Threading + security

- **v1.21.6** — UI freeze during player loading: move FTP calls to background thread
- **v1.21.2** — dashboard crash fix (missing `ModeTabStyle`), security hardening

## See also

- [project-overview-pdr.md](project-overview-pdr.md) — what the app is, why it exists
- [system-architecture.md](system-architecture.md) — the subsystems most of these fixes touched
- `git log --oneline` from the repo root — full history
