"""The recovery drill's snapshot and comparison, against an installation played by this file. Standard library only.

    python3 tests/scripts/recovery_drill_tests.py

A drill that repairs what it is about to compare reports a loss as "the same". So the pretend installation accepts
every write the drill could send and records it: a snapshot that writes would both be caught writing and bring back
what the test took away. What is expected is spelled out here and not taken from the drill.
"""

import contextlib
import copy
import io
import json
import os
import sys
import tempfile
import unittest
from unittest import mock

PASSWORD, SESSION = "sentinel-password", "sentinel-session"
FEED, LIMIT = "http://sentinel.example/torznab", "sentinel-limit"
SENTINELS = (PASSWORD, SESSION, FEED, LIMIT, "sentinel-body")
WORK = tempfile.TemporaryDirectory()
os.environ.update(DRILL_ADMIN_USER="drill-admin", DRILL_ADMIN_PASSWORD=PASSWORD, CINOMNI_URL="http://127.0.0.1:1",
                  DRILL_EVIDENCE=os.path.join(WORK.name, "evidence"), DRILL_TOKEN_FILE=os.path.join(WORK.name, "session"))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "scripts", "recovery-drill"))
import recovery_drill as drill  # noqa: E402  (its settings come from the environment above)

STATE = {
    "/api/identity/users": [
        {"id": "u1", "username": "drill-admin", "role": "Administrator", "isDisabled": False, "createdAt": "x"},
        {"id": "u2", "username": "drill-member", "role": "Member", "isDisabled": False, "createdAt": "x"}],
    "/api/catalog/works": [
        {"id": "w1", "title": "Film One", "year": 2026, "kind": "Movie"}, {"id": "w2", "title": "Film Two", "year": None, "kind": "Movie"}],
    "/api/library/assets/": [
        {"id": "a1", "workId": "w1", "state": "Available", "unitIds": []}, {"id": "a2", "workId": "w2", "state": "Available", "unitIds": []}],
    "/api/playback/in-progress": [{"assetId": "a1", "positionTicks": 300_000_000, "played": False, "title": "x"}],
    "/api/downloads/": [
        {"id": "d1", "infoHash": "h1", "name": "One", "state": "Downloading", "progress": 0.40},
        {"id": "d2", "infoHash": "h2", "name": "Two", "state": "Seeding", "progress": 1.0}],
    "/api/discovery/indexers": [{"id": "i1", "name": "swarm", "baseUrl": FEED, "priority": 25}],
    "/api/operations/settings": [
        {"key": "requests.defaultOpenRequestLimit", "value": LIMIT, "source": "database"},
        {"key": "library.root", "value": "/data/library", "source": "environment"}],
}
PROGRESS, SETTINGS, DOWNLOADS = "/api/playback/in-progress", "/api/operations/settings", "/api/downloads/"
BUILD = "/api/system/info"


class Installation:
    """Answers like the API and does what it is told, so a write is both recorded and effective."""

    def __init__(self, state=None):
        self.state = copy.deepcopy(STATE if state is None else state)
        self.has_administrator, self.requests, self.answers = True, [], {}
        self.build = "0.1.0-alpha.5+aaaa"

    def call(self, method, path, body=None, token=None):
        self.requests.append((method, path))
        route = path.split("?")[0]
        if (method, route) in self.answers:
            answer = self.answers[method, route]
            if isinstance(answer, Exception):
                raise answer
            return answer
        if method == "GET":
            return self.read(route, token)
        return self.write(route, body)

    def read(self, route, token):
        if route == "/api/identity/setup-required":
            return 200, {"setupRequired": not self.has_administrator}
        if token != SESSION or not self.has_administrator:
            return 401, {"error": "unauthorized", "message": "sentinel-body"}
        if route == BUILD:
            return 200, {"version": "0.1.0", "informationalVersion": self.build}
        return (200, {"id": "u1"}) if route == "/api/identity/me" else (200, copy.deepcopy(self.state[route]))

    def write(self, route, body):
        if route == "/api/identity/setup":
            self.has_administrator = True
        elif route == "/api/identity/login":
            return 200, {"token": SESSION}
        elif route == "/api/playback/sessions":
            return 201, {"sessionId": "s1", "method": "DirectPlay"}
        elif route.endswith("/progress"):
            self.state[PROGRESS] = [{"assetId": "a1", "positionTicks": body["positionTicks"], "played": False}]
        elif route.startswith(SETTINGS + "/"):
            self.state[SETTINGS].append({"key": route.rsplit("/", 1)[1], "value": body["value"], "source": "database"})
        return 200, None

    @property
    def writes(self):
        return [request for request in self.requests if request[0] != "GET"]


class DrillTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.mkdtemp(dir=WORK.name)
        drill.EVIDENCE = os.path.join(self.folder, "evidence")
        drill.RESULTS.clear()
        with open(os.environ["DRILL_TOKEN_FILE"], "w", encoding="utf-8") as stream:
            stream.write(SESSION)
        self.installation = Installation()

    def path(self, name):
        return os.path.join(self.folder, name)

    def run_drill(self, command, *args):
        """(exit code, everything printed) of one command, each a new process as far as its results go."""
        drill.RESULTS.clear()
        drill.api.call = self.installation.call
        printed, code = io.StringIO(), 0
        with contextlib.redirect_stdout(printed), contextlib.redirect_stderr(printed):
            try:
                drill.COMMANDS[command](*args)
            except SystemExit as leaving:
                code = leaving.code or 0
        said = printed.getvalue() + (code if isinstance(code, str) else "")
        return (1 if isinstance(code, str) else code), said

    def written(self):
        """Everything the drill left on the disk."""
        texts = []
        for folder, _, names in os.walk(self.folder):
            for name in names:
                with open(os.path.join(folder, name), encoding="utf-8") as stream:
                    texts.append(stream.read())
        return "\n".join(texts)

    def snapshot(self, name, at):
        with mock.patch.object(drill, "now", return_value=at):
            self.assertEqual(0, self.run_drill("snapshot", self.path(name))[0])

    def after(self, change, *expected):
        """Baseline, then `change`, then a second snapshot and the comparison. Neither snapshot may write."""
        self.snapshot("before.json", "2026-01-01T10:00:00Z")
        change(self.installation.state)
        left = copy.deepcopy(self.installation.state)
        self.snapshot("after.json", "2026-01-01T11:00:00Z")
        read = len(self.installation.requests)
        code, said = self.run_drill("compare", self.path("before.json"), self.path("after.json"), *expected)
        self.assertEqual(read, len(self.installation.requests), "comparing contacted the installation")
        self.assertEqual([], self.installation.writes)
        self.assertEqual(left, self.installation.state)
        for sentinel in SENTINELS:
            self.assertNotIn(sentinel, said + self.written())
        return code, [line for line in said.splitlines() if line.startswith("FAIL")]


