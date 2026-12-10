# Downloads

Cinomni downloads with its own BitTorrent engine, built on libtorrent, which runs in a separate
container (`torrent-sidecar`). It only sees the downloads folder: never your library, never the
recycle folder, never the database.

## Following a download

**Activity** lists every title Cinomni is acquiring. Open one to see:

- **Attempts**: each release that was tried, most recent first, and what became of it;
- the **download**: progress, speed, peers, and its own history;
- the **state history** of the acquisition as a whole.

From there you can **Pause**, **Resume** and **Retry** a download.

A download that fails does not give up on the title. Cinomni records why, and searches for another
release.

## Restarts

Download progress is saved in the database, not only on disk. After a restart (of Cinomni, of the
engine, or of the whole machine) downloads resume where they were, without starting again.

## Stalls and seeding

These are application settings, set in the `cinomni` service's `environment` in the compose file:

| Setting | Default | Meaning |
|---|---|---|
| `Downloads__Transfers__StallTimeout` | `1.00:00:00` (1 day) | How long a download may make no progress before it fails and another release is searched for. A paused or held download is waiting, not stalled. |
| `Downloads__Transfers__SeedRatioLimit` | `1.0` | Stop seeding once the upload reaches this multiple of the size. `none` removes the limit. |
| `Downloads__Transfers__SeedTimeLimit` | `7.00:00:00` (7 days) | Stop seeding after this long. `none` removes the limit. |

Seeding ends when the engine restarts: a finished download is closed rather than added again, because
re-adding it would download again whatever has been removed from the downloads folder since.

## Usenet

A Newznab release is not given to the torrent engine. Set these on the `cinomni` service if you want
that release downloaded. Leave the host empty and a Usenet release fails with that reason before its
NZB is taken from the indexer, so none of the indexer's NZB downloads is spent on it.

| Setting | Meaning |
|---|---|
| `Downloads__Usenet__Host` | The server host name. Empty means Usenet is off. |
| `Downloads__Usenet__Port` | `563` with TLS, `119` without, when unset. |
| `Downloads__Usenet__UseTls` | `true` by default. |
| `Downloads__Usenet__Username` / `__Password` | Optional sign-in. The password is not logged. |
| `Downloads__Usenet__Par2Path` | `par2` by default. The program that verifies and repairs a release. |
| `Downloads__Usenet__UnarPath` / `__LsarPath` | `unar` and `lsar` by default. The programs that extract an archive and list it first. |

The three programs are in the packaged image. They are read from configuration when Cinomni starts,
not from the console, so nothing sent to the server can point them at another program.

Usenet leaves over this machine's own connection. It does not use the torrent tunnel, and a tunnel
hold does not stop it.

### What is fetched, and what happens next

A release can be a video file, or an archive of one (rar, including multi-volume RAR 5, 7z or zip),
usually with par2 files beside it. Cinomni fetches the video or the archive volumes and the small par2
file that describes them. The par2 recovery volumes, usually most of the par2 data, are fetched only if
something turns out to be missing, and then only as many as the repair needs. Pictures, nfo and sfv
files are not fetched at all.

Once everything is on disk, the download runs through these steps, each one written on its history so
you can see what was decided:

