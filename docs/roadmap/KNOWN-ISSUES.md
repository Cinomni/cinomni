# Known issues and open decisions

[Evidence](BETA-STATUS.md) · [Gates](BETA-CHECKLIST.md)

Convert a lead into a defect only after confirming the affected version, and retain an issue link if one exists.

## Triage queue

| Ref | What to check | Decision or proof needed |
|---|---|---|
| Q01, resolved | [#89](https://github.com/Cinomni/cinomni/pull/89) reports loss of seeding after sidecar recreation | Integrated in `06fdaeb`. Proof in the recovery drill |
| Q02, decided for this candidate | [#90](https://github.com/Cinomni/cinomni/pull/90) combines several changes, including broader Usenet support | Reconcile individual fixes. The supplied local scope allows single-video NZBs only. Repair and unpacking stay out: the scope allows only an NZB that is already a video file. The rest is integrated. The maintainer decides about `28524d8` separately |
| Q03 | Previous GPU and tunnel validation may describe different images or environments | Tie claims to image digest, GPU, driver and tunnel type. A local WireGuard peer is distinct from a commercial provider |
| Q04 | The proposed Definition of Done contains historical license and branch-protection wording | Check revised ADR-0002, the code license and current ruleset. Report the documentation drift separately |
| Q05, resolved | README badges and implementation differed in the reference snapshot | Badges, ruleset text, proxy paragraph and example versions corrected in `4c97b05` |

## Defects

S0 covers data loss, access boundary failures or unusable installation. S1 covers a broken core path or unreliable recovery. S2 has a safe workaround. S3 is minor polish. Severity describes impact independently of implementation order. Open S0 or S1 issues block both beta recommendations.

| ID | Severity | Candidate and case | Reproduction / expected / actual | Impact and workaround | State | Fix and retest |
|---|---|---|---|---|---|---|
| BUG-001 | S2 | M5 tree, T09 | A prepared copy that carries on from the middle of an MPEG-TS source / the picture continues / 2.5 s of frozen picture at the seam, frame count unchanged | A visible freeze once per film. No workaround | Fixed | `1f8f897`, EV-003 |
| BUG-002 | S1 | `fd8f958`, T24 | Free space is read from the root of the path (`/` on Linux), not from the volume that holds the folder / the media disk's free space / the container's own filesystem | A full media disk is reported as healthy | Fixed | Free space is measured on the volume of each folder. `StorageGuardTests`, EV-010 |
| BUG-003 | S1 | `fd8f958`, T23 | An import that parks (unavailable mount, conflict) leaves the acquisition goal in `Importing` for good / bounded, actionable state / stuck | Title can never be acquired again without a database repair | Open | Work package C |
| BUG-004 | S1 | `fd8f958`, T19 | A folder that is unavailable for a moment is only retried when the process starts again / automatic retry / stuck until restart | Restart the application | Open | Work package C |
| BUG-005 | S1 | `fd8f958`, T23 | Environmental failures (disk full, sidecar down) count as failures of the release and exclude it for good / only bad releases are excluded / good releases lost | Exclusions cannot be lifted | Open | Work package C |
| BUG-006 | S2 | `fd8f958`, T10 | A finished film or episode watched again never resumes and is missing from Continue watching, because `played` is never cleared; a finished film still offers Resume | Seek by hand | Fixed | Resume, start over and Continue watching follow the last viewing. EV-009, EV-010 |
| BUG-007 | S1 | `fd8f958`, T13 | An administrator cannot reset a member's password or second factor, and disabling an account leaves its sessions to expire on their own checks | Command line recovery for administrators only | Fixed | Recovery from Users and from the command line; disabling ends sessions and playback at once. EV-010 |
| BUG-008 | S2 | `fd8f958`, T17 | Progress and session reads by id skip the content check, so a member keeps reading their own progress of a title hidden from them later | Reveals only the member's own rows | Fixed | Hidden reads as missing on every route, checked by a structural test and over HTTP. EV-010 |
| BUG-009 | S2 | `fd8f958`, T14 | Two simultaneous requests can both pass the open-request limit; two administrators can decide the same request | Small overrun | Fixed | Quota under a lock per requester, one winner per decision. EV-010 |
| BUG-010 | S2 | `fd8f958`, L2 | Home, search, calendar, activity and the bell each load the whole catalogue; home also every asset | Slow on large libraries | Open | Work package G |
| BUG-011 | S3 | M5 tree | Jumping to a point in an MPEG-TS source can show a still picture for up to one keyframe interval | Wait or jump again | Open | Known limit candidate |
| BUG-012 | S2 | M7 tree before `949f2b1`, T14 | A module that handles its own unique-key conflict (a second install of the same indexer) inside an audited action / the winner is returned / PostgreSQL refuses the rest of the transaction and the request fails | Repeat the action | Fixed | Nested units of work join behind a savepoint. `UnitOfWorkTests`, EV-009 |
| BUG-013 | S3 | M6 tree, T22 | The season line counted from monitoring, so an adopted series had no count and one with a missing file still said it was complete | Look at the series header | Fixed | `d8b03ed`, EV-010 |
| BUG-014 | S3 | `d8b03ed`, T03 | The poster and the Home feature of a film whose adopted file is missing say "Not downloaded"; the title page says "File missing" | Open the title | Open | Accepted for the beta |
| BUG-015 | S1 | `main` `fd8f958` and later, T09, T10 | Play a title the browser cannot open directly but whose video can be copied (H.264 in MKV), on a fast disk / it starts at 0:00 / it starts near what is already prepared, minutes in, **Start from the beginning** included | Seek back | Fixed | FFmpeg's growing playlist has no end, so players joined it as a live broadcast. `HlsPlaylistTests`, `PlaybackHttpTests`; browser: first picture at 0.04 s with 84 s prepared, before at 24 s |
| BUG-016 | S2 | M6 tree, T03, T22 | Correct a file already in the library to the same series, or to fewer episodes / it stays in the library / it became an extra copy of itself and the episode was no longer available | **Use this copy** | Fixed | `IdentificationTests` |
| BUG-017 | S3 | M6 tree, T03 | Naming one episode of a series did not reach the other files with the same title already waiting | Select all, **Set title** | Fixed | `IdentificationTests`, browser |
| BUG-018 | S3 | M9 tree | Home cut the top of the first heading under the hero; an undetermined language read “root” | None | Fixed | `quality.test.ts`, browser |
| BUG-019 | S2 | `main` `fd8f958` and later, T10 | Resume, deep into it, a title whose video is only repackaged / it goes on from the saved place / the opening of the film played, with sound, until everything before the place had been copied (about 5 s for 45 minutes on a fast disk, longer on a slow one), and leaving in the meantime saved that as the place | Wait | Fixed | The stream now starts at the exact keyframe before the place and nothing plays or is reported before it is reached. `RemuxStartTests` (real FFmpeg, frame comparison), `PlaybackChoicesTests`, `PlayerViewing.test.tsx`; browser: the time shown equals the timecode in the picture |
| BUG-020 | S1 | `main` `fd8f958` and later, T09, R1 | Play an MKV with AV1 or VP9 video, or with FLAC, Opus or Vorbis sound / picture and sound / no picture, no start, or silence, with nothing said | Choose a lower quality, which converts the whole video | Fixed | A client's codecs are about files; `StreamFormat` says what a stream carries. `PlaybackPlannerTests`, `RemuxStartTests` (sound and picture within 120 ms, real FFmpeg); 15 codec combinations played in Chromium: 8 before, 15 after |
| BUG-021 | S2 | `main` `fd8f958` and later | Sound alone the browser cannot play (AC-3, E-AC-3, DTS) made the server convert the whole picture | None | Fixed | Decided while fixing BUG-020, which needs the same path: the picture is copied, the sound converted |

Use IDs such as `BUG-001`. Keep minimal, sanitized reproduction steps. Record transitions from open to fixed to verified. A proposed fix in a PR does not close an issue on a different build. Follow the repository’s private reporting instructions for sensitive findings.
