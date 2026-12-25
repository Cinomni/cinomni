# Readiness decision

**READY FOR INTERNAL TESTING** — The highest stage the evidence supports for `0.1.0-alpha.6`, on 2026-12-25. No S0 or S1 is open. The checks that can be made from this repository pass, with one exception that is described below: a comparison when going back to `0.1.0-alpha.5`. A closed beta needs two official conditions that only a person with a real installation can meet: O01 and O04.

[Acceptance register](BETA-CHECKLIST.md) · [Evidence](BETA-STATUS.md) · [Issues](KNOWN-ISSUES.md) · [Tests](TEST-MATRIX.md)

This page answers three separate questions. Whether **0.1.0-alpha.6** can be published: it needs the checks below and a person's review, and nothing else. Whether **0.1.0 can enter beta**: that is the four official criteria, O01 to O04. Whether it reaches the **wider target** of this plan: G01 to G12, and P01 and P02 for a public beta.

## Candidate

| Field | Record at assessment |
|---|---|
| Version | `0.1.0-alpha.6`. Prepared, not published |
| Previous version | `0.1.0-alpha.5`, upgraded from its published images and a populated installation |
| Tested revision | `d45e441`. What follows it changes only documents |
| Components | Application, `-hwaccel` variant, torrent sidecar (libtorrent 2.0.8), indexer egress guard and FlareSolverr, all built from the same tree |
| Environment | Linux amd64, PostgreSQL 16, Docker 29, FFmpeg 8.0.1 in the image and 6.1.1 outside it. Chromium, and the Playwright builds of Firefox and WebKit, with phones emulated. No physical phone, television, Safari or GPU |
| Review | Automated checks completed. Human review pending |
| Remote CI | Has not run on this revision. Its last green run, seven checks, was on `8c47dff`, an earlier revision of the same pull request. The same steps passed locally on the tested revision (EV-043, EV-046, EV-047), which does not replace it |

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
| What changed for a household? | It can adopt the films and series it already has, where they are, and play them without setting up anything else. A guided first start; backups, storage and health in the console, with a diagnosis free of secrets; an optional check for new releases. Every wait and failure says why, what comes next and what can be done. Next episode, watched state, history and preferences for each viewer. Accounts recovered from Users. Left out: repair and unpacking of Usenet releases, personal lists, cast, related titles |
| Are the official beta conditions met? | Two of four. O02 and O03 are verified, O03 with a generated 4K HDR10 source. O01 and O04 are external |
| Does an upgrade keep everything? | Yes, in the rehearsal (EV-044): 20 of 20 comparisons after upgrading a populated `0.1.0-alpha.5` and after a second start, with the transfer moving and the finished downloads seeding. A backup of the new version restores 20 of 20. Going back to `0.1.0-alpha.5` with the backup from before keeps everything except its two finished downloads, 19 of 20: that version closes them whenever its sidecar is recreated, upgraded or not. An earlier drill reported 16 of 16 and could not have failed for progress or settings (EV-032) |
| What survived interruption? | Transfers and imports, in 37 of 37 checks (EV-045): the sidecar recreated, the application killed, the database restarted, a finished file deleted, and the application killed as a transfer ended. Nothing was fetched twice |
| What was usable in the browser? | The whole path from an empty installation to playing, at the size of a computer and of a phone: 50 of 50 in Chromium, the playback journeys in Firefox, 8 of 8, and 49 of 49 in WebKit at both sizes (EV-047) |
| Can it cost a household a file? | None of the known ways is left (EV-043, EV-048). A file is set aside or deleted only when it is what an import wrote down when it landed it; in doubt it stays and the console lists it. Nothing is written to a library folder that is not recognised, with or without titles, until its disk is back or an administrator confirms the new one. The days in the recycle folder count from the move. What remains is the instant between the last check and the move itself |
| Where are the operating limits? | With four processor threads and no GPU, two people converting at 1080p, or one with a 4K HDR film. A thousand films, a hundred series and 5,000 episodes answer in milliseconds (EV-040, [performance](../administration/performance.md)). A conversion takes 1.5 to 2.1 s to start, about twice as long as before, because it now waits until there are seconds of video in hand |
| How long was it observed? | Hours. P01 has not started |
| What blocks the next stage? | Only O01 and O04 |

