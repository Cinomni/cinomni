# Performance and limits

What one installation was measured to do, so that you can judge yours. These are figures of one machine
on one day, not a promise.

## What was measured

- **Library:** 1,000 films, 100 series with 5,000 episodes, 5,377 titles with a file, three accounts with
  progress, collections with restricted access.
- **Machine:** four processor threads of an Intel i9-9900KF, a local disk, PostgreSQL 16 on the same machine with
  its durability settings on, FFmpeg 6.1. The application was limited to those four threads.
- **Method:** `tests/Cinomni.Perf` starts the application on a copy of that library, warms up, and asks for
  each page 30 times. The figures are the two last complete runs; where they differ, both are given. Other
  work was going on in the same computer, on other threads, so the slowest answers are worse than on a machine
  left alone.

## Pages

| Page | Time to answer, median | 95 of 100 are under |
|---|---|---|
| Home, everything it asks for | 45 to 50 ms | 142 to 212 ms |
| Library, first page and a page far down | 4 to 8 ms | 13 to 27 ms |
| Search while typing | 3 to 4 ms | 4 to 24 ms |
| A film | 5 ms | 9 to 35 ms |
| A series with its episodes | 10 to 13 ms | 19 to 62 ms |
| Upcoming | 21 to 35 ms | 67 to 84 ms |
| Activity | 22 to 38 ms | 76 to 88 ms |
| **Needs attention** and its count | 5 to 7 ms | 7 to 8 ms |

Home, Upcoming, Activity and the notifications list read the whole catalogue each time, so what they send
grows with it: 2.2 MB for Home with this library, some 0.6 MB as it travels, because answers are compressed.
Nothing here is slow on a home network at this size. Away from home, a slow connection is what you will notice.

## Starting a video

| How it is delivered | Until the first piece of video, median |
|---|---|
| Direct Play | 10 to 16 ms |
| Remux, with or without converting the sound | 0.13 s |
| Transcode, HEVC 1080p to H.264 on the processor | 1.5 to 1.9 s |

Three people watching at once, two of them on Direct Play, added nothing measurable to these pages. Nor did a
scan of 1,000 files going on beside three people: no request failed.

## Converting on the processor

How fast four threads convert, compared with playing it. Under 1.0 a video cannot be watched as it is
converted.

| Source | One at a time | Two at a time, each |
|---|---|---|
| HEVC 1080p to H.264 1080p | 3.1 times | 1.8 times |
| HEVC 4K HDR to H.264 1080p, colours brought to SDR | 1.25 times | 0.66 times: too slow |

So with four threads and no GPU, count on **two** people whose videos need converting at 1080p, or **one** with
a 4K HDR film and nothing to spare. A real film with much grain is harder than the generated picture used here.
When a conversion falls behind, Cinomni says so and prepares a copy in the background
([Transcoding and hardware](transcoding.md)). Most films need none of this: only their sound is converted.

## The rest

| | Measured |
|---|---|
| Start, from nothing to ready | 7 to 9 s |
| Memory with this library | 260 MB idle, 380 MB at most under load, and level after three rounds |
| Scan of a new folder | 40 files a second, reading each with ffprobe |
| Backlog after an outage | 10,000 events and 2,000 tasks caught up in 9 to 11 s |
| Looking for black bars in a library that has just been added | About an hour for 5,377 files, one at a time in the background |

After the load no FFmpeg process, temporary file, open session or unfinished task was left.

## What was not measured

GPUs, spinning disks and network shares, slow or lossy connections, televisions and phones, libraries much
larger than this one, and weeks without a restart. A folder on a network share or a spinning disk will be
scanned and repackaged at the speed of that disk.

## Repeating it

`tests/Cinomni.Perf/README.md` has the commands. It needs PostgreSQL, FFmpeg and no network, and never touches an
installation. Give it a machine with nothing else to do.
