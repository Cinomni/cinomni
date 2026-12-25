# The recovery drill

Interrupts a real Cinomni stack in the middle of its work and checks what is left: a download in
flight, a finished one that is seeding, an import, a backup, an upgrade and a restore. It uses the
local tracker and seeder of the [VPN drill](../vpn-drill/README.md) and three generated films, so it
needs no subscription and no public swarm, and nothing leaves the machine except image pulls.

Never point it at an installation you use. It kills containers, deletes a staged file and replaces a
database. Give it a Compose project, a data directory and a port of its own.

You need Docker with Compose v2.24 or newer and Python 3.8 or newer.

## Prepare

An `.env` for the drill alone (`POSTGRES_PASSWORD`, `CINOMNI_SIDECAR_CONTROL_TOKEN`,
`CINOMNI_SECRET_KEY`, `CINOMNI_TORRENT_EGRESS=direct`, `CINOMNI_HTTP_PORT`, `CINOMNI_DATA_DIR`), and:

```bash
export DRILL_COMPOSE="docker compose -p cinomni-recovery --env-file /path/to/drill.env \
  -f docker-compose.yml -f docker-compose.build.yml -f scripts/recovery-drill/docker-compose.recovery.yml"
export CINOMNI_URL=http://127.0.0.1:18981
export DRILL_ADMIN_USER=drill-admin DRILL_ADMIN_PASSWORD="$(openssl rand -hex 16)"
export DRILL_TOKEN_FILE=/path/to/drill.session   # the drill's session; keep it out of the evidence
export DRILL_EVIDENCE=./evidence

$DRILL_COMPOSE build cinomni torrent-sidecar drill-services
$DRILL_COMPOSE up -d postgres torrent-sidecar cinomni drill-payload drill-services drill-seeder
```

`up` names its services so that FlareSolverr and its egress proxy, which take no part, are not started.
The data directory must hold `downloads` and `library`, owned by the account the containers run as.

## Interruptions

```bash
drill=scripts/recovery-drill/recovery_drill.py
python3 $drill arrange         # admin, member, indexer, three films; two finish and are imported, one stays in flight
python3 $drill interruptions   # recreate the sidecar; the same with a staged file gone; kill the app; restart the database
python3 $drill finish          # the last film completes, and the app is killed as it does
```

After each interruption the transfer in flight must go on from its checkpoint as the same task, a
finished download must seed again without fetching a byte, and one whose file is gone must be closed
with the reason and never fetched again. What the seeder sent is measured, not inferred. The slow film
takes about twenty minutes at its default rate, which is the time `interruptions` has.

## Upgrade and restore

Three things are kept apart, because a drill that mixes them can report a loss as "the same":

- **Preparing** (`arrange`, `seed`) writes, once, before the baseline. Every answer is checked, and `seed` refuses to
  run a second time: it would put back what an upgrade had lost.
- **Observing** (`snapshot`) only reads. It uses the session `arrange` left in `DRILL_TOKEN_FILE`, never signs in or
  creates an account, and ends without a file when an answer is not the documented one.
- **Comparing** (`compare`) reads two files and contacts nothing.

`python3 tests/scripts/recovery_drill_tests.py` proves the three against a pretend installation, without Docker. CI runs it.

Start from the older version, with its published images: take `docker-compose.yml` from its release, keep this
directory and `../vpn-drill` from the checkout, and leave `docker-compose.build.yml` out of `DRILL_COMPOSE`. The film
in flight has to stay in flight for as long as the whole drill takes: `export DRILL_UPLOAD_KIBPS="12;20000;20000"`
gives about two hours. Then `up -d` as above and:

```bash
python3 $drill arrange
python3 $drill seed                    # progress on a film and a changed setting
python3 $drill snapshot before.json
python3 $drill backup                  # creates, verifies and checks a set; prints its timestamp
```

Copy the set out of its volume, `$DRILL_COMPOSE cp cinomni:/data/backups/. ./sets/`, and keep a copy of the data
directory for the way back. Switch to the new version (same project, environment file and volumes), application
and sidecar together, and:

```bash
python3 $drill carries-on before.json  # the transfer moves again, what was finished seeds again
python3 $drill snapshot after.json  && python3 $drill compare before.json after.json 0.1.0-alpha.6
$DRILL_COMPOSE restart cinomni         # a second start must change nothing
python3 $drill carries-on before.json
python3 $drill snapshot second.json && python3 $drill compare before.json second.json 0.1.0-alpha.6
```

`compare` looks at what is written down, and a row the old version stored is still there when the new one cannot take
its download back. `carries-on` is what notices: it waits for each transfer to move past the first reading it takes
here, and for a resumption of each finished download that is newer than the baseline. The version at the end of
`compare` is the one the second snapshot has to be of; both builds are printed either way.

The way back is a **separate, empty** installation of the older version, never the older image on the upgraded
database: another project name, the copy of the data directory, the same `CINOMNI_SECRET_KEY`, and the copied set in
its backup volume. Start only `postgres` and the sidecar, then:

```bash
PGPASSWORD=… python3 $drill restore <timestamp>
python3 $drill carries-on before.json transfers
python3 $drill snapshot restored.json && python3 $drill compare before.json restored.json 0.1.0-alpha.5
```

`0.1.0-alpha.5` and earlier close a finished download whenever their sidecar is recreated, so `finished downloads`
fails here when that is the older version. It is a failure of the comparison and stays one. To tell it from a loss in
the restore, run the control: on an installation of the older version that was never upgraded, recreate only the
sidecar and compare.

The restored database remembers its earlier backups. With the copied set in the volume the next backup works; with an
empty volume it is refused as `backup.folder_not_recognized` until an administrator accepts the folder on the console.

Do the same once more with a backup the new version took of itself, restored with the new version. There `carries-on`
is run without `transfers`: that version does take its finished downloads back.

Each command writes its results to `$DRILL_EVIDENCE/<command>.json` and exits 1 when a check fails. Neither those files
nor the snapshots hold a password, a session, an address or the value of a setting: addresses and values are kept
as keyed fingerprints, so they can be compared and not read, and a difference is reported by category and field.
`$DRILL_COMPOSE down -v` removes the containers, networks and volumes; the data directory is yours to
delete.