class ComparisonTests(DrillTests):
    def test_an_unchanged_installation_passes(self):
        code, failed = self.after(lambda state: None)
        self.assertEqual((0, []), (code, failed))

    def assert_caught(self, change, *categories):
        code, failed = self.after(change)
        self.assertEqual(1, code)
        self.assertEqual(sorted(f"FAIL  {category} are the same" for category in categories),
                         sorted(line.split("  (")[0] for line in failed))

    def test_lost_progress_is_caught(self):
        self.assert_caught(lambda state: state[PROGRESS].clear(), "progress")

    def test_a_lost_setting_is_caught(self):
        self.assert_caught(lambda state: state[SETTINGS].pop(0), "settings")

    def test_losing_progress_and_the_setting_together_is_caught(self):
        def lose(state):
            state[PROGRESS].clear()
            state[SETTINGS].pop(0)
        self.assert_caught(lose, "progress", "settings")

    def test_a_value_that_changed_with_the_same_number_of_rows_is_caught(self):
        changes = {
            "settings": lambda state: state[SETTINGS][0].update(value="6"),
            "progress": lambda state: state[PROGRESS][0].update(positionTicks=1),
            "users": lambda state: state["/api/identity/users"][1].update(role="Administrator"),
            "assets": lambda state: state["/api/library/assets/"][0].update(workId="w2"),
            "works": lambda state: state["/api/catalog/works"][0].update(year=2025),
            "indexers": lambda state: state["/api/discovery/indexers"][0].update(baseUrl="http://other.example/"),
            "finished downloads": lambda state: state["/api/downloads/"][1].update(infoHash="h9"),
            "transfer progress": lambda state: state["/api/downloads/"][0].update(progress=0.05),
        }
        for category, change in changes.items():
            with self.subTest(category):
                self.setUp()
                self.assert_caught(change, category)

    def test_a_finished_download_that_was_closed_is_a_failure(self):
        self.assert_caught(lambda state: state["/api/downloads/"].pop(1), "finished downloads")

    def test_a_transfer_that_went_on_is_not_a_difference(self):
        self.assertEqual((0, []), self.after(lambda state: state["/api/downloads/"][0].update(progress=0.7)))

    def test_a_transfer_that_fell_back_further_than_a_checkpoint_is_caught(self):
        self.assertEqual((0, []), self.after(lambda state: state[DOWNLOADS][0].update(progress=0.31)))
        self.setUp()
        self.assert_caught(lambda state: state[DOWNLOADS][0].update(progress=0.29), "transfer progress")

    def test_a_transfer_that_is_gone_is_caught(self):
        self.assert_caught(lambda state: state[DOWNLOADS].pop(0), "downloads in flight", "transfer progress")

    def test_a_download_that_nobody_asked_for_is_caught(self):
        self.assert_caught(lambda state: state[DOWNLOADS].append(
            {"id": "d3", "infoHash": "h3", "name": "Three", "state": "Queued", "progress": 0}), "downloads in flight")
        self.setUp()
        self.assert_caught(lambda state: state[DOWNLOADS].append(
            {"id": "d3", "infoHash": "h3", "name": "Three", "state": "Seeding", "progress": 1}), "finished downloads")

    def test_two_rows_of_the_same_thing_are_caught(self):
        self.assert_caught(lambda state: state["/api/identity/users"].append(dict(state["/api/identity/users"][0])), "users")

    def test_one_reading_compared_with_itself_proves_nothing(self):
        self.snapshot("before.json", "2026-01-01T10:00:00Z")
        code, said = self.run_drill("compare", self.path("before.json"), self.path("before.json"))
        self.assertEqual(1, code)
        self.assertIn("FAIL  these are two different readings", said)

    def test_it_says_which_builds_were_compared_and_refuses_another_than_the_expected(self):
        for build, passes in (("0.1.0-alpha.6+bbbb", True), ("0.1.0-alpha.6", True), ("0.1.0-alpha.5+aaaa", False), ("0.1.0-alpha.60", False)):
            with self.subTest(build):
                self.setUp()
                change = lambda state: setattr(self.installation, "build", build)  # noqa: E731
                code, failed = self.after(change, "0.1.0-alpha.6")
                self.assertEqual(0 if passes else 1, code)
                self.assertEqual([] if passes else [f"FAIL  the second one is of 0.1.0-alpha.6  ({build})"], failed)

    def test_a_baseline_with_nothing_to_compare_fails(self):
        self.installation.state[PROGRESS].clear()
        code, failed = self.after(lambda state: None)
        self.assertEqual((1, ["FAIL  progress were there to compare"]), (code, failed))

    def test_a_file_that_is_not_a_snapshot_is_refused(self):
        self.run_drill("snapshot", self.path("before.json"))
        for text in ("", "[]", '{"format": 2, "categories": {}}', '{"progress": []}',
                     '{"format": 3, "takenAt": "x", "build": "y", "categories": {}}', '{"format": 3, "categories": {"users": []}}'):
            with self.subTest(text):
                with open(self.path("after.json"), "w", encoding="utf-8") as stream:
                    stream.write(text)
                self.assertEqual(1, self.run_drill("compare", self.path("before.json"), self.path("after.json"))[0])

    def test_a_category_missing_from_one_snapshot_fails(self):
        self.run_drill("snapshot", self.path("before.json"))
        with open(self.path("before.json"), encoding="utf-8") as stream:
            document = json.load(stream)
        document["takenAt"] = "2026-01-01T11:00:00Z"
        del document["categories"]["settings"]
        with open(self.path("after.json"), "w", encoding="utf-8") as stream:
            json.dump(document, stream)
        self.assertEqual(1, self.run_drill("compare", self.path("before.json"), self.path("after.json"))[0])


