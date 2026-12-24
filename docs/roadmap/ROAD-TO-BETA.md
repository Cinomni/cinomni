# Road to beta • engineering index

[Plan](BETA-MASTER-PLAN.md) · [Gate register](BETA-CHECKLIST.md) · [Status and evidence](BETA-STATUS.md) · [Verification](TEST-MATRIX.md) · [Known issues](KNOWN-ISSUES.md) · [Decision](BETA-READINESS-REPORT.md)

The root `ROADMAP.md` holds the official release plan. This directory holds the engineering work towards the first beta. [Status and evidence](BETA-STATUS.md) is its only progress record.

## What each milestone has to prove

| Work | Requirement | Proof in this plan |
|---|---|---|
| M5 downloads and recovery | Transfers, seeding and stored data survive restarts, recreation and upgrades | G01, G02, O04, T19–T21 |
| M6 reconciliation and import | Files already owned are adopted in place, and imports are atomic and repeatable | G03–G04, L1, T22 |
| M7 administration | Backups, storage, health and access can be managed from the console | G05–G06, R4 |
| M8 durable acquisition | Every goal reaches a result or says what it waits for | G07, T06–T08, T23–T24 |
| M9 playback and preferences | Playback path, progress, tracks and subtitles follow the viewer | G08, O01, O03, R1 |
| M10 identity and requests | Accounts, sessions, requests and content limits hold on every route | G09, O02, R5 |
| M11 integration | The movie and series scenarios run end to end | G10, C1 |
| M12 load and operating limits | Limits come from repeatable measurements | G11, L2 |
| M13 candidate decision | The root release plan and the evidence agree | G12, P01, P02 |

## Decisions for reviewers

1. **Existing requirements versus new scope.** Scanning and reconciling registered media is a requirement. A wizard for unrelated libraries, a matching queue and a 1,000-entry test are extensions of this plan. Scanning a completed download is separate from both.
2. **Provenance.** Everything is implemented from neutral acceptance criteria, without porting from other products. Linking libtorrent, with its notice, is the named exception. General-purpose libraries go through the normal dependency review in `CONTRIBUTING.md`.
3. **Licence.** AGPL-3.0-or-later, as in `LICENSE`.
4. **Post-MVP scope.** The MVP exclusions do not roll back features that already ship. Usenet covers an NZB that is already a single video file; repair and unpacking stay out. Server updates reuse the existing server-sent event stream.

## Change review

For each change record the requirement or extension, acceptance proof, failure behaviour, authorization, persisted decision and recovery path where they apply. Test critical logic against a failing example first. Keep lifecycle transitions explicit and relational state typed. Verify durable state after replay and check that logs carry no secrets. Report missing review or CI evidence.
