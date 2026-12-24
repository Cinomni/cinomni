"""Interrupts a real Cinomni stack in the middle of its work and checks what is left. Standard library only.

    recovery_drill.py arrange            first-run admin, a member, the local swarm as an indexer, three films
    recovery_drill.py interruptions      recreates the sidecar, deletes a finished download's file, kills the
                                         application and restarts the database, with a transfer in flight
    recovery_drill.py finish             lets the last transfer complete, kills the application as it does, and
                                         checks that every film was imported once
    recovery_drill.py seed               leaves progress on a film and changes a setting, once, before the baseline
    recovery_drill.py sign-in            a new session for the account that exists, when the stored one has expired
    recovery_drill.py snapshot FILE      reads what an upgrade or a restore must preserve; changes nothing
    recovery_drill.py compare A B [VERSION]
                                         fails when two snapshots differ, or when B is not of VERSION; reads the
                                         two files and nothing else
    recovery_drill.py carries-on A [transfers]
                                         waits until what snapshot A had under way moves again and, unless it is
                                         told `transfers`, until what was finished seeds again; changes nothing
    recovery_drill.py backup             takes and verifies a backup; prints its timestamp
    recovery_drill.py restore STAMP      the documented restore, into the recreated database

It talks to the stack through its own API and through Compose. Environment:

    DRILL_COMPOSE         the Compose command that reaches the stack, overlay included
    CINOMNI_URL           where the application answers
    DRILL_ADMIN_USER, DRILL_ADMIN_PASSWORD
    DRILL_TOKEN_FILE      keeps the drill's session between commands; put it outside the evidence directory
    DRILL_EVIDENCE        a directory for the results (default: ./evidence)
    PGPASSWORD            the database password, for `restore` only

See README.md in this directory.
"""

import json
import os
import re
import shlex
import subprocess
import sys
import time

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "vpn-drill"))
os.environ.setdefault("DRILL_FILMS", "Drill Film Alpha;Drill Film Bravo;Drill Film Charlie")
import drill_api as api  # noqa: E402  (the path and the film list have to be set first)
import observation  # noqa: E402

COMPOSE = shlex.split(os.environ.get("DRILL_COMPOSE", ""))
EVIDENCE = os.environ.get("DRILL_EVIDENCE", "evidence")
SLOW, KEPT, DELETED = "Drill.Film.Alpha", "Drill.Film.Bravo", "Drill.Film.Charlie"
SEEDED_SETTING, SEEDED_VALUE = "requests.defaultOpenRequestLimit", "5"
SEEDED_POSITION, SEEDED_DURATION = 300_000_000, 900_000_000
RESULTS = []


def now():
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


def check(name, passed, detail=""):
    RESULTS.append({"at": now(), "check": name, "passed": bool(passed), "detail": detail})
    print(f"{'PASS' if passed else 'FAIL'}  {name}" + (f"  ({detail})" if detail else ""), flush=True)


def finish_run(name):
    os.makedirs(EVIDENCE, exist_ok=True)
    with open(os.path.join(EVIDENCE, f"{name}.json"), "w", encoding="utf-8") as stream:
        json.dump(RESULTS, stream, indent=2)
    failed = [r["check"] for r in RESULTS if not r["passed"]]
    print(f"{name}: {len(RESULTS) - len(failed)} passed, {len(failed)} failed")
    sys.exit(1 if failed else 0)


def compose(*args, check_exit=True, env=None):
    if not COMPOSE:
        sys.exit("set DRILL_COMPOSE")
    done = subprocess.run(
        COMPOSE + list(args), stdin=subprocess.DEVNULL, capture_output=True, text=True, env={**os.environ, **(env or {})}
    )
    if check_exit and done.returncode != 0:
        sys.exit(f"compose {' '.join(args)} failed:\n{done.stdout}\n{done.stderr}")
    return done.stdout


def until(probe, seconds, every=3):
    """The first truthy value the probe returns, or None. An application on its way back up is not an error."""
    deadline = time.time() + seconds
    while time.time() < deadline:
        try:
            value = probe()
            if value:
                return value
        except (OSError, SystemExit):
            pass
        time.sleep(every)
    return None


def ready():
    return api.call("GET", "/health")[0] == 200


def task(name):
    return next((t for t in api.downloads(api.token()) if t["name"].startswith(name)), None)


def history(task_id):
    return (api.call("GET", f"/api/downloads/{task_id}", token=api.token())[1] or {}).get("history", [])


def triggers(task_id):
    return [entry["trigger"] for entry in history(task_id)]