Open, all S3, and none deletes anything: BUG-059 (some files Cinomni could have deleted stay as extra copies, which the console lists), BUG-074 (a torrent that was not recorded before a stop stays in your own qBittorrent) and BUG-075 (a subtitle that was not recorded before a stop is not checked by itself). They are that way on purpose: what nobody can vouch for stays. BUG-066 is not a defect of the player. [Issues](KNOWN-ISSUES.md) has the rest.

Independent automated review found faults that are fixed (EV-041, EV-048). It is not an approval: nobody has reviewed this change yet.

## What is needed next

| For | What | Who | How it is recorded |
|---|---|---|---|
| Publishing `0.1.0-alpha.6` | Review of the change by a person, and the CI and image jobs on the final revision | Maintainer | The review and the checks on the pull request |
| Closed beta | **O04.** Upgrade a real installation from the published `0.1.0-alpha.5` to the published `0.1.0-alpha.6`, with a backup taken first. It cannot be done before `0.1.0-alpha.6` is published | Maintainer, about half an hour | Form 1 |
| Closed beta | **O01.** Play a real film, an episode and a real 4K HDR title in the web player; change the sound and the quality; show text and picture subtitles | Maintainer, a computer and a phone, about an hour | Form 2 |
| Public beta | **P01.** Seven days in a row of ordinary use | Maintainer | Form 3 |
| Public beta | **P02.** Safari and a real phone, one GPU on the new image; or keep saying they were not tried | Maintainer and testers | Form 4 |

P01 and P02 are observations for a public beta. They are not conditions for this alpha.

## Forms

Copy the filled table under the evidence ledger, with a new EV number. Leave out host names, folder names and titles.

**Form 1. Upgrade of a real installation (O04, R2)**

| Step | What to write down | Result |
|---|---|---|
| 1 | Version shown in **System** before, and how many accounts, titles and files there are | |
| 2 | Backup taken, **Check this set** passed, copy kept outside the machine: time of each | |
| 3 | `.env`, the compose files and the image tag in use, copied with the backup | |
| 4 | Free space on the data disk (more than the floor, 5 GiB unless changed) | |
| 5 | Application and sidecar pulled at the same version; time from `up -d` to healthy | |
| 6 | Version shown after; accounts, titles, files and a place in a film the same as in 1 | |
| 7 | A download in progress went on; what was seeding seeds again | |
| 8 | A second restart changes nothing in 6 | |
| 9 | **Needs attention**: what it lists, and whether it is right | |
| 10 | With a GPU: *Run hardware test* again, and its result | |

If anything in 6 is wrong, stop there and go back as [upgrading](../administration/upgrading.md) says: the backup from step 2, restored with the version from step 1. Never start the older version on the upgraded database.

**Form 2. Pass on real titles (O01, R1)**, one row for each title and device

| Title kind | Device and browser | Video, sound, subtitles in the file | How it was delivered | Starts, seeks, resumes | Sound changed | Quality changed | Text subtitles | Picture subtitles | Result |
|---|---|---|---|---|---|---|---|---|---|
| Film | | | | | | | | | |
| Episode | | | | | | | | | |
| 4K HDR | | | | | | | | | |

**Form 3. Seven days (P01, L3)**, one row a day; a change of version starts it again

| Day | Version | Restarts | Errors and what needed attention | Memory and disk | What was watched and downloaded | Anything done by hand |
|---|---|---|---|---|---|---|
| 1 | | | | | | |

**Form 4. Devices and hardware (P02, R1, R3)**

| Device, system, browser or GPU and driver | Image tag | What was tried | Result | What the documentation may say |
|---|---|---|---|---|
| | | | | |

## For whoever operates it

- Install: [README](../../README.md) and [DEPLOYMENT](../../DEPLOYMENT.md). Playing only: `docker-compose.playback-only.yml`.
- Upgrade and way back: [upgrading](../administration/upgrading.md). A database that has been upgraded is not opened with the older version: the backup is restored.
- Recovery without a console: [backup and restore](../administration/backup-and-restore.md) and [troubleshooting](../administration/troubleshooting.md).
- Not supported or not tried: HEVC in a browser that plays it, conversion on a GPU since FFmpeg 8, a commercial VPN, the tunnel drill of `DEPLOYMENT.md` section 8 on this version (its last run was on an earlier build), a film provider with a real key, a real Usenet provider, more than one server.