1. **Verify.** par2 checks every file. "par2 found every block of the release" means nothing is missing.
2. **Fetch recovery**, if blocks are missing: the history says how many blocks par2 needs, how many
   recovery files were chosen to cover them and how many blocks those hold ("par2 needs 12 more
   blocks; fetching 2 recovery files holding 12 recovery blocks").
3. **Repair.** par2 rebuilds the missing blocks: "par2 rebuilt 12 blocks using 2 recovery files".
4. **Unpack.** The archive is listed first and judged from that listing, then extracted into a folder
   of its own. Only the video files are kept; the archives, the par2 files and everything else are
   removed, so Import finds the video and the NZB.

A download that is verifying, repairing or unpacking still shows as downloading. One step of one
download runs at a time, apart from the article fetching, and a restart picks up the step that was
running and runs it again from its start.

Pausing or removing a Usenet download stops a repair or an extraction running on it at once: the
program is stopped, the release's files are put back, and only then is the download paused, or its
files deleted. Resuming it runs the step it was paused in again from its start.

### When a release is refused or fails

| On the history | What it means |
|---|---|
| This release is packed, and unpacking it needs 'unar' … | The programs are missing. A packed release is refused before any of it is fetched. |
| The Usenet server does not have part of this release, and the release carries no par2 data to rebuild it. | An article is gone and there is nothing to repair it with. |
| 40 blocks of this release are missing or damaged, and it carries 12 recovery blocks, so par2 cannot repair it. | More is gone than the release can rebuild. Decided as soon as par2 says so, before the recovery volumes are fetched. |
| After 2 recovery files, par2 still needs 3 more blocks, and the recovery files left hold 1 … | The recovery data fetched was not enough (some of it was damaged too), and what is left cannot make up the difference. |
| Part of this release never arrived, and par2 is not available on this server to rebuild it. | par2 was there when the articles were fetched and is not now. |
| Part of this release never arrived in a file its par2 data does not cover … | The hole is in a file the recovery set does not describe, so nothing can rebuild it. |
| The archive is protected by a password … | Cinomni does not unpack protected archives. |
| The archive holds a link … / names a file outside its own folder … / holds a device or a pipe … | The archive was built to write somewhere it should not. Nothing was extracted. |
| The archive would unpack to … | It claims, or turns out, to be far larger than its packed size, or than the disk can take. An extraction that writes past the limit is stopped. |
| The archive holds no video file this installation can import. | Nothing in it would be imported. |

Every failure leaves only the NZB in the download's folder, and the goal looks for another release.

A server that does not answer, or drops the connection, does not fail the download: it is tried again
and carries on from the articles already fetched. If the server has stayed silent for 15 minutes, the
download fails and the goal looks for another release. Without par2 on this server (a native install
without it), a release is not verified, and an article the server does not have fails the download at
once.

## Egress: direct or through a VPN

`CINOMNI_TORRENT_EGRESS` in `.env` records your choice, and has no default on purpose.

### Direct

The engine connects to trackers and peers over this machine's own internet connection. Your public
IP address is what every tracker and every peer sees. **Console → System → Torrent egress** says so.

### Through a VPN

With the VPN overlay, the engine runs inside a tunnel container's network and has no network of its
own:

```bash
docker compose -f docker-compose.yml -f docker-compose.vpn.yml up -d
```

Set `CINOMNI_TORRENT_EGRESS=vpn` and fill in the VPN block of `.env`: at least
`VPN_SERVICE_PROVIDER`, and the WireGuard or OpenVPN credentials your provider gives you. The default
tunnel image is gluetun, pinned to a known version; another image can be used if it meets the contract
described in [DEPLOYMENT.md §8](../../DEPLOYMENT.md#8-the-vpn-overlay-opt-in).

Only torrent traffic goes through the tunnel. Indexer searches, metadata and subtitles use the
server's normal connection.

Cinomni checks regularly that torrent traffic would really leave through the tunnel (the device
exists, an ordinary packet would leave through it, and the source address, in IPv4 and IPv6, is the
tunnel's). When
that stops being true:

- the engine stops its own traffic immediately;
- every download is **held**: paused, with its progress kept, and marked *Network held*;
- administrators get a notification;
- nothing fails and nothing is searched for again.

When the tunnel is back and verified, held downloads resume on their own and another notification is
sent.

How strictly this is enforced is `CINOMNI_TUNNEL_LOSS_POLICY`:

| Policy | Behaviour |
|---|---|
| `block` (default) | Hold on the first failed check. A held download cannot be resumed by hand. |
| `pause-and-alert` | Hold after two failed checks in a row. **Resume anyway** is allowed, and recorded. |
| `ignore` | Only report. Traffic continues over whatever route exists. |

Before you trust it, run the drop drill in
[DEPLOYMENT.md §8](../../DEPLOYMENT.md#the-drop-drill) against your own tunnel.

## Using your own qBittorrent instead (opt-in)

Instead of the built-in engine, Cinomni can drive an existing qBittorrent through its Web API. Set
these in the `cinomni` service's `environment`:

| Setting | Meaning |
|---|---|
| `Downloads__Engine` | `Qbittorrent`. Unset, the built-in engine is used. |
| `Downloads__Qbittorrent__BaseAddress` | The Web UI address, for example `http://qbittorrent:8080`. |
| `Downloads__Qbittorrent__Username` / `__Password` | Its Web UI credentials (the username defaults to `admin`). |

qBittorrent must save into the same downloads folder, **at the same path**, that Cinomni imports from
(`/data/downloads` in the packaged layout), or finished downloads cannot be imported. Cinomni only
takes over torrents that save into that folder, never the ones you added to the client yourself.

qBittorrent is somebody else's process: Cinomni cannot see or enforce where its traffic goes. With a
VPN tunnel configured, the egress check therefore fails closed and downloads stay held; the
guarantees in the previous section, and the list below, apply only to the built-in engine. See
[SECURITY.md](../../SECURITY.md#external-processes-ffprobe-ffmpeg-the-sidecar).

## What the built-in engine will not do

- Connect to addresses on your own machine or local network, for peers or trackers. A tracker hosted
  on your LAN is unreachable.
- Use DHT, local peer discovery or UPnP/NAT-PMP port mapping.
- Accept commands without the shared `CINOMNI_SIDECAR_CONTROL_TOKEN`.
