# Cinomni.Perf

The load and measurement tool for the L2 catalogue (1,000 films, 100 series, 5,000 episodes, about 6,000 library
files). It is an application, not a test assembly: `dotnet test` skips it and nothing references it.

```text
Cinomni.Perf seed    [--database cinomni_perf_seed] [--anchor yyyy-MM-dd] [--films 1000] [--series 100]
Cinomni.Perf run     --host <Cinomni.Host.dll> --out <folder> [--label text] [--client current|previous] [--quick]
Cinomni.Perf pages   --host <Cinomni.Host.dll> --out <folder> [--label text] [--client current|previous] [--samples 30]
Cinomni.Perf compare <result-a.json> <result-b.json> [--markdown <file>]
```

## Repeat it

Build the Host in Release and the tool, seed once, then run. Nothing else should be using the processors while a run is on.

```bash
dotnet build src/Host/Cinomni.Host -c Release
dotnet build tests/Cinomni.Perf -c Release
dotnet tests/Cinomni.Perf/bin/Release/net10.0/Cinomni.Perf.dll seed
dotnet tests/Cinomni.Perf/bin/Release/net10.0/Cinomni.Perf.dll run \
  --host src/Host/Cinomni.Host/bin/Release/net10.0/Cinomni.Host.dll --out ./perf-run-1 --label base
```

It needs PostgreSQL 16 on 127.0.0.1:5442 with the development credentials (`CINOMNI_PERF_PG_PORT` names another port, which is what a measurement should use: a server of its own, with no other work on it), `ffmpeg` and `ffprobe` on the path, and no network.
Files go under `~/.cache/cinomni-perf` (`CINOMNI_PERF_DATA` overrides it): the generated media fixtures, a library of
hard links to them, and two folders of a thousand files each for the scan scenarios. A seed makes the same catalogue every time;
the ids of accounts, versions and streams come from the product's own factories and are the only thing that differs. `--films` and
`--series` make a larger one (fifty episodes to a series); give it a `--database` of its own and name it to a run with
`--seed-database`.

## Two builds of the pages

`pages` measures only what the web client asks for when it opens Home, the search field, Upcoming, Activity and the notifications,
in a few minutes, so that two builds can be measured in turns: A, B, A, B. That matters more than anything else on a machine that does
other work, because the load changes between one run and the next.

```bash
export CINOMNI_PERF_PG_PORT=5464
for turn in 1 2 3; do
  taskset -c 0-3 dotnet Cinomni.Perf.dll pages --host before/Cinomni.Host.dll --client previous --label before --out before-$turn
  taskset -c 0-3 dotnet Cinomni.Perf.dll pages --host after/Cinomni.Host.dll --client current --label after --out after-$turn
done
dotnet Cinomni.Perf.dll compare before-1/pages.json after-1/pages.json
```

`--client` says which requests a page makes: `current` is the web client of this checkout, `previous` the one up to 0.1.0-alpha.5, which
read the whole catalogue on these pages. A build only answers the client made for it. Each page gets a Host process of its own and a
copy of the seeded database, and the result has, per visit: the time, the bytes plain, with gzip and with Brotli, the requests, the
commands and the rows the database read, the Host's processor time, and the most memory it held for one person and for four at once.
`otherProcessesCores` is what everything else on those processors used meanwhile. Start the database server with autovacuum off once the
seed has been analysed, or its own reads can be counted as idle work and hide those of a page.

## What a run does

1. Clones the seeded database, so every run starts from the same rows. The seed already holds the black-bar rows an installed
   library has; the background cost of a library that has just landed is measured separately at the end.
2. Starts the Host as its own process several times to time a cold start to a ready answer, then once more for the rest.
3. Measures the idle floor (CPU, transactions and rows per second), then every read the web client makes, page by page, as the
   median and p95 of a fixed sample after a warm-up, with the bytes of the answer, the rows the database read for it and the Host's
   CPU, each with the idle floor taken off.
4. Starts playback as Direct Play, as a repackage (MKV to HLS) and as a conversion (HEVC to H.264), each a separate row, with the
   time to the first piece of media.
5. Holds one, two and three viewers reporting progress, a mixed set, and three viewers while a library scan of a thousand files runs.
   With three viewers, and again during the scan, somebody else opens Home every two seconds: `homeMs` is how long that took.
6. Fills the outbox and the command queue and times the drain.
7. Repeats a short mixed round three times and then checks that no FFmpeg or ffprobe process, transcode file, running command,
   unpublished event, open session or extra connection is left, and that memory is flat.
8. Starts the Host a last time with the data-access command log on and counts the commands each read causes, by request.

`result.json` is the machine-readable result; `host*.log` are the Host's own output. `compare` puts two of them side by side.
Progress reports are sent every two seconds instead of the web client's ten so that a short window holds enough of them; the
result states how many there were and how many outbox rows each caused, which does not depend on the beat.

Not measured here: hardware encoders, spinning disks, slow or lossy networks, and real playback devices.
