# Cinomni • 0.1.0 closed beta plan

A household should be able to set up a Linux amd64 server, keep its existing media, acquire a permitted title, watch it and recover from a restart without repairing database rows by hand.

This is a proposed product plan. The root `ROADMAP.md` owns public scope and release history. Preserve M0–M4 and the existing MVP catalogue. M5–M13 are local planning IDs, independent of tags. Before the official feature freeze, choose which proposed capabilities ship. Once frozen, restrict the release branch to fixes and validation.

[Checklist](BETA-CHECKLIST.md) · [Current handoff](BETA-STATUS.md) · [Test matrix](TEST-MATRIX.md) · [Issues](KNOWN-ISSUES.md) · [Verdict](BETA-READINESS-REPORT.md)

**Order.** Start M5 first. M6 and M7 can proceed independently once storage contracts are understood. M8 consumes their failure states. M9 and M10 cover viewer workflows. Add M11 tests as each feature lands. Measure the baseline for M12 before changing performance-sensitive paths. Run M13 on the integrated candidate. Do not wait on hardware to implement independent work.

## Status

| Milestone | State on the candidate | Proof |
|---|---|---|
| M5 — Preserve data across change | Done | EV-024, EV-025 |
| M6 — Adopt an existing library | Done | EV-011, EV-012 |
| M7 — First run, backups and storage | Done | EV-012, EV-017, EV-018 |
| M8 — Recover without guesswork | Done | EV-015, EV-024, EV-030 |
| M9 — Everyday viewing | Done for G08. Personal lists, cast and related titles were left out | EV-013, EV-014, EV-030 |
| M10 — Household access | Done | EV-010, EV-030 |
| M11 — Reproducible product journeys | Done. The new CI job has not run on GitHub yet | EV-026, EV-030 |
| M12 — Performance and operating limits | Done on one machine | EV-022 |
| M13 — Candidate validation | Done as far as this repository allows. O01, O04, P01 and P02 need people, devices and time | [Decision](BETA-READINESS-REPORT.md) |

## M5 — Preserve data across change

