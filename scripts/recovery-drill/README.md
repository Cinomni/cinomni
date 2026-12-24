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

Start from the older version: check out its tag, copy this directory and `../vpn-drill` into it, build
and run `arrange` there. Then:

```bash
python3 $drill snapshot before.json    # also leaves progress on a film and changes a setting
python3 $drill backup                  # prints the timestamp
```

Switch to the new version (same project, `.env` and volumes), build, `up -d` again, and:

```bash
python3 $drill snapshot after.json  && python3 $drill compare before.json after.json
$DRILL_COMPOSE restart cinomni      # a second start must change nothing
python3 $drill snapshot second.json && python3 $drill compare before.json second.json
```

To prove the way back, give the older version a clean database, never the upgraded one: `down`, remove
the project's `cinomni-pgdata` volume, switch back to the older tag and its images, start only
`postgres`, and `PGPASSWORD=… python3 $drill restore <timestamp>`. Then take a snapshot and compare it
with `before.json`.

Each command writes its results to `$DRILL_EVIDENCE/<command>.json` and exits 1 when a check fails.
`$DRILL_COMPOSE down -v` removes the containers, networks and volumes; the data directory is yours to
delete.
