"""The drill's conversation with Cinomni's own API. Standard library only.

    drill_api.py arrange          first-run admin, the swarm's Torznab feed as an indexer, one film per
                                  release, an interactive search and a manual grab of each; then waits
                                  until every download is transferring
    drill_api.py snapshot         tunnel status, every download with its last history lines, and the
                                  latest notifications, as one JSON document
    drill_api.py try-resume       asks to resume every download and prints each answer verbatim
    drill_api.py wait KEY VALUE [SECONDS]
                                  polls until a condition holds (see `wait` below)

Reads CINOMNI_URL and the admin credentials from the environment drill.sh exports.
"""

import json
import os
import sys
import time
import urllib.error
import urllib.request

BASE = os.environ.get("CINOMNI_URL", "http://127.0.0.1:18980").rstrip("/")
USER = os.environ.get("DRILL_ADMIN_USER", "drill-admin")
PASSWORD = os.environ.get("DRILL_ADMIN_PASSWORD", "")
FEED = os.environ.get("DRILL_FEED_URL", "http://11.70.0.10:6969/torznab/api")
FILMS = [f for f in os.environ.get("DRILL_FILMS", "Drill Film Alpha;Drill Film Bravo").split(";") if f]
YEAR = int(os.environ.get("DRILL_YEAR", "2026"))
TOKEN_FILE = os.environ.get("DRILL_TOKEN_FILE", "")


def call(method, path, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(BASE + path, data=data, method=method)
    request.add_header("Accept", "application/json")
    if data is not None:
        request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=120) as response:
            raw = response.read()
            return response.status, (json.loads(raw) if raw else None)
    except urllib.error.HTTPError as error:
        raw = error.read()
        try:
            return error.code, json.loads(raw) if raw else None
        except ValueError:
            return error.code, raw.decode(errors="replace")


def token():
    if TOKEN_FILE and os.path.exists(TOKEN_FILE):
        with open(TOKEN_FILE, encoding="utf-8") as stream:
            cached = stream.read().strip()
        if cached and call("GET", "/api/identity/me", token=cached)[0] == 200:
            return cached
    status, body = call("GET", "/api/identity/setup-required")
    if status == 200 and body.get("setupRequired"):
        status, body = call("POST", "/api/identity/setup", {"username": USER, "password": PASSWORD})
        if status != 200:
            sys.exit(f"setup failed: {status} {body}")
    status, body = call("POST", "/api/identity/login", {"username": USER, "password": PASSWORD})
    if status != 200 or not body.get("token"):
        sys.exit(f"login failed: {status} {body}")
    if TOKEN_FILE:
        with open(TOKEN_FILE, "w", encoding="utf-8") as stream:
            stream.write(body["token"])
    return body["token"]


def downloads(auth):
    status, body = call("GET", "/api/downloads/", token=auth)
    if status != 200:
        sys.exit(f"downloads failed: {status} {body}")
    return body


def find_work(auth, title):
    _, page = call("GET", "/api/catalog/works", token=auth)
    works = page if isinstance(page, list) else (page or {}).get("items", [])
    return next((w for w in works if w.get("title") == title), None)