**First task.** Reconcile the current branch with PRs [#89](https://github.com/Cinomni/cinomni/pull/89) and [#90](https://github.com/Cinomni/cinomni/pull/90). Identify merged, superseded and missing behavior per change. Check application and sidecar versions together. Never merge an entire PR as a shortcut.

- Recreate the sidecar with an active download and a complete seeded transfer. Preserve totals and identity. Missing staging files must produce an explained state without fetching deleted data. A VPN-only job waits for verified egress and resumes exactly once.
- Exercise Direct Play, remux and HLS against the shipped image. Confirm audio, quality, subtitles, progress, cleanup and an actionable 4K outcome at default limits. Validate prepared copies or tone mapping only where implemented.
- Keep the single-video NZB contract. For a branch with broader Usenet behavior, document the scope conflict and isolate unrelated work. Do not add repair, unpacking or advertised support without a separate decision.
- Prove backup, upgrade and restore with disposable data. Keep evidence of the official real installation upgrade separate.

**Exit** — G01, G02, O02 and O03. Schedule O01 and O04 for M13 if real evidence is unavailable.

## M6 — Adopt an existing library

**User outcome.** An administrator can adopt files in place, preview matches, correct mistakes, then play the media with the original tree untouched.

- Verify FR-LIB-2 against current code first. Reconcile registered assets with missing, changed and newly discovered files without deleting records on a temporary mount failure. Treat guided adoption as an extension.
- Support multiple explicit roots, permissions, overlap checks and ignored internal folders. Start read-only. Distinguish an unavailable mount from mass deletion. Avoid repeated traversal of aliases, links and duplicates.
- Support initial, incremental, scheduled and manual scans with bounded work, cancellation, restart, progress and history. Reprobe changes only. Preserve stable identities when the match is unchanged.
- Prefer verified IDs. Resolve title/year, season, episode, specials, multi-episode files and editions. Queue doubtful matches for review. Allow preview, reassignment and retry. Never start acquisition or reorganization implicitly.
- Verify using the 1,000-file manifest in the test matrix, with manual corrections surviving a second scan.

**Exit** — G03 and G04. Add a regression for each wrong match that the test corpus reveals.

## M7 — First run, backups and storage

**User outcome.** An operator can reach first playback, understand an unhealthy service and plan a safe upgrade without browsing database tables.

- Guide initial administrator setup, storage, metadata, sources, egress, quality, languages, playback and optional library adoption. Persist progress. Explain disabled capabilities. A playback-only household can skip acquisition entirely.
- Show backup age, last error, retention, manual creation and verification. Guide offline restore using existing tooling. Keep dumps and manifests outside web downloads. Explain separate protection for media and environment secrets.
- Show free space, staging, library, transcodes, backups, recycle and applicable prepared copies. Distinguish logical bytes from physical use. Pause before exhaustion, preview cleanup and retain originals. Destructive cleanup stays opt-in.
- Show readiness, version, pending work, hardware status and actionable errors. Export only a redacted diagnostic summary. Provide optional release-channel checks and Compose upgrade guidance without Docker socket access.

**Exit** — G05 and G06. Automatic updating and online restore are outside this scope.

## M8 — Recover without guesswork

**User outcome.** An administrator can see what failed, what the system will do next and how to intervene.

Persist reason, attempts, last transition and next retry. Bound retries and alternative selection. Cover stalled transfers, failed providers, unavailable mounts, bad files, import conflicts and full disks. Preserve seeding obligations and existing quality rules. Allow applicable actions such as retry, cancel, rematch or choosing an alternative. Prevent retry storms and duplicate imports. Exercise interruptions around external effects and durable checkpoints.

**Exit** — G07. Demonstrate one automatic recovery and one manual resolution from the UI.

## M9 — Everyday viewing

**User outcome.** A viewer can choose a title and finish watching across sessions.

Prove resume, restart, watched state, next available episode, cancelable autoplay, track preferences, seek and recovery on reconnect. Check keyboard, touch, full screen and picture-in-picture where available. Prioritize a truthful availability indicator and useful empty states. Then consider personal lists, favorites, history, filters, preserved navigation, cast, related titles and discovery using configured providers. Skip credits only with reliable timing data.

**Exit** — G08 for playback basics. Track additional viewer features as E01.

## M10 — Household access

**User outcome.** Each member sees only permitted content, requests and personal progress.

Exercise two viewers with disjoint access, an administrator and a restricted account. Check search, artwork, episode lists, playback, deep links, notifications and history after switching accounts. Verify password change and existing 2FA recovery. Evaluate device listing, session revocation, per-viewer preferences and stream limits where needed. Keep quota decisions distinct from installation-owned downloads.

**Exit** — G09 and O02. Track optional controls as E02.

## M11 — Reproducible product journeys

Map the matrix to existing tests before adding infrastructure. Preserve the authoritative `tests/VALIDATION-SCENARIOS.md` and its paired data. Add browser coverage where gaps remain, using Playwright if there is no equivalent. Keep controlled providers and generated fixtures independent of real subscriptions. Attach sanitized failure traces to CI only when appropriate.

**Exit** — G10. Each critical journey has a repeatable check and known coverage limits.

## M12 — Performance and operating limits

Measure a fixed workload on an identified host. Capture cold start, list/search latency, first frame, query counts, memory, CPU, disk use, scan duration and worker backlog. Investigate the biggest measured bottleneck. Retain a performance change only when repeat runs show improvement beyond normal variance and correctness is unchanged. Record the supported concurrency instead of promising universal 4K conversion.

**Exit** — G11. Recheck resource cleanup after the load ends.

## M13 — Candidate validation

Run the four official checks and controlled recovery tests on identifiable builds. For a public recommendation add the seven-day observation, device coverage and an independent review of open risks. Log unavailable hardware and provider checks explicitly. Use the [report](BETA-READINESS-REPORT.md) to name the highest defensible release stage. Never publish from this task.

**Exit** — O01–O04, G12 and the applicable public checks. No feature additions during stabilization.

## Out of scope

Native applications, HA, federation, multiple servers, third-party client compatibility, music, books, plugin platforms and automatic production updates stay deferred. A commercial VPN drill and real GPU results belong to the claims they support. Do not turn a future 1.0 criterion into a new official 0.1.0 gate.
