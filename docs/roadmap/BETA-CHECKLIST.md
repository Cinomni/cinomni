# Beta acceptance register

This is the single source for gate state. [Plan](BETA-MASTER-PLAN.md) · [Test cases](TEST-MATRIX.md) · [Evidence IDs](BETA-STATUS.md) · [Decision](BETA-READINESS-REPORT.md)

Use `PENDING`, `IN_PROGRESS`, `IMPLEMENTED`, `VERIFIED`, `BLOCKED` or `DEFERRED`. Record a proof ID for each verified row. A failed test needs an issue ID. Never count an implementation, skip, simulated device or old CI run as fresh proof. A change affecting a verified behavior reopens that row. Preserve earlier evidence.

## Official criteria from the root roadmap

Reconcile this snapshot with the current root `ROADMAP.md` before making a decision. O02 and O03 were recorded there as delivered in alpha.3. Recheck them on the proposed candidate.

| ID | Observable result | Cases | State | Proof or gap |
|---|---|---|---|---|
| O01 | Manual web player pass on a real movie, series and 4K HDR source with audio, quality, text and picture subtitles | T09, T11, R1 | PENDING | Needs manual record |
| O02 | A member can change their own password and sign in with the new one | T16 | IMPLEMENTED | EV-010 (`IdentityPasswordHttpTests`, `HouseholdRecoveryHttpTests`). Browser journey pending |
| O03 | At default limits 4K plays or the UI explains the limitation and what to change | T09, R1 | IMPLEMENTED | Roadmap claim, recheck |
| O04 | A real installation was backed up before moving between consecutive alphas | T18, T20, R2 | PENDING | Record both tags and backup order |

## Proposed closed beta checks

These are additional acceptance decisions for this plan. Keep them distinct from official requirements. Apply all G rows to a closed-beta recommendation. Never defer a required row silently.

| ID | Milestone | Passing condition | Cases | State | Proof |
|---|---|---|---|---|---|
| G01 | M5 | Restart preserves active transfers and eligible seeding. No duplicate or unwanted download | T07, T19, R3 | IN_PROGRESS | EV-007, on `dd9ca10`. Run again on the candidate |
| G02 | M5 | Isolated upgrade and restore retain accounts, progress, settings and library | T18, T20, T21 | IN_PROGRESS | EV-008, on `bb96c18`, changed setting not exercised. Run again on the candidate |
| G03 | M6 | 1,000-file adoption and repeat scan preserve files and stable identities | T03, T19, L1 | IN_PROGRESS | EV-011 on `319d645`. Repeat on the candidate |
| G04 | M6 | Ambiguities can be reviewed and corrected without implicit acquisition | T22, L1 | IN_PROGRESS | EV-010, EV-011. Browser pass on the candidate pending |
| G05 | M7 | Fresh install reaches playback without mandatory acquisition setup | T01, T02, T09 | IN_PROGRESS | EV-010. Browser and image pass on the candidate pending |
| G06 | M7 | Backup status, storage guard and redacted diagnosis are usable from administration | T18, T24, R4 | IN_PROGRESS | EV-010. Browser and image pass on the candidate pending |
| G07 | M8 | Interrupted operations recover or give a bounded, actionable resolution | T06, T08, T19, T23, T24 | PENDING | — |
| G08 | M9 | Movie and episode progress survive reload, next episode and cancellation work | T09–T12, T25 | IN_PROGRESS | EV-009, EV-010. Browser journeys on the candidate pending |
| G09 | M10 | Requests, access, recovery and progress respect each viewer | T13–T17, R5 | IN_PROGRESS | EV-010. Browser journeys on the candidate pending |
| G10 | M11 | Repeatable critical paths and applicable CI jobs pass on the integrated revision | T01–T25, C1 | PENDING | — |
| G11 | M12 | Repeatable load, measured limits and cleanup recorded | L2 | PENDING | — |
| G12 | M13 | Candidate reviewed, all blocking issues closed, limits and recovery documented | R6 | PENDING | — |

## Additional public checks and optional scope

| ID | Scope | Passing condition | Cases | State | Proof |
|---|---|---|---|---|---|
| P01 | Public | Seven consecutive observed days without unresolved critical incidents or manual database repair | L3 | PENDING | — |
| P02 | Public | Supported client and hardware claims match the observed matrix. Untested claims are withdrawn or bounded explicitly | R1, R3, R6 | PENDING | — |
| E01 | Optional | Personal discovery and library improvements selected for this release are tested | T10, T12, T25 | DEFERRED | Select before freeze |
| E02 | Optional | Optional session controls and personal preferences tested when included | T13, T17, R5 | DEFERRED | Select before freeze |

If an optional item ships, verify its advertised behavior or remove the claim. A release-critical defect in any shipped function still blocks the decision.
