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
| Q05 | README badges and implementation differed in the reference snapshot | Confirm current release, lockfile and UI before reporting versions |

## Defects

S0 covers data loss, access boundary failures or unusable installation. S1 covers a broken core path or unreliable recovery. S2 has a safe workaround. S3 is minor polish. Severity describes impact independently of implementation order. Open S0 or S1 issues block both beta recommendations.

| ID | Severity | Candidate and case | Reproduction / expected / actual | Impact and workaround | State | Fix and retest |
|---|---|---|---|---|---|---|
| BUG-001 | S2 | M5 tree, T09 | A prepared copy that carries on from the middle of an MPEG-TS source / the picture continues / 2.5 s of frozen picture at the seam, frame count unchanged | A visible freeze once per film. No workaround | Fixed | `dd9ca10`, EV-003 |
| BUG-002 | S1 | `fd8f958`, T24 | Free space is read from the root of the path (`/` on Linux), not from the volume that holds the folder / the media disk's free space / the container's own filesystem | A full media disk is reported as healthy | Open | Work package B |
| BUG-003 | S1 | `fd8f958`, T23 | An import that parks (unavailable mount, conflict) leaves the acquisition goal in `Importing` for good / bounded, actionable state / stuck | Title can never be acquired again without a database repair | Open | Work package C |
| BUG-004 | S1 | `fd8f958`, T19 | A folder that is unavailable for a moment is only retried when the process starts again / automatic retry / stuck until restart | Restart the application | Open | Work package C |
| BUG-005 | S1 | `fd8f958`, T23 | Environmental failures (disk full, sidecar down) count as failures of the release and exclude it for good / only bad releases are excluded / good releases lost | Exclusions cannot be lifted | Open | Work package C |
| BUG-006 | S2 | `fd8f958`, T10 | A finished film or episode watched again never resumes and is missing from Continue watching, because `played` is never cleared; a finished film still offers Resume | Seek by hand | Open | Work package D |
| BUG-007 | S1 | `fd8f958`, T13 | An administrator cannot reset a member's password or second factor, and disabling an account leaves its sessions to expire on their own checks | Command line recovery for administrators only | Open | Work package E |
| BUG-008 | S2 | `fd8f958`, T17 | Progress and session reads by id skip the content check, so a member keeps reading their own progress of a title hidden from them later | Reveals only the member's own rows | Open | Work package E |
| BUG-009 | S2 | `fd8f958`, T14 | Two simultaneous requests can both pass the open-request limit; two administrators can decide the same request | Small overrun | Open | Work package E |
| BUG-010 | S2 | `fd8f958`, L2 | Home, search, calendar, activity and the bell each load the whole catalogue; home also every asset | Slow on large libraries | Open | Work package G |
| BUG-011 | S3 | M5 tree | Jumping to a point in an MPEG-TS source can show a still picture for up to one keyframe interval | Wait or jump again | Open | Known limit candidate |

Use IDs such as `BUG-001`. Keep minimal, sanitized reproduction steps. Record transitions from open to fixed to verified. A proposed fix in a PR does not close an issue on a different build. Follow the repository’s private reporting instructions for sensitive findings.
