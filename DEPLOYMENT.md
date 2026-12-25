# Deploying Cinomni

This document is for the person who runs Cinomni on their own machine. It is self-contained: it
describes the image, the settings it reads, the one storage rule that is not optional, and what to do
when something is wrong.

For development (building, testing, the module pattern), read [CONTRIBUTING.md](./CONTRIBUTING.md)
instead. For security practices and how to report a vulnerability, read
[SECURITY.md](./SECURITY.md).

---

## 1. What you are deploying

One image, built from the repository root by [`Dockerfile`](./Dockerfile):

| | |
|---|---|
| Platform | `linux/amd64` only. One node. |
| Contains | The ASP.NET Core Host (every module, in one process), the built web client in `/app/wwwroot`, `ffmpeg` / `ffprobe`, the PostgreSQL 16 client so the installation can back up *and restore* its own database, and the restore script itself at `/app/scripts/cinomni-restore.sh` (section 6). |
| Runs as | uid/gid **1654**, the non-root account the .NET base image provides. Never root. Every capability is dropped, and the container filesystem is read-only apart from `/data` and a temporary filesystem for scratch, so the application never rewrites its own code or the bundle it serves. |
| Listens on | port **8080**, plain HTTP. There is no TLS inside the image. |
| Serves | `/api/**` (the API), `/health` (the probe), and every other path from `index.html` so a deep link survives a reload. |
| Storage | `/data/library`, `/data/downloads`, `/data/transcodes`, `/data/prepared`, `/data/backups`. |
| Database | PostgreSQL 16, a separate container. Cinomni applies every schema migration itself, on startup. |

The libtorrent sidecar is a second image, built from `sidecar/torrent/`. It runs as the same uid
(section 4 explains why that matters), it is never published on the host, and it is given the download
staging directory only, not your library.

FlareSolverr 3.4.5 is an isolated browser service at `http://flaresolverr:8191` on the internal
`indexer-control` network. It has no host port and no internet-capable network. Its explicit
`PROXY_URL` points to `indexer-egress`, the only service on both `indexer-control` and `edge`.
That forward proxy resolves names itself, rejects every DNS answer unless all answers are public, and
connects to the validated numeric address rather than resolving the name again. It accepts HTTP proxy
requests and HTTPS CONNECT, but never logs target hosts, paths, queries, or URLs. Cinomni's derived
image keeps the upstream image pinned by digest and adds Chrome's `--proxy-bypass-list=<-loopback>`;
without that flag Chrome can silently bypass a configured proxy for loopback and link-local targets.
FlareSolverr runs at warning log level with bounded CPU, memory, processes and application concurrency.

`docker-compose.yml` wires the three together and needs nothing else: no overlay, no tunnel.
`docker-compose.dev.yml` and `docker-compose.sidecar.yml` are development files: they are not used
here, and the credentials in them are development-only and must never be reused.

> ### Read this before you acquire anything
>
> **In the default topology the torrent sidecar talks to trackers and peers over this machine's own
> internet connection.** Your household's public address is what the swarm sees and what a tracker
> records for every torrent you take part in. Cinomni does not hide it, and there is nothing here that
> stops traffic if a tunnel goes down.
>
> That is why `CINOMNI_TORRENT_EGRESS` has no default: `docker compose up` refuses to start until you
> write down which of the two you are choosing.
>
> | `CINOMNI_TORRENT_EGRESS` | What you get |
> |---|---|
> | `direct` | The above. Everything works; nothing is hidden. |
> | `vpn` | You also apply `docker-compose.vpn.yml` (section 8) with a tunnel image you chose and trust. The sidecar runs inside a tunnel container's network namespace with no addresses of its own, libtorrent is bound to the tunnel device by name, and Cinomni holds every download the moment its traffic stops verifiably leaving through that tunnel. Downloads keep their progress and resume on their own. |
>
> The value is recorded on the sidecar container and is not enforced. It exists so that nobody starts
> downloading without having made the choice. What enforces anything is the overlay, and only when it
> is applied.

---

## 2. Before the first run

You need Docker with the Compose plugin, **v2.24 or newer** (`docker compose version`). The VPN overlay
in section 8 uses a merge directive older versions do not understand. And you need a directory for your
media.

```bash
git clone https://github.com/cinomni/cinomni.git
cd cinomni

cp .env.example .env
# Open .env and set POSTGRES_PASSWORD, CINOMNI_TORRENT_EGRESS and CINOMNI_SIDECAR_CONTROL_TOKEN
# (openssl rand -hex 32). Nothing starts until all three are set — see the box in section 1 for what
# the second one means.
```

Or let `scripts/init-env.sh` write it: it generates `POSTGRES_PASSWORD`, `CINOMNI_SIDECAR_CONTROL_TOKEN` and
`CINOMNI_SECRET_KEY`, records `CINOMNI_UID`/`CINOMNI_GID`, creates the data folders, makes the file readable
by its owner only and never overwrites an existing `.env`.

```bash
scripts/init-env.sh --playback-only                  # no downloads: see "Playback only" below
scripts/init-env.sh --acquisition --egress direct    # or vpn; there is no default for this one
```

Add `--media <folder>` to read a folder of films and series you already have, where it is, read-only
(`docker-compose.media.yml`). The folder must exist, and must not be, hold or sit inside the data folder.
Without a clone, download `docker-compose.yml`, `init-env.sh`, `env.example` and the overlays you use from the
release into one folder and run `sh ./init-env.sh` there.

**Overlays go in `COMPOSE_FILE`, in `.env`**, so that a plain `docker compose up -d` is always right
(`;` separates them on Windows). `scripts/init-env.sh` writes the line for what it knows; add the others
yourself, for example
`COMPOSE_FILE=docker-compose.yml:docker-compose.playback-only.yml:docker-compose.media.yml:docker-compose.hwaccel.yml`.
**A `-f` on the command line replaces `COMPOSE_FILE`; it does not add to it.** With `-f`, name every file,
or an overlay you left out silently stops applying: without the playback-only one, the torrent sidecar,
FlareSolverr and the egress guard start.

### Playback only

An installation that only plays media it already has can leave out the torrent sidecar, the indexer
egress guard and FlareSolverr:

```bash
COMPOSE_FILE=docker-compose.yml:docker-compose.playback-only.yml     # in .env
```

The overlay sets `Downloads__Engine=None`, so the application is healthy without a sidecar, never polls one
and answers anything that would need one with `downloads.not_configured`. Compose substitutes every file
before it merges them, so the two variables the base file requires (`CINOMNI_TORRENT_EGRESS` and
`CINOMNI_SIDECAR_CONTROL_TOKEN`) still need some text even though what they name does not start: put
`CINOMNI_TORRENT_EGRESS=none` and any text for the token in `.env` (the script does, and also sets
`COMPOSE_FILE` so a plain `docker compose up -d` uses the overlay). Without the overlay the stack is exactly
what it was. The checklist on Console → System has **I only want to play my own media**, which leaves the
acquisition steps out of it.

### The data folders

Skip this if you used `scripts/init-env.sh`: it created the folders, owned by the account it wrote to `.env`,
and running the `chown` below afterwards would give them to an account `.env` does not name. By hand, create
the folders and give them to the account the containers run as:

```bash
mkdir -p data/library data/downloads data/prepared
sudo chown -R 1654:1654 data
```

If your media already lives somewhere and is owned by you, point `CINOMNI_DATA_DIR` at it and set
`CINOMNI_UID` / `CINOMNI_GID` to your own ids (`id -u`, `id -g`) instead of chowning anything.

If you do that **after having started Cinomni once**, also remove the transcode volume, which was
created for the previous account and would otherwise stay unwritable:

```bash
docker compose down
docker volume rm cinomni_cinomni-transcodes
```

Cinomni will not refuse to start over it (an unwritable transcode directory is a logged warning and
costs only just-in-time transcoding), but transcodes will fail until the volume is recreated. The same
applies to the sidecar's development volume if you ever used `docker-compose.sidecar.yml` before this
version: `docker volume rm cinomni-torrent-data`, or give it to the new account once with
`docker run --rm -u 0:0 -v cinomni-torrent-data:/data ghcr.io/cinomni/cinomni-torrent-sidecar:<version> chown -R 1654:1654 /data`.
Unlike the transcode volume, the sidecar refuses to start when it cannot write its data root, and says
so in its log.

---

## 3. Settings

Everything comes from `.env`, which `docker-compose.yml` reads. `.env` is git-ignored; `.env.example`
is the committed template and holds no real values.

### Required

| Variable | What happens without it |
|---|---|
| `POSTGRES_PASSWORD` | `docker compose up` aborts. There is no default and there will never be one. Two characters cannot be used: `'`, which ends the quoted password inside the connection string, and `$`, which Compose expands while reading `.env`, so the value that arrives is not the one you pasted. Letters, digits and `-_.~` are always safe. |
| `CINOMNI_TORRENT_EGRESS` | `docker compose up` aborts. `direct` or `vpn`; read the box in section 1. There is no default because there is no answer Cinomni can pick for you. |
| `CINOMNI_SIDECAR_CONTROL_TOKEN` | `docker compose up` aborts. The credential on the torrent sidecar's gRPC control port, in either topology (section 8, "The control port"). `openssl rand -hex 32`. |

### Secret storage

| Variable | Default | Meaning |
|---|---|---|
| `CINOMNI_SECRET_KEY` | *(empty)* | The key stored secrets are encrypted with: an indexer's credential (its API key, or the password for a definition-backed login), a metadata provider key entered under Settings, and the authenticator secret of two-factor sign-in. Without the key nobody can turn two-factor on. 32 bytes, base64: `openssl rand -base64 32`. |

Empty is a supported state, not a broken one: the installation starts, logs once that the variable is
unset, and **refuses to store a credential** rather than saving one in plaintext. The attempt fails
naming this variable. Everything that needs no credential (a public indexer, the whole rest of the
application) is unaffected.

Treat it like the database password, and note what losing it costs. It does not lose the
installation; it makes every secret stored under it unreadable, and Cinomni reports those as *not
configured* rather than pretending to decrypt them. Changing the key does the same thing, so rotate
deliberately and re-enter what it protected. Nothing here can re-encrypt what it can no longer read.

### Storage and identity

| Variable | Default | Meaning |
|---|---|---|
| `CINOMNI_DATA_DIR` | `./data` | Host directory mounted at `/data` in **both** containers. Read section 4. |
| `CINOMNI_UID` / `CINOMNI_GID` | `1654` | The account both containers run as. It must own `CINOMNI_DATA_DIR`. |
| `TZ` | `UTC` | Time zone for timestamps in the interface and the logs. |

### Downloads

Application settings rather than `.env` variables: set them in the `cinomni` service's `environment`
(for example `Downloads__Transfers__StallTimeout: "12:00:00"`).

| Setting | Default | Meaning |
|---|---|---|
| `Downloads__Transfers__StallTimeout` | `1.00:00:00` | How long a download may make no progress while the engine is trying before it fails and its goal searches for another release. Paused, held and engine-queued downloads are waiting, not stalled. Also the live setting `downloads.stallTimeout`. |
| `Downloads__Transfers__MetadataTimeout` | `02:00:00` | How long a magnet may take to say what it contains before it fails the same way. One longer than the stall timeout changes nothing. Also the live setting `downloads.metadataTimeout`. |
| `Downloads__Transfers__SeedRatioLimit` | `1.0` | A new download stops seeding once it has uploaded this multiple of what it downloaded. Empty or `none` removes the bound. |
| `Downloads__Transfers__SeedTimeLimit` | `7.00:00:00` | A new download stops seeding after this long. Empty or `none` removes the bound. |

Seeding survives a sidecar restart, which is what an upgrade does to it. Within a checkpoint pass
(30 seconds) of the new sidecar, and once egress verifies, a finished download is added back
**seed-only** from its last checkpoint: the sidecar puts it in libtorrent's upload mode, outside the
session's queue, so it never requests a piece and nothing deleted from staging since it finished is
fetched again. It goes back only when every file it wanted is still in its folder at its size; if
one is gone, cut short, or a link, or if the engine's check then finds it incomplete, it is closed
on its history (`SeedingLost`, with the reason) and its files are left where they are. The seeding
limits keep counting from the checkpoint, so a download that had given back its share stops at once.

The sidecar never connects to an address on this machine or its networks (private, loopback,
link-local, CGNAT and multicast ranges, in IPv4 and IPv6) for peers and trackers alike. A tracker
hosted on your own network is therefore unreachable from Cinomni.

### Network

| Variable | Default | Meaning |
|---|---|---|
| `CINOMNI_BIND_ADDRESS` | `127.0.0.1` | Loopback by default, because the image speaks plain HTTP. Widen it only behind a reverse proxy. |
| `CINOMNI_HTTP_PORT` | `8080` | Published port on the host. |

The browser boundary publishes no ports. Cinomni reaches FlareSolverr by the stable Compose service
name `flaresolverr`; FlareSolverr has no ambient `HTTP_PROXY` or `HTTPS_PROXY`, only its application
specific `PROXY_URL=http://indexer-egress:8080`. Do not attach FlareSolverr directly to `edge` or add
other services to `indexer-control`: either change removes the deployment boundary's useful isolation.

### Publishing beyond loopback

`CINOMNI_BIND_ADDRESS` defaults to `127.0.0.1` because the image speaks plain HTTP and carries none of
the defences a public endpoint needs. Widening it puts an unprotected application on the network, so
widen it **only** behind a reverse proxy, and only one that does all four of the following. None of
them is optional, and none of them is something Cinomni will do for you. See *What an internet-facing
deployment does not get from Cinomni* in [SECURITY.md](./SECURITY.md).

1. **Terminate TLS**, and redirect plain HTTP to it. Credentials and the session bearer token cross
   the network on every request.
2. **Declare the proxy, and make it write `X-Forwarded-For` itself.** Cinomni throttles
   `POST /api/identity/login` and `POST /api/identity/setup` (ten requests a minute per client by
   default, adjustable under **Console → Settings**), but it counts the address the request *arrives
   from*. Behind a proxy you have not declared, that address is the proxy for everybody: the whole
   household lands in one bucket and locks each other out, while the attacker sharing it is no more
   restricted than before. Two things are needed, and **both** of them:

   - Set `CINOMNI_TRUSTED_PROXIES` to your proxy's address or its CIDR range (comma-separated for
     several; a container's address is assigned by the runtime, so the range is usually the stabler
     choice). Set `CINOMNI_PROXY_HOPS` if more than one proxy is chained; it counts *hops*, not
     addresses. A proxy left out is simply not believed, which fails safe.
   - **Configure the proxy to set the header, not to relay one.** nginx:
     `proxy_set_header X-Forwarded-For $remote_addr;` (or `$proxy_add_x_forwarded_for` to append to a
     chain you control). A bare `proxy_pass` forwards the client's own headers untouched, and then a
     caller picks their own rate-limit bucket by typing a different `X-Forwarded-For` on each
     request. That is a complete bypass that looks identical from Cinomni's side, because from here a
     relayed header and one the proxy wrote are the same bytes. Caddy and Traefik set it correctly by
     default; nginx does not.

   Cinomni logs at startup which address it is counting and how many proxies it trusts, so you can
   confirm the result rather than assume it.
3. **Keep the session token out of your access log.** The web client appends the bearer token as a
   query parameter for media elements, which cannot set headers. Anything logging full request URLs
   will record those tokens; exclude the query string, or the log becomes a credential store.
4. **Forward the scheme, and set `CINOMNI_HSTS=true`.** Cinomni sets its own content security
   policy and hardening headers on every response, so there is nothing for the proxy to add. HSTS is
   the exception and it needs both halves: the switch, because it is a statement about your
   deployment that no request can establish, and `proxy_set_header X-Forwarded-Proto $scheme;` so
   Cinomni can tell which requests actually arrived over TLS.

   Do not set the switch unless TLS really is in front. `Strict-Transport-Security` tells a browser
   to refuse plain HTTP to this host for six months, and the only way back is clearing HSTS state in
   every browser that saw it. Leaving it off costs nothing but a header: everything that protects
   the session token is in the content security policy, which is always sent.

   If your proxy sets its own copy of any of these headers it wins, which is the right way round; a
   proxy that strips them leaves the client with none.
5. **Complete first-run setup before the address is reachable.** `POST /api/identity/setup` has to be
   anonymous (there is no account yet to authorize it), and it hands the administrator account to
   whoever calls it first. Create yours over loopback, then publish.

A single-user installation reached over a VPN or a private network needs none of this, which is the
deployment this default is aimed at.

### Database

| Variable | Default | Meaning |
|---|---|---|
| `POSTGRES_USER` | `cinomni` | Change only before the first start; the data volume is created for whatever this says. |
| `POSTGRES_DB` | `cinomni` | Same. |

### VPN: only read when you apply the overlay

Nothing here is read without `docker-compose.vpn.yml`. Section 8 explains what they do; this is the
list.

