# Cinomni beta verification

[Acceptance](BETA-CHECKLIST.md) · [Evidence ledger](BETA-STATUS.md) · [Findings](KNOWN-ISSUES.md)

Run only in an authorized test environment. Use dedicated database volumes and generated or licensed fixtures. Confirm the working directory, ports, database target, paths and free space first. Never point a drill at a shared database or deliberately exhaust a host disk. Keep release images, test fixtures and results identifiable.

## C1 — Build and integration baseline

Check the current `.github/workflows/ci.yml` and `CONTRIBUTING.md` first. The following commands mirror it. Use Bash for shell gates. Run from the repository root unless a block changes directory.

```bash
docker compose -f docker-compose.dev.yml up -d --wait
dotnet tool restore
dotnet restore src/Cinomni.slnx
dotnet build src/Cinomni.slnx -c Release --no-restore -warnaserror
dotnet test src/Cinomni.slnx -c Release --no-build
```

```bash
cd web
npm ci
npm run typecheck
npm run lint
npm run test
npm run build
```

```bash
bash .github/scripts/check-module-boundaries.sh
bash .github/scripts/check-solution-completeness.sh
bash tests/scripts/restore-guard-tests.sh
bash tests/scripts/init-env-tests.sh
bash tests/scripts/disposable-folder-tests.sh
python3 tests/scripts/recovery_drill_tests.py
```

For sidecar changes run `docker build --target test ./sidecar/torrent` from the root. Follow the workflow for schema checks, migration safety, double application, drift, upgrade from base and repeated Host boot, always against a disposable database. The reference CI uses PostgreSQL 16 clients and `CINOMNI_REQUIRE_BACKUP_DRILL=1`. A skipped local restore is a gap.

The browser journeys run against `tests/Cinomni.E2E.Host`, the real modules with a scripted provider, indexer and transfer engine. [Their guide](../../tests/e2e/README.md) has the options.

```bash
(cd web && npm ci && npm run build)
dotnet build tests/Cinomni.E2E.Host
cd tests/e2e && npm ci
bash scripts/e2e-up.sh
npx playwright test
bash scripts/e2e-down.sh
```

Check the integrated SHA for `web`, `gates`, `backend-integration`, `migrations` and `e2e`, plus any newly required jobs. Record the CI URL, failed and skipped cases. Keep the 15 existing MVP scenarios and their matching recovery catalogue intact.

## Product journeys

Use two restricted viewers, an administrator, owned test media, controlled provider responses and an isolated local download fixture. Use browser tests for user actions and assert persisted state through appropriate integration checks. Record which layers were actually exercised. A service-only test cannot prove a browser workflow. [`tests/BETA-JOURNEYS.md`](../../tests/BETA-JOURNEYS.md) says which tests prove each case, in which layer, and what they leave out; a test of the build keeps it honest.

| ID | Action | Observable pass condition |
|---|---|---|
| T01 | Start with an empty installation and create the administrator | Only one first administrator, setup closes, login survives reboot |
| T02 | Interrupt setup, resume and skip acquisition | Progress persists, disabled options are explained, local playback remains available |
| T03 | Adopt and rescan the L1 tree | Same logical identities, no implicit downloads, original files intact |
| T04 | Add a film with a known external ID twice | One work, correct year, repeat is safe |
| T05 | Add a series and select a season | Correct units, policy and aired states persist |
| T06 | Compare two releases and select an allowed alternative | Reasons for selection and rejection survive reload |
| T07 | Acquire a controlled test release and restart mid-transfer | One transfer resumes with a recognized checkpoint and correct totals |
| T08 | Import a movie and a season pack, interrupt once | Each expected unit is playable exactly once, no partial assets exposed |
| T09 | Play a movie, an episode and 4K HDR with default limits | Planned path and reason visible, first frame or actionable 4K limit, cleanup on close |
| T10 | Pause, close and resume on a second client | Correct viewer and title resume at the saved point within the documented progress interval |
| T11 | Change audio, quality, text and picture subtitles | Selected tracks match visible output, position retained and synchronization checked |
| T12 | Complete an episode, cancel autoplay, then choose next | Cancel prevents autoplay, next eligible episode starts exactly once |
| T13 | Create and restrict a member, exercise account recovery | Only intended privileges and sessions remain |
| T14 | Submit a request twice as a member | No duplicated work or inconsistent quota state |
| T15 | Approve the request and reload both views | Exactly one acquisition intent, consistent member status |
| T16 | Change own password and start a fresh session | New secret works, old one fails, recovery policy respected |
| T17 | Switch viewers with different libraries and content ceilings | Hidden items behave as missing and private progress never crosses accounts |
| T18 | Create and verify a backup using the documented tools | Valid dump and matching manifest, visible status, no credentials in UI |
| T19 | Recreate the sidecar, restart during a scan and interrupt import | Eligible seeding resumes, missing files never refetch, work reconciles once |
| T20 | Upgrade a populated disposable installation after backup | Settings, progress, accounts, assets and transfer state reconcile after a second boot |
| T21 | Restore into a separate clean environment using the matching build | Restored data matches the pre-upgrade snapshot and the Host starts |
| T22 | Correct an ambiguous file and run the scanner again | Choice persists, unmatched items remain reviewable |
| T23 | Inject provider downtime and a stalled release | Bounded retries, clear history, working manual recovery |
| T24 | Simulate low space with a test quota, then restore capacity | Guard pauses writes, protected files stay intact, recovery is visible |
| T25 | Navigate at mobile and desktop widths using touch and keyboard | No clipped controls, focus returns after dialogs, back and reload preserve context |

