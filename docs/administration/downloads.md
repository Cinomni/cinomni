# Downloads

Cinomni downloads with its own BitTorrent engine, built on libtorrent, which runs in a separate
container (`torrent-sidecar`). It only sees the downloads folder: never your library, never the
recycle folder, never the database.

## Following a download

**Activity** lists every title Cinomni is acquiring. Open one to see:

- **Attempts**: each release that was tried, most recent first, and what became of it;
- the **download**: progress, speed, peers, and its own history;
- the **state history** of the acquisition as a whole.

From there you can **Pause**, **Resume** and **Retry** a download. A transfer the disk holds says *Waiting for disk
space* (or *for the disk*) and goes on by itself, so it has no Resume; one that is not moving says since when it is
stalled and when it is given up. A release chosen but not yet handed to the engine is shown under its title with the
cause and the next try.

A download that fails does not give up on the title. Cinomni records why, whose fault it was, and does
what follows from it:

| Whose fault | For example | What happens |
|---|---|---|
| The release | Nobody shares it, the torrent is broken, the file is not a video | It is not chosen again for that title, and another one is searched for a minute later. This is the only kind that uses up one of the title's attempts. |
| This installation | The disk, the network, the download engine | Nothing is held against the release. It is tried again after 5 minutes, then after longer, up to every 6 hours. |
| The indexer | It did not serve the file, or refused the account | The same. |
| A person | Somebody removed the download | The title waits 6 hours before it searches again. |

A title that keeps failing for reasons outside the release gives up after 24 times in a row, which is more
than four days; one whose releases keep failing gives up when its attempts are spent. **Retry now** starts it
over in both cases. A title is never left waiting for a download or an import that no longer exists:
Cinomni looks once a minute, and moves it on with the reason.

A release that was chosen and cannot be handed to the engine yet (the engine does not answer, the disk is
full) is not a download, so it is not in the list of downloads. `GET /api/downloads/waiting` shows it, with
what it waits for.

## Restarts

Download progress is saved in the database, not only on disk. After a restart (of Cinomni, of the
engine, or of the whole machine) downloads resume where they were, without starting again.

## When the disk is full or away

Cinomni looks at the free space of the downloads folder every 15 seconds. Below the free-space floor
(**Console → Settings → Storage**), or when the folder's disk is not mounted:

- every download is paused with its progress kept, and its history says why;
- a release chosen meanwhile waits, and starts later;
- finished downloads keep seeding, which only reads;
- nothing fails and nothing is searched for again.

When there is room again, or the disk is back, the downloads go on by themselves. One you paused yourself
stays paused. Resuming one by hand before that is refused with `downloads.storage_low` or
`downloads.storage_unavailable`. A finished download is never written off because its disk is away. See
[Storage and cleanup](storage-and-cleanup.md#the-floor-and-what-pauses).

## Stalls and seeding

These are application settings, set in the `cinomni` service's `environment` in the compose file. The two
timeouts are also live settings (`downloads.stallTimeout` and `downloads.metadataTimeout`): when the
environment does not fix them, they can be changed while Cinomni runs and apply to the downloads in progress.

| Setting | Default | Meaning |
|---|---|---|
| `Downloads__Transfers__StallTimeout` | `1.00:00:00` (1 day) | How long a download may make no progress before it fails and another release is searched for. A paused or held download is waiting, not stalled. |
| `Downloads__Transfers__MetadataTimeout` | `02:00:00` (2 hours) | How long a magnet link may take to say what it contains. Until it does nothing can be downloaded, and a swarm that has not answered in a couple of hours is almost always empty. |
| `Downloads__Transfers__SeedRatioLimit` | `1.0` | Stop seeding once the upload reaches this multiple of the size. `none` removes the limit. |
| `Downloads__Transfers__SeedTimeLimit` | `7.00:00:00` (7 days) | Stop seeding after this long. `none` removes the limit. |

Seeding survives a restart of the engine: a finished download goes back to seeding only, never to
downloading, as long as its files are still in the downloads folder. If they are not, it is closed.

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

Usenet leaves over this machine's own connection. It does not use the torrent tunnel, and a tunnel
hold does not stop it. A packed release (rar or par2) is refused and not downloaded: unpacking and
repair are not built.

A server that does not answer, or drops the connection, does not fail the download: it is tried again
and carries on from the articles already fetched. If the server has stayed silent for 15 minutes, the
download fails and the goal looks for another release. An article the server does not have fails it
at once, because repair is not built and waiting would not bring the article back. The articles are
kept in the download's folder until it finishes or fails, and are then removed.

## Egress: direct or through a VPN

`CINOMNI_TORRENT_EGRESS` in `.env` records your choice, and has no default on purpose.

### Direct

The engine connects to trackers and peers over this machine's own internet connection. Your public
IP address is what every tracker and every peer sees. **Console → System → Torrent egress** says so.

### Through a VPN

With the VPN overlay, the engine runs inside a tunnel container's network and has no network of its
own. List it in `COMPOSE_FILE` in `.env` (`scripts/init-env.sh --acquisition --egress vpn` writes this line;
a `-f` on the command line replaces it, so with `-f` name every file):

```bash
COMPOSE_FILE=docker-compose.yml:docker-compose.vpn.yml
docker compose up -d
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
(`/data/downloads` in the packaged layout), or finished downloads cannot be imported.

You can go on using the client for torrents of your own, in the same folder too:

- Every download of Cinomni's saves into a folder of its own inside the downloads folder, and that
  folder is how Cinomni knows its torrents. One you added yourself is never taken over, wherever it saves.
- When Cinomni picks a release whose torrent you already have in the client, it leaves yours alone and
  the title tries another release. To let Cinomni download that release, remove the torrent from the
  client first.
- When a download is removed with its files, or its seeding ends, Cinomni first asks the client where the
  torrent saves. If that is not the download's own folder, the torrent and its files stay, and the
  download's history says so. Moving a torrent of Cinomni's to another folder in the client therefore
  makes it yours.
- After a download has failed or been removed, a torrent you add for the same release is yours.
- Early versions saved straight into the downloads folder. The files of such a download are never
  deleted through the client; delete them by hand.

qBittorrent is somebody else's process: Cinomni cannot see or enforce where its traffic goes. With a
VPN tunnel configured, the egress check therefore fails closed and downloads stay held; the
guarantees in the previous section, and the list below, apply only to the built-in engine. See
[SECURITY.md](../../SECURITY.md#external-processes-ffprobe-ffmpeg-the-sidecar).

## What the built-in engine will not do

- Connect to addresses on your own machine or local network, for peers or trackers. A tracker hosted
  on your LAN is unreachable.
- Use DHT, local peer discovery or UPnP/NAT-PMP port mapping.
- Accept commands without the shared `CINOMNI_SIDECAR_CONTROL_TOKEN`.
