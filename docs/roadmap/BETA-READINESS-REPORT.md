# Cinomni • 0.1.0-beta.1 decision

**READY FOR INTERNAL TESTING** — The highest stage the evidence supports on 2026-12-24. Every check that can be made from this repository passes and no S0 or S1 is open. A closed beta needs two official conditions that only a person with a real installation can meet: O01 and O04.

[Acceptance register](BETA-CHECKLIST.md) · [Evidence](BETA-STATUS.md) · [Issues](KNOWN-ISSUES.md) · [Tests](TEST-MATRIX.md)

## Candidate

| Field | Record at assessment |
|---|---|
| Date and reviewers | 2026-12-24. Assessed by whoever wrote the changes. Three separate reviewers who had not seen the code looked at the candidate (EV-027, EV-028); all of this was automated. **No person has reviewed it yet** |
| Branch and revision | `feat/road-to-beta`, local, never pushed, from `main` `fd8f958`. Drills, images and gates on `e17a516`; the final suites on `3b0565b`, which differs from it in the web client only (three texts and two styles). What follows is documentation and tests |
| Previous alpha and migrations | `0.1.0-alpha.5`. Upgraded from it with its own images and data, and from `main` in the migration gates |
| Sidecar | libtorrent 2.0.8, built from the same tree |
| Environment | Linux amd64, PostgreSQL 16, Docker 29. FFmpeg 8.0.1 in the image, 6.1.1 on the test machine. Headless Chromium 160 at the size of a computer and of a phone. No physical phone, television, Safari, Firefox or GPU |
| CI | The steps of the workflow were reproduced locally: 13 of 13, EV-026. **Not run on GitHub for this branch**, the new `e2e` job included |

## Decision rules

Choose the highest stage fully supported by evidence. An unknown required result prevents promotion. Distinguish the upstream beta criteria from the additional household-quality target.

1. **NOT READY** — No safe runnable build, an open S0/S1 issue, or failed baseline integrity.
2. **READY FOR INTERNAL TESTING** — An isolated installation starts, smoke tests pass and no S0/S1 issue is open. Remaining beta checks have named owners or next actions.
3. **READY FOR CLOSED BETA** — All O and G checks pass, applicable shipped extras are verified, and there are no open S0/S1 issues. Supply the recovery procedure and known limitations to testers.
4. **READY FOR PUBLIC BETA** — Closed criteria plus P01 and P02 pass. All public compatibility claims match observed evidence. Release notes and support instructions are ready.

A green recommendation authorizes no release action. Keep official feature freeze and publication decisions with the maintainer.

## Findings

| Question | Assessment |
|---|---|
| What changed for a household? | It can adopt the films and series it already has, where they are, and play them without setting up anything else. A guided first start; backups, storage and health in the console, with a diagnosis free of secrets. Every wait and failure says why, what comes next and what can be done. Next episode, watched state, history and preferences for each viewer. Accounts recovered from Users. Left out: repair and unpacking of Usenet releases, personal lists, cast, related titles |
| Are the official beta conditions met? | Two of four. O02 and O03 are verified, O03 with a generated 4K HDR10 source. O01 and O04 are external |
| What survived interruption? | G01 to G07. The sidecar recreated, the application killed, the database restarted, a file taken away, a disk full, a provider and an indexer down: 37 of 37 checks. Upgrade from `0.1.0-alpha.5`: 16 of 16, twice. Restored with the older version: 15 of 16, and the difference is a defect of that older version (Q01) |
| What was usable in the browser? | G08 to G10. 40 journeys on a computer and on an emulated phone, with two viewers, an administrator and a restricted account. Missing: every browser but Chromium, HEVC playback, screen readers |
| Where are the operating limits? | On four processors, with 1,000 films and 5,000 episodes: pages of data in 1 to 50 ms, two 1080p conversions at once, one 4K HDR conversion at a time and no more. One machine only. See [performance](../administration/performance.md) |
| How long was it observed? | Hours. P01 has not started |
| What blocks the next stage? | Only O01 and O04. See below |

Open defects, none above S2, all accepted for the beta: BUG-010 (S2, Home and search read the whole catalogue; measured), BUG-011, BUG-014, BUG-030, BUG-031 and BUG-032 (S3).

## What is needed next

| For | What | Who | How it is proved |
|---|---|---|---|
| Closed beta | **O01.** Play a real film, an episode and a real 4K HDR title in the web player; change the sound and the quality; show text and picture subtitles | Maintainer, a computer and a phone, about an hour | R1 of the [test matrix](TEST-MATRIX.md), one row for each title |
| Closed beta | **O04.** On the real installation: back up, copy the backup out of the volume, upgrade to a build of this branch published as the next alpha, look at accounts, progress and library | Maintainer, about half an hour | R2. Both versions, the time of the backup and of the upgrade |
| Before merging | Push the branch and let CI run, the new `e2e` job included | Maintainer | The URL of the run |
| Public beta | **P01.** Seven days in a row of ordinary use | Maintainer | L3, one line a day |
| Public beta | **P02.** Safari, Firefox and a real phone; one GPU on the new image; or keep saying they were not tried | Maintainer and testers | R1, R3 |

O04 asks for a move between two consecutive alphas, so the natural order is `0.1.0-alpha.6` from this branch, the upgrade and the pass on real titles with it, and `0.1.0-beta.1` once both are recorded.

## Operator handoff

- Install: [README](../../README.md) and [DEPLOYMENT](../../DEPLOYMENT.md). Playing only: `docker-compose.playback-only.yml`.
- Upgrade and way back: [upgrading](../administration/upgrading.md). A database that has been upgraded is not opened with the older version: the backup is restored.
- Recovery without a console: [backup and restore](../administration/backup-and-restore.md) and [troubleshooting](../administration/troubleshooting.md).
- Unsupported or not tried: HEVC in a browser that plays it, conversion on a GPU since FFmpeg 8, a commercial VPN, the tunnel drill of `DEPLOYMENT.md` section 8 on this candidate (its last run was on an earlier build), a film provider with a real key, the literal quick start of the README on an empty machine (its files and commands were checked one by one), more than one server.