## Manual and operational drills

- **R1 — Playback.** Capture build, client, OS, source codec, HDR type, audio and subtitle formats, selected method, resource limits and observed result per row. Cover Direct Play, remux and HLS where supported. Test a real film, a series episode, 4K HDR, audio and quality switches, text and image subtitles. Check full screen and PiP. Separate Chrome, Firefox, Edge, Safari, Chrome Android and Safari iOS. Mark physical hardware versus emulation. Test CPU and available VAAPI, QSV or NVENC hardware on the candidate image.
  The combinations of codecs that need no device were played in Chromium with generated files: EV-013 and EV-017.
- **R2 — Upgrade.** The isolated half is scripted: `scripts/recovery-drill/README.md`. Its snapshots only read, `tests/scripts/recovery_drill_tests.py` proves it, and a difference stays a failure whatever its cause. Follow `docs/administration/upgrading.md` and `docs/administration/backup-and-restore.md`. Record consecutive alpha tags, backup time before upgrade, verification, first boot and retained data. Preserve database backup, media and environment secrets separately. Restore the backup with the older matching image in an isolated installation. Never point an older build at an upgraded database. Use an authorized real installation record for O04. Synthetic runs alone prove G02 at most.
- **R3 — Egress and recovery.** Use the documented `DEPLOYMENT.md` drill in an isolated authorized setup. Observe blocked traffic while verification is absent, controlled recovery after reconnection and no unintended refetch. Identify local peer versus provider. No live tunnel available means mark that part pending.
- **R4 — Administration.** Force a controlled backup failure and a storage warning. Confirm reason and next action, then recover. Confirm relevant administrative actions have attributable, persistent audit records with no secret values. Inspect diagnostics with test-only sentinel values to ensure secrets, raw paths and private identifiers are excluded.
- **R5 — Household.** Exercise 2FA recovery with disposable accounts. Compare list, search, artwork, episode, request and playback visibility before and after logout and account switching. Verify API behavior along with the UI.
- **R6 — Release review.** Reconcile each claim with the exact branch, image and evidence. Review installation, recovery docs, change notes, missing external checks and open defects. Record who reviewed it, and whether that was a person or an automated check.

## Library, load and endurance

**L1 — Manifest.** Build a deterministic corpus of 1,000 media entries. Include 600 unambiguous movies, 300 ordinary episode files, 40 multi-episode files, 20 alternate editions, 20 duplicate copies and 20 intentionally ambiguous names. Record expected IDs per file. Use small valid fixtures for probing and playback. Compare path, size and digest before and after. Keep logical unit counts distinct from file counts. Stop the worker halfway, resume, scan again and check for zero unexpected writes, duplicate registrations or silently accepted ambiguities. Simulate an unavailable root separately.

**L2 — Load.** The tool is `tests/Cinomni.Perf` and its README has the commands; the results are in `docs/administration/performance.md`. Use a fixed catalogue with 1,000 films, 100 series and 5,000 episodes. Compare one, two and three concurrent sessions while scanning. Separate Direct Play from conversion. Record host, image, limits, warm-up, sample size, median and p95 where meaningful. Include cold boot, queries, scan throughput, first frame, CPU, peak memory, disk and post-run worker counts. Establish limits from repeatable measurements. Investigate sustained growth or orphaned processes.

**L3 — Endurance.** Keep a daily record for seven consecutive observed days. Capture start/end time, build, restarts, errors, memory, disk, queue depth, playback and acquisition failures, plus any operator intervention. Identify observation gaps. If a fix changes the candidate, restart the observation window for that candidate. Do not infer elapsed days from a short stress test.
