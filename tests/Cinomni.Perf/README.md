# Cinomni.Perf

The load and measurement tool for the L2 catalogue (1,000 films, 100 series, 5,000 episodes, about 6,000 library
files). It is an application, not a test assembly: `dotnet test` skips it and nothing references it.

```text
Cinomni.Perf seed    [--database cinomni_perf_seed] [--anchor yyyy-MM-dd]
Cinomni.Perf run     --host <Cinomni.Host.dll> --out <folder> [--label text] [--quick]
Cinomni.Perf compare <result-a.json> <result-b.json> [--markdown <file>]
```

## Repeat it

Build the Host in Release and the tool, seed once, then run. Everything heavy goes through the build lock on a shared machine,
and nothing else should be using the cores while a run is on.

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
the ids of accounts, versions and streams come from the product's own factories and are the only thing that differs.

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
6. Fills the outbox and the command queue and times the drain.
7. Repeats a short mixed round three times and then checks that no FFmpeg or ffprobe process, transcode file, running command,
   unpublished event, open session or extra connection is left, and that memory is flat.
8. Starts the Host a last time with the data-access command log on and counts the commands each read causes, by request.

`result.json` is the machine-readable result; `host*.log` are the Host's own output. `compare` puts two of them side by side.
Progress reports are sent every two seconds instead of the web client's ten so that a short window holds enough of them; the
result states how many there were and how many outbox rows each caused, which does not depend on the beat.

Not measured here: hardware encoders, spinning disks, slow or lossy networks, and real playback devices.
