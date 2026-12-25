# Beta acceptance register

This is the single source for gate state. [Plan](BETA-MASTER-PLAN.md) · [Test cases](TEST-MATRIX.md) · [Evidence IDs](BETA-STATUS.md) · [Decision](BETA-READINESS-REPORT.md)

Use `PENDING`, `IN_PROGRESS`, `IMPLEMENTED`, `VERIFIED`, `BLOCKED` or `DEFERRED`. Record a proof ID for each verified row. A failed test needs an issue ID. Never count an implementation, skip, simulated device or old CI run as fresh proof. A change affecting a verified behavior reopens that row. Preserve earlier evidence.

## Official criteria from the root roadmap

Reconcile this snapshot with the current root `ROADMAP.md` before making a decision. O02 and O03 were recorded there as delivered in alpha.3 and were checked again on the 0.1.0-alpha.6 candidate. `BLOCKED` in this register means that what is missing cannot be produced from this repository: the forms to fill in for O01, O04, P01 and P02 are in the [decision](BETA-READINESS-REPORT.md#forms).

The states below are those of the 0.1.0-alpha.6 candidate. Every behavior it changed was run again, so the proofs named are the ones taken on it; earlier evidence stays in the ledger.

| ID | Observable result | Cases | State | Proof or gap |
|---|---|---|---|---|
| O01 | Manual web player pass on a real movie, series and 4K HDR source with audio, quality, text and picture subtitles | T09, T11, R1 | BLOCKED | External: needs a person, real titles and a real 4K HDR source. Generated media only so far: EV-016, EV-017, EV-036 |
| O02 | A member can change their own password and sign in with the new one | T16 | VERIFIED | EV-036 (browser, computer and phone sizes) |
| O03 | At default limits 4K plays or the UI explains the limitation and what to change | T09, R1 | VERIFIED | EV-036, with a generated 4K HDR10 source. A real source belongs to O01 |
| O04 | A real installation was backed up before moving between consecutive alphas | T18, T20, R2 | BLOCKED | External: needs a real installation and its operator, moving from 0.1.0-alpha.5 to 0.1.0-alpha.6 once it is published. The same path passes in isolation, EV-033 |

## Proposed closed beta checks

These are additional acceptance decisions for this plan. Keep them distinct from official requirements. Apply all G rows to a closed-beta recommendation. Never defer a required row silently.

| ID | Milestone | Passing condition | Cases | State | Proof |
|---|---|---|---|---|---|
| G01 | M5 | Restart preserves active transfers and eligible seeding. No duplicate or unwanted download | T07, T19, R3 | VERIFIED | EV-034 (real containers), EV-036 (T07, T19). A sidecar of 0.1.0-alpha.5 or older still ends its finished downloads when it is recreated, which an upgrade does once: EV-033 |
| G02 | M5 | Isolated upgrade and restore retain accounts, progress, settings and library | T18, T20, T21 | VERIFIED | EV-033, with the comparison corrected in EV-032. The first proof, EV-025, is qualified there: one of its checks could not fail. Isolated installations only; it does not stand for O04 |
| G03 | M6 | 1,000-file adoption and repeat scan preserve files and stable identities | T03, T19, L1 | VERIFIED | EV-011, EV-035, EV-036 (T03, T19) |
| G04 | M6 | Ambiguities can be reviewed and corrected without implicit acquisition | T22, L1 | VERIFIED | EV-035, EV-036 (T22) |
| G05 | M7 | Fresh install reaches playback without mandatory acquisition setup | T01, T02, T09 | VERIFIED | EV-038 (published files and images on an empty machine), EV-036 (T01, T02, T09) |
| G06 | M7 | Backup status, storage guard and redacted diagnosis are usable from administration | T18, T24, R4 | VERIFIED | EV-035 (failed backup, audit and redaction tests), EV-036 (T18, T24), EV-033 (command line) |
| G07 | M8 | Interrupted operations recover or give a bounded, actionable resolution | T06, T08, T19, T23, T24 | VERIFIED | EV-034, EV-036 (T06, T08, T19, T23, T24) |
| G08 | M9 | Movie and episode progress survive reload, next episode and cancellation work | T09–T12, T25 | VERIFIED | EV-036 (T09 to T12, T25). In Firefox a resumed picture can stand still for about a second (EV-042) |
| G09 | M10 | Requests, access, recovery and progress respect each viewer | T13–T17, R5 | VERIFIED | EV-035, EV-036 (T13 to T17) |
| G10 | M11 | Repeatable critical paths and applicable CI jobs pass on the integrated revision | T01–T25, C1 | VERIFIED | EV-035, EV-036, EV-037, run locally with the commands of the CI jobs. The jobs themselves have not run on this candidate: that needs it pushed |
| G11 | M12 | Repeatable load, measured limits and cleanup recorded | L2 | VERIFIED | EV-040, `docs/administration/performance.md` |
| G12 | M13 | Candidate reviewed, including an independent automated review, all blocking issues closed, limits and recovery documented | R6 | VERIFIED | EV-041. No S0 or S1 open; limits in the user documentation and in the release notes. No person has reviewed the changes: that belongs to whoever merges them |

## Additional public checks and optional scope

| ID | Scope | Passing condition | Cases | State | Proof |
|---|---|---|---|---|---|
| P01 | Public | Seven consecutive observed days without unresolved critical incidents or manual database repair | L3 | BLOCKED | External: seven real days have not passed. Nothing shorter stands for them |
| P02 | Public | Supported client and hardware claims match the observed matrix. Untested claims are withdrawn or bounded explicitly | R1, R3, R6 | BLOCKED | External: no physical device, GPU or Safari was tried on this candidate. The documentation says so |
| E01 | Optional | Personal discovery and library improvements selected for this release are tested | T10, T12, T25 | VERIFIED | Shipped: next episode, history, watched state, filters kept on the way back. EV-036 (T10, T12, T25). Personal lists, cast and related titles are not in this release |
| E02 | Optional | Optional session controls and personal preferences tested when included | T13, T17, R5 | VERIFIED | Shipped: sessions of an account, its own streams and playback preferences. EV-035, EV-036 (T10, T13, T16, T17) |

If an optional item ships, verify its advertised behavior or remove the claim. A release-critical defect in any shipped function still blocks the decision.