class SnapshotTests(DrillTests):
    def test_it_reads_once_and_saves_what_it_summarises(self):
        _, said = self.run_drill("snapshot", self.path("one.json"))
        reads = [path for _, path in self.installation.requests]
        self.assertEqual(sorted(set(reads)), sorted(reads))
        with open(self.path("one.json"), encoding="utf-8") as stream:
            saved = json.load(stream)["categories"]
        self.assertIn(str({name: len(rows) for name, rows in saved.items()}), said)

    def assert_refused(self, route, answer):
        self.installation.answers["GET", route] = answer
        code, said = self.run_drill("snapshot", self.path("refused.json"))
        self.assertEqual(1, code, f"{route} {answer}")
        self.assertFalse(os.path.exists(self.path("refused.json")))
        self.assertEqual([], self.installation.writes)
        self.assertNotIn("sentinel", said)

    def test_an_answer_that_is_not_the_documented_one_ends_the_run(self):
        answers = [(500, {"error": "x", "message": "sentinel-body"}), (401, None), (403, None), (404, None), (204, None), (200, None),
                   (200, {}), (200, {"items": []}), (200, "sentinel-body"), (200, ["sentinel-body"]), (200, [{}]),
                   ConnectionResetError("sentinel-body"), TimeoutError(), ValueError("sentinel-body")]
        for route in STATE:
            for answer in answers:
                with self.subTest(f"{route} {answer}"):
                    self.setUp()
                    self.assert_refused(route, answer)

    def test_a_build_that_does_not_say_what_it_is_ends_the_run(self):
        for answer in ((500, None), (200, None), (200, []), (200, {"informationalVersion": None}), (200, {"version": "0.1.0"})):
            with self.subTest(answer):
                self.setUp()
                self.assert_refused(BUILD, answer)

    def test_a_row_without_its_identity_ends_the_run(self):
        self.assert_refused("/api/identity/users", (200, [{"id": None, "username": "x", "role": "Member", "isDisabled": False}]))

    def test_a_full_page_of_progress_is_not_taken_for_all_of_it(self):
        rows = [{"assetId": f"a{n}", "positionTicks": 1, "played": False} for n in range(50)]
        self.assert_refused(PROGRESS, (200, rows))

    def test_a_missing_or_refused_session_ends_the_run_without_signing_in(self):
        for stored in (None, "expired"):
            with self.subTest(stored):
                self.setUp()
                os.remove(os.environ["DRILL_TOKEN_FILE"])
                if stored:
                    with open(os.environ["DRILL_TOKEN_FILE"], "w", encoding="utf-8") as stream:
                        stream.write(stored)
                self.assertEqual(1, self.run_drill("snapshot", self.path("refused.json"))[0])
                self.assertEqual([], self.installation.writes)

    def test_an_installation_without_accounts_is_never_given_one(self):
        self.installation.has_administrator = False
        for command in (("snapshot", self.path("empty.json")), ("sign-in",), ("seed",)):
            with self.subTest(command[0]):
                self.assertEqual(1, self.run_drill(*command)[0])
                self.assertEqual([], self.installation.writes)
        self.assertFalse(self.installation.has_administrator)


class SeedTests(DrillTests):
    def setUp(self):
        super().setUp()
        self.installation.state[PROGRESS].clear()
        self.installation.state[SETTINGS].pop(0)

    def test_it_leaves_progress_and_a_setting_once(self):
        self.assertEqual(0, self.run_drill("seed")[0])
        self.assertEqual([("a1", 300_000_000)], [(p["assetId"], p["positionTicks"]) for p in self.installation.state[PROGRESS]])
        self.assertIn({"key": "requests.defaultOpenRequestLimit", "value": "5", "source": "database"}, self.installation.state[SETTINGS])
        written = len(self.installation.writes)
        self.assertEqual(1, self.run_drill("seed")[0])
        self.assertEqual(written, len(self.installation.writes))

    def test_a_step_that_fails_ends_it(self):
        steps = [("POST", "/api/playback/sessions"), ("POST", "/api/playback/sessions/s1/progress"),
                 ("POST", "/api/playback/sessions/s1/stop"), ("PUT", SETTINGS + "/requests.defaultOpenRequestLimit")]
        for step in steps:
            with self.subTest(step):
                self.setUp()
                self.installation.answers[step] = (409, {"error": "refused", "message": "sentinel-body"})
                code, said = self.run_drill("seed")
                self.assertEqual(1, code)
                self.assertNotIn("sentinel", said)

    def test_a_write_that_was_accepted_and_not_kept_fails(self):
        self.installation.answers["PUT", SETTINGS + "/requests.defaultOpenRequestLimit"] = (200, None)
        self.assertEqual(1, self.run_drill("seed")[0])