| Variable | Default | Meaning |
|---|---|---|
| `VPN_SERVICE_PROVIDER` | **none** | Required by the overlay. Which provider the tunnel image connects to. |
| `VPN_TYPE` | `wireguard` | `wireguard` or `openvpn`. |
| `WIREGUARD_PRIVATE_KEY`, `WIREGUARD_ADDRESSES`, `WIREGUARD_PRESHARED_KEY` | empty | WireGuard credentials, passed to the tunnel image unread. Cinomni never parses or logs them. | 
| `WIREGUARD_PUBLIC_KEY`, `WIREGUARD_ENDPOINT_IP`, `WIREGUARD_ENDPOINT_PORT` | empty | A peer you bring yourself. Set `VPN_SERVICE_PROVIDER=custom` and fill these from the config's `[Peer]` block. The endpoint must be an IP. Leave them empty for a provider on gluetun's list. |
| `OPENVPN_USER`, `OPENVPN_PASSWORD` | empty | The OpenVPN equivalent. |
| `VPN_SERVER_COUNTRIES`, `VPN_SERVER_CITIES` | empty | Where the provider should put you. |
| `CINOMNI_TUNNEL_LOSS_POLICY` | `block` | `block`, `pause-and-alert` or `ignore`. Read by both the sidecar and the application, which accept the same three words in any casing. A value that is not one of the three becomes `block`. |
| `CINOMNI_TUNNEL_DEVICE` | `tun0` | The interface the tunnel creates, libtorrent binds to and Cinomni verifies: one name for all three. |
| `CINOMNI_TUNNEL_POLL_INTERVAL` | `00:00:30` | How often the application re-checks. The sidecar stops its own traffic on the first failed observation regardless. |
| `CINOMNI_VPN_IMAGE` | pinned gluetun | A different tunnel image. Section 8 states the contract it has to satisfy. |
| `CINOMNI_SIDECAR_LISTEN` | `0.0.0.0:50051` | Where the control port binds inside the tunnel namespace. |
| `CINOMNI_VPN_OUTBOUND_SUBNETS` | empty | Only if Cinomni's own network is on a subnet the tunnel container does not treat as local. |

### Resource limits

