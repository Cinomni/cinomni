# Cinomni beta handoff

[Gate state](BETA-CHECKLIST.md) · [Plan](BETA-MASTER-PLAN.md) · [Test matrix](TEST-MATRIX.md) · [Issues](KNOWN-ISSUES.md)

## Resume here

- **Active milestone** — M8 (work package C) and M11 (F) in progress in their own worktrees. M6 (A), M7 (B), M9 (D) and M10 (E) are merged, reviewed and corrected, and pass together (EV-010). M12 (G) follows C, then M13.
- **Branch / HEAD** — `feat/road-to-beta`, local only, never pushed. It starts at `main` `fd8f958`. Work packages are written on `beta/wp-*` branches in their own worktrees and merged here after an independent review and one correction round.
- **Next action** — When a work package comes back: read its report, merge it into `feat/road-to-beta`, run the full backend suite, the web gates and the CI gates (`cin-build-test`, `cin-gates`), record the evidence below, start the next package.
- **Blockers** — None for the remaining work. `Cinomni/docs` cannot be read with the access available, so FR/NFR identifiers are taken as this directory words them. Real devices, GPUs, a commercial VPN and elapsed days are external.

## Reference snapshot, 2026-12-24

The remote reference examined while preparing this plan was [fd8f958](https://github.com/Cinomni/cinomni/commit/fd8f958335751fb3c282d37556400b528308fd9b). Its root roadmap named `0.1.0-alpha.5`. [#89](https://github.com/Cinomni/cinomni/pull/89) and [#90](https://github.com/Cinomni/cinomni/pull/90) were open at that observation. PR evidence belongs to the tested branch. Confirm status again before taking action.

The root README had inconsistent version labels and a React 18 badge. `web/package.json` declared React `^19.3.1`. Use the actual checkout and lockfile. The separate design repository was read at [b25da5a](https://github.com/Cinomni/docs/commit/b25da5a9dd446c677ae09d8a23824987185794bd). See the [requirements map](ROAD-TO-BETA.md) for design links and known discrepancies.

## Evidence ledger

Append one row per meaningful check. Reuse an ID across gates where the same run proves several claims. Keep sensitive outputs in approved protected storage. Record only sanitized references here.

| ID | Date and build | Gate / case | Environment and input | Command or manual action | Expected and observed | Result / reference |
|---|---|---|---|---|---|---|
| EV-001 | 2026-12-24, `fd8f958` | Baseline | Agent machine, .NET 10.0.405, PostgreSQL 16, FFmpeg 6.1.1 | Full build with `-warnaserror`; the 21 backend test projects one by one | 0 warnings. 2,857 passed, 0 failed, 1 skipped (platform-gated) | PASS |
| EV-002 | 2026-12-24, M5 tree before `1f8f897` | M5 / C1 | Same | Full backend suite after integrating #89 and the selected parts of #90 | 3,020 passed, 1 failed, 5 skipped (4 need FFmpeg 8 with libplacebo, 1 platform-gated). The failure is BUG-001 | FAIL, fixed in `1f8f897` |
| EV-003 | 2026-12-24, `1f8f897` | M5 / T09 | FFmpeg 6.1.1 here and the shipped 8.0.1 in the lab image | `PreparedCopy` tests plus frame comparison of the seam on both FFmpeg versions | 63 passed. The new freeze check fails without the fix | PASS |
| EV-004 | 2026-12-24, `1f8f897` | C1 web | Node 22 | `typecheck`, `lint`, `test`, `build` | All pass, 68 test files | PASS |
| EV-005 | 2026-12-24, `1f8f897` | C1 gates and migrations | PostgreSQL 16, Debug build | The CI `gates` and `migrations` steps: boundaries, completeness, restore guard, migration safety, from empty, twice, drift, schemas, upgrade from `main`, Host boot twice | 13 of 13 steps pass | PASS |
| EV-006 | 2026-12-24, `1f8f897` | C1 sidecar | Lab host, Docker 29, `docker build --target test ./sidecar/torrent` | Sidecar unit tests in the image | 137 tests, OK | PASS |
| EV-007 | 2026-12-24, `1f8f897` | G01 / T07, T19 | Lab host, Docker 29, images built from the tree, FFmpeg 8.0.1, libtorrent 2.0.8, local tracker and seeder, three generated films | `scripts/recovery-drill`: `arrange`, `interruptions`, `finish` | Sidecar recreated, staged file deleted, application killed, database restarted, application killed as the last transfer completed. The transfer in flight went on from its checkpoint every time as the same task; a finished download seeded again with 0 bytes fetched; the one whose file was gone closed with the reason and was not fetched; three films, three files, no failed command. Three checks of the first run failed because the drill expected closed downloads to be listed; the drill was corrected and is run again on the candidate | PASS for the product; rerun on the candidate |
| EV-008 | 2026-12-24, `0.1.0-alpha.5` to `a58cdda` | G02 / T18, T20, T21 | Same lab, both versions built from source | Populated `0.1.0-alpha.5`, backup taken and verified, upgraded, second start, then restored into a clean PostgreSQL cluster with `0.1.0-alpha.5` images | Accounts, works, assets, progress, indexers and downloads identical after the upgrade, after a second start and after the restore, except that `0.1.0-alpha.5` closes finished downloads when its sidecar is recreated (Q01, fixed in this line). The changed setting was not exercised: the drill picked a key fixed by the environment; corrected for the candidate run | PASS with that gap; rerun on the candidate |
| EV-009 | 2026-12-24, `949f2b1` | M7, M9 / C1 | Agent machine, PostgreSQL 16, FFmpeg 6.1.1, Node 22 | Full build with `-warnaserror`, the 21 backend test projects one by one, the web gates and the CI `gates` and `migrations` steps on packages B and D together | 3,179 passed, 0 failed, 5 skipped (4 need FFmpeg 8 with libplacebo, 1 platform-gated). Web: 522 tests in 77 files, typecheck, lint and build clean. 13 of 13 CI steps. An earlier run of the same tree had two Host failures because two suites shared the test databases; it was repeated alone | PASS |
| EV-010 | 2026-12-24, `d8b03ed` | M6, M7, M9, M10 / C1 | Agent machine, PostgreSQL 16, FFmpeg 6.1.1, Node 22 | Full build with `-warnaserror`, the 22 backend test projects one by one, the web gates and the CI `gates` and `migrations` steps on packages A, B, D and E together | 3,526 passed, 0 failed, 5 skipped (4 need FFmpeg 8 with libplacebo, 1 platform-gated). Web: 561 tests in 81 files, typecheck, lint and build clean. 13 of 13 CI steps, upgrade from `main` included | PASS |
| EV-011 | 2026-12-24, `d8b03ed` | G03 / T03, T19, L1 | Agent machine, generated corpus of 1,000 files with known identities | `Cinomni.LibraryAdoption.Tests` | 87 passed. The corpus scan is interrupted half way and resumed, everything is adopted, a second scan changes nothing, no adopted file is written, moved or deleted, identities equal the known list | PASS |
| EV-012 | 2026-12-24, `c0e670a` | G03, G05, G06 / T01, T03, T09 to T11, T16, T20, T22 (manual) | Agent machine, headless Chromium 160 at 1366x900 and 390x844, generated films and episodes, TVmaze live, no film provider | Hand-driven browser pass: first start, two folders added and adopted, corrections, Direct Play, remux and 2160p to 1080p conversion, external subtitles, reload and resume, next episode, server stopped 12 s and started again while playing, a file taken away and put back, password reset by an administrator with a second browser signed in, backup, check of a set, diagnostics export | Works from start to end. Playback went on across the restart. The forced password screen has no way round. The export holds no path, name, title or secret. Found BUG-015 to BUG-018, fixed and repeated. Not covered here: a film provider with a real key, real devices, HEVC | PASS after fixes |
| EV-013 | 2026-12-24, `9b1d553` | G08, R1 (simulation) / T09, T10 | Agent machine, headless Chromium 160, FFmpeg 6.1.1, generated files of one minute and one hour | Fifteen combinations of container, video and audio codec played through the interface; an hour-long MKV resumed, reloaded and sought forwards and back | 15 of 15 with decoded picture and sound (8 of 15 before). 2 converted, 12 repackaged, 1 played as it is. Resume at 45:30 in under one second; the time shown equals the timecode in the picture in both directions. HEVC could not be played in this browser and no real device was used | PASS after BUG-015, BUG-019, BUG-020 and BUG-021 |

Use `EV-001` onward. Identify real hardware, emulation, CI and fixtures separately. Results are `PASS`, `FAIL`, `SKIP` or `BLOCKED`. Record skip counts and causes. Reuse an older result only if its revision and tested behavior still support the exact claim.

## End-of-session handoff

Replace the “Resume here” block at each handoff. Include the active ID, files changed, observed behavior, open issues, next smallest safe action and exact command. Append a short entry below when the milestone changes.

| Date / revision | Milestone | Change and proof IDs | Remaining work / next command |
|---|---|---|---|
| — | M5 | Planning baseline only | `/cinomni-beta start` |
| 2026-12-24, `1f8f897` | M5 | #89 integrated whole. From #90: history numbering, WireGuard drill, Dolby Vision colour, crop, prepared copies. Left out: Usenet repair and unpacking (`28524d8`, Q02) and its roadmap text. EV-001 to EV-006 | Recovery drill (G01), upgrade and restore drill (G02) |
| 2026-12-24, `2185b99` | M9 | Work package D merged after independent review and one correction round: next episode, reconnection, watched state, history, playback preferences, library address state. EV-007 and EV-008 for M5 | Full suite on the integrated tree together with packages A and B |
| 2026-12-24, `d8b03ed` | M6, M7, M9, M10 | Packages A, B, D and E merged, each after two independent reviews and one correction round. EV-009 to EV-011 | Product pass in a browser on the integrated build; package C, then F and G |
