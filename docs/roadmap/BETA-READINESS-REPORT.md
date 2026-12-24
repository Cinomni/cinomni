# Cinomni • 0.1.0-beta.1 decision

**NOT ASSESSED** — This template contains no release approval. Replace this notice after evaluating an identified candidate.

[Acceptance register](BETA-CHECKLIST.md) · [Evidence](BETA-STATUS.md) · [Issues](KNOWN-ISSUES.md) · [Tests](TEST-MATRIX.md)

## Candidate

| Field | Record at assessment |
|---|---|
| Date, reviewer and independent reviewer | Pending |
| Branch, SHA, local changes and image digests | Pending |
| Previous alpha, migration base and sidecar version | Pending |
| Supported environment and real devices | Pending |
| CI results and evidence IDs | Pending |

## Decision rules

Choose the highest stage fully supported by evidence. An unknown required result prevents promotion. Distinguish the upstream beta criteria from the additional household-quality target.

1. **NOT READY** — No safe runnable build, an open S0/S1 issue, or failed baseline integrity.
2. **READY FOR INTERNAL TESTING** — An isolated installation starts, smoke tests pass and no S0/S1 issue is open. Remaining beta checks have named owners or next actions.
3. **READY FOR CLOSED BETA** — All O and G checks pass, applicable shipped extras are verified, and there are no open S0/S1 issues. Supply the recovery procedure and known limitations to testers.
4. **READY FOR PUBLIC BETA** — Closed criteria plus P01 and P02 pass. All public compatibility claims match observed evidence. Release notes and support instructions are ready.

A green recommendation authorizes no release action. Keep official feature freeze and publication decisions with the maintainer.

## Findings to complete

| Question | Required evidence | Assessment |
|---|---|---|
| What changed for a household? | Implemented scope, exclusions and user-visible regressions | Pending |
| Are the official beta conditions met? | O01–O04, with real versus simulated evidence identified | Pending |
| What survived interruption? | G01–G07, backup ID without secrets, recovery and upgrade outcomes | Pending |
| What was usable in the browser? | G08–G10, roles, devices, playback paths and missing combinations | Pending |
| Where are operating limits? | G11–G12, host specs, measurements and open risks | Pending |
| How long was it observed? | P01–P02, dates, gaps and public claim boundaries | Pending |
| What blocks the next stage? | Issue IDs, impact, owner, safe next action and required proof | Pending |

## Operator handoff

Reference the verified installation guide, release notes, upgrade instructions and offline recovery procedure for this build. State known unsupported paths, unresolved design conflicts and manual tests still needed. Include the minimum reproducible next step. Do not include real credentials, usernames, library paths or dumps.