`CINOMNI_CPUS` (4.0), `CINOMNI_MEMORY` (2g), `SIDECAR_CPUS` (2.0), `SIDECAR_MEMORY` (1g). These are
Compose v2 `deploy.resources.limits`; older tooling ignores them silently. The application defaults
are sized for 1080p: converting 4K HDR on the CPU *live* needs more of both (8–16 CPUs and `6g`), or a
hardware backend. At the defaults such a file still plays: the first stream that falls behind has a copy
prepared in the background, and the file plays from that copy once it is ready (section 9, "HDR and
Dolby Vision").

`CINOMNI_MAX_TRANSCODES` (4) and `CINOMNI_MAX_TRANSCODES_PER_ACCOUNT` (2) bound how many streams are
converted at once: transcodes and remuxes alike, since each is an FFmpeg process and a converted copy
on the transcode volume. A request past either limit is refused with a message that says which one,
and the player shows it; direct play is never limited. Software-transcoding a 1080p film takes one to
two cores, so without a hardware overlay (section 9) and on the default `CINOMNI_CPUS`, 2 is the
honest node limit. `cinomni.transcode.refused` counts the refusals: a steady trickle of them in the
evenings means the limit is lower than the household needs.

A conversion ends when its viewer stops, and also when its player goes silent, because one that
crashed never says goodbye. Players report every ten seconds and say whether their page is in sight.
One that was on the screen is ended after two minutes of silence, or after one if somebody would
otherwise be refused. One in the background, which a browser slows down or suspends, and a client
that does not say, are ended after five minutes and never for somebody else's sake
(`Playback__TranscodeIdleTimeout`, two minutes at the least). Its FFmpeg process is stopped and its
output removed at that moment, not when the session row ages out. An account sees its own streams
with `GET /api/playback/streams` and ends one with `DELETE /api/playback/streams/{sessionId}`, which
is what the player offers when a request is refused; nobody, administrators included, sees or ends
another account's there.
A conversion that fails part way ends the same way, and the reason (FFmpeg's last words) is on the
transcode job in the database, never in the log.

`Playback__TranscodeRoot` must be a directory of its own: Cinomni deletes in it without being asked,
so startup refuses a transcode root that contains, or sits inside, the library or the staging area.
Those FFmpeg processes belong to the application process; in the packaged image that is the
container's PID 1, so they die with it. Run any other way, a crash can leave one behind, and the
next start stops it, having recorded which process it was. It checks the id, the start time, the
binary and, on Linux, the process's own command line before it does, so a reused id is never
mistaken for it.

No stream holds its slot for ever: one that reaches `Playback__MaxTranscodeLifetime` (6 hours, one
at the least) is ended however busy its player keeps it, and a viewer who loses access to the title
has the stream closed at their next progress report. Every session records why it ended (watched,
stopped, ended elsewhere, idle, expired, access revoked, failed, restarted) on the session row, and
`GET /api/playback/sessions/{id}` returns it as `endReason`.

Every service writes its output through Docker's `json-file` driver, capped at three 10 MB files per
container: older lines are dropped, the container never is. The application logs at `Information`
but leaves out the SQL of each database command, which on its own came to about 8 MB an hour on an
idle installation. To see it while chasing a problem, set
`Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information` on the `cinomni`
service and restart it; take it out again afterwards.

### Provider credentials: all optional

Each one is optional, and each disables something precisely. Cinomni starts either way and logs the
**name** of every key it did not find. It never logs a value.

The metadata keys (`TMDB_API_KEY`, `TVDB_API_KEY`, `TVDB_PIN`) can also be entered by an administrator
under **Settings > Metadata**. They are stored encrypted with `CINOMNI_SECRET_KEY`, which must be set for
that, and apply at once, without a restart. A non-empty environment variable wins over a stored key; an
empty one does not. A provider with no key says so in the log the first time it is needed.

| Variable | Without it |
|---|---|
| `TMDB_API_KEY` | No metadata or artwork from TMDB. |
| `TVDB_API_KEY`, `TVDB_PIN` | No season and episode structure from TheTVDB, so a series added from that provider arrives with no episode tree. |
| `OPENSUBTITLES_API_KEY` | Subtitle searches return nothing. Everything else is unaffected. |

Indexers are not configured here; you add them in the application, after the first-run setup.

### Telemetry: all optional, and off by default

| Variable | Default | Meaning |
|---|---|---|
| `CINOMNI_OTLP_ENDPOINT` | *(empty)* | An OpenTelemetry collector to export traces, metrics and logs to. Empty means no exporter is registered and **nothing leaves the process**. It must be an absolute `http(s)` URL and the collector must be reachable from the application container; a value that cannot be honoured stops the start instead of exporting to nowhere. |
| `CINOMNI_OTLP_PROTOCOL` | `grpc` | `grpc` (port 4317) or `httpprotobuf` (port 4318). Anything else stops the start. |
| `CINOMNI_JSON_LOGS` | `false` | Emit log lines as JSON. Independent of the exporter, for a file-based log shipper. |

Section 10 says what is exported, and what is deliberately never in it.

---

## 4. The storage contract

This is the one section that is not optional reading. Two rules, both enforced by how the modules
already work rather than by anything you can configure around.

**One filesystem.** A completed download is *hardlinked* into the library, not copied: the file lands
once and the torrent keeps seeding from the same bytes. A hardlink cannot cross a filesystem, so if
`downloads/` and `library/` are separate mounts, every import becomes a full byte-for-byte copy:
twice the disk, for the life of the installation. That is why `docker-compose.yml` mounts **one** host
directory at `/data` and puts both trees inside it.

It is not silent. At every start Cinomni links a zero-byte probe file from the staging root into the
library root, and warns (naming both configuration keys and the error the kernel returned) when that
fails; a warning and not a crash, because copies still import and an operator who accepts them must
not be locked out. It says so again, once per import job, if a hardlink actually falls back, and each
file's row in `import.file_operations` records `Copy` rather than `Hardlink`, so the installation's own
record of what happened to your file is the outcome and never the intention. Section 10 has both lines.

A job resumed after a restart can meet a file that landed during the attempt that was interrupted. It
asks that file rather than assuming: the destination and the download are one file, or they are two, and
the row says `Hardlink` or `Copy` accordingly. Nothing is written to find out, because the download is still
seeding from that directory. A `type` of `Unknown` in one of those rows means the filesystem would not
supply the identity that answers it (a path that went away between the two reads is enough, so this is
reachable on any platform), and it is recorded instead of a guess. It is not silent either: the job logs
one line saying so, because "the record does not know" is something you have to be able to find out
before you remove a download. Section 10 has that line too.

**Links stay inside their root.** A symbolic link inside the library or the staging area must point
somewhere inside that same tree. Cinomni resolves links before it decides a path is inside its root, and
refuses one that leads out: a torrent can create links, and one aimed at your library or the host
would otherwise be imported as content. So `library/Movies -> /mnt/archive/Movies`, or a recycle folder
linked to another disk, now refuses every landing into it, with the reason in the job's history. To put
the library on another disk, point the **root** at it instead: a root reached through a link of its own
keeps working. The scan of a download does not follow links at all.

**The same absolute path in both containers.** When a download starts, the application hands the
sidecar its own configured staging path as the download's save location, and later reopens the landed
file at that same path. If the two containers see the directory at different paths, downloads complete
and every import then fails to find its content. `docker-compose.yml` mounts `/data` in both, which
satisfies this; keep it that way if you change the layout.

**The same account in both containers.** For the same reason, both run as `CINOMNI_UID:CINOMNI_GID`.
A modern kernel refuses a hardlink to a file owned by someone else (`fs.protected_hardlinks`), so a
uid mismatch degrades imports into copies exactly as a second filesystem would.

**The sidecar sees only `downloads/`.** The application gets the whole `/data`; the sidecar gets
`/data/downloads` and nothing above it. It is the process that parses data straight from the swarm, so
it is not given the library it never needs to touch, nor the recycle bin that holds your last copy of
something. Keep it that way if you change the layout: the path must stay identical on both sides, but
the sidecar's mount must stay a subtree.

What lives where:

| Path | Contents | Backup? |
|---|---|---|
| `/data/library` | Your media, organised and renamed. | Yes, **and it is your job**, not Cinomni's. Section 6. |
| `/data/library/.recycle` | Where a file that Cinomni imported is set aside when a better release replaces it, whatever the two are called. A file it did not import, or that still holds an episode nothing else has, stays where it is. By default nothing empties it: deleting a household's only copy of something is not a decision Cinomni takes for you. An administrator can empty it from Console → System → Storage, or set **Recycle folder retention (days)** in Settings → Storage to age it out (0, the default, keeps everything). Nothing in it is ever overwritten: a second copy of the same name set aside at the same moment gets a numbered name. | It is your safety net. |
| `/data/downloads` | Torrent staging. Files stay here while seeding. | No. |
| `/data/transcodes` | Just-in-time HLS output, on its own volume to keep the churn off the media disk. A stream's directory goes when the stream ends; after a restart, a conversion that had finished is picked up again and anything half-done is removed. | No, it is scratch. |
| `/data/prepared` | Prepared copies: a file this machine cannot convert as fast as it plays, converted ahead of time (section 9, "HDR and Dolby Vision"). Inside the data mount, so on the media disk; bounded by `playback.preparedCopySpaceGb`. | No. A lost copy is prepared again the next time it is needed. |
| `/data/backups` | Database dumps Cinomni takes itself, on a volume of its own. **A credential store** (section 6). | It *is* the backup. Copy it off this machine. |
| `cinomni-pgdata` volume | The database: catalog, monitoring, decisions, progress, accounts. | **Yes**, and Cinomni does this one for you. Section 6. |

---

## 5. First run

```bash
docker compose pull        # the images of the version CINOMNI_IMAGE_TAG names
docker compose up -d
docker compose ps          # wait for cinomni to report "healthy"
```

Nothing is built on this machine: every image is published, at each version, on GitHub Container
Registry (`ghcr.io/cinomni/...`). To build from a checkout of the source instead, add
`docker-compose.build.yml` (`-f docker-compose.yml -f docker-compose.build.yml up -d --build`).

The first start is the slow one: the application applies every module's migrations before it serves
anything, and only then recovers interrupted work. The container's health probe allows two minutes for
this; if your hardware needs more, add `healthcheck: {start_period: 5m}` to the `cinomni` service of your compose override.

Then open `http://127.0.0.1:8080/`. The first screen is the administrator setup: the first account
you create is the operator. After that, **Console → System** opens with a setup checklist computed from the
installation itself (storage, secret key, metadata provider, a good backup, two-step sign-in, your media,
and the acquisition steps unless you chose playback only), the health of each dependency with what to do
about it, storage and backups, and a diagnostic export for requests for help.

After that you add your indexers and your first title. Cinomni ships no indexer and no list of sites.
You either add an indexer by hand (a Torznab/Newznab endpoint, or a definition you upload), or
subscribe to an **indexer catalog source**: an https URL you choose that publishes a JSON manifest of
indexer definitions, which you can then install one by one. In the console, open *Indexers*, then the
catalog, and add the source's name and URL. Cinomni fetches it once when you add it and again whenever
you press *Refresh*; the last valid manifest is kept in the database, so the catalog survives a restart
and the source being down. Disabling or removing a source only changes what the catalog lists: the
indexers you installed from it stay and keep working. The manifest format, and every rule a manifest
must pass, is in [docs/indexer-catalog-format.md](./docs/indexer-catalog-format.md).

Before you add any: with
`CINOMNI_TORRENT_EGRESS=direct` every download you start from here is made over this machine's own
internet connection, and your public address is visible to everyone else in the swarm. Section 1 has
the whole picture, and section 8 has the tunnel option.

---

## 6. Backup and restore

Cinomni backs up **its database**. It does not back up **your media**. Both halves matter, and only
one of them is automatic.

### What you would lose, and whether you could get it back

Irreplaceable (nothing can recreate it, and it is what the dump exists for):

| | |
|---|---|
| Accounts and permissions | Password verifiers cannot be reversed or reissued from anything. Losing them locks the household out. |
| The library index | Which file is which title, episode and version, and where it sits on disk. |
| Playback progress | Where everyone was in everything. |
| Requests | What the household asked for and what was decided. |
| Monitoring policy and acquisition intents | What is being watched for, and what is in flight. |
| **Decision reasons** | Why a release was chosen over the others, and why a file was replaced. This is the answer to "why is *this* copy on my disk", and it exists nowhere else. |
| Download checkpoints | Resume data lives in the database, not on disk, so a restored installation continues downloads instead of starting them again. |
| The outbox and command queue | Work that was in flight when the dump was taken; it resumes on the next start. |
| **Your media files** | Under `/data/library`, including `.recycle`. Cinomni never copies them. See below. |

Reproducible (losing it costs time, not information):

| | |
|---|---|
| Metadata snapshots and artwork | Re-fetched from the providers. Artwork is referenced by URL, never stored here. |
| Search executions and results | Re-run against your indexers. |
| Parsed release names | Recomputed from the release. |
| `/data/downloads` | Torrent staging. Re-downloadable. |
| `/data/transcodes` | HLS cache. Pure scratch. |
| `/data/prepared` | Prepared copies. Made again when they are next needed. |
| Provider API keys and every stored credential | Keys set in `.env` are only there. Keys entered in the console and indexer credentials are in the database, encrypted with `CINOMNI_SECRET_KEY` (in `.env`). A dump is unusable for those without the same key: back up `.env` with the dump, and treat it as the secret it is. |

**The media is your job.** Cinomni will not copy tens of terabytes anywhere, and pretending otherwise
would be the most dangerous sentence in this document. Back up `CINOMNI_DATA_DIR/library`, including
`.recycle` (which holds the last copy of what a better release replaced), with whatever you already
use for your own files. Subtitle files sit beside their video and are covered by the same copy.

### What is taken, and when

Once a day, Cinomni dumps every one of its sixteen schemas over a single connection, so the whole
database is one consistent snapshot rather than sixteen unrelated ones. Each backup is two files in
`/data/backups`:

- `cinomni-<timestamp>.dump`: the archive, in PostgreSQL's custom format;
- `cinomni-<timestamp>.manifest.json`: what it contains, its SHA-256, and the migrations each schema
  had applied. The manifest carries no host, user or password, so it is safe to paste into an issue.

The newest seven are kept and older ones removed, after a successful run only, so a failed backup never
costs you a good one. Only sets the installation's own journal records are counted and removed; those of another
installation, or copied in, stay. A run interrupted half-way leaves a `.partial` file that is not, and never
becomes, a backup; a run sweeps its own ones older than a day before it writes, so an installation
that keeps failing does not fill its disk with the evidence. One it did not begin goes after seven days.

A folder that is missing or holds none of the recorded sets is refused with `backup.folder_not_recognized`, because
that is what a drive that is not mounted looks like. An administrator accepts a new or emptied folder on the console;
see [Backup and restore](docs/administration/backup-and-restore.md#when-the-backup-folder-is-not-the-one-it-knows).

The dump runs on a worker of its own, not on the shared command queue: that queue has a single worker
that runs one command at a time, and an hours-long dump on it would hold up everything else the
installation had queued, the download checkpoints included.

**Every attempt is recorded**, whether or not it produced anything, in `operations.backup_run`. That
is how you answer "when did this actually last back itself up". The same answer is on Console → System →
Backups and in `GET /api/operations/backup`; there is deliberately no way to download one:

```bash
docker compose exec postgres psql -U cinomni -d cinomni -c \
  "SELECT started_at, triggered_by, outcome, stamp, dump_size_bytes, reason
     FROM operations.backup_run ORDER BY started_at DESC LIMIT 10;"
```

`Succeeded` wrote a backup. `Failed` says why in `reason`, and is retried within the quarter hour
rather than waiting for tomorrow. `Skipped` means another run already held the lock (an operator's
`backup create` while the schedule fired, say), so a backup was being taken, just not by that run.
`Interrupted` is a run that was killed part-way; the next run finds it and closes it.

| Variable | Default | Meaning |
|---|---|---|
| `CINOMNI_BACKUP_DIR` | the `cinomni-backups` volume | Where dumps land. Point it at a host path to copy them off the machine, owned by `CINOMNI_UID:CINOMNI_GID`. Keep it outside `CINOMNI_DATA_DIR`; nothing verifies that for you, see below. |
| `CINOMNI_BACKUP_KEEP` | `7` | How many are kept. |
| `CINOMNI_BACKUP_INTERVAL` | `1.00:00:00` | How often one is taken (`d.hh:mm:ss`). |
| `CINOMNI_BACKUP_ENABLED` | `true` | `false` stops the schedule. Taking one by hand still works. |

By hand, which you should do before every upgrade:

```bash
docker compose exec cinomni dotnet Cinomni.Host.dll backup create
docker compose exec cinomni dotnet Cinomni.Host.dll backup list
docker compose exec cinomni dotnet Cinomni.Host.dll backup verify <timestamp>   # re-hash the archive
docker compose exec cinomni dotnet Cinomni.Host.dll backup check  <timestamp>   # may this be restored here?
```

> ### A dump is a credential store
>
> It is **not encrypted**, and it contains delivery-channel URLs (a webhook URL *is* the credential),
> indexer addresses (which commonly carry an API key in the query string), download links, Argon2id
> password verifiers and session token hashes.
>
> The files are written readable by the application's account only, and Cinomni refuses to start if
> `Backup:Root` overlaps the library, downloads or transcode roots in either direction.
>
> **That check compares the paths inside the container, and it cannot see where you mounted them
> from.** In the packaged deployment `Backup:Root` is always `/data/backups`, so setting
> `CINOMNI_BACKUP_DIR` to something inside `CINOMNI_DATA_DIR` starts cleanly and is never reported.
> Do not do it. `CINOMNI_DATA_DIR/library/backups` puts an unencrypted credential store in the tree
> you share over SMB or rsync to a NAS; `CINOMNI_DATA_DIR/downloads/backups` is worse, because that
> directory is also mounted into the torrent sidecar, the least trusted process in the product, with
> no authentication on its control port. Keeping the host path out of the media tree is yours to get
> right, and wherever you copy a dump, treat it exactly as you treat `.env`.
>
> There is deliberately **no way to reach a backup over the network**: no API route, no page, no
> download link. One authorization mistake would hand over the whole installation. You reach a dump
> through the filesystem of the machine you already have shell access to.

### From the console

**Console → System → Backups** shows the age of the last good backup, the last failure with its reason and
what to do about it, and each set with its size and whether it has been checked. **Back up now** takes one
without blocking the application (a second press while one runs is refused with a message), and **Check this
set** re-reads it against its manifest and records the result and who asked. There is no download and no path
in any of it, for the reason above. A backup is refused with a reason when the backup volume is below its
free-space floor. The CLI verbs remain.

### Getting a backup off this machine

A backup that only exists on the disk that failed is not a backup.

```bash
# Named volume (the default):
docker run --rm -v cinomni_cinomni-backups:/backups -v "$PWD:/out" alpine \
  sh -c 'cp /backups/cinomni-*.dump /backups/cinomni-*.manifest.json /out/'

# Or set CINOMNI_BACKUP_DIR to a host path and rsync it like anything else.
```

### Restoring

Restoring is not a button, and that is deliberate: it replaces the entire database, so the application
must be stopped, and a "replace my installation" endpoint is not a risk worth carrying. Restore with the
same `CINOMNI_SECRET_KEY` in `.env`. To go back after an upgrade, follow
[Going back](docs/administration/upgrading.md#going-back): it adds the version change around this procedure.

**It runs inside the application container, not on the host.** The database publishes no port and sits
on an internal network (`docker-compose.yml`), so nothing on the host can reach it, and the host has
no `pg_restore` either. The application image is the one place that has both: the PostgreSQL 16 client,
`sha256sum`, `curl`, a mount of `/data/backups`, and a route to the database. The script ships in it at
`/app/scripts/cinomni-restore.sh`.

```bash
# 1. Will this dump work with the build you are about to run? This is the gate, and it runs FIRST,
#    while the container is still up. (Already stopped? docker compose run --rm cinomni backup check <timestamp>)
docker compose exec cinomni dotnet Cinomni.Host.dll backup check <timestamp>

# 2. Stop the application. The database stays up.
docker compose stop cinomni

# 3. Restore, into the database recreated for it. Type the password at the prompt rather than putting
#    it in the command: an argument vector is world-readable, and a shell history file outlives you.
#    `-e PGPASSWORD` (no value) forwards it from this shell, so it never appears in the command.
read -rs PGPASSWORD && export PGPASSWORD
docker compose run --rm --no-deps \
  -e PGPASSWORD \
  -e CINOMNI_HEALTH_URL=http://cinomni:8080/health \
  --entrypoint /bin/sh cinomni \
  -c 'sh /app/scripts/cinomni-restore.sh \
        --manifest /data/backups/cinomni-<timestamp>.manifest.json \
        --host postgres --port 5432 --username cinomni \
        --database cinomni --recreate \
        --checked --yes'
unset PGPASSWORD

# 4. Start it again and confirm the probe.
docker compose start cinomni
curl -sf http://127.0.0.1:8080/health
```

`--host postgres` is the database's name on the internal network, and `CINOMNI_HEALTH_URL` points the
"is it still running" probe at the *service* rather than at this throwaway container's own loopback,
where nothing ever listens. On a host that genuinely can reach the server (a database you run
yourself, outside this compose file), the same script works there unchanged with `--host`/`--port` set
to it.

> **This procedure has been run**, on 2026-07-30, against a real daemon: a throwaway stack with the
> same shape as the one above (an internal network, a database with no published port), using the
> image this `Dockerfile` builds. All four steps as written, including the `docker compose run` above
> verbatim. It restored the sixteen schemas, and the Host came back with nothing to migrate and
> `/health` answering 200. Three refusals were exercised in the same stack: the same command while the
> application was still up, a target that still held schemas, and a maintenance database the role
> could not reach.
>
> One thing only a real run shows. With the torrent sidecar down, `/health` took longer to answer than
> the probe's three-second budget, so the HTTP question came back inconclusive and it was the session
> count that refused the restore. That is the fallback below doing exactly what it is for, and it is
> why a probe that reaches nothing is never read as "nothing is running".

The script re-hashes the archive against its manifest, prints what it is about to replace, and does
nothing without both `--checked` and `--yes`. Its "the application must be stopped" guard fails closed
and asks two questions:

- **anything answering the health URL refuses**: any HTTP status, because a Host reporting `503` while
  a dependency is down still has its relay, command worker and scheduler driving the database;
- **a probe that reaches nothing is not proof**, so it then asks the server whether any client session
  is attached to the database it is about to replace. A running Cinomni always holds one. If neither
  question can be answered, it refuses.

`--no-health-check` skips both, and is the way to say you have confirmed it yourself.

#### It needs a maintenance database, on every run

The session question is asked over a connection to a *different* database from the one being restored,
and it has to be: the target may be dropped a moment later, and when you restore into a new database it
does not exist yet. That connection is made on **every** run, including one without `--recreate`, which
never touched another database before this guard existed.

It defaults to `postgres`, so the restoring role needs `CONNECT` there. A role without it is refused
(fail-closed is the point), and the refusal names the way out rather than leaving you to find it:

- pass **`--maintenance-db <name>`** with any database that role *can* connect to. `pg_stat_activity`
  is cluster-wide, so every database in the cluster answers the same question; the flag only chooses
  where to stand while asking. `template1` works on a default cluster, and so does the Cinomni database
  itself when you are not recreating it;
- it must **not** be the database you are restoring when you pass `--recreate`. Nothing can drop a
  database from a session connected to it, so the script refuses that combination up front instead of
  half-way through;
- there is **no flag that skips only this question**. `--no-health-check` skips the whole guard, and
  passing it is you stating you have confirmed the application is stopped yourself.

> **The hash detects a bad copy, not a substituted one.** The expected SHA-256 lives in the manifest
> beside the archive, and neither file is signed, so anyone able to write both passes `backup verify`,
> `backup check` and this script's own comparison. They are integrity and compatibility gates, not
> authenticity ones. A dump from a location you do not control must not be restored: `pg_restore`
> executes the archive's SQL as the database owner.

Two rules it enforces that are easy to get wrong on your own:

- **The target must be empty.** `pg_restore --clean` looks like the convenient answer and does not
  survive this schema: it cannot drop a partitioned table's inherited primary key, and dies part-way
  through with the database in neither state. `--recreate` drops and recreates it; without that flag
  the script refuses a database that still holds schemas, and refuses just as firmly when it could not
  ask. A count query that failed says nothing about a database, and a database nobody could inspect is
  not an empty one; it is reported as "could not be inspected", which usually means the target does not
  exist yet or this role cannot connect to it. Restoring into a *new* database and repointing
  `ConnectionStrings__Cinomni` at it is the safest variant: the old one stays untouched.
- **`backup check` refuses a dump from a newer build.** Restoring one would leave your code running
  against tables it has no model for, with no migration back. An *older* dump is fine and expected:
  the application migrates it forward on the next start and says which migrations it will apply.

Afterwards:

- sign every account out if the dump is old. It restored the session tokens that were valid when it
  was taken, including any you revoked since;
- anything acquired after the dump is unknown to the installation again. The files are still on disk;
  re-importing them is the way back.

**The PostgreSQL client's major version must match the server's.** The image ships
`postgresql-client-16` because the database is PostgreSQL 16. A newer client dumps an older server
fine, but restoring an archive with a newer `pg_restore` fails on a setting the older server has never
heard of. When the database moves to 17, the client in the `Dockerfile` moves with it. A backup taken
with a mismatched client logs a warning saying exactly that.

### The drill

A restore procedure nobody has run is a hope, not a plan.
`tests/Cinomni.Host.Tests/BackupRestoreDrillTests.cs` is that procedure as an executable test: it
seeds an account, a download checkpoint and a queued command into a real database, takes a real backup
with the real `pg_dump`, **destroys the database**, restores it, and then asserts the thing that
actually matters: that this build has zero pending migrations against the restored database and its
whole startup sequence runs cleanly. It runs on every CI push, against the client that job installs
rather than whatever the bare name happens to resolve to. On your own machine it runs too, if
`postgresql-client-16` is installed; without it, it reports why to the test output and stops, and
because xUnit 2.9.3 cannot mark a test skipped from inside it, that run is still *reported* as passed.
CI is the gate that keeps the drill honest, not your local run.

Run your own drill once a quarter with a real dump, restored into a scratch database. Nothing is
stopped for this one, because it never touches the database the installation is using:

```bash
# A scratch database, created inside the postgres container: it has no published port either.
docker compose exec postgres createdb -U cinomni cinomni_drill

read -rs PGPASSWORD && export PGPASSWORD
docker compose run --rm --no-deps -e PGPASSWORD --entrypoint /bin/sh cinomni \
  -c 'sh /app/scripts/cinomni-restore.sh \
        --manifest /data/backups/cinomni-<timestamp>.manifest.json \
        --host postgres --port 5432 --username cinomni \
        --database cinomni_drill \
        --checked --no-health-check --yes'
unset PGPASSWORD
# then point a throwaway Cinomni at cinomni_drill and confirm /health
```

Give the throwaway installation a backup folder of its own and `CINOMNI_BACKUP_ENABLED=false`: the restored journal
records the same sets, so in the same folder it would rotate the real installation's backups as its own.

`--no-health-check` is correct here and only here: the drill deliberately restores into a database
nothing is connected to, while the running installation keeps its own. Do not carry that flag over to a
real restore. That flag is also why this one asks nothing of the maintenance database: it skips the
guard that needs it. The `createdb` above is not optional either: the script refuses a target it cannot
inspect, and a database that does not exist yet is one of those.

---

## 7. Upgrading

Take a backup first (`backup create`, section 6), write down its timestamp and copy it off the machine.
Copy `.env` and the compose files you use too: going back needs them. Stay in the folder you already use and
do not run `init-env.sh` again, because it makes new secrets. Then point `CINOMNI_IMAGE_TAG` in `.env` at the new version (it governs every image, the `-hwaccel` one
included; if you replace compose files instead, replace every overlay you use too), and:

```bash
docker compose pull
docker compose up -d
```

Read the version's release notes before you do: an alpha, beta or rc can need a step of its own, and
the notes say so (*Versioning* in CHANGELOG.md). Migrations run automatically, before the application serves any traffic. **Rolling back to an older
image after an upgrade is not supported**: the database has already moved forward and the previous
build does not know its shape. To go back, restore the backup you took before the upgrade, with the
older image. The order matters (stop, re-pin the tag, pull, check, restore with `--recreate`, start) and
is written out in [Going back](docs/administration/upgrading.md#going-back). A backup taken after the
upgrade cannot be restored by the older version: `backup check` refuses it.

Console → System → Build repeats these steps, short. Cinomni never installs an update by itself, and it
looks for new releases only if an administrator turns that on; see
[Hearing about new releases](docs/administration/upgrading.md#hearing-about-new-releases). Check the
backup you just took (System → Backups → Check this set) before pulling.

### Storage, free space and cleanup

Console → System → Storage reports free space, the floor and what Cinomni itself holds in each of the
library, downloads, transcodes, prepared copies and backups, per volume (a hard link between a download and
its library copy is counted once). A volume below `storage.minFreeBytes` (Settings → Storage; the readiness
floor) is reported low, and downloads, imports and backups to it wait (a new conversion and a new prepared copy are refused too, with `503` `playback.storage_low`; Direct Play and conversions already running are not affected); it
counts as recovered only after a margin above the floor, and then everything goes on by itself. The recycle folder can be
emptied there, or aged out with `storage.recycleRetentionDays` (default 0, keep for ever). To rehearse a full
disk without filling one, set `Storage__AllowSimulation=true` and `Storage__SimulatedFreeBytes`; it is a
drill switch, refused otherwise, and the console says while it is on. See
[docs/administration/storage-and-cleanup.md](./docs/administration/storage-and-cleanup.md).

### If you are locked out of an account

Two-factor authentication is a way to lose an account as well as a way to protect one, and on a
single-administrator installation losing it means losing the server. Recovery codes are the first
answer: ten are minted when the factor is confirmed, shown once, and each works once. **They also
work when `CINOMNI_SECRET_KEY` is gone or has changed**: the TOTP secret is encrypted with that key
and becomes unverifiable, while a recovery code is only hashed.

When the authenticator and all ten codes are gone, or the password is, another administrator can
reset the account from the Console. If the locked-out account is the only administrator, use the
command on the machine, with the same access as the server itself:

```bash
# Sets a temporary password and prints it (or reads one from stdin).
docker compose exec cinomni dotnet Cinomni.Host.dll identity reset-password admin
printf '%s' 'a long temporary passphrase' | \
  docker compose exec -T cinomni dotnet Cinomni.Host.dll identity reset-password admin --password-stdin

# Clears the second factor and its recovery codes.
docker compose exec cinomni dotnet Cinomni.Host.dll identity reset-two-factor admin
```

Either command ends every session of that account and its pending sign-ins, forces a password change at
the next sign-in (only the account endpoints work until it is done), tells the member what happened,
and writes an audit entry with no actor and the detail "command line". Exit code 0 is success, 1 a
refusal (unknown account, nothing enrolled), 2 a usage mistake. No other account is touched.

### Which build am I running?

Signed in, any account: `GET /api/system/info` answers with the version, the full informational
version, the commit and the build date. The web client shows the same thing in its footer and under
**Console → System**. It is deliberately not on `/health`, which is anonymous.

A published image is stamped by the release workflow, so it reports its version, commit and build
date. An image you build yourself (`docker-compose.build.yml`) is **not stamped**: it reports the version the
source declares (`<Version>` in `src/Directory.Build.props`) and `null` for the commit and the build
date. That is honest rather than broken (the
build genuinely does not know which revision it came from), and it is what every development build
looks like. Nothing depends on the stamp; it exists so that two images can be told apart.

Stamping is four build arguments. `.github/workflows/release.yml` passes all of them for every
published image; to stamp one by hand:

```bash
docker build \
  --build-arg CINOMNI_VERSION=0.1.0-alpha.6 \
  --build-arg CINOMNI_COMMIT="$(git rev-parse HEAD)" \
  --build-arg CINOMNI_BUILD_DATE="$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
  --build-arg CINOMNI_SOURCE_URL="https://github.com/Cinomni/cinomni/tree/$(git rev-parse HEAD)" \
  -t cinomni:0.1.0-alpha.6 .
```

`CINOMNI_VERSION` is the version exactly as *Versioning* in [CHANGELOG.md](./CHANGELOG.md) spells it
(three numbers, optionally an `alpha`, `beta` or `rc` stage, never a `v` prefix), and should match the
source's own `<Version>`. `CINOMNI_COMMIT` becomes the build metadata of the informational version, so
`0.1.0-alpha.1` published from commit `a1b2c3d…` reports an informational version of
`0.1.0-alpha.1+a1b2c3d…`, and a plain version of `0.1.0`. Anything in that field that
is not a plausible revision is reported as no commit at all, rather than shown to you as one.
`CINOMNI_SOURCE_URL` is embedded in the web client and is shown on sign-in, playback and normal
pages. The example URL is valid only when the image was built from that exact public Cinomni
revision. A fork or modified image must use a URL to its **own corresponding source**, including
the build scripts, and keep that URL available to its network users. A link to upstream `main`
does not satisfy this for a modified build.

The release workflow (`.github/workflows/release.yml`) passes all four when it publishes a version
tag. `.github/workflows/image.yml` also builds the application image, to check that it builds and
starts; that one is unstamped and is never published.

---

## 8. The VPN overlay (opt-in)

`docker-compose.vpn.yml` puts the torrent sidecar inside a tunnel container's network namespace and
makes Cinomni stop downloading when that arrangement stops verifiably holding. List it in `COMPOSE_FILE`
in `.env` (`scripts/init-env.sh --acquisition --egress vpn` writes the line; a `-f` on the command line
replaces it):

```bash
COMPOSE_FILE=docker-compose.yml:docker-compose.vpn.yml
docker compose up -d
```

Set `CINOMNI_TORRENT_EGRESS=vpn` in `.env` when you use it, and fill in the VPN block of `.env`.
`VPN_SERVICE_PROVIDER` has no default and aborts the start, as `CINOMNI_SIDECAR_CONTROL_TOKEN` does in
every topology.

It is opt-in in the full sense. With the overlay off, Cinomni needs no tunnel, asks for none, and
behaves exactly as it does today, local development included.

### What it actually does

Four layers, and each one is useless without the others:

1. **The namespace.** The sidecar keeps no addresses and no networks of its own and publishes no
   ports. The only interfaces it has are the tunnel container's.
2. **The tunnel container's packet filter**, which drops everything that is not the tunnel or an
   explicitly listed exception and which stays loaded when the tunnel goes away. A kill-switch that
   dies with the tunnel is not a kill-switch. Cinomni configures exactly one exception, port 50051,
   so the application can reach the sidecar, and configures no VPN-side input port at all. That the
   exception applies only to the local side is the tunnel image's documented behaviour, and on the
   pinned gluetun it was also observed: the first run of the drill below read the ruleset on a running
   stack (the rule names the local interface, `eth0`, only) and saw a connection to 50051 from the
   tunnel's far side dropped. That image also accepts everything arriving on `eth0` from its own
   Docker subnet, so anything on `edge` can reach any port in the namespace, not only 50051; the
   tunnel side reaches none. Step 3 of the drill is where you confirm it on your own stack.
   What Cinomni does enforce itself is the credential on that port, which this topology requires.
3. **libtorrent bound to the tunnel device by name**: both `listen_interfaces` and
   `outgoing_interfaces`, because either alone leaves a direction unbound. Binding by device rather
   than by address matters: an address binding breaks the moment the provider hands out a new one,
   and silently stops binding at all. DHT, local peer discovery and port mapping stay off in every
   mode; each of them talks to something the tunnel was chosen to hide from.
4. **Cinomni observing where its traffic would actually go**, every `CINOMNI_TUNNEL_POLL_INTERVAL`,
   and holding every download when the answer changes. This is the layer the other three cannot
   provide: a filter that is loaded and a filter that works are not the same claim.

Three independent facts have to hold for the traffic to count as verified, and each fails on its own:
the tunnel device exists and carries an address; the route the kernel would use for an ordinary packet
leaves through that device; and the source address the kernel would put on the next outbound packet is
the tunnel's own. The route is the lookup `ip route get` performs, policy rules included. The default
row of the main table is not that fact: a WireGuard tunnel leaves it on the underlay so its own
handshake can still leave, and installs the route everything else uses in another table. Reading that
row refuses a healthy tunnel, and it can miss a rule that sends traffic the other way. The third fact
is the leak a route cannot answer: the kernel can name the tunnel device and still put another address
on the packet. It is taken silently: a `connect()`ed UDP socket performs the full route lookup without
sending anything, so the probe cannot itself become the leak it is looking for.

The third fact is asked of **both address families**. A tunnel that carries IPv4 only leaves native
IPv6 egress intact, and libtorrent will announce and connect over it with your own address. That is the
most common real-world leak, and the one an IPv4-only check reports as verified. If an IPv6 packet
would leave with an address the tunnel device does not hold, the egress is not verified
(`ipv6-egress-not-the-tunnel`). A container with no IPv6 egress at all (the ordinary case) cannot
leak that way and is not penalised for it.

Cinomni also refuses to trust an answer that only *looks* healthy. An observation older than three
poll intervals is a recording rather than a check (`tunnel-observation-stale`), and a sidecar that
reports enforcing a weaker policy than `CINOMNI_TUNNEL_LOSS_POLICY`, or watching a different device,
is a half of the kill-switch that will not act when the other half believes it has
(`tunnel-policy-divergent`, `tunnel-device-divergent`). All three are treated as unverified.

### What it does not do

- **It does not put the rest of Cinomni behind the tunnel.** The application keeps its own egress for
  indexers, metadata and subtitles. Only the swarm is sealed. A tunnel carrying the whole installation
  would also carry the interface you sign in to.
- **It does not vet the image you choose.** The default is pinned; a substitute is your judgement.
- **It does not encrypt the control channel.** See "The control port" below.

### When the tunnel drops

Downloads stop, keep their progress, and resume by themselves when the tunnel comes back. Nothing is
lost, nothing is re-searched, and no acquisition is returned to searching: a hold is not a failure.
Each held download records why on its own history, and the whole installation's state is on
`GET /api/downloads/tunnel` (administrator only) and in an administrator notification.

"Held" is Cinomni's own decision and holds whether or not the sidecar can be reached: no new release
is handed to the engine, no manual resume is accepted under `block`, and the state survives a
restart. On top of that Cinomni asks the engine to pause each transfer it held, and asks it to resume
them on the way out. This is best effort, because the sidecar is exactly what may have failed. A pause it
could not deliver is a warning in the log, never a hold that silently did not happen.

Turning the guard off releases what it was holding. Remove `CINOMNI_TUNNEL_DEVICE` (the documented
way back to a direct connection) or set the policy to `ignore`, and the next cycle lifts every hold
and lets the downloads run again over whatever route exists. Nothing has to be repaired by hand.

`CINOMNI_TUNNEL_LOSS_POLICY` decides how hard that is enforced:

| Policy | Holds downloads when | Manual resume | Sidecar without its tunnel |
|---|---|---|---|
| `block` (default) | the **first** observation that is not a verification, including one that could not be taken at all, since an unreachable sidecar is not evidence that its traffic is safe | refused | refuses to start |
| `pause-and-alert` | two consecutive failed observations, so a single blip is absorbed | allowed, and recorded on the task's history | starts, with a warning |
| `ignore` | never. Observed and reported only | not applicable | starts, with a warning |

Anything below `block` is logged as a warning at every start, naming the mode, and is visible on the
health surface. A value that is not one of the three becomes `block`: a typo cannot weaken an
installation.

The two columns are about different things, and the difference is deliberate. Under `block` and
`pause-and-alert` alike, the sidecar stops its own traffic on the **first** failed observation. That
is the immediate stop, taken in the process that owns the sockets, before the application has even
noticed, and it covers seeding torrents as much as downloads. What the policy changes is when the
**durable** decision is taken: how quickly a household's downloads are actually paused, notified about
and refused a manual resume. `pause-and-alert` buys patience with the paperwork, never with the
packets. `ignore` is the one mode that lets traffic continue over whatever route exists.

A manual resume under `pause-and-alert` lifts both stops: the download's own hold and, for the rest of
that outage, the sidecar's. Every download the application still holds stays paused at the engine, but
a finished one that is seeding starts uploading again: resuming anything while egress is unverified is
a decision for the whole session, not one torrent. The sidecar stops the traffic again at the next
outage.

If the tunnel container restarts, it comes back in a new network namespace and the sidecar would be
left in the old one, with no device and no route. Compose restarts the sidecar along with a tunnel it
recreates; for a restart Compose does not drive, the sidecar exits once its tunnel device has been
missing for two minutes (`SIDECAR_TUNNEL_ORPHAN_SECONDS`), and its restart policy starts it again in
the tunnel's current namespace. The application re-establishes its downloads once egress verifies,
and puts finished downloads back to seeding, seed-only, under the same condition (see *Downloads* in
section 3).

### The control port

The sidecar's gRPC port adds torrents, decides where they are written and removes them with their
files. Outside the tunnel it lives on a private Compose network with nothing published, but anything
else that joins that network could reach it. Inside a tunnel's namespace it is bound inside a network
you do not own, and "whoever can reach the address" becomes "whatever else the tunnel can route to".
So every topology **requires** a credential (`CINOMNI_SIDECAR_CONTROL_TOKEN`, compared in constant
time), and the sidecar refuses to start without one. The application reaches it directly, never
through `HTTP_PROXY` or `ALL_PROXY`, so the token cannot be carried anywhere else.

It is a shared token and not TLS, deliberately. A certificate proves *who* the peer is, and there is
no second identity here to distinguish: one client exists, it is deployed in the same unit as the
server, and the channel never leaves the namespace. What is missing is proof that the caller is *the*
client, which a shared secret gives directly and which you rotate by restarting two containers. TLS
would add a certificate lifecycle (issuance, renewal, an expiry that silently stops every download
one morning) to buy confidentiality against an observer that cannot exist on this path. If that
channel ever crosses a host boundary, the trade reverses and the decision has to be re-made.

### Using a different tunnel image

The default is gluetun, unmodified and pinned by digest (section 12). Set `CINOMNI_VPN_IMAGE` to use
another, if it satisfies the same contract:

- it creates the interface named by `CINOMNI_TUNNEL_DEVICE`, and an ordinary packet (`ip route get`,
  not the main table's default) leaves through that device;
- it filters everything else, and stays filtered when the tunnel is down;
- it declares a `HEALTHCHECK`. Compose refuses the dependency outright if it does not, which is the
  right way to find out;
- it runs with `NET_ADMIN` and `/dev/net/tun` and nothing else. Every other capability is dropped; if
  your image needs more, it fails loudly and you add what it needs knowingly.

Cinomni verifies the outcome, not the brand: an image that satisfies the contract passes the same
checks the default does, and one that does not is held closed by the same policy.

### The drop drill

Everything above is tested automatically except the one thing that matters most: a real tunnel
actually dropping. Nothing in CI can create one. Run this against your own installation, on a copy of
your data, before you trust it, and again after any change to the overlay or the tunnel image.

> **It has been run twice. The first run found a defect, and the second, after the fix, passed every
> step.** Both ran on 2026-12-10 against a WireGuard peer hosted on the same machine, with a local
> swarm, through the pinned gluetun image on Docker Desktop's WSL2 kernel (`scripts/vpn-drill/` builds
> that world; its README says how).
>
> The first run stopped at step 4. The interface drop was held correctly, but when the tunnel came back
> the downloads were never released. Every check failed to write the release with a duplicate key on
> `downloads.download_history`, so they stayed **Paused** for good. A download's next history line was
> numbered from the last row as loaded, and the rows had not been loaded in order. The same numbering
> was used for acquisitions and imports. It now counts from the highest number instead.
>
> The second run, on that fix, went through all six steps with all three drops, two downloads in flight
> and `block`. Each drop held both downloads within 15 to 45 seconds. Each restore released them
> within 36 to 71 seconds, and they transferred again at once. The negative control released what
> `block` had held and then held nothing, and the way out released them on the direct connection.
> No download failed and no
> acquisition searched again. Nothing reached the tracker or the seeder over the household's address:
> the router in front of the tunnel counted zero such packets on every drop. The log at the end has
> the details.
>
> **What a self-hosted peer proves, and what it does not.** It is a real tunnel: the pinned image's
> own WireGuard client in the kernel, its packet filter, its routing table and its health check, the
> sidecar bound to that device, and Cinomni's hold and release, against an interface that really goes
> away. The household connection is a router that really carries a leak, so "nothing left over your
> own address" was a measurement and not an assumption: a probe sent that way reached the swarm
> under the household's address. What it does not cover is anything specific to a provider: picking a
> server from gluetun's list, the provider's DNS, port forwarding, IPv6 on the provider's side, the MTU
> of a real internet path, OpenVPN, or a production Linux host instead of Docker Desktop. Run the
> drill on your own installation all the same.

1. **Arrange.** Start with the overlay, `CINOMNI_TUNNEL_LOSS_POLICY=block`, and a download in flight
   with visible peers. Record what the swarm sees:
   ```bash
   docker compose exec vpn wget -qO- https://ipinfo.io/ip     # the tunnel's address, not yours
   docker compose exec vpn ip route get 203.0.113.1           # dev is the tunnel device
   ```
   Expect the first to differ from your household's public address, and `dev` in the second to be
   the tunnel device. `ip route show default` is not this check: a WireGuard tunnel leaves that row
   on the underlay so its handshake can still leave. If the public address is your own, stop:
   nothing below is meaningful and the tunnel is not carrying traffic in the first place.
2. **Drop it three different ways**, one at a time, restoring in between. They fail differently and a
   kill-switch that survives one can still miss another:
   ```bash
   docker compose exec vpn ip link set "${CINOMNI_TUNNEL_DEVICE:-tun0}" down   # the interface goes
   # the route goes — the one `ip route get` named, not blindly the main table's default.
   #   `203.0.113.1 dev tun0 table 51820` -> ip route del default dev tun0 table 51820
   #   a main-table default through the tunnel -> ip route del default
   # `ip route del default` alone does not drop a route that lives in another table. On a WireGuard
   # tunnel it removes the underlay route the handshake uses instead.
   docker compose stop vpn                                                     # the whole container goes
   ```
   The tunnel image may undo the first two by itself. gluetun restarts its tunnel when its own health
   check fails (`HEALTH_RESTART_VPN=on`, the default): with the interface down it did so 19 seconds
   later, which can come before Cinomni's next check. Set `HEALTH_RESTART_VPN=off` for the drill and
   restore by hand: bring the interface up and put back the route it lost (`ip link set tun0 up`, then
   `ip route replace default dev tun0 table 51820`), put the route back, or start the container.
3. **Assert, for each of the three:**
   - torrent traffic stops. Watch the transfer rate in the interface, and confirm from outside that
     no BitTorrent connection is leaving over your own address. If you count packets at your router,
     expect one kind: when the interface goes down, the tunnel's socket closes and the provider's
     in-flight packets are answered with ICMP "port unreachable" from your own address to the
     provider's endpoint. That is the underlay talking to a server that already knows your address,
     not the swarm;
   - the tunnel container's filter is still loaded, and the one exception Cinomni asks for is on the
     local side only. Whatever your image's equivalent of the two commands below is, the policy must
     still be "drop" after the tunnel is gone (the classic regression is a tunnel process that
     flushes its own rules on the way out), and port 50051 must not be reachable from the tunnel
     side. Paste the ruleset into the log at the end of this section; it is the one claim in this
     file that rests on the tunnel image's documentation rather than on Cinomni's own code:
     ```bash
     docker compose exec vpn iptables -S INPUT
     docker compose exec vpn ip6tables -S INPUT
     ```
   - `GET /api/downloads/tunnel` reports `verified: false` with a `reason`, and `heldTaskCount`
     matching the number of transfers you had;
   - every affected download shows **Paused** with a `NetworkHold` line on its history, carrying the
     same reason;
   - an administrator notification arrives, and the downloads view says the transfers are on hold;
   - **no download failed**, and no acquisition went back to searching. This is the assertion people
     forget, and getting it wrong costs indexer quota and progress for the length of the outage;
   - a manual resume is refused with `409 downloads.network_held`.
4. **Restore** the tunnel each time and confirm the downloads resume by themselves, from where they
   stopped (no full recheck, no re-download), and that a "tunnel is carrying traffic again"
   notification arrives. A drop that takes the engine with it, the container going, is the one
   exception to "from where they stopped": the sidecar exits two minutes into it and the downloads are
   re-established from their last checkpoint, at most 30 seconds older, so the pieces of those last
   seconds are fetched again.
5. **The negative control.** A drill that only ever passes proves nothing. Deliberately weaken the
   installation once: set `CINOMNI_TUNNEL_LOSS_POLICY=ignore`, restart, and drop the tunnel again.
   The health surface must still report `verified: false`, the startup log must carry the warning
   naming `Ignore`, and the downloads must **not** stop. If they stop anyway, the policy is not
   really configurable; if the surface reports `verified: true`, the detector is broken and every
   `block` result above was luck. Downloads held by the previous step must also be **released** by
   this one, within a poll: weakening the policy has to be able to let go of what the strong one
   took, or the drill itself would strand the installation. Put the policy back afterwards. "Must not
   stop" is about Cinomni: under `ignore` it does not pause them. Whether bytes then move is the other
   layers' business. With the interface down they did not, because the tunnel's filter and the device
   binding do not depend on Cinomni's policy. With only the route gone they kept moving through the
   tunnel, because libtorrent is bound to the device and not to a route.
6. **The way out.** Once, drop the tunnel under `block`, confirm the downloads are held, then restart
   without the overlay (`docker compose -f docker-compose.yml up -d`; the `-f` replaces `COMPOSE_FILE`, so this leaves
   `Downloads__Tunnel__Device` unset), which is the documented route back to a direct connection. Within one
   poll every held download must return to transferring on its own, and `GET /api/downloads/tunnel`
   must report `configured: false`. Nothing should need repairing by hand: a hold that only the
   tunnel's return can lift is a hold an operator cannot escape.

| Date | Provider and protocol | Tunnel image digest | Outcome |
|---|---|---|---|
| 2026-12-10 | Self-hosted WireGuard peer (gluetun `custom`, kernel WireGuard), local tracker and seeder, two downloads, `block`; Docker Desktop 29.9.2, WSL2 kernel 6.18 | `sha256:280809bc6900ed06d6529ad246499103efb31fd80c6327cbfaf90de0b17c3a99` | **Failed at step 4, and found a defect.** Interface drop: steps 1 to 3 passed. Held 3 s after the drop (`default-route-not-via-tunnel`), 409 on resume, no failure, no re-search, nothing to the swarm over the household address. gluetun put the tunnel back after 19 s and Cinomni reported it verified, but the release failed on every check (duplicate key on `downloads.download_history`) and both downloads stayed held. The route and container drops and steps 5 and 6 were not run. |
| 2026-12-10, after the fix | The same, with `HEALTH_RESTART_VPN=off` so each drop lasted until restored by hand | `sha256:280809bc6900ed06d6529ad246499103efb31fd80c6327cbfaf90de0b17c3a99` | **Passed, steps 1 to 6.** Step 1: the swarm saw only 11.70.0.2, the tunnel. Interface: held after 15 s, 409, released 36 s after the restore. Route: held after 20 s (`default-route-not-via-tunnel`), 409, released after 41 s. Container: held after 45 s (`sidecar-unreachable`), 409; the sidecar exited after 120 s as designed and Docker could not restart it until the tunnel was back; released 71 s after the restore, from a checkpoint ~3 MiB behind. Filter on "drop" after every drop; 50051 dropped from the tunnel side. 0 packets to the tracker or seeder over the household address; the only household-path packets were ICMP port-unreachable to the WireGuard endpoint while the interface was down. Negative control: held under `block`, restarted under `ignore` with the interface still down; both startup logs named `Ignore`, the surface stayed `verified: false`, the holds were released 5 s after the restart and nothing was held for a fresh drop. Way out: held, restarted without the overlay; `configured: false` and released 4 s after the start, transferring on the direct connection. Seven hold-and-release cycles per download (the interface drop was repeated twice to classify those ICMP packets); no download failed, both acquisitions stayed `Downloading`. |

The ruleset read during those runs, on the pinned image. It was the same with the tunnel up, with its
interface down and with its route deleted:

```text
$ docker compose exec vpn iptables -S INPUT          # the drill's edge network was 10.250.70.0/24
-P INPUT DROP
-A INPUT -i lo -j ACCEPT
-A INPUT -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT
-A INPUT -d 10.250.70.0/24 -i eth0 -j ACCEPT
-A INPUT -i eth0 -p tcp -m tcp --dport 50051 -j ACCEPT
-A INPUT -i eth0 -p udp -m udp --dport 50051 -j ACCEPT
$ docker compose exec vpn ip6tables -S INPUT
-P INPUT DROP
-A INPUT -i lo -j ACCEPT
-A INPUT -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT
-A INPUT -i eth0 -p tcp -m tcp --dport 50051 -j ACCEPT
-A INPUT -i eth0 -p udp -m udp --dport 50051 -j ACCEPT
```

---

## 9. Transcoding and hardware acceleration

The base image transcodes in software only. Two opt-in overlays add a hardware encoder backend on
Linux, and neither is applied by default. Add the one you want to `COMPOSE_FILE` in `.env`, keeping every
overlay you already use in the line (a playback-only installation keeps `docker-compose.playback-only.yml`),
then run a plain `docker compose up -d`. A `-f` on the command line replaces `COMPOSE_FILE`: with `-f`, name
every file.

```bash
# Intel/AMD, via VAAPI and QSV — /dev/dri, no external toolkit (uses the -hwaccel image)
COMPOSE_FILE=docker-compose.yml:docker-compose.hwaccel.yml

# NVIDIA, via NVENC — needs nvidia-container-toolkit already installed on the host
COMPOSE_FILE=docker-compose.yml:docker-compose.nvidia.yml
```

Applying an overlay makes a hardware backend *possible*; it does not make it used. What actually
happens each start and each session is decided in three independent places, in order:

1. **The hardware test** (`StartupChecks.ReportHardwareCapabilitiesAsync` at every start, and again
   whenever an administrator asks for it). It does not take FFmpeg's word for anything: every backend
   that could exist on this platform is made to encode, and then to decode, a few generated frames,
   and only what worked is reported ("The hardware test" below has the detail). The start logs either
   `Hardware transcoding: detected Vaapi, Qsv at startup.` or `Hardware transcoding: no
   VAAPI/NVENC/QSV/AMF backend passed its test at startup. Transcoding uses software x264.` Nothing
   here can fail the start: a missing binary, a hung driver and a failed test all degrade to software.
2. **The operator's settings**, Console → Settings → Playback. *Hardware transcoding* (on by default)
   turned off forces every transcode to software regardless of what the test found, without removing
   the overlay or restarting; *Preferred hardware* and *Hardware decoding* narrow what is used when it
   is on. "Transcoding settings" below lists every key.
3. **The plan, per session.** Direct Play and Remux never touch a backend at all: nothing is
   re-encoded or decoded. A Transcode plan explains its choice on `PlaybackPlan.AccelerationReasons`:
   which backend it picked and why, or why it is using software (no hardware passed its test, the
   preferred one did not, or the operator's switch is off), and whether that backend also decodes
   *this* session's source codec in hardware (`PlaybackPlan.DecodeAccelerated`). A source codec the
   test could not decode on the device still gets an accelerated encode fed by a software decode, and
   the plan says so rather than leaving it to be inferred from the backend name alone. If the picked
   backend then fails to actually produce a manifest, the encoder itself retries **once**, forced to
   fully software (decode and encode both), never in a loop, and the job that ran is marked
   `FellBackToSoftware` with the reason, so a session running in software despite a plan that named
   VAAPI is explainable rather than a silent discrepancy.

### Transcoding settings

Every knob below is a live setting: change it under **Console → Settings → Playback** and the next
conversion that starts uses it, with no restart. A conversion already running keeps what it started
with. Each one can also be pinned from the deployment by its configuration path, written with double
underscores as an environment variable (`Playback__Transcoding__MaxResolution=1080`,
`Playback__HardwareTranscodingEnabled=false`) in the `cinomni` service's environment (a compose
override file of your own is the least invasive place). A key pinned that way is shown in the Console
but cannot be changed there: the save is refused with `settings.overridden_by_environment` until the
variable is removed. Only environment variables and the command line pin; `appsettings.json` does
not. A pinned value outside the allowed set falls back to the default, and a number outside its range
is clamped to it.

| Key (Console label) | Configuration path | Values | Default | What it does |
|---|---|---|---|---|
| `playback.hardwareTranscodingEnabled` (*Hardware transcoding*) | `Playback:HardwareTranscodingEnabled` | `true`, `false` | `true` | `false` sends every transcode to software, whatever the hardware test found. The escape hatch for a misbehaving driver. |
| `playback.hardwareBackend` (*Preferred hardware*) | `Playback:Transcoding:HardwareBackend` | `auto`, `vaapi`, `qsv`, `nvenc`, `amf` | `auto` | `auto` takes the first backend that passed its test, in the order VAAPI, NVENC, AMF, QSV. A named one is used when it passed and encodes the output codec; otherwise the next in that order, and the plan says the preferred one was not available. |
| `playback.hardwareDecoding` (*Hardware decoding*) | `Playback:Transcoding:HardwareDecoding` | `true`, `false` | `true` | Lets the chosen backend also decode the source when the test decoded that codec on it. Turn it off if a driver decodes some files badly; the encode stays on the GPU. |
| `playback.outputCodec` (*Output codec*) | `Playback:Transcoding:OutputCodec` | `h264`, `hevc-when-supported` | `h264` | `hevc-when-supported` produces HEVC only when the client plays HEVC **and** a hardware backend passed its HEVC encode test; otherwise H.264, and the plan says why. See "Picture subtitles and HEVC output". |
| `playback.encoderPreset` (*Encoder speed*) | `Playback:Transcoding:Preset` | `fastest`, `fast`, `balanced`, `quality` | `fast` | Speed against compression, mapped onto each encoder's own words: x264/x265 `ultrafast`/`veryfast`/`fast`/`medium`, NVENC `p1`/`p3`/`p4`/`p6`, QSV `veryfast`/`faster`/`medium`/`slower`, AMF `speed`/`speed`/`balanced`/`quality`. VAAPI has no preset and ignores it. |
| `playback.videoQuality` (*Video quality*) | `Playback:Transcoding:Quality` | `15`–`40` | `23` | Constant-quality target: CRF for x264/x265, CQ for NVENC, `global_quality` for QSV, QP for VAAPI and AMF. Lower looks better and costs more bandwidth. Used when nothing caps the bitrate; with a cap (this server's or the quality the viewer picked), the hardware encoders switch to a capped variable rate and x264/x265 keep the CRF under a `maxrate`. |
| `playback.maxResolution` (*Maximum resolution*) | `Playback:Transcoding:MaxResolution` | `original`, `2160`, `1440`, `1080`, `720`, `480` | `original` | A server-wide ceiling on picture height. A file taller than it is **converted for every viewer**, even one whose device would play it directly. That is useful on a weak CPU or a slow uplink, expensive otherwise. Any other transcode is also scaled to fit under it. |
| `playback.softwareMaxResolution` (*Software encoder maximum resolution*) | `Playback:Transcoding:SoftwareMaxResolution` | `original`, `2160`, `1440`, `1080`, `720` | `1080` | A ceiling on picture height that applies only when the CPU converts. A taller file is brought down to it, so the encoder spends nothing on pixels a stream that cannot keep up would never show. A hardware backend is not held to it. `original` lifts it. |
| `playback.maxBitrateKbps` (*Maximum bitrate*) | `Playback:Transcoding:MaxBitrateKbps` | `0`–`200000` | `0` (no limit) | A file whose measured bitrate is above it is converted down for every viewer. A file whose bitrate the probe could not measure is not held against it. |
| `playback.encoderThreads` (*Software encoder threads*) | `Playback:Transcoding:Threads` | `0`–`64` | `0` (FFmpeg decides) | Software encoders only. Lower it to leave CPU for the rest of the machine; it bounds the encoder, not a software decode. |
| `playback.toneMapping` (*HDR tone mapping*) | `Playback:Transcoding:ToneMapping` | `true`, `false` | `true` | Brings an HDR source (HDR10, HDR10+, HLG, Dolby Vision) to SDR **when it is being transcoded anyway**. It never causes a transcode on its own. Needs `zscale` in the FFmpeg build; see "HDR and Dolby Vision". |
| `playback.toneMapAlgorithm` (*Tone mapping curve*) | `Playback:Transcoding:ToneMapAlgorithm` | `hable`, `reinhard`, `mobius`, `bt2390` | `hable` | The curve that brings HDR highlights into SDR's range. |
| `playback.maxAudioChannels` (*Maximum audio channels*) | `Playback:Transcoding:MaxAudioChannels` | `original`, `6`, `2` | `original` | Surround above it is folded down in a transcode. It does not cause a conversion by itself. |
| `playback.audioBitrateKbps` (*Audio bitrate*) | `Playback:Transcoding:AudioBitrateKbps` | `64`–`640` | `192` | The bitrate of re-encoded audio. Copied audio is untouched. |
| `playback.preparedCopies` (*Prepared copies*) | `Playback:PreparedCopies:Enabled` | `true`, `false` | `true` | When a CPU conversion cannot keep up, prepare a copy of the file that every browser plays, in the background ("HDR and Dolby Vision" below). `false`: a stream that falls behind only stops and says why, nothing new is made, and copies already made still play. |
| `playback.preparedCopySpaceGb` (*Prepared copy space*) | `Playback:PreparedCopies:SpaceGigabytes` | `5`–`100000` | `100` | The most disk the prepared copies may take together, in GB. The copy played longest ago makes room first; one played in the last 12 hours never does. |
| `playback.burnInImageSubtitles` (*Burn in picture subtitles*) | `Playback:Transcoding:BurnInImageSubtitles` | `true`, `false` | `true` | Whether a picture subtitle (PGS, VobSub) the viewer picks is drawn into the video. Off, such a subtitle cannot be shown in a browser at all. See "Picture subtitles and HEVC output". |

A few settings are deployment-only, read once at start, and are **not** in the Console:

| Configuration path | Default | Meaning |
|---|---|---|
| `Playback:Ffmpeg:BinaryPath` | `ffmpeg` | The FFmpeg that transcodes. The hardware test runs this same binary, so it answers for the hardware the encoder actually gets. |
| `Playback:Ffmpeg:ProbeBinaryPath` | `Import:Ffprobe:BinaryPath`, else `ffprobe` | The ffprobe Playback uses. Unset, it is the one Import uses. |
| `Playback:HardwareAcceleration:DevicePath` | `/dev/dri/renderD128` | Linux only: the render node VAAPI and QSV are tested and run on. |
| `Playback:HardwareAcceleration:NvidiaDevicePath` | `/dev/nvidiactl` | Linux only: the node whose presence says an NVIDIA GPU was granted to the container. Without it NVENC is not even tested. |
| `Playback:HardwareAcceleration:VulkanDevice` | empty | The Vulkan device that reads Dolby Vision colour ("HDR and Dolby Vision" in section 9). Empty lets the hardware test choose, a GPU before a CPU device; a number names an index in FFmpeg's own listing, other text the first device whose name contains it. One that matches nothing turns Dolby Vision colour off and the Console says so. |
| `Playback:TranscodeRoot` | `/data/transcodes` | Where conversions are written ("Resource limits" in section 3). |
| `Playback:PreparedRoot` | `/data/prepared` | Where prepared copies are kept ("HDR and Dolby Vision" below). It must not overlap the transcode root, the library, the download staging area or the backup root: Cinomni deletes copies there on its own initiative, so start-up refuses an overlap. |

### The hardware test

Listing an encoder proves nothing about the machine: every common FFmpeg build carries `h264_nvenc`,
GPU or no GPU. So the test goes further, in three steps, each FFmpeg run bounded to ten seconds:

1. **Read the build.** `ffmpeg -version`, `-hwaccels`, `-encoders` and `-filters`. From these it
   narrows the candidates to what this platform can have. On **Linux**, every candidate also needs
   its device: VAAPI and QSV the render node (`Playback:HardwareAcceleration:DevicePath`), NVENC the
   NVIDIA control node (`/dev/nvidiactl`, which nvidia-container-toolkit creates only in a container
   that was granted a GPU). On **Windows** there are no device nodes to look at, so NVENC, QSV and AMF
   are each a candidate when the build lists `h264_nvenc`, `h264_qsv` or `h264_amf`, and the test
   decides. AMF is never a candidate on Linux, VAAPI never on Windows.
2. **Encode.** Each candidate encodes five frames of a generated picture with its H.264 encoder and,
   where the build has it, its HEVC one, and throws them away. A backend is usable only if its H.264
   encode worked; it produces HEVC only if its HEVC encode worked too.
3. **Decode.** A short H.264 clip and a short HEVC clip are generated in software (the HEVC one needs
   `libx265` in the build) in a temporary directory, and each usable backend decodes them *through the
   device's own pipeline*, keeping the frame on the GPU, so a driver that silently falls back to a
   software decode fails the test instead of passing it. Hardware decode is therefore only ever used
   for **H.264 and HEVC sources**; any other source codec decodes in software and feeds the hardware
   encoder.

It also reads three facts off the build's own listings: `zscale` and `tonemap` (HDR tone mapping),
`overlay` (picture-subtitle burn-in) and `libx265` (software HEVC, which the HEVC decode test needs
for its sample; the planner never picks software HEVC for a stream, being too slow for a viewer who
is waiting).

**Where to read it.** Console → Settings → Playback shows a **Transcoding hardware** panel: each
backend that passed with the codecs it encodes and decodes (or "decodes in software"), whether HDR
tone mapping, subtitle burn-in and software HEVC are available, and the platform, FFmpeg version and
time of the test. **Show test details** lists every test that ran (backend, encode or decode, codec),
marked Passed or Failed, and for a failure FFmpeg's own last line of complaint, cut to 240
characters, with the temporary sample path shown as `<sample>`. The same report is
`GET /api/playback/hardware`; both are administrator-only, because they name the platform and the
FFmpeg build.

**Running it again.** **Run hardware test** (`POST /api/playback/hardware/probe`) repeats the whole
test and puts its result in effect at once for every conversion that starts afterwards, with no restart.
Only one runs at a time: a second request while one is running gets `409 playback.probe_running`.
The result lives in memory, so a restart always tests again from scratch. Run it after anything
changes underneath a running server: a driver installed or updated, a GPU freed by another program,
a device permission fixed on the host. A change to the container itself (a different device passed
through, `CINOMNI_RENDER_GID`, an overlay applied) recreates the container, and the start tests it
anyway. Changing `Playback:Ffmpeg:BinaryPath` or the device paths needs a restart; they are read at
start.

**Reading a failure.**

- **No tests listed at all** means nothing was a candidate. On Linux, the device node is missing in
  the container (no overlay, the wrong `DevicePath`, or no GPU granted to it); on Windows, this FFmpeg
  build carries none of `h264_nvenc`, `h264_qsv`, `h264_amf`.
- **An encode test failed** is the one that matters: that backend is not used at all. A permission
  error on the render node is `CINOMNI_RENDER_GID` (see `docker-compose.hwaccel.yml` below); a
  driver that cannot be initialised or loaded points at the driver package, the toolkit, or a GPU
  generation that driver does not cover. The line is FFmpeg's, verbatim, so search for it as such.
- **Only the HEVC encode failed**: the GPU encodes H.264 and not HEVC, which is common on older generations.
  H.264 output still uses it, and `hevc-when-supported` quietly stays H.264.
- **Only a decode test failed**: the backend still encodes, fed by a software decode for that codec.
  Heavier on the CPU (noticeably so for 4K HEVC), but correct.

### Which setup for which GPU

| Where the server runs | GPU | How | Backend | Notes |
|---|---|---|---|---|
| Linux, Docker (the supported deployment) | AMD | `docker-compose.hwaccel.yml`, `CINOMNI_RENDER_GID` set | VAAPI, through Mesa's `radeonsi` driver (`mesa-va-drivers`) | HEVC encode depends on the GPU generation; the test says which. QSV is Intel-only: if the build lists it, its test fails here, harmlessly. |
| Linux, Docker | Intel | `docker-compose.hwaccel.yml`, `CINOMNI_RENDER_GID` set | VAAPI through Intel's `iHD` driver (`intel-media-va-driver-non-free`, Broadwell and newer); QSV through Intel's oneVPL runtime on top of it (`libmfx-gen1.2`, Tiger Lake and newer, Arc included) | Both run on the same render node. `auto` takes VAAPI first, which FFmpeg itself recommends on Linux; set *Preferred hardware* to `qsv` to use QSV instead, when it passed. Before Tiger Lake QSV fails its test, harmlessly, and VAAPI serves. |
| Linux, Docker | NVIDIA | `docker-compose.nvidia.yml`, with nvidia-container-toolkit installed on the host | NVENC; decode through CUDA (NVDEC) | No image rebuild. The container must actually be granted the GPU, or `/dev/nvidiactl` is absent and NVENC is not tested. |
| Windows, native (outside the MVP; see below) | AMD | The Host run natively with an FFmpeg build that has AMF | AMF; decode through D3D11VA | Needs a current AMD driver. |
| Windows, native | Intel | Same, with a build that has QSV | QSV | Needs a current Intel graphics driver. |
| Windows, native | NVIDIA | Same, with a build that has NVENC | NVENC; decode through CUDA | Needs a current NVIDIA driver. |
| Windows, Docker Desktop | any | The packaged image, as on Linux | **None: software only** | Docker Desktop runs Linux containers in a WSL 2 VM that exposes no `/dev/dri`, and whose GPU paravirtualisation (`/dev/dxg`) is none of the devices the image's VAAPI, QSV or NVENC paths use. Do not apply either overlay there. Run the Host natively to use the GPU. |

### `docker-compose.hwaccel.yml`: VAAPI and QSV

Uses the `-hwaccel` image (the base image plus `mesa-va-drivers`,
`intel-media-va-driver-non-free` and `libmfx-gen1.2`), published beside the base one and following `CINOMNI_IMAGE_TAG`, instead of the base image, and passes
`/dev/dri` through as a device. Two things it needs from you that it cannot default safely:

- **`CINOMNI_RENDER_GID`**, in `.env`, no default. The container runs as a fixed non-root uid
  (`CINOMNI_UID`) that belongs to no group on the host's render device by default; without the host's
  actual `render` group id, the device exists inside the container and every open on it still fails
  with `EACCES`. Find it with `getent group render`.
- **The right device**, if the host has more than one GPU. The default tested and used is
  `/dev/dri/renderD128`; point at another with `Playback__HardwareAcceleration__DevicePath` in the
  `cinomni` service's environment (the same key the test, an actual VAAPI encode, and an accelerated
  VAAPI decode all read).

### `docker-compose.nvidia.yml`: NVENC

No image rebuild: the base image's `ffmpeg` already carries `h264_nvenc`. Only the BSD-licensed,
header-only `ffnvcodec` headers were ever needed to compile that in, never the proprietary driver.
What this overlay does is ask Docker for the GPU, through the Compose device-reservation syntax
[nvidia-container-toolkit](https://github.com/NVIDIA/nvidia-container-toolkit) implements. The
toolkit itself has to already be installed and configured on the host; the overlay does not install
it. Confirm the daemon actually sees the GPU before applying it:

```bash
docker run --rm --gpus all ubuntu:26.04 nvidia-smi
```

Docker inside an unprivileged LXC container (Proxmox, for one) needs two things more. The container
must be given the NVIDIA device nodes (`/dev/nvidia0`, `/dev/nvidiactl`, `/dev/nvidia-uvm`,
`/dev/nvidia-uvm-tools`) and the driver's user-space libraries at exactly the host's driver version,
which NVIDIA's own installer puts there with `--no-kernel-modules`. And the toolkit cannot write a
cgroup from there: set `no-cgroups = true` in `/etc/nvidia-container-runtime/config.toml`, or the
check above fails with `nvidia-container-cli: mount error: failed to add device rules: unable to find
any existing device filters attached to the cgroup`.

### Running the server natively on Windows

> **Outside the supported deployment.** The MVP is one Linux amd64 node running the packaged image.
> Running the Host natively on Windows exists for one reason (a GPU that Docker Desktop cannot pass
> to a Linux container), and it is **not verified in CI** or by any drill in this document. The
> other moving parts stay Linux- and Docker-oriented: the torrent sidecar and the VPN overlay have no
> Windows build.

The usual shape is PostgreSQL (and, if you use it, the sidecar) in Docker, and the Host as a native
process. What the Host needs:

- **The .NET 10 runtime** (ASP.NET Core), and the Host built from this repository (`dotnet publish
  src/Host/Cinomni.Host -c Release`), with the web client built (`npm ci && npm run build` in `web/`)
  and `web/dist` copied into the published output's `wwwroot`, which is what the image does.
- **A PostgreSQL 16 it can reach.** The production compose file publishes no database port, on
  purpose; give the database a port bound to loopback deliberately, or run one of your own.
- **An FFmpeg build that has the hardware encoders and the filters**: AMF, QSV and NVENC, plus
  `zscale` (HDR tone mapping) and `libx265` (the HEVC decode test's sample). A "full" Windows build
  from one of the builds linked from ffmpeg.org usually carries all of them; verify rather than
  assume:

  ```powershell
  ffmpeg -hide_banner -encoders | findstr "amf qsv nvenc libx265"
  ffmpeg -hide_banner -filters  | findstr "zscale tonemap overlay"
  ```

  A build without `zscale` plays HDR washed out; one without `libx265` never tests HEVC decode. The
  Console's hardware panel says which is missing.
- **Configuration**, as environment variables (or the command line), with Windows paths:

  ```powershell
  $env:ConnectionStrings__Cinomni       = "Host=127.0.0.1;Port=5432;Database=cinomni;Username=cinomni;Password='...'"
  $env:Playback__Ffmpeg__BinaryPath      = "C:\Tools\ffmpeg\bin\ffmpeg.exe"
  $env:Playback__Ffmpeg__ProbeBinaryPath = "C:\Tools\ffmpeg\bin\ffprobe.exe"
  $env:Import__Ffprobe__BinaryPath       = "C:\Tools\ffmpeg\bin\ffprobe.exe"
  $env:Playback__TranscodeRoot           = "D:\Cinomni\transcodes"
  $env:Import__LibraryRoot               = "D:\Media"
  $env:Backup__Root                      = "D:\Cinomni\backups"
  $env:Backup__PgDumpPath                = "C:\Program Files\PostgreSQL\16\bin\pg_dump.exe"
  ```

  Every root in `appsettings.json` defaults to a `/data/...` path that means nothing on Windows, so
  set each one. The same rules as the image apply: the transcode root is a directory of its own that
  Cinomni deletes in, and must not contain or sit inside the library or the staging area; the backup
  root must not overlap the media roots. `Playback:HardwareAcceleration:*` is Linux-only and can be
  left alone.

**Downloads do not cross that boundary.** The staging path is sent to the sidecar as its save path
and reopened by the Host afterwards, verbatim (section 4). A Windows Host and a Linux sidecar cannot
agree on one string for the same directory, and hardlinking across them is out of the question. A
native Windows Host is a practical way to *play* a library with the GPU; acquiring through the
sidecar from it is not a configuration this project supports.

Once it is up, **Run hardware test** in the Console. The panel's platform line should name Windows,
and the backend your GPU has should be listed as passed.

### Where the frame travels

A transcode moves each frame one of two ways, and the choice decides what it costs:

- **The device pipeline**: decode, scale and encode all on the GPU, the frame never copied to system
  memory. Only VAAPI and NVENC have it, and only when hardware decode is in use for this source and
  nothing needs the frame in system memory.
- **System-memory filtering**: everything else. Tone mapping and subtitle burn-in both need the frame
  in system memory, and QSV and AMF always filter there in this pipeline. **Decode stays on the GPU**
  wherever it can (FFmpeg downloads each decoded frame), because decoding is the expensive half of a
  4K HEVC source; the frame is filtered on the CPU and handed back to the encoder (uploaded again, for
  VAAPI). So an HDR film converted on an Intel or AMD GPU still decodes and encodes on the GPU, and
  spends CPU only on the filtering in between. That filtering scales the picture down *first* and
  tone-maps the smaller frame after, which is about twice as fast as the reverse for a 4K source going to
  1080p.

### HDR and Dolby Vision

- **Tone mapping needs `zscale`** (and `tonemap`) in the FFmpeg build. Check the packaged image's
  build in the Console like any other; a native build must be checked too. Without them an HDR source is
  still converted when it has to be, and plays with washed-out colours, and the plan says why. The
  Console panel's *HDR tone mapping* badge is the quickest check.
- **Tone mapping runs only in a transcode.** An HDR file a device plays directly, or after a remux,
  reaches it untouched: an HDR screen shows it as intended.
- **Dolby Vision colour is read from the file's own metadata.** Profile 5 carries no HDR10 base
  layer: its colour lives in Dolby's own format, described by the metadata (the RPU) on every frame,
  which the `zscale` path does not interpret. FFmpeg's `libplacebo` filter does, on a Vulkan device.
  When the hardware test proves it (below), every Dolby Vision source in a conversion, whatever its
  profile, is read from that metadata and brought to SDR BT.709 in one pass, and the plan says so and
  names the device. That also ends the guess for a file whose profile could not be read. HDR10 and HLG
  keep the `zscale` curve.
- **What the hardware test asks for Dolby Vision**, in order, each "no" written in the Console's
  *Transcoding hardware* panel: a `libplacebo` filter that applies Dolby Vision metadata; a Vulkan device
  FFmpeg can list; libplacebo **7.360 or newer**; and a real conversion of a generated HDR picture on
  the device, which is the actual gate. A GPU is tried before a CPU device, and
  `Playback:HardwareAcceleration:VulkanDevice` can name one. The image carries Mesa's Vulkan drivers,
  so it always has llvmpipe on the CPU, and an Intel or AMD GPU passed to the container through
  `/dev/dri` is found by Mesa's own drivers. An NVIDIA GPU brings its Vulkan driver through the
  container toolkit, which is why `docker-compose.nvidia.yml` asks for the `graphics` capability. Beside
  a VAAPI encoder the conversion is tried a second time in the shape it runs there (libplacebo opening
  the GPU itself, the frame uploaded to VAAPI); where that fails, a Dolby Vision conversion runs on the
  CPU encoder instead, and the plan says why.
- **Why the image moved to Ubuntu 26.04 for this.** On two real profile 5 samples (Dolby's colour
  pattern and the 4K *Sol Levante* from Dolby's own repository), libplacebo 6.338 (Ubuntu 24.04's, the
  image before) and 7.349 (Debian 13) drew the right colours with blocks and stripes over them,
  different on every run of the same frame, with Mesa 25.2 and Mesa 26.3 alike. Ubuntu 26.04's
  libplacebo 7.360 with FFmpeg 8.0.1, and 7.387 with FFmpeg 9.1, drew both samples clean: neutral greys,
  no blocks, and the same bytes on each of three runs. An older libplacebo is not used for Dolby Vision
  at all.
- **Speed.** On a GPU the conversion is cheap: libplacebo brought a generated 4K 10-bit picture to 1080p
  at about 4.4× real time on an AMD Radeon RX 7800 XT and 1.25× on an AMD integrated GPU (FFmpeg 9.0.2
  on Windows). On the CPU it is right but slow: in this image, with llvmpipe, the 4K profile 5 sample
  converted to 1080p H.264 at about 0.13× real time with 4 CPUs and 0.43× with 24, and the 1080p colour
  pattern at 0.31× and 0.71×, where decoding the 4K sample alone ran at about 4.9× (4 CPUs). It is the
  llvmpipe conversion that costs, not the decode. A CPU-only host converts it well below real time, so
  such a file plays from a prepared copy (below), which reads its colour the same way.
- **Without that device** (a native FFmpeg with no libplacebo, an older libplacebo, or no Vulkan
  driver) a file whose profile was read as 5 is converted without the HDR10 curve (that was the green or
  purple cast) and without its own colour either, and the plan says so. Profiles 7 and 8 carry an HDR10
  (or HLG) base layer and tone-map from it; a file whose profile could not be read is tone-mapped as
  HDR10, right for 7 and 8 and wrong for an unread 5. The import records the stream as `DoVi` without
  the profile; playback reads the profile from the file header when it plans a conversion.
- **4K HDR on the CPU does not keep up live at the defaults.** Measured on the packaged container with
  `CINOMNI_CPUS=4.0` and `CINOMNI_MEMORY=2g`, a 4K HEVC 10-bit Dolby Vision source decoded in
  software at about 0.73× real time on its own, and at about 0.65× with scaling, tone mapping and x264
  encoding added. That is slower than playback, so the viewer buffers. A software decode of 4K HEVC also
  needs more memory than the 2 GB default comfortably allows. For CPU-only 4K/HDR transcoding, raise
  both (`CINOMNI_CPUS` to 8–16 and `CINOMNI_MEMORY=6g`) or use a hardware backend, which takes the
  decode and the encode off the CPU and leaves it only the filtering.
- **What happens when it does not keep up.** By default a software transcode is held to 1080 lines
  (`playback.softwareMaxResolution`), which removes the cost of encoding 4K but not of decoding it — and
  the decode alone is below real time at the default limits. So Cinomni measures every conversion from
  the playlist it writes: one that stays below 0.9× real time for a whole minute, after a 30-second
  warm-up, is ended, its transcode job records the speed, and the player tells the viewer the video
  could not be converted fast enough. A conversion the system kills (exit code 137, almost always the
  memory limit) is reported the same way, as too little memory; `CINOMNI_MEMORY` raises it.
- **Then a copy is prepared, and the file plays at the default limits.** A stream that is ended for
  falling behind asks for a *prepared copy* of its file and audio track: the same picture converted
  again in the background, without a viewer waiting on it, into something every browser plays as it
  is (H.264 and AAC in an MP4, SDR, no taller than `playback.softwareMaxResolution`, 1080 lines by
  default; sound above 5.1 folded to 5.1). The viewer is told when it should be ready, from the speed
  the stream was converted at and the copies queued ahead of it. Until then, a request that would
  convert that file on the CPU again is answered with the same estimate (`409 playback.preparing`)
  instead of starting a conversion that would fail the same way. Once it is ready, the file plays at
  once: the session is direct play of the copy, and its plan says which copy and why it exists. Text
  subtitles play over it as they do over any file. A viewer who picks a picture subtitle still gets a
  live conversion, because a copy has none drawn into it.
  - **Nothing a viewer is watching waits for it.** One copy is made at a time, FFmpeg runs at the
    lowest CPU priority, and it is the first process the system stops when memory runs out.
  - **It survives being stopped.** The picture is converted in six-second pieces and every finished
    piece is kept, so a restart, a stop for memory or `playback.preparedCopies` being turned off
    loses at most the piece in progress, and the next pass carries on from there. The sound is
    encoded from the source in one pass at the end, when the pieces are joined, so the joins leave no
    seam in it. A pass that fails without moving forward five times gives the copy up; the next
    stream of that file that falls behind asks again.
  - **It takes disk, within a budget.** Copies live under `/data/prepared` (`Playback:PreparedRoot`),
    inside the data mount and so on the media disk by default. A copy of a two-hour film is a few
    gigabytes. Before a copy starts, room is made for twice its estimated size (the pieces and the
    joined file exist together for a moment) within `playback.preparedCopySpaceGb` (100 GB by
    default) and with 2 GB of the volume always left free, by removing the copies played longest ago.
    A copy played in the last 12 hours is never removed for room, and nothing is removed for a copy
    that would not fit even then: it fails and says which setting to raise. A copy is also removed when
    its file leaves the library, and when it is next asked for if its file has changed since.
  - **You can see them.** Console → Settings → Playback lists every copy: queued, being prepared (how
    far, how fast, when it should be ready), ready (its size, when it was last played) or failed (why),
    with the space they take. A copy that is not being prepared right now can be removed there.
  - **What it costs is time.** At the measured 0.65× a two-hour film takes about three hours to
    prepare on the default limits. More CPU (`CINOMNI_CPUS`) or a hardware backend still shortens
    that, and lets the file play live without a copy.

### Picture subtitles and HEVC output

**Burn-in always converts.** A browser cannot draw PGS or VobSub subtitles, so when a viewer picks one
the plan becomes a transcode, even for a file the device would otherwise play directly, and the
subtitle is drawn over the picture at the source's own size (FFmpeg's `overlay` filter) before
scaling and tone mapping. A subtitle made for another size, such as a disc's 1920x1080 on a 720p or a
4K picture, is fitted whole into the frame and centred. It takes the frame through system memory, so it never uses the device
pipeline, and it costs a full conversion slot (`CINOMNI_MAX_TRANSCODES`) for as long as it plays.
With *Burn in picture subtitles* off, or a build without `overlay`, the stream plays without them and
the plan says so. Text subtitles (SRT, ASS, WebVTT) are unaffected: they never cause a conversion.

**HEVC output needs two things at once**: a client that says it plays HEVC, and a hardware backend
whose HEVC encode passed its test. Either missing, the conversion is H.264 and the plan says which.
Software x265 is never used for a stream. When it applies, HEVC needs roughly 40% less bandwidth than
H.264 at the same quality, which matters on a slow uplink and little on a home network. Browsers
play HEVC only from **fragmented MP4 HLS segments** tagged `hvc1`, so an HEVC stream (converted, or an
HEVC, AV1 or VP9 source copied through a remux) is written as `init.mp4` plus `.m4s` segments rather than MPEG-TS
`.ts`; an H.264 stream keeps `.ts`. Nothing to configure, but a proxy or cache in front of Cinomni
should pass both.

### What neither overlay does

- **Guarantee decode acceleration.** Both overlays make the *encode* half unconditional once a backend
  passes its test; decode is opportunistic, per session, and depends on the same test also having
  decoded that source's own codec on the device (only H.264 and HEVC are tested; anything else, or a
  codec the installed driver does not cover, plans an accelerated encode fed by a software decode
  instead, explained on `PlaybackPlan.DecodeAccelerated`, never silent). Section 11 records this as
  a standing limitation of what a driver package can be relied on to cover, not specific to either
  overlay.
- **QSV before Tiger Lake.** The image carries the oneVPL runtime (`libmfx-gen1.2`), not the legacy
  Media SDK one those generations need, so their QSV test fails and VAAPI serves them. Nor anything at
  all on an Intel generation before Broadwell (2014). The test reports nothing usable rather than a
  broken state, and a session plans and runs in software exactly as it would with no overlay applied.
- **Anything for a GPU neither overlay targets.** No overlay here reaches into a container that was
  not asked for one: `docker-compose.hwaccel.yml` never touches `deploy.resources`, and
  `docker-compose.nvidia.yml` never touches `/dev/dri`.
- **Anything on Docker Desktop.** See the table above: software only there.

### What it has been run on

CI has no GPU, so everything below was run by hand, on one Proxmox host with two cards, from Docker
inside an unprivileged LXC container, against the `-hwaccel` image with both overlays applied:

| Date | GPU and driver | Backend | Encode H.264 / HEVC | Decode H.264 / HEVC |
|---|---|---|---|---|
| 2026-12-09 | Intel Arc A380 (DG2), `iHD` 24.1.0 | VAAPI | Passed / Passed | Passed / Passed |
| 2026-12-09 | Intel Arc A380 (DG2), `iHD` 24.1.0 + `libmfx-gen1.2` 23.2.3 | QSV | Passed / Passed | Passed / Passed |
| 2026-12-09 | NVIDIA GeForce RTX 2070 (Turing), driver 595.91.07 | NVENC | Passed / Passed | Passed / Passed (CUDA) |

The same A380 had failed every QSV test before `libmfx-gen1.2` was in the image, with
`Error creating a MFX session: -9`: the image carried the oneVPL dispatcher and no runtime behind it.

Nothing else has been run on real hardware: no AMD GPU, no Intel generation before Arc, no other
NVIDIA generation, and none of the native Windows backends. Those rest on FFmpeg's own documented
hardware pipelines, encode-only and full-hardware alike
(<https://trac.ffmpeg.org/wiki/Hardware/VAAPI>), on Ubuntu's package contents and on the toolkit's
own documented Compose integration, not on an observed outcome. The hardware test exists so that this
matters less: a backend that does not behave as documented here fails its test and is not used. If
a GPU still does not do what you expect, the Console's test details, the startup
log's `Hardware transcoding:` line, and a session's `PlaybackPlan.AccelerationReasons` /
`PlaybackPlan.DecodeAccelerated` / `TranscodeJob.FellBackToSoftware` are where to look first. All
are designed so the failure mode is "this installation transcodes in software," never a failed start
or a failed session.

---

## 10. Health, logs and troubleshooting

**The probes** are anonymous, so an orchestrator needs no credentials, and because they are, they
say nothing but a status and a fixed check name. No path, no address, no exception, no connection
string.

| Path | Question it answers | When it fails |
|---|---|---|
| `/health/live` | Is this process alive? | Only if it cannot answer at all. It runs no check, deliberately: a probe that pinged the database would fail during a database restart, and restarting Cinomni does not fix a database. This is what the container `HEALTHCHECK` calls, so an unhealthy container means a restart is worth trying. |
| `/health/ready` | Is it worth sending requests here? | `503` when PostgreSQL is unreachable. `200` with `"status":"Degraded"` when the sidecar is down or a storage root is low: a reduced installation still browses, plays and serves its interface, and taking it out of rotation would turn a partial outage into a total one. Point a load balancer here. |
| `/health` | The same as `/health/ready`, under its original name. | Unchanged, permanently. It is what the development web server proxies and what `host-smoke.sh` calls. |

```json
{"status":"Degraded","checks":[{"name":"library-storage","status":"Healthy"},{"name":"postgres","status":"Healthy"},{"name":"sidecar","status":"Degraded"},{"name":"transcode-storage","status":"Healthy"}]}
```

Checks are `postgres`, `sidecar`, `library-storage` and `transcode-storage`. A storage root reports
`Degraded` below the free-space floor (5 GiB by default) and `Unhealthy` if it has vanished, which is what a missing mount looks
like; a root that stops answering at all (the usual sign of a stale NAS mount) reports `Degraded`
within a minute. The free space is read on a timer inside the application and never while a probe is
being answered, so a wedged mount can never stop `/health` from replying. `sidecar` is the download engine,
whichever one is configured, and reports `Degraded` when it does not answer. When an administrator has chosen
to only play and nothing is being downloaded or acquired, nobody needs it and it reports `Healthy` whether it
answers or not, so a monitor is not woken for it.

Neither the free byte count nor the path is in the answer, and no description, exception or duration
ever is. What an anonymous caller does learn is the list of check names and each one's status: that
this installation has a torrent sidecar, for instance, and whether it is currently up. The image
binds to loopback by default; if you publish it through a reverse proxy, decide deliberately whether
to forward `/health` or to expose only `/health/live` and `/health/ready`.

Startup is the one thing the split does not cover: the schemas are applied before the server binds,
so during a long upgrade the probes are refused rather than answered. That is what the
`HEALTHCHECK`'s two-minute start period is for.

**Telemetry** is off until you set `CINOMNI_OTLP_ENDPOINT` to a collector you run. With it empty no
exporter is registered and nothing leaves the process. With it set, Cinomni exports over OTLP:

- **traces**: one trace per acquisition, carried across the outbox and the command queue, so
  "search → decide → download → import" is one story rather than five unrelated ones;
- **metrics**: outbox backlog and relay lag, command queue depth by state, job runs, refusals by
  the SSRF guard, per-indexer search time and failures, download rates and stalls, tunnel holds,
  import duration by outcome, and transcodes running on this node;
- **log records reduced to their message template** (`Library root {Root} is not accessible.`),
  with the level, the logger's category and the trace and span id of the work that produced them.
  Correlation is on in every installation, exporter or not, so a log line can be tied to its trace
  from the console too.

The values a log message interpolates never leave this node, and neither does an exception's message
or stack trace. A log line in this product routinely names a library root, a media path, an info hash
or a search term, and an FFmpeg failure quotes the file it was handed, so a log record is held to
exactly the same rule as a span attribute, and only the template, which is a constant written in the
source, is exported. Read the values with `docker compose logs`, on the machine that produced them.

There is no scrape endpoint and no Prometheus exporter in the image. Run an OpenTelemetry Collector
and let it expose one; that also keeps a metrics surface off the port that serves your library.

What is exported is treated as public, and it is filtered in code rather than promised: no secret,
api key, indexer URL or provider host, info hash, path, title, search term, account or session id
ever becomes a span attribute, a metric label or a log record. An outgoing request's span keeps the
path and nothing else: not the query string, because that is where the key is, and not the host,
because it names the private tracker, metadata provider or webhook you configured. The built-in
`System.Net.Http` metrics keep the method, scheme, status and error kind and lose the host with them.
*Which* provider was slow is answered by Cinomni's own per-indexer instruments, which carry the name
you gave the indexer.

One thing to know if you publish Cinomni beyond your own network: ASP.NET Core adopts the W3C
`traceparent` and `tracestate` headers of an incoming request, so a caller can put your spans on a
trace id of their choosing and have them sampled regardless of `Observability:Traces:SampleRatio`.
Cinomni refuses to carry a `tracestate` that is not well formed, but the sampling decision is still
the caller's. Strip both headers at the reverse proxy if that matters to you.

**Logs** go to the container's standard output:

```bash
docker compose logs -f cinomni
docker compose logs -f torrent-sidecar
```

| Symptom | What it means |
|---|---|
| `Storage root '/data/library' (configuration 'Import:LibraryRoot') is not writable by this process` and the container exits | The host directory is not owned by `CINOMNI_UID`, or the filesystem behind it is read-only or full. This check runs before anything else precisely so this is one line at start-up instead of imports that defer forever: nothing has been migrated, nothing is serving, and the exit code is `78` (`EX_CONFIG`, "the configuration is wrong") rather than a stack trace and a process killed by a signal, so `docker ps -a` shows a refusal to start and not a crash. It proves the account can write, and no more: an absent root is created, so a bind mount whose backing filesystem never came up looks fine to it and quietly starts an empty library on the wrong disk. If your media lives on a NAS or an external disk, make sure it is mounted before Cinomni starts. |
| `Nothing is written to the configured library ...: The configured library is, holds or lies inside the library folder "..."` | `Import:LibraryRoot` was changed to a folder that overlaps an adopted one. The application starts so that it can be corrected, and neither the check above nor anything else touches the folder. Correct the setting and restart. [Import and storage](docs/administration/import-and-storage.md#a-library-that-overlaps-an-adopted-folder) has both ways out. |
| The same message for `Playback:TranscodeRoot`, as a **warning**, and the application keeps running | Transcoding is scratch and Cinomni will not take the whole installation down for it. Direct play, the library and the interface work; a transcode fails for its own session. The usual cause after changing `CINOMNI_UID` is a transcode volume created for the previous account; section 2 has the one-line remedy. |
| `A hardlink from the download staging root (configuration 'Downloads:Sidecar:StagingPath') into the library root (configuration 'Import:LibraryRoot') is not possible on this installation: link() failed with EXDEV (18) ...` | The storage contract in section 4 is broken, and every import will copy instead of hardlinking: twice the disk, and the library keeps its copy when you remove the download. `EXDEV` means the two roots are on **two filesystems**: with the packaged compose file, `/data/library` or `/data/downloads` was pointed somewhere else, or a volume was mounted over one of them. `EPERM` means a **uid mismatch** instead: the two containers are not running as the same account, and `fs.protected_hardlinks` refuses the link. A warning and not a crash, because copies still import, but this is the one line that says an installation is silently using twice the disk it needs. Docker's volumes make the device *number* useless for this, so the check attempts a real link rather than comparing `stat`. |
| `Import job ... copied at least one file into the library instead of hardlinking it` | The same fault, observed while importing rather than at boot, once per job. The per-file rows in `import.file_operations` record `Copy` for exactly the files it happened to, so the job's own trail says what was done to each one. |
| `Import job ... found at least one file already in the library from an earlier attempt that was interrupted ... recorded as Unknown` | Not a fault, and nothing was lost: a job resumed after a restart found its file already in place and the filesystem would not say whether it shares its bytes with the download or is a second copy of them (section 4). The affected rows in `import.file_operations` carry `Unknown` rather than a guess. The one thing it costs you is certainty about that file: before removing the download, check whether the library copy survives it, because the installation cannot tell you. It takes a restart in the middle of an import *and* a filesystem read that fails, so it is rare; a file whose row was written is never asked again. |
| The sidecar exits with `data root /data/downloads is not writable by uid 1654` | Same cause on the other side, and here it is fatal on purpose: a sidecar that cannot write is a sidecar whose every download fails, and it must not report healthy while doing it. |
| `TMDB is disabled: no API key is configured` (or `TheTVDB is disabled`), or `Optional credential 'Subtitles:Provider:ApiKey' is not set` | Informational. That provider is unavailable; everything else works. Only the key's name is ever logged. |
| `Hardware transcoding: no VAAPI/NVENC/QSV/AMF backend passed its test at startup` | Expected without an overlay, and on Docker Desktop. With one applied, open Console → Settings → Playback → *Transcoding hardware* → *Show test details*: no tests listed means the device never reached the container, and a failed test carries FFmpeg's own reason. Section 9, "The hardware test". |
| `External tool 'ffmpeg' ... was not found` | Should not happen with the packaged image; it means the runtime layer was modified. Transcoding will report a failure instead of running. |
| `External tool 'pg_dump' (configuration 'Backup:PgDumpPath') was not found` | Same cause, and it means **this installation is not backing itself up**. Everything else works. Reinstall `postgresql-client-16` in the image, or point `Backup:PgDumpPath` at a client of the server's major version. The failed run is also recorded in `operations.backup_run`, not only in this log line. |
| `Backup:Root ('...') is inside the storage root '...'` and the container exits | A dump is a credential store and the media roots are served to clients; the two may not overlap in either direction. This compares the paths *inside* the container, so with the packaged compose file it means one of `Backup__Root`, `Import__LibraryRoot`, `Downloads__Sidecar__StagingPath` or `Playback__TranscodeRoot` was overridden. Changing `CINOMNI_BACKUP_DIR` cannot produce or fix it: that is a host path, and the check never sees it. |
| `The backup client reports 'pg_dump (PostgreSQL) 17.x' and the server is 16.x` | The dump is valid; restoring it is not, because `pg_restore` writes a preamble the older server rejects. Section 6, last paragraph before the drill. |
| The restore script says `REFUSED: ... the database could not be asked whether anything is still attached`, naming `postgres` | The restoring role cannot connect to the maintenance database, which **every** run needs and not only `--recreate`; that is where the "is the application stopped" question is asked from. Pass `--maintenance-db` naming a database the role can connect to; any of them answers it. Section 6, "It needs a maintenance database, on every run". |
| The restore script says `REFUSED: '<name>' could not be inspected` | Whether the target is empty could not be established, so it is not assumed to be. Usually the database does not exist yet (create it, or pass `--recreate`), or this role cannot connect to it. Never a reason to skip the check: a database nobody could inspect is not an empty one. |
| `cinomni` never reaches `healthy` | Look for a migration error in the logs. A failed migration is a crash loop by design: the application never serves traffic against a schema it could not bring up to date. |
| `Using an in-memory repository. Keys will not be persisted` / `Using an ephemeral key repository` | Harmless today, and expected: the container's filesystem is read-only apart from `/data`, so ASP.NET Core's data protection finds nowhere to keep its keys. Nothing in Cinomni uses it: sessions are opaque tokens stored hashed in the database, not encrypted cookies. Revisit if that ever changes. |
| `Torrent egress: no tunnel is configured ...` | Informational, and the expected first line without the overlay. It states, at every start, that torrent traffic leaves over your own connection. |
| `Torrent egress: bound to tunnel device 'tun0' under the PauseAndAlert policy, which is weaker than the Block default` | You chose a weaker policy. It is a warning at every start on purpose: an installation running below the default must never look like one that is not. |
| The sidecar exits with `tunnel egress cannot be verified on device tun0 ... SIDECAR_TUNNEL_POLICY is 'block'` | The tunnel is not there and the policy says do not run without it. Usually the tunnel container failing its own health probe; read its log first. This is the intended behaviour, not a bug: a sidecar that started here would download over your own connection. |
| `Downloads are on hold: the VPN tunnel is not carrying their traffic` | The guard did what it is for. `GET /api/downloads/tunnel` carries the observed reason; the table below is the whole vocabulary. Transfers resume by themselves. |
| `The sidecar could not report its egress path (Unimplemented)` | A sidecar image older than the application. Pull both (`docker compose pull`) and start the sidecar first. Under `block` this holds the downloads, deliberately: an old sidecar is also one that never learned to bind to the tunnel. |
| `409 downloads.network_held` when resuming a download | Under `block` a held download is released by the tunnel coming back and by nothing else. Under `pause-and-alert` you may override it with `POST /api/downloads/{id}/resume?force=true`, and the override is written to the task's history. |

**Every egress reason**, as `GET /api/downloads/tunnel` reports it. This is the whole vocabulary: a
value not listed here is a defect, not a state.

| `reason` | What was observed, and where to look |
|---|---|
| `tunnel-egress-verified` | All the facts hold. Nothing to do. |
| `not-yet-observed` | No observation has been taken yet, as in a freshly started installation. It is never a verification. |
| `tunnel-guard-disabled` | The sidecar has no `SIDECAR_TUNNEL_DEVICE`. Torrent traffic leaves over your own connection. Expected without the overlay; a misapplied overlay otherwise. |
| `tunnel-device-missing` | The interface does not exist. The tunnel never came up; read the tunnel container's own log first. |
| `tunnel-device-has-no-address` | The interface exists and carries no address. Usually transient: the tunnel process is up and the provider has not handed out an address yet. Persisting means the provider handshake is failing. |
| `default-route-not-via-tunnel` | Up, but the kernel would not send an ordinary packet through it (`ip route get`, policy rules included). A restarted tunnel looks like this before it reinstalls its routes. The main table's default is not this check. |
| `egress-identity-not-the-tunnel` | Routed and still leaking: the kernel would put another address on the next packet. A policy route or a second interface. This is the leak the first two checks miss. |
| `ipv6-egress-not-the-tunnel` | The IPv4 half is correct and IPv6 would leave with an address the tunnel does not hold. Either give the tunnel IPv6 or remove IPv6 egress from the container's namespace. |
| `no-egress-route` | Nothing can leave at all, including the probe. What a correctly sealed container looks like while its tunnel is down. |
| `tunnel-guard-observation-failed` | The sidecar's own guard could not take the observation: a syscall failed, typically under file-descriptor pressure. Read the sidecar log; it names the error. |
| `sidecar-unreachable` | Nobody could be asked: the sidecar is down, too old to answer, or refusing the control credential. Not the same as fine. |
| `tunnel-observation-stale` | The sidecar answered with an observation older than three poll intervals. Its guard has stopped observing, or the two containers' clocks disagree. |
| `tunnel-policy-divergent` | The sidecar reports enforcing a weaker policy than `CINOMNI_TUNNEL_LOSS_POLICY`. Both halves read the same variable in the shipped overlay, so this is a hand-edited or partially applied deployment. |
| `tunnel-device-divergent` | The sidecar reports a different interface than `CINOMNI_TUNNEL_DEVICE`. Same cause, same fix: one variable feeds both. |
| `tunnel-guard-removed` | The tunnel was taken out of the configuration while downloads were held, and the holds were released. Recorded so "why did these stop and start again" has an answer. |

Stopping is graceful: the application gets 60 seconds to finish in-flight work before it is killed.

```bash
docker compose down          # stop, keep the data
docker compose down -v       # stop and DELETE the database, the transcode scratch and the backups volume
                             # (with the default CINOMNI_BACKUP_DIR that is every backup you have: copy them out first)
```

---

## 11. Not supported

Deliberately, and matching the MVP scope in [ROADMAP.md](./ROADMAP.md):

- **No TLS in the image.** It serves plain HTTP on 8080. Put a reverse proxy in front for anything
  beyond loopback.
- **No reverse-proxy header trust by default.** Unless `CINOMNI_TRUSTED_PROXIES` names the proxy, the
  application ignores `X-Forwarded-For` and `X-Forwarded-Proto`, so behind a proxy it sees the
  proxy's address and its own scheme. Declaring a proxy means believing whatever that proxy writes in
  those headers, so declare only one that sets them itself (section 3, "Publishing beyond loopback").
- **No guaranteed decode acceleration.** VAAPI/NVENC/QSV/AMF (section 9, opt-in) always accelerate
  the *encode* half of a transcode once a backend passes its test. Decode is opportunistic: it only
  accelerates when the hardware test also decoded that session's own source codec on the same
  backend (only H.264 and HEVC are tested), which a driver package or an older GPU generation is not
  guaranteed to provide for every codec. When it does not, the source decodes in software and feeds
  an otherwise-accelerated encode, and the plan says so (`PlaybackPlan.DecodeAccelerated`) rather than
  leaving it to be inferred. Direct Play and Remux never decode or encode at all.
- **No Usenet repair or unpacking**, no multi-node or high availability, no Kubernetes, no native mobile or TV apps. A video-file NZB can be downloaded when `Downloads__Usenet__Host` is set; see docs/administration/downloads.md.
- **No supported Windows deployment.** Running the Host natively on Windows to reach a GPU is
  described in section 9 and is meant for playback only; it is outside the MVP, not verified in CI, and
  the torrent sidecar and the VPN overlay remain Linux-only.
- **One instance.** Migrations and recovery run at startup on the assumption of a single process.
  Do not scale the `cinomni` service.

---

## 12. Base images, tools and licences

Every base image is pinned by digest, so a rebuild always starts from the same bytes. **The layers built
on top are not pinned**: `apt-get install` and `pip install` take whatever the archives serve on the day,
so the package versions in the tables below are what one build on 2026-12-08 produced, not a guarantee
about yours. Read them as provenance, not as a lockfile. Pinning those layers (exact versions and
hashes) is open work.

The base images, verified by reading each one and not from memory: `aspnet` on 2026-12-10, `sdk` and
`node` on 2026-12-08, `postgres` and `debian` on 2026-12-09, the rest on 2026-07-29:

| Image | Digest | Provenance | Licence |
|---|---|---|---|
| `mcr.microsoft.com/dotnet/aspnet:10.0-resolute` | `sha256:f198eefd7be1ca040f297ebad00bd4b61537fb3e827971b0ae83e5be87bf99a6` | Microsoft Container Registry. .NET 10.0.16 runtime on **Ubuntu 26.04 LTS (resolute)**, not Debian. Provides the non-root `app` account, uid/gid 1654. Base of the runtime image and of the stage that checks the PostgreSQL repository's key. Moved from 24.04 for Dolby Vision (section 9, "HDR and Dolby Vision"). | .NET: MIT. Ubuntu base: the distribution's own package licences. |
| `mcr.microsoft.com/dotnet/sdk:10.0` | `sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd` | Microsoft Container Registry. .NET SDK 10.0.405 on Ubuntu 24.04 LTS. Build stage only; nothing from it ships. | MIT (.NET). |
| `node:22-bookworm-slim` | `sha256:be979e5523c76fa4d5ca4ebd3099078f220aa47ec39c48ad5b5df9314debd6eb` | Docker Official Image. Node.js 22.23.5. Build stage only. | Node.js: MIT. Debian base: the distribution's own package licences. |
| `postgres:16` | `sha256:ce81150802644ddfac1db4da9e63be6f2a3818aa6ee98a7a28838aeea65dc37a` | Docker Official Image. PostgreSQL 16.16 on Debian 13 (trixie). | PostgreSQL Licence (permissive, BSD-like). |
| `debian:bookworm-slim` | `sha256:e67eeead736ff7bbe258ef088bff683635c561b1fcfefad0806c1df4ab49ce0e` | Docker Official Image. Base of the torrent sidecar and indexer egress images. | The distribution's own package licences. |
| `ghcr.io/flaresolverr/flaresolverr:v3.4.5` | `sha256:4f4e5f759aa3a9a64305e99188ea1db1ec2944a5e7d290d2b089af5f2f6f48e4` | FlareSolverr upstream image, run unmodified on the isolated browser network. | MIT (FlareSolverr); bundled Chromium and packages retain their own licences. |
| `qmcgaw/gluetun:v3.41.2` | `sha256:280809bc6900ed06d6529ad246499103efb31fd80c6327cbfaf90de0b17c3a99` | Docker Hub, from [github.com/qdm12/gluetun](https://github.com/qdm12/gluetun). **Only used by the VPN overlay** (section 8); the default topology never pulls it. Unmodified and run as-is: it is a dependency the way libtorrent is a dependency, and no Cinomni code, configuration or wording is taken from it. Digest resolved from the registry on 2026-07-29 and verified to carry `linux/amd64`. | MIT (the image's own `org.opencontainers.image.licenses` label). It bundles OpenVPN and WireGuard tooling under their own licences, run as processes inside that image. |

Packages installed into the runtime layer, from the Ubuntu 26.04 archive except where a row says
otherwise, read off a build on 2026-12-10; the versions are what that day's archives served, and a
rebuild may get newer ones. The image's installed packages came to about 809 MB, against about 589 MB on
Ubuntu 24.04, and the runtime image to 1.40 GB against 1.07 GB (the `-hwaccel` image: 1.47 GB against
1.13 GB). `mesa-vulkan-drivers` is about 133 MB of that; the rest is FFmpeg 8 and the newer release:

| Package | Version | Why | Licence |
|---|---|---|---|
| `ffmpeg` | `7:8.0.1-3ubuntu2` (FFmpeg 8.0.1; `libplacebo360` `7.360.0-3`) | Provides both `ffmpeg` and `ffprobe`, which Playback and Import launch as child processes. Its `libplacebo` filter reads Dolby Vision colour. | This build reports `--enable-gpl --enable-libx264`, so the binaries are **GPL-2.0-or-later**; libplacebo is LGPL-2.1-or-later. Cinomni does not link against FFmpeg (it starts it as a separate process and passes an argument vector), so each component retains its own licence when shipped together. |
| `mesa-vulkan-drivers` | `26.2.4-1ubuntu1~26.04.1` (about 133 MB installed; `libvulkan1` `1.4.341.0-1` comes with `ffmpeg`) | Mesa's Vulkan drivers: llvmpipe, the CPU device every host has, and the Intel and AMD GPU drivers for a GPU passed to the container. libplacebo needs a Vulkan device to read Dolby Vision colour. | MIT/X11-style (the Mesa project's own licence); individual files carry others, listed in the package's copyright file. |
| `curl` | `8.18.0-1ubuntu2.8` | The only HTTP client in the runtime image; it exists so the container `HEALTHCHECK` has something to probe `/health/live` with. | curl licence (MIT/X-derivative). |
| `postgresql-client-16` | `16.16-1.pgdg26.04+1`, from **apt.postgresql.org** (`resolute-pgdg`), with Ubuntu's `libpq5` `18.7-0ubuntu0.26.04.1` and `postgresql-client-common` `290ubuntu1`; about 10 MB installed | `pg_dump`, `pg_restore` and `psql`. The scheduled backup runs inside this container, so an image without them is an installation that cannot copy its own database. The major version tracks the `postgres` image in `docker-compose.yml`: a restore needs client and server to match. Ubuntu 26.04 packages only PostgreSQL 18's client, so 16's comes from PostgreSQL's own repository. Its key is fetched in a separate build stage and refused unless it is a single primary key with fingerprint `B97B0AFCAA1A47F044F244A07FCC7D46ACCC4CF8`; apt trusts it for that repository alone (`signed-by`), at pin priority 100, so a package Ubuntu also carries is still Ubuntu's. A dump and restore of a scratch database against a PostgreSQL 16.14 server was checked from this image. | PostgreSQL Licence (permissive, BSD-like). |

Packages installed only into the `runtime-hwaccel` target (section 9's `docker-compose.hwaccel.yml`,
never the base `runtime` layer), read off a build on 2026-12-10 on Ubuntu 26.04. Section 9's Arc A380
run was on the Ubuntu 24.04 build of these packages and has not been repeated on these. The base image
already carries `libva2` `2.23.0-1ubuntu1` and `libvpl2` `1:2.16.0-1` (the oneVPL dispatcher) as
dependencies of `ffmpeg`:

| Package | Version | Why | Licence |
|---|---|---|---|
| `mesa-va-drivers` | `26.2.4-1ubuntu1~26.04.1` (now a transitional package; the drivers themselves are in `mesa-libgallium`, which `ffmpeg` already pulls in) | The open VAAPI backend for AMD GPUs (`radeonsi`). | MIT/X11-style (the Mesa project's own licence); individual files carry others, listed in the package's copyright file. |
| `intel-media-va-driver-non-free` | `26.1.2+ds1-1` | Intel's iHD VAAPI driver for Broadwell (2014) and newer; QSV runs on top of it. Ubuntu's `multiverse` component; "non-free" names its redistribution terms, not a licence Cinomni's own code takes on. | Expat (MIT), per the package's copyright file; its bundled test framework is BSD-3-Clause. Read that file before redistributing a built image. |
| `libmfx-gen1.2` | `26.1.2-1` (about 8.5 MB installed, no further dependencies) | Intel's oneVPL GPU runtime, which ffmpeg's `h264_qsv` and `hevc_qsv` open through `libvpl2` for Tiger Lake and newer, Arc included. Without it every QSV session fails with `MFX_ERR_UNSUPPORTED`. | MIT, per the package's copyright file. |

NVENC needs no package here at all: the base `runtime` target's `ffmpeg` already carries `h264_nvenc`
(only the BSD-licensed, header-only `ffnvcodec-headers` were needed to compile it in), and
[nvidia-container-toolkit](https://github.com/NVIDIA/nvidia-container-toolkit) (Apache-2.0, installed
and configured on the **host**, never pulled into any Cinomni image) injects the proprietary driver
libraries into the container at start. `docker-compose.nvidia.yml` documents the prerequisite; there is
nothing here to pin because nothing here is Cinomni's to build.

The sidecar image additionally installs `python3`, `python3-libtorrent`, `python3-pip`,
`python3-venv` and `ca-certificates` from Debian, plus `grpcio`, `grpcio-tools` and `protobuf` from
PyPI. None of those are version-constrained either, and the PyPI ones are the weakest link in the chain:
each image build fetches whatever the index currently offers, into the process that holds your download
directory. libtorrent is BSD-3-Clause and is linked as a third-party dependency, never as a source of
Cinomni code.

**Redistribution.** The project publishes these images on GitHub Container Registry, which makes it a
distributor of the binaries they package: Cinomni under AGPL-3.0-or-later, an FFmpeg build under
GPL-2.0-or-later, and the Debian, Ubuntu and upstream packages each base image carries, each under its
own terms. Every published image names its exact source revision in its OCI labels
(`org.opencontainers.image.source` and `.revision`), and the release it belongs to is tagged at that
revision. If you push an image of your own to a registry, you become a distributor of it too, and the
corresponding source and licence notices are yours to provide. Running a build privately does not
trigger a redistribution obligation.
If you run a **modified** Cinomni build for users over a network, AGPL section 13 also requires a
prominent offer of that build's corresponding source to those users. The app shows a source link on
sign-in, playback and normal pages; set `CINOMNI_SOURCE_URL` to the modified source when building.

### Refreshing a pin

A digest pin means a rebuild never silently changes base image, and also that security updates do not
arrive on their own. Refresh deliberately:

```bash
docker pull --platform linux/amd64 mcr.microsoft.com/dotnet/aspnet:10.0-resolute
docker image inspect mcr.microsoft.com/dotnet/aspnet:10.0-resolute --format '{{index .RepoDigests 0}}'
```

Dependabot proposes new digests every week for the application image's three bases and for the Debian
base of the sidecars. `postgres` in `docker-compose.yml` is moved by hand. Either way, put the new digest
in place, rebuild, and update the table above; the `app-image` job in
`.github/workflows/image.yml` prints the versions in the image it built. Note the codename and the
package versions from the image you actually pulled; this table was written that way and must stay
that way.