def grab_films():
    """Adds the swarm's feed as an indexer and one film per release, then searches for and grabs each."""
    auth = token()
    status, indexers = call("GET", "/api/discovery/indexers", token=auth)
    if not any(i.get("baseUrl") == FEED for i in (indexers or [])):
        status, body = call(
            "POST",
            "/api/discovery/indexers",
            {"name": "vpn-drill swarm", "protocol": "Torznab", "baseUrl": FEED, "priority": 25},
            token=auth,
        )
        print(f"indexer: {status} {body}")

    existing = {d["name"] for d in downloads(auth)}
    for film in FILMS:
        # Looked up first: the catalog accepts a second work with the same title and year when neither
        # carries a provider id, and a rerun must not plant a duplicate that searches on its own.
        work = find_work(auth, film)
        if work is None:
            status, body = call("POST", "/api/catalog/works", {"title": film, "year": YEAR}, token=auth)
            if status not in (200, 201):
                sys.exit(f"{film}: not added ({status} {body})")
            work = find_work(auth, film)
        if work is None:
            sys.exit(f"{film}: added but not found in the catalog")
        # Monitoring creates the target when WorkAdded reaches it, a moment after the work exists.
        for _ in range(30):
            status, target = call("GET", f"/api/monitoring/works/{work['id']}/target", token=auth)
            if status == 200:
                break
            time.sleep(2)
        else:
            sys.exit(f"{film}: no target ({status} {target})")
        status, search = call("POST", f"/api/decision/targets/{target['id']}/search", token=auth)
        if status != 200:
            sys.exit(f"{film}: search failed ({status} {search})")
        wanted = ".".join(film.split())
        candidate = next((c for c in search["candidates"] if c["releaseTitle"].startswith(wanted)), None)
        if candidate is None:
            sys.exit(f"{film}: the feed returned no matching release: {search}")
        print(f"{film}: {candidate['releaseTitle']} verdict={candidate['verdict']}")
        if any(name.startswith(wanted) for name in existing):
            print(f"{film}: already downloading")
            continue
        status, body = call("POST", f"/api/decision/evaluations/{candidate['evaluationId']}/grab", token=auth)
        print(f"{film}: grab {status}")


def arrange():
    grab_films()
    wait("transferring", str(len(FILMS)), 600)


def snapshot():
    auth = token()
    _, tunnel = call("GET", "/api/downloads/tunnel", token=auth)
    tasks = []
    for task in downloads(auth):
        _, detail = call("GET", f"/api/downloads/{task['id']}", token=auth)
        history = (detail or {}).get("history", [])
        tasks.append({**task, "history": history[-6:]})
    _, notes = call("GET", "/api/notifications/?limit=8", token=auth)
    print(json.dumps({"at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "tunnel": tunnel,
                      "downloads": tasks, "notifications": notes}, indent=2, default=str))


def try_resume():
    auth = token()
    for task in downloads(auth):
        status, body = call("POST", f"/api/downloads/{task['id']}/resume", token=auth)
        print(json.dumps({"download": task["name"], "status": status, "body": body}))


def wait(key, value, seconds=300):
    """Polls every 5 s until the condition holds; exits 1 when it never does.

    transferring N   N downloads are Downloading with bytes arriving
    held N           the tunnel surface reports N held tasks and every download is network-held
    released         no download is network-held
    verified true|false
    configured true|false
    """
    auth = token()
    deadline = time.time() + int(seconds)
    while True:
        _, tunnel = call("GET", "/api/downloads/tunnel", token=auth)
        tasks = downloads(auth)
        if key == "transferring":
            ok = sum(1 for t in tasks if t["state"] == "Downloading" and t["downloadRate"] > 0) >= int(value)
        elif key == "held":
            ok = tunnel.get("heldTaskCount") == int(value) and tasks and all(t["networkHeld"] for t in tasks)
        elif key == "released":
            ok = tasks and not any(t["networkHeld"] for t in tasks)
        elif key in ("verified", "configured"):
            ok = str(tunnel.get(key)).lower() == value.lower()
        else:
            sys.exit(f"unknown condition {key}")
        if ok:
            print(f"{key} {value}: reached at {time.strftime('%H:%M:%S')}")
            return
        if time.time() > deadline:
            print(f"{key} {value}: NOT reached in {seconds}s; tunnel={tunnel}")
            print(json.dumps(tasks, indent=2))
            sys.exit(1)
        time.sleep(5)


if __name__ == "__main__":
    command = sys.argv[1] if len(sys.argv) > 1 else ""
    if command == "arrange":
        arrange()
    elif command == "snapshot":
        snapshot()
    elif command == "try-resume":
        try_resume()
    elif command == "wait" and len(sys.argv) >= 4:
        wait(*sys.argv[2:5])
    else:
        sys.exit(__doc__)
