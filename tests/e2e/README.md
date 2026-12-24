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
imports made to copy instead of link, a scan or an import held part of the way, the engine emptied as if it had started
again, and the call counts of the fakes read back (adds by release, so that one title fetched twice shows). The storage
drill the product ships (`Storage__AllowSimulation`, `Storage__SimulationFile`) is turned on by `e2e-up.sh` and the file
does not exist until a journey writes it.

`restartHost({ reset: false })` stops the host's process and starts it again on the same data; with `kill: true` it goes
without a word (`CINOMNI_E2E_KILL=1 bash scripts/e2e-down.sh`), as it does when the power goes. The transfer engine is part
of that process and keeps its torrents in a file beside it, so a restart leaves them as a separate engine would.

The host does not look for the hardware at start, as the product does. Picture subtitles are offered once it has, so a journey
that needs them asks for it first (`POST /api/playback/hardware/probe`).

Rules the suite keeps: credentials are random per run; media is generated with FFmpeg at run time and never
committed; a spec starts from what it creates and does not rely on another spec's leftovers; waits are on
conditions, never fixed sleeps; `networkidle` is never used because the live-update stream never settles.
Control endpoints (`/__e2e/...`) exist only in the test host and answer only on loopback.

## What a failed run leaves behind

On your own machine: a picture of every page the journey had open, a trace and the HTML report. The last two carry the
session and the passwords of the run, so CI makes neither and keeps only the pictures, for a week.

The picture and the log of a CI job can be seen by others, so nothing that signs anybody in may reach them:

- `support/fixtures.ts` takes the picture and paints over every password or code field and the temporary password an
  administrator is shown. A journey that puts another secret on the screen adds it there.
- `newSecret()`, the administrator's password and every session `Api` opens go through `keepOutOfTheLog`, which has GitHub
  print `***` instead. A secret a journey reads off a page, out of an answer or from a file goes through it too.
- The address of a stream carries the session; what a page logs about one is kept without it.

## The film the subtitle journeys watch

`movie-disc.mkv` is made by `scripts/make-fixtures.sh` like the rest: 60 s of a flat picture, with two sounds (440 and
880 Hz), two text subtitles and two picture ones. Nothing in it is taken from a disc or from another project.

- **The number of every frame is written along its top edge**, 16 black or white blocks, lowest bit first. A journey
  reads the pixels of what is shown (`support/picture.ts`) and so knows which moment of the film it is looking at.
- **The picture subtitles are written by `support/picture-subtitles.ts`**, from the structure of the format: FFmpeg reads
  Presentation Graphics (PGS, `.sup`) and cannot write it. Each line is a flat block of colour in a place of its own.
  The PGS track is drawn for 1920x1080, as a disc's is, over a picture of 1280x720; the VobSub one is made from the same
  program by FFmpeg's own `dvdsub` encoder. The journey reads its times and places from that same file.
- **How exact it is**: a picture subtitle must come and go within two frames (83 ms) of its time, for every frame that
  reached the screen. A text subtitle is drawn by the page, which hears where the film is about four times a second, and
  has half a second.
- **A line that began before the stream did is not shown**, only the next one: FFmpeg starts reading the subtitles where
  the picture starts. The journeys that restart a stream do it from a stop between two lines.

## Third-party component

| Component | Version | Licence | Provenance |
| --- | --- | --- | --- |
| `@playwright/test` | 1.66.1 (exact) | Apache-2.0 | npm registry, Microsoft; development dependency of this folder only, never shipped |
| `typescript` | 6.0.3 | Apache-2.0 | npm registry; same version as `web/`, used only for `npm run typecheck` here |
| `@types/node` | 26.6.11 | MIT | npm registry (DefinitelyTyped); same version as `web/` |
