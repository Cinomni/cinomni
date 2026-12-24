# Road to beta • engineering index

[Plan](BETA-MASTER-PLAN.md) · [Gate register](BETA-CHECKLIST.md) · [Handoff](BETA-STATUS.md) · [Verification](TEST-MATRIX.md) · [Triage](KNOWN-ISSUES.md) · [Decision](BETA-READINESS-REPORT.md)

Use the root `ROADMAP.md` for the official release plan. Start from the handoff and reconcile the checkout before implementing. The handoff doubles as the implementation status so there is a single progress record.

## Design baseline

The documentation baseline is [Cinomni/docs at b25da5a](https://github.com/Cinomni/docs/tree/b25da5a9dd446c677ae09d8a23824987185794bd). Verify later revisions before using it. Access may require the maintainer’s GitHub connection. Links below point to the current branch. Keep internal design material out of public artifacts.

| Work | Design references | Proof in this plan |
|---|---|---|
| M5 downloads and recovery | FR-DL-1..3, FR-OPS-1..2, NFR-REL-1..4 | G01, G02, O04, T19–T21 |
| M6 reconciliation and import | FR-LIB-1..2, FR-IMP-1..3 | G03–G04, L1, T22 |
| M7 administration | FR-OPS-3..4, FR-ID-1 | G05–G06, R4 |
| M8 durable acquisition | FR-ACQ-1..3, FR-OPS-1..2 | G07, T06–T08, T23–T24 |
| M9 playback and preferences | FR-PB-1..5, FR-SUB-1..2 | G08, O01, O03, R1 |
| M10 identity and requests | FR-ID-1..2, FR-REQ-1 | G09, O02, R5 |
| M11 integration | MVP scenarios and slice completion | G10, C1 |
| M12 load and operating limits | NFR-PERF-1..4 | G11, L2 |
| M13 candidate decision | Root release plan and reviewed evidence | G12, P01, P02 |

Read the relevant [functional requirements](https://github.com/Cinomni/docs/blob/main/product/functional-requirements.md), [quality requirements](https://github.com/Cinomni/docs/blob/main/product/non-functional-requirements.md), [dependency matrix](https://github.com/Cinomni/docs/blob/main/architecture/dependency-rules.md), [recovery design](https://github.com/Cinomni/docs/blob/main/architecture/failure-recovery.md) and [filesystem rules](https://github.com/Cinomni/docs/blob/main/security/filesystem-security.md). The mapping above establishes traceability. Additional UX and test targets are proposals.

## Decisions for reviewers

1. **Existing requirements versus new scope.** FR-LIB-2 covers scanning and filesystem reconciliation. A wizard for unrelated libraries, a matching queue and a 1,000-entry test are proposed extensions. Verify what already exists first. Keep scanning a completed download separate from reconciling registered media.
2. **Prior decisions.** Follow [ADR-0001](https://github.com/Cinomni/docs/blob/main/architecture/adr/ADR-0001-clean-room-y-reutilizacion.md) over earlier reuse guidance. Implement from neutral acceptance criteria. No porting from studied products, including MIT projects. Linking libtorrent with its notice is the named exception. General-purpose libraries remain subject to normal dependency review.
3. **License and CI drift.** [Revised ADR-0002](https://github.com/Cinomni/docs/blob/main/architecture/adr/ADR-0002-licencia-producto.md) records AGPL-3.0-or-later. The older GPL wording and advisory CI description in the [proposed Definition of Done](https://github.com/Cinomni/docs/blob/main/delivery/definition-of-done.md) are historical. Verify current code, license and branch rules. Flag documentation corrections separately.
4. **Post-MVP scope.** The original MVP exclusions do not roll back shipped features. Preserve the current single-video NZB boundary, watch for superseding explicit decisions and check pending PRs individually. Reuse SSE for server updates where appropriate under [ADR-0010](https://github.com/Cinomni/docs/blob/main/architecture/adr/ADR-0010-tiempo-real.md).

## Change review

For each change record the requirement or proposed extension, acceptance proof, failure behavior, authorization, persisted decision and recovery path where applicable. Test critical logic against a failing example first. Keep lifecycle transitions explicit and relational state typed. Verify durable state after replay and check observability without secrets.

At handoff identify any follow-up in the separate design repository. Decisions go to ADRs, new events to the event catalogue, schema changes to entity and relational models, lifecycle changes to state machines, and new dependencies to the third-party register. Keep provenance for original implementation. Report missing review or CI evidence. Do not edit the design repository as a side effect of a code task.