def uploaded(name):
    """Bytes of a film the swarm has sent out since its seeder started: what a second fetch would add to."""
    peers = json.loads(compose("exec", "-T", "drill-seeder", "cat", "/swarm/peers.json"))
    return next(t["totalUpload"] for t in peers["torrents"] if t["title"].startswith(name))


def settled(name):
    """The same, once the seeder has published it twice without a change. It does so every ten seconds, and a
    count taken in the middle of the first fetch made that one fetch look like two."""
    count, since = uploaded(name), time.time()
    while time.time() - since < 25:
        time.sleep(5)
        latest = uploaded(name)
        if latest != count:
            count, since = latest, time.time()
    return count


def announces(info_hash):
    lines = compose("exec", "-T", "drill-services", "cat", "/swarm/announces.jsonl").splitlines()
    return [a for a in map(json.loads, lines) if a["infoHash"] == info_hash]


def staged(name):
    return [f for f in compose("exec", "-T", "cinomni", "find", "/data/downloads", "-type", "f").split("\n") if name in f]


def library_files():
    return [f for f in compose("exec", "-T", "cinomni", "find", "/data/library", "-name", "*.mkv").split("\n") if f]


def assets():
    return api.call("GET", "/api/library/assets/", token=api.token())[1] or []


def arrange():
    # The seeder publishes its releases once the films have been generated.
    seeded = until(lambda: "releases.json" in compose("exec", "-T", "drill-seeder", "ls", "/swarm"), 900)
    check("the swarm seeds the three films", seeded)
    api.grab_films()
    auth = api.token()
    users = api.call("GET", "/api/identity/users", token=auth)[1]
    if not any(u["username"] == "drill-member" for u in users):
        accepted(api.call("POST", "/api/identity/users",
                          {"username": "drill-member", "password": os.environ["DRILL_ADMIN_PASSWORD"], "role": "Member"},
                          token=auth), "the member was not created")
    check("three downloads exist, one per film", until(lambda: len(api.downloads(auth)) == 3, 120))
    check("the slow film is transferring", until(lambda: (task(SLOW) or {}).get("downloadRate", 0) > 0, 900))
    check("the two fast films were imported", until(lambda: len(assets()) == 2, 900), f"{len(assets())} assets")
    for name in (KEPT, DELETED):
        check(f"{name} is seeding", until(lambda: task(name)["state"] == "Seeding", 120), str(task(name)))
    finish_run("arrange")


def slow_goes_on(before, what, listed=3):
    """The slow transfer carries on from its checkpoint: same task, never back to the start, and no other
    download appears. A closed download is no longer listed, so there are fewer once one has been closed."""
    lowest = [1.0]

    def moving():
        current = task(SLOW)
        if current and current["state"] in ("Downloading", "Completed", "Seeding"):
            lowest[0] = min(lowest[0], current["progress"])
        # More than before, and not only as much: the last row stored before the interruption still says it is
        # moving, and would pass here with nothing transferring at all.
        return current if current and current["downloadRate"] > 0 and current["progress"] > before["progress"] else None

    after = until(moving, 900)
    check(f"after {what}, the transfer in flight goes on", after, f"{before['progress']:.3f} -> {after and round(after['progress'], 3)}")
    check(f"after {what}, it is the same task", after and after["id"] == before["id"])
    check(f"after {what}, it did not start again", lowest[0] >= before["progress"] - 0.10, f"lowest progress seen {lowest[0]:.3f}")
    names = [t["name"] for t in api.downloads(api.token())]
    check(f"after {what}, no other download appeared", len(names) == listed, str(names))


