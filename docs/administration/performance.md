# Performance and limits

What one installation was measured to do, so that you can judge yours. These are figures of one machine
on one day, not a promise.

## What was measured

- **Library:** 1,000 films, 100 series with 5,000 episodes, 5,377 titles with a file, three accounts with
  progress, collections with restricted access.
- **Machine:** four processor threads of an AMD Ryzen 9 9900X, a local disk, PostgreSQL 16 on the same machine with
  its durability settings on, FFmpeg 8.0. The application was limited to those four threads. How fast it converts was
  measured on four threads of an older processor, an Intel i9-9900KF, with FFmpeg 6.1.
- **Method:** `tests/Cinomni.Perf` starts the application on a copy of that library, warms up, and asks for
  each page 30 times. The figures are two complete runs; where they differ, both are given. Other work was going on
  in the same computer, on other threads, so the slowest answers are worse than on a machine left alone.

## Pages

| Page | Time to answer, median | 95 of 100 are under |
|---|---|---|
| Home, everything it asks for | 8 to 11 ms | 12 to 14 ms |
| Library, first page and a page far down | 5 to 7 ms | 6 to 11 ms |
| Search while typing | 4 ms | 5 to 6 ms |
| A film | 6 ms | 10 to 12 ms |
| A series with its episodes | 9 to 11 ms | 13 to 16 ms |
| Upcoming | 4 to 5 ms | 5 to 6 ms |
| Activity | 8 to 10 ms | 12 to 13 ms |
| **Needs attention**, with a long list | 49 to 63 ms | 62 to 70 ms |

Each page asks only for what it shows, so what is sent hardly depends on the size of the library. Before
0.1.0-alpha.6 most of them read the whole catalogue. The first number of each pair is from before, the second from
now, and the size in brackets is what travels, because answers are compressed:

| Page | 1,100 titles, 5,000 episodes | 5,400 titles, 20,000 episodes |
|---|---|---|
| Home | 2,271 kB (606) → 23 kB (5) | 10,111 kB (2,876) → 23 kB (5) |
| Opening the search | 852 kB (111) → 17 kB (3) | 4,184 kB (541) → 17 kB (3) |
| Upcoming | 871 kB (114) → 22 kB (4) | 4,260 kB (557) → 89 kB (18) |
| Activity | 2,675 kB (523) → 171 kB (37) | 11,661 kB (2,603) → 212 kB (44) |
| The notifications list | 866 kB (115) → 13 kB (4) | 4,197 kB (545) → 13 kB (4) |

It also takes less of the processor. On the same machine, a visit to Home went from some 65 ms of processor time to
14 ms, Upcoming from 27 to 4 ms, and the notifications list from 31 to 5 ms.

Upcoming grows with what airs in the month on screen. Searching used to happen in the browser, over the
catalogue it had read. Now the server is asked at each pause in the typing, and sends 6 kB.

## Starting a video

| How it is delivered | Until the first piece of video, median |
|---|---|
| Direct Play | 9 to 13 ms |
| Remux, with or without converting the sound | 0.12 s |
| Transcode, HEVC 1080p to H.264 on the processor | 1.5 to 2.1 s |

A conversion is handed over once there are some seconds of video in hand, or after two seconds at most, so that it
does not stop right after it starts. It used to be handed over in 0.8 to 1.0 s on this machine.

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
| Start, from nothing to ready | 6 to 7 s |
| Memory with this library | 290 MB idle, 360 MB at most under load |
| Scan of a new folder | 48 to 65 files a second, reading each with ffprobe |
| Backlog after an outage | 10,000 events and 2,000 tasks caught up in 9 to 12 s |
| Looking for black bars in a library that has just been added | About half an hour for 5,377 files, one at a time in the background |

After the load no FFmpeg process, temporary file, open session or unfinished task was left.

## What was not measured

GPUs, spinning disks and network shares, slow or lossy connections, televisions and phones, libraries much
larger than this one, and weeks without a restart. A folder on a network share or a spinning disk will be
scanned and repackaged at the speed of that disk.

## Repeating it

`tests/Cinomni.Perf/README.md` has the commands. It needs PostgreSQL, FFmpeg and no network, and never touches an
installation. Give it a machine with nothing else to do.
