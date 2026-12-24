"""What an upgrade or a restore must preserve: read from a running installation, and compared. Standard library only.

Reading never changes the installation. Everything goes through `Observer`, which can only send GET, uses a
session that already exists and never signs in, creates an account or fills in a value that is missing. An answer
that is not what the API documents ends the run, because a snapshot with a hole in it would compare as "the same"
with another that has the same hole.

A snapshot is evidence that gets kept, so it holds no address and no setting value, only a keyed fingerprint of each:
enough to see that one changed. The key is the drill's own administrator password, which is never written.
"""

import hashlib
import hmac
import json
import sys

FORMAT = 3
BUILD = "/api/system/info"
# The most the API returns in one answer. A full page may be hiding more, so it is refused, not trusted.
PROGRESS_LIMIT = 50
# How far back a transfer may fall when it goes on from its last checkpoint.
CHECKPOINT_LAG = 0.10
FINISHED = ("Completed", "Seeding")


class Unreadable(Exception):
    """The installation did not answer what it should have. The message never quotes the answer."""


def fingerprint(key, value):
    return hmac.new(key.encode(), json.dumps(value).encode(), hashlib.sha256).hexdigest()[:16]


class Observer:
    """Read-only access to one installation, with a session that something else opened."""

    def __init__(self, call, session, key):
        self._call, self._session, self._key = call, session, key

    def fingerprint(self, value):
        return fingerprint(self._key, value)

    def build(self):
        """The version and commit that answered, as the installation words them."""
        status, body = self._answer(BUILD)
        name = body.get("informationalVersion") if status == 200 and isinstance(body, dict) else None
        if not isinstance(name, str) or not name:
            raise Unreadable(f"{BUILD}: it does not say which build it is")
        return name

    def _answer(self, path):
        try:
            return self._call("GET", path, token=self._session)
        except (OSError, ValueError) as error:
            raise Unreadable(f"{path}: no usable answer ({type(error).__name__})") from None

    def rows(self, path, *fields):
        """The list at `path`, each row cut down to `fields`. Every field has to be there, even when it is null."""
        status, body = self._answer(path)
        if status != 200:
            raise Unreadable(f"{path}: answered {status}")
        if not isinstance(body, list) or not all(isinstance(row, dict) for row in body):
            raise Unreadable(f"{path}: the answer is not a list of rows")
        for field in fields:
            if any(field not in row for row in body):
                raise Unreadable(f"{path}: a row has no {field}")
        if any(row[fields[0]] is None for row in body):
            raise Unreadable(f"{path}: a row has no value for {fields[0]}")
        return sorted(({field: row[field] for field in fields} for row in body), key=lambda row: str(row[fields[0]]))


def read(observer):
    """One reading of the installation. The first field of every row is what identifies it."""
    progress = observer.rows(f"/api/playback/in-progress?limit={PROGRESS_LIMIT}", "assetId", "positionTicks", "played")
    if len(progress) >= PROGRESS_LIMIT:
        raise Unreadable(f"playback progress: {PROGRESS_LIMIT} rows or more, so some may be missing")
    listed = observer.rows("/api/downloads/", "id", "infoHash", "name", "state", "progress")
    # Two questions, because the older version of an upgrade may answer them differently: 0.1.0-alpha.5 and
    # earlier close a finished download when the sidecar is recreated.
    finished = [row for row in listed if row["state"] in FINISHED]
    moving = [row for row in listed if row["state"] not in FINISHED]
    return {
        "users": observer.rows("/api/identity/users", "id", "username", "role", "isDisabled"),
        "works": observer.rows("/api/catalog/works", "id", "title", "year", "kind"),
        "assets": observer.rows("/api/library/assets/", "id", "workId", "state", "unitIds"),
        "progress": progress,
        "downloads in flight": [_only(row, "id", "infoHash", "name") for row in moving],
        "finished downloads": [_only(row, "id", "infoHash", "name") for row in finished],
        "transfer progress": [_only(row, "id", "progress") for row in moving],
        "indexers": [{**row, "baseUrl": observer.fingerprint(row["baseUrl"])}
                     for row in observer.rows("/api/discovery/indexers", "id", "name", "baseUrl", "priority")],
        "settings": [{"key": row["key"], "value": observer.fingerprint(row["value"])}
                     for row in observer.rows("/api/operations/settings", "key", "value", "source")
                     if row["source"] == "database"],
    }


def _only(row, *fields):
    return {field: row[field] for field in fields}


def save(path, categories, taken_at, build):
    """`build` is what answered, in its own words: a comparison is worth nothing without knowing what was compared."""
    with open(path, "w", encoding="utf-8") as stream:
        json.dump({"format": FORMAT, "takenAt": taken_at, "build": build, "categories": categories}, stream, indent=2)


def load(path):
    """The whole snapshot: when it was taken, of which build, and its categories."""
    try:
        with open(path, encoding="utf-8") as stream:
            document = json.load(stream)
    except (OSError, ValueError) as error:
        sys.exit(f"{path}: not a snapshot ({type(error).__name__})")
    if (not isinstance(document, dict) or document.get("format") != FORMAT
            or not isinstance(document.get("takenAt"), str) or not isinstance(document.get("build"), str)
            or not isinstance(document.get("categories"), dict) or not document["categories"]):
        sys.exit(f"{path}: not a snapshot of this version of the drill; take it again")
    return document


def differences(first, second, expected=None):
    """[(category, passed, detail)] for two snapshots. Only the files are read; no installation is contacted. The
    detail counts what differs and names the fields, never their values. `expected` is how the build of the second
    one has to begin."""
    results = [("these are two different readings", first["takenAt"] != second["takenAt"],
                f"{first['takenAt']} of {first['build']}, {second['takenAt']} of {second['build']}")]
    if expected:
        results.append((f"the second one is of {expected}", second["build"].split("+")[0] == expected or second["build"] == expected,
                        second["build"]))
    return results + _differences(first["categories"], second["categories"])


def _differences(before, after):
    if set(before) != set(after):
        return [("both snapshots hold the same categories", False, ", ".join(sorted(set(before) ^ set(after))))]
    results = []
    for category, rows in before.items():
        passed, detail = _compare(category, rows, after[category])
        results.append((f"{category} are the same", passed, detail))
        results.append((f"{category} were there to compare", len(rows) > 0, ""))
    return results


def _compare(category, before, after):
    first, second = _by_id(before), _by_id(after)
    if len(first) != len(before) or len(second) != len(after):
        return False, "two rows have the same identity"
    if category == "transfer progress":
        lost = [i for i in first if i not in second or second[i]["progress"] < first[i]["progress"] - CHECKPOINT_LAG]
        return not lost, f"{len(first)} kept what they had" if not lost else f"{len(lost)} of {len(first)} fell back or are gone"
    missing, added = first.keys() - second.keys(), second.keys() - first.keys()
    changed = [i for i in first.keys() & second.keys() if first[i] != second[i]]
    if not (missing or added or changed):
        return True, f"{len(before)} kept"
    fields = sorted({field for i in changed for field in first[i] if first[i][field] != second[i].get(field)})
    return False, (f"{len(missing)} missing, {len(added)} added, {len(changed)} changed"
                   + (f" in {', '.join(fields)}" if fields else ""))


def _by_id(rows):
    return {str(next(iter(row.values()))): row for row in rows}