def interruptions():
    kept, deleted = task(KEPT), task(DELETED)

    sent = settled(KEPT)
    before, marker = task(SLOW), now()
    compose("rm", "-sf", "torrent-sidecar")
    compose("up", "-d", "--no-deps", "torrent-sidecar")
    check("after recreating the sidecar, the finished download seeds again",
          until(lambda: "SeedingResumed" in triggers(kept["id"]) and task(KEPT)["state"] == "Seeding", 600), str(triggers(kept["id"])[-3:]))
    slow_goes_on(before, "recreating the sidecar")
    said = until(lambda: [a for a in announces(kept["infoHash"]) if a["at"] > marker and a["event"] != "stopped"], 400)
    check("it announces itself complete", said and said[-1]["left"] == "0", str(said and said[-1]))
    check("nothing of it was fetched again", settled(KEPT) == sent, f"{sent} bytes before and {uploaded(KEPT)} after")

    sent = settled(DELETED)
    before, files = task(SLOW), staged(DELETED)
    check("the finished download has its file in staging", len(files) == 1, str(files))
    compose("exec", "-T", "cinomni", "rm", *files)
    compose("rm", "-sf", "torrent-sidecar")
    compose("up", "-d", "--no-deps", "torrent-sidecar")
    closed = until(lambda: next((h for h in history(deleted["id"]) if h["trigger"] == "SeedingLost"), None), 600)
    check("a finished download whose file is gone is closed, saying why", closed and closed.get("note"), str(closed and closed.get("note")))
    slow_goes_on(before, "deleting a finished file", listed=2)
    check("the deleted file was not fetched again", settled(DELETED) == sent and not staged(DELETED))
    check("the film it belonged to is still in the library", len(assets()) == 2 and len(library_files()) == 2)

    before = task(SLOW)
    compose("kill", "cinomni")
    compose("up", "-d", "--no-deps", "cinomni")
    check("the application comes back after being killed", until(ready, 300))
    slow_goes_on(before, "killing the application", listed=2)

    before = task(SLOW)
    compose("restart", "postgres")
    check("the application answers after the database restarts", until(ready, 300))
    slow_goes_on(before, "restarting the database", listed=2)
    finish_run("interruptions")


def finish():
    compose("up", "-d", "--no-deps", "drill-seeder", env={"DRILL_UPLOAD_KIBPS": "20000"})
    done = until(lambda: task(SLOW)["state"] in ("Completed", "Seeding"), 1200, every=0.5)
    compose("kill", "cinomni")
    check("the last transfer completed, and the application was killed as it did", done)
    compose("up", "-d", "--no-deps", "cinomni")
    check("the application comes back", until(ready, 300))
    check("the last film is in the library", until(lambda: len(assets()) == 3, 600), f"{len(assets())} assets")
    time.sleep(30)
    auth = api.token()
    works = {a["workId"] for a in assets()}
    check("each film has exactly one file", len(assets()) == 3 and len(works) == 3 and len(library_files()) == 3, str(library_files()))
    names = [t["name"] for t in api.downloads(auth)]
    check("nothing was searched for and downloaded twice", len(names) == len(set(names)) and len(names) <= 3, str(names))
    failed = api.call("GET", "/api/operations/commands/failed", token=auth)[1]
    count = len(failed if isinstance(failed, list) else (failed or {}).get("items", []))
    check("no background command failed for good", count == 0, str(count))
    finish_run("finish")


def accepted(answer, refusal):
    """The body of an answer that says yes. A step of the preparation that failed must not pass unnoticed."""
    status, body = answer
    if status not in (200, 201, 204):
        api.refused(refusal, status, body)
    return body


def watch(auth, asset):
    """Leaves half a minute of progress on a film, the way the player reports it."""
    capability = {"containers": ["mkv", "matroska", "mp4"], "videoCodecs": ["h264"], "audioCodecs": ["aac"],
                  "subtitleFormats": ["vtt"], "supportsHls": True}
    ticket = accepted(api.call("POST", "/api/playback/sessions", {"assetId": asset, "capability": capability}, token=auth),
                      "playback refused")
    session = f"/api/playback/sessions/{ticket['sessionId']}"
    accepted(api.call("POST", f"{session}/progress",
                      {"positionTicks": SEEDED_POSITION, "durationTicks": SEEDED_DURATION, "isPaused": True}, token=auth),
             "the progress was not accepted")
    accepted(api.call("POST", f"{session}/stop", token=auth), "the session was not closed")
    return ticket["method"]


def reading(session, look=observation.read):
    """One reading of the installation, or the end of the run when any part of it cannot be read."""
    try:
        return look(observation.Observer(api.call, session, api.PASSWORD))
    except observation.Unreadable as error:
        sys.exit(f"the installation could not be read: {error}")


def seed():
    """The state the comparison needs and `arrange` does not leave: progress on a film and a changed setting. It
    runs once, before the baseline and the backup, and refuses an installation that already has either: seeding
    again later would put back exactly what an upgrade had lost."""
    auth = api.token()
    before = reading(auth)
    if before["progress"] or any(s["key"] == SEEDED_SETTING for s in before["settings"]):
        sys.exit("already seeded: seed once, before the baseline")
    if not before["assets"]:
        sys.exit("no film in the library yet; run `arrange` first")
    film = before["assets"][0]["id"]
    print("watched", watch(auth, film))
    accepted(api.call("PUT", f"/api/operations/settings/{SEEDED_SETTING}", {"value": SEEDED_VALUE, "expectedVersion": 0}, token=auth),
             "the setting was not changed")

    after = reading(auth)
    kept = [(p["assetId"], p["positionTicks"]) for p in after["progress"]]
    check("the film keeps the progress left on it", kept == [(film, SEEDED_POSITION)], f"{len(kept)} rows")
    expected = {"key": SEEDED_SETTING, "value": observation.fingerprint(api.PASSWORD, SEEDED_VALUE)}
    check("the setting keeps its new value", expected in after["settings"], SEEDED_SETTING)
    finish_run("seed")


