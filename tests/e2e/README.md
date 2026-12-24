# Browser journeys

Playwright specs that drive the built web app against `tests/Cinomni.E2E.Host`: the real modules, a real
database, filesystem, ffprobe, FFmpeg and playback, with a scripted metadata provider, indexer and transfer
engine. One spec per journey of `docs/roadmap/TEST-MATRIX.md`, named after its case (`T05-...spec.ts`).

```bash
# once: the web build, the host build and the browser
(cd web && npm ci && npm run build)
dotnet build tests/Cinomni.E2E.Host
cd tests/e2e && npm ci

# every run
bash scripts/e2e-up.sh      # starts the host on 127.0.0.1:5290, empty database, generated fixtures
npx playwright test         # desktop and mobile projects, one worker
bash scripts/e2e-down.sh    # stops the host
```

Set `CHROME` to a Chromium binary to use it instead of the browser Playwright installs
(`npx playwright install chromium`). `CINOMNI_E2E_PORT`, `CINOMNI_E2E_DIR` and `CINOMNI_E2E_DATABASE`
move the host, its folders and its database.

The host also has controls for the journeys about waiting and failing (all in `tests/Cinomni.E2E.Host/ControlEndpoints.cs`):
the provider and the indexer can be switched off, the engine held, the host's clock moved forward (every backoff and
retry time the modules compute is arithmetic on it), a scheduled job made due now (the scheduler runs on the real clock),
imports made to copy instead of link, and the call counts of the fakes read back. The storage drill the product ships
(`Storage__AllowSimulation`, `Storage__SimulationFile`) is turned on by `e2e-up.sh` and the file does not exist until a
journey writes it.

Rules the suite keeps: credentials are random per run; media is generated with FFmpeg at run time and never
committed; a spec starts from what it creates and does not rely on another spec's leftovers; waits are on
conditions, never fixed sleeps; `networkidle` is never used because the live-update stream never settles.
Control endpoints (`/__e2e/...`) exist only in the test host and answer only on loopback.

## Third-party component

| Component | Version | Licence | Provenance |
| --- | --- | --- | --- |
| `@playwright/test` | 1.66.1 (exact) | Apache-2.0 | npm registry, Microsoft; development dependency of this folder only, never shipped |
| `typescript` | 6.0.3 | Apache-2.0 | npm registry; same version as `web/`, used only for `npm run typecheck` here |
| `@types/node` | 26.6.11 | MIT | npm registry (DefinitelyTyped); same version as `web/` |
