# Transcoding and hardware

## When Cinomni converts a video

For every playback, Cinomni picks one of three methods and records why (viewers see it in the player;
see [Watching](../user-guide/playback.md#direct-play-remux-and-transcode)):

- **Direct Play**: the file as it is. Almost free.
- **Remux**: the same video, repackaged. The sound is copied too, or converted to AAC when the browser or
  the stream cannot take it. Cheap: the picture is never converted.
- **Transcode**: converted to HLS on the fly with FFmpeg. Expensive.

A transcode happens when the browser cannot play the video codec, when a picture subtitle is burned
in, when the viewer picks a lower quality, or when the file is above the server's **Maximum
resolution** or **Maximum bitrate**. HDR tone mapping never causes a transcode on its own; it applies
when one is happening anyway.

## Limits

| `.env` variable | Default | Meaning |
|---|---|---|
| `CINOMNI_MAX_TRANSCODES` | 4 | Conversions (transcodes and remuxes) running at once on the server. |
| `CINOMNI_MAX_TRANSCODES_PER_ACCOUNT` | 2 | The same, per account. |
| `CINOMNI_CPUS` / `CINOMNI_MEMORY` | `4.0` / `2g` | Resources for the whole application container. |

A request above a limit is refused with a message saying which one; Direct Play is never limited. Below the
**Free space floor** (Settings → Storage) no new conversion is started, answered with `503`, `playback.storage_low` and
a message that says the server is low on disk space; Direct Play and the conversions already running go on, and a
new prepared copy is not begun either. On
the default 4 CPUs without a GPU, 2 simultaneous 1080p transcodes is a realistic limit, or one of a 4K HDR film
([measured](performance.md#converting-on-the-processor)).

A conversion stops when its viewer stops, when its player has gone silent, or after six hours at most. Its
FFmpeg process and its files go with it.

Silence is measured against what the player last said of itself, because a page on the screen reports every
10 seconds and one in the background may not be able to:

| The player was last seen | Its place is given to somebody who would be refused | It ends by itself |
|---|---|---|
| on the screen, playing or paused | after 1 minute | after 2 minutes |
| in a background tab, on a locked phone, or in a client that does not say | never | after 5 minutes (`Playback__TranscodeIdleTimeout`) |

The check for the last column runs every 30 seconds. The five minutes are for pages the browser slows down:
in Chromium 160 the 10-second timer of a hidden tab with nothing playing kept its pace for five minutes, and
ran once a minute from then on; a tab put to sleep reports nothing. A shorter time would end the
stream of somebody who switched tabs. A player that comes back later than that is told so, and opens the
stream again from the same position.

Anyone refused for want of a place sees their own streams and can end one of them. Nobody sees or ends another
account's there, administrators included: **Sign out everywhere** in **Console → Users** is what ends whatever
an account is playing.

## Where a stream starts

A remux or a transcode that does not begin at the start of the film (a resume, a jump to a part that is not
prepared) begins as near the place asked for as the file allows:

- A transcode shows its first picture at the place itself.
- A remux copies the picture, so it can only begin at a keyframe: the last one before the place. The player
  then goes to the place inside the stream. This costs reading and copying up to one keyframe interval.
- Transport and program streams (`.ts`, `.m2ts`, `.mpg`, `.vob`) have no index of their keyframes. Cinomni
  reads the stretch before the place to find one: 3 seconds, then 12, then 40, and no longer than 5 seconds of
  work in all.

A stream is given to the player once it reaches far enough past the viewer's place to be played until the player
asks for more, or two seconds after its first segment, whichever comes first. On a server that converts slower
than about three times real time those two seconds pass without gaining anything, and a slow answer in the first
seconds of a stream can still stop the picture for as long as it takes.

Measured in Chromium with a 150-second transport stream of 1280×720 H.264, a keyframe every 10 seconds,
converted on the processor of a server that had two to five times as much work queued as it had processors. The
lowest and highest of five runs; the resumes include opening the page:

| | Picture moving after | Longest still picture |
|---|---|---|
| A jump inside what is prepared | 0.1 to 0.4 s | 0.2 s |
| A resume or a jump outside it, remux | 1.3 to 3.7 s | 0.2 s |
| A resume or a jump outside it, transcode | 1.4 to 5.4 s | 0.2 s |

In all of them the picture was within 0.1 s of the place it was asked for, and so was the sound.

Where no keyframe is found in those 40 seconds, a remux begins at the start of the film and the player waits
until it reaches the place, and a transcode may show a still picture until the next keyframe.

## Using a GPU

The standard image converts on the CPU. An overlay adds a GPU:

| Server | GPU | Overlay | Backend |
|---|---|---|---|
| Linux | Intel or AMD | `docker-compose.hwaccel.yml` | VAAPI, or Quick Sync on Intel |
| Linux | NVIDIA | `docker-compose.nvidia.yml` | NVENC (decode with NVDEC) |
| Windows / macOS with Docker Desktop | any | none | CPU only: Docker Desktop cannot pass the GPU through |

### Intel or AMD

1. Find the host's `render` group id: `getent group render`.
2. Set it in `.env`: `CINOMNI_RENDER_GID=<id>`.
3. Add the overlay to `COMPOSE_FILE` in `.env` (`;` instead of `:` on Windows) and start:

   ```bash
   COMPOSE_FILE=docker-compose.yml:docker-compose.hwaccel.yml
   docker compose pull
   docker compose up -d
   ```

   Keep every overlay you already use in that line: a playback-only installation, for instance, lists
   `docker-compose.playback-only.yml` too. A `-f` on the command line replaces `COMPOSE_FILE`; if you use
   it, name every file. The `-hwaccel` image follows `CINOMNI_IMAGE_TAG`, like every other image.

If the server has more than one GPU, point `Playback__HardwareAcceleration__DevicePath` at the
right `/dev/dri/renderD…` node in the `cinomni` service's environment.

### NVIDIA

1. Install and configure the NVIDIA Container Toolkit on the host, and check that Docker sees the GPU:
   `docker run --rm --gpus all ubuntu:26.04 nvidia-smi`.
2. Add the overlay to `COMPOSE_FILE` in `.env` (`;` instead of `:` on Windows) and start. Keep every overlay
   you already use in that line, the playback-only one included; a `-f` on the command line replaces
   `COMPOSE_FILE`.

   ```bash
   COMPOSE_FILE=docker-compose.yml:docker-compose.nvidia.yml
   docker compose up -d
   ```

## The hardware test

Applying an overlay makes a GPU *available*; Cinomni only uses it after testing it. At every start,
and whenever you press **Run hardware test**, each possible backend must really encode (and then
decode) a few frames. Only what passes is used; anything else falls back to the CPU, never to a failed
start or a failed playback.

**Console → Settings → Playback → Transcoding hardware** shows:

- each backend that passed, with the codecs it encodes and decodes;
- whether HDR tone mapping, subtitle burn-in and software HEVC are available;
- **Show test details**: every test that ran, and FFmpeg's own error for each failure.

Run the test again after installing or updating a driver; no restart is needed.

| What you see | Likely cause |
|---|---|
| No tests listed | The GPU device never reached the container: no overlay, wrong device path, or (NVIDIA) no GPU granted. |
| Encode failed with a permission error | `CINOMNI_RENDER_GID` is missing or wrong. |
| Only HEVC encode failed | The GPU encodes H.264 but not HEVC; common on older GPUs. H.264 still uses it. |
| Only a decode failed | The GPU still encodes; decoding that codec is done on the CPU. |

## 4K and HDR

- Converting 4K HDR on the CPU is slower than real time with the default resources. The first time a
  stream of such a file falls behind, Cinomni prepares a copy of it in the background that every browser
  plays as it is, tells the viewer when it should be ready, and plays the copy from then on. Copies are
  kept under `/data/prepared`, up to *Prepared copy space* (100 GB by default); the one played longest
  ago makes room first. To play such files live instead, give the container 8–16 CPUs and about 6 GB
  (`CINOMNI_CPUS`, `CINOMNI_MEMORY`), or use a GPU.
- Tone mapping brings HDR10 and HLG to SDR when converting. Dolby Vision, profile 5 included, is read
  from the file's own metadata and brought to SDR with its real colours, once the hardware test has
  proved it on a Vulkan device. The *Transcoding hardware* panel shows *Dolby Vision colour*, the device,
  and, when it is unavailable, why.
- The image always has a CPU Vulkan device, so Dolby Vision colour is right everywhere, but a CPU-only
  host converts it well below real time: such a file plays from a prepared copy, as above. An Intel or AMD GPU passed to the container is used for it
  automatically; for an NVIDIA GPU, the NVIDIA overlay asks the toolkit for its Vulkan driver.
- Where the test fails (a native install whose FFmpeg has no libplacebo 7.360 or newer, for instance),
  profiles 7 and 8 tone-map from their HDR10 base layer, profile 5 is converted without its own colour
  and the plan says so, and a file whose profile could not be read is tone-mapped as HDR10.
- A device that plays the file directly receives it untouched, so an HDR screen shows real HDR.

## Everything else

Every setting, the exact test procedure, running the server natively on Windows for a GPU, and what
has and has not been verified on real hardware are in
[DEPLOYMENT.md §9](../../DEPLOYMENT.md#9-transcoding-and-hardware-acceleration).