def snapshot(path):
    """Reads the installation once and saves that reading. Nothing here writes to it, the first time included."""
    session = api.stored_session()
    build, categories = reading(session, observation.Observer.build), reading(session)
    observation.save(path, categories, now(), build)
    print(build, {category: len(rows) for category, rows in categories.items()})


def compare(first, second, expected=None):
    for result in observation.differences(observation.load(first), observation.load(second), expected):
        check(*result)
    finish_run("compare-" + os.path.basename(second).removesuffix(".json"))


def carries_on(path, only=None):
    """After a switch or a restore: the work goes on, and is not only still written down. The rows of a comparison
    are the ones the previous version stored, and they stay as they were when the engine never takes them back."""
    if only not in (None, "transfers"):
        sys.exit("carries-on takes a snapshot and, at most, the word `transfers`")
    before, session = observation.load(path), api.stored_session()
    under_way = [row["id"] for row in before["categories"]["transfer progress"]]
    finished = [] if only else [row["id"] for row in before["categories"]["finished downloads"]]
    check("there was work to go on with", under_way and (only or finished), f"{len(under_way)} under way, {len(finished)} finished")

    def current(task_id):
        status, body = api.call("GET", f"/api/downloads/{task_id}", token=session)
        return {**body["task"], "history": body["history"]} if status == 200 else None

    def moves(task_id, start):
        found = current(task_id)
        return found and found["progress"] > start and (found["downloadRate"] > 0 or found["state"] in observation.FINISHED)

    def seeds_again(task_id):
        found = current(task_id)
        return found and found["state"] == "Seeding" and any(
            entry["trigger"] == "SeedingResumed" and entry["occurredAt"][:19] >= before["takenAt"][:19] for entry in found["history"])

    for number, task_id in enumerate(under_way, 1):
        # Against its own first reading here, not the snapshot: the version before went on for a while after it.
        start = (until(lambda: current(task_id), 300) or {}).get("progress", 1)
        check(f"transfer {number} moves", until(lambda: moves(task_id, start), 900), f"from {start:.3f}")
    for number, task_id in enumerate(finished, 1):
        check(f"finished download {number} seeds again", until(lambda: seeds_again(task_id), 600))
    finish_run("carries-on-" + os.path.basename(path).removesuffix(".json"))


def host_command(*args):
    return compose("exec", "-T", "cinomni", "dotnet", "Cinomni.Host.dll", *args)


def backup():
    stamp = re.search(r"Wrote cinomni-(\S+)\.dump", host_command("backup", "create")).group(1)
    host_command("backup", "verify", stamp)
    host_command("backup", "check", stamp)
    print(stamp)


def restore(stamp):
    # Works from a running installation and from a new, empty one where the application never started.
    if compose("ps", "-q", "cinomni"):
        host_command("backup", "check", stamp)
        compose("stop", "cinomni")
    else:
        compose("run", "--rm", "--no-deps", "-T", "cinomni", "backup", "check", stamp)
    print(compose(
        "run", "--rm", "--no-deps", "-T", "-e", "PGPASSWORD", "-e", "CINOMNI_HEALTH_URL=http://cinomni:8080/health",
        "--entrypoint", "/bin/sh", "cinomni", "-c",
        f"sh /app/scripts/cinomni-restore.sh --manifest /data/backups/cinomni-{stamp}.manifest.json "
        "--host postgres --port 5432 --username cinomni --database cinomni --recreate --checked --yes"))
    compose("up", "-d", "--no-deps", "cinomni")
    check("the application starts on the restored database", until(ready, 300))
    finish_run("restore")


COMMANDS = {"arrange": arrange, "interruptions": interruptions, "finish": finish, "seed": seed, "sign-in": api.sign_in,
            "snapshot": snapshot, "compare": compare, "carries-on": carries_on, "backup": backup, "restore": restore}

if __name__ == "__main__":
    if len(sys.argv) < 2 or sys.argv[1] not in COMMANDS:
        sys.exit(__doc__)
    if sys.argv[1] not in ("compare", "restore") and not until(ready, 300):
        sys.exit(f"nothing healthy answers at {api.BASE}")
    COMMANDS[sys.argv[1]](*sys.argv[2:])