class CarriesOnTests(DrillTests):
    """The rows an upgrade left are the ones the old version wrote. What counts is that they move again."""

    def setUp(self):
        super().setUp()
        self.snapshot("before.json", "2026-01-01T10:00:00Z")
        # Read as they are, the stored rows look like a transfer under way and a film being seeded.
        self.tasks = {
            "d1": [{"state": "Downloading", "progress": 0.45, "downloadRate": 70_000}],
            "d2": [{"state": "Seeding", "progress": 1.0, "downloadRate": 0}]}
        self.history = {"d1": [], "d2": [{"trigger": "SeedingResumed", "occurredAt": "2026-01-01T09:00:00.5+00:00"}]}

    def carries_on(self, *only):
        def call(method, path, body=None, token=None):
            task = path.removeprefix(DOWNLOADS)
            if method == "GET" and task in self.tasks:
                readings = self.tasks[task]
                self.installation.requests.append((method, path))
                return 200, {"task": readings.pop(0) if len(readings) > 1 else readings[0], "history": self.history[task]}
            return Installation.call(self.installation, method, path, body, token)

        def until(probe, seconds, every=3):
            return next((found for found in (probe() for _ in range(5)) if found), None)

        self.installation.call = call
        with mock.patch.object(drill, "until", until):
            code, said = self.run_drill("carries-on", self.path("before.json"), *only)
        self.assertEqual([], self.installation.writes)
        return code, [line.split("  (")[0] for line in said.splitlines() if line.startswith("FAIL")]

    def moves_and_seeds(self):
        self.tasks["d1"].append({"state": "Downloading", "progress": 0.46, "downloadRate": 70_000})
        self.history["d2"].append({"trigger": "SeedingResumed", "occurredAt": "2026-01-01T11:00:00.5+00:00"})

    def test_rows_that_only_say_so_are_not_enough(self):
        self.assertEqual((1, ["FAIL  transfer 1 moves", "FAIL  finished download 1 seeds again"]), self.carries_on())

    def test_a_transfer_that_moves_and_a_film_that_seeds_again_pass(self):
        self.moves_and_seeds()
        self.assertEqual((0, []), self.carries_on())

    def test_a_transfer_that_finished_meanwhile_passes(self):
        self.moves_and_seeds()
        self.tasks["d1"][1] = {"state": "Seeding", "progress": 1.0, "downloadRate": 0}
        self.assertEqual((0, []), self.carries_on())

    def test_a_film_that_resumed_and_stopped_does_not_pass(self):
        self.moves_and_seeds()
        self.tasks["d2"][0]["state"] = "Completed"
        self.assertEqual((1, ["FAIL  finished download 1 seeds again"]), self.carries_on())

    def test_an_older_version_is_asked_about_its_transfers_only(self):
        self.tasks["d1"].append({"state": "Downloading", "progress": 0.46, "downloadRate": 70_000})
        self.assertEqual((0, []), self.carries_on("transfers"))

    def test_a_baseline_without_work_under_way_or_finished_proves_nothing(self):
        for closed in ("d1", "d2"):
            with self.subTest(closed):
                self.setUp()
                self.moves_and_seeds()
                self.installation.state[DOWNLOADS] = [row for row in self.installation.state[DOWNLOADS] if row["id"] != closed]
                self.snapshot("before.json", "2026-01-01T10:00:00Z")
                self.installation.requests.clear()
                self.assertEqual((1, ["FAIL  there was work to go on with"]), self.carries_on())

    def test_a_download_that_is_gone_does_not_pass(self):
        self.moves_and_seeds()
        del self.tasks["d1"]
        self.installation.answers["GET", DOWNLOADS + "d1"] = (404, None)
        self.assertEqual((1, ["FAIL  transfer 1 moves"]), self.carries_on())


class InterruptionTests(unittest.TestCase):
    """What the drill takes for a transfer that goes on after an interruption."""

    def goes_on(self, *progress):
        rows = [{"id": "d1", "name": "One", "state": "Downloading", "progress": p, "downloadRate": 70_000} for p in progress]

        def until(probe, seconds, every=3):
            return next((found for found in (probe() for _ in rows) if found), None)

        said = io.StringIO()
        with mock.patch.object(drill, "task", side_effect=rows), mock.patch.object(drill, "until", until), \
                mock.patch.object(drill, "RESULTS", []), mock.patch.object(drill.api, "token", return_value=SESSION), \
                mock.patch.object(drill.api, "downloads", return_value=rows[:1]), contextlib.redirect_stdout(said):
            drill.slow_goes_on({"id": "d1", "progress": 0.40}, "the test", listed=1)
            return drill.RESULTS[0]["passed"]

    def test_the_row_stored_before_the_interruption_is_not_progress(self):
        self.assertFalse(self.goes_on(0.40, 0.40, 0.40))

    def test_a_transfer_that_moves_has_gone_on(self):
        self.assertTrue(self.goes_on(0.40, 0.41))


if __name__ == "__main__":
    unittest.main(verbosity=1)
