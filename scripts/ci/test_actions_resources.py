"""Offline contract checks for Actions workflows. Requires PyYAML."""
import io
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

import yaml


WORKFLOWS = Path(__file__).resolve().parents[2] / ".github" / "workflows"


def workflow(name):
    with (WORKFLOWS / name).open(encoding="utf-8-sig") as file:
        return yaml.load(file, Loader=yaml.BaseLoader)


def upload(file, job):
    steps = workflow(file)["jobs"][job]["steps"]
    step, = [s for s in steps if s.get("uses", "").startswith("actions/upload-artifact@")]
    return step["with"]


class ArtifactRetention(unittest.TestCase):
    def test_android_keeps_release_and_manual_tags_at_repository_default(self):
        apk = upload("android-packaging.yml", "android-build")
        self.assertEqual(apk["name"], "unlimotion-android-apk")
        self.assertEqual(apk["retention-days"],
                         "${{ github.event_name != 'release' && github.ref_type != 'tag' && 7 || 0 }}")

    def test_only_validation_packages_use_short_retention(self):
        packages = upload("publish-nuget.yml", "pack")
        self.assertEqual(packages["retention-days"], "${{ needs.plan.outputs.mode == 'validate' && 7 || 0 }}")
        pack = workflow("publish-nuget.yml")["jobs"]["pack"]
        self.assertEqual(pack["if"], "needs.plan.outputs.mode != 'verify'")
        self.assertEqual(pack["outputs"]["artifact"], "${{ steps.upload.outputs.artifact-id }}")


REPO = "Kibnet/Unlimotion"
REF = "refs/pull/332/merge"


def cache(key, ref=REF):
    return {"id": key, "key": "same-nuget-key", "ref": ref, "size_in_bytes": 100}


class CacheCleanup(unittest.TestCase):
    """Run the actual workflow body against a stateful, offline GitHub API."""

    def setUp(self):
        self.config = workflow("cleanup-pr-cache.yml")
        self.job = self.config["jobs"]["cleanup"]
        self.step, = self.job["steps"]
        self.caches = [cache(k) for k in range(1, 4)]
        for k in range(4, 8):
            self.caches += [cache(k, "refs/heads/main"), cache(k + 4, "refs/pull/333/merge")]
        self.deleted = []
        self.reads = 0
        self.reopen_after = None
        self.base = "main"
        self.status = {}
        self.keep = set()
        self.late = []
        self.change_page = lambda page, body: body
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.summary = Path(tmp.name) / "summary"

    def execute(self, number="332"):
        env = {"PR_NUMBER": number, "GH_TOKEN": "fixture", "GITHUB_STEP_SUMMARY": str(self.summary)}
        with patch.dict(os.environ, env, clear=True), patch("http.client.HTTPSConnection") as https:
            self.connection = https.return_value
            self.connection.request.side_effect = self.respond
            code = compile(self.step["run"], "cleanup-pr-cache.yml", "exec")
            exec(code, {})
            for call in https.call_args_list:
                self.assertEqual(call.args[0], "api.github.com")
        return self.summary.read_text(encoding="utf-8")

    def respond(self, method, url, headers):
        self.assertEqual(headers["Authorization"], "Bearer fixture")
        request = urlsplit(url)
        root = f"/repos/{REPO}/"
        self.assertTrue(request.path.startswith(root))
        path = request.path[len(root):]
        body, status = {}, 200
        if method == "GET" and path == "pulls/332":
            state = "open" if len(self.deleted) == self.reopen_after else "closed"
            body = {"number": 332, "state": state, "base": {"ref": self.base, "repo": {"full_name": REPO}}}
        elif method == "GET" and path == "actions/caches":
            query = parse_qs(request.query)
            self.assertEqual(query["ref"], [REF])
            self.reads += 1
            page = int(query["page"][0])
            size = int(query["per_page"][0])
            entries = [c for c in self.caches if c["ref"] == REF]
            body = self.change_page(page, {"total_count": len(entries),
                                           "actions_caches": entries[(page - 1) * size:page * size]})
        else:
            self.assertEqual(method, "DELETE")
            self.assertRegex(path, r"^actions/caches/[1-9][0-9]*$")
            key = int(path.split("/")[-1])
            self.deleted.append(key)
            status = self.status.get(key, 204)
            if status in (204, 404) and key not in self.keep:
                self.caches = [c for c in self.caches if c["id"] != key]
                self.caches.extend(self.late)
                self.late = []
        response = io.BytesIO(json.dumps(body).encode())
        response.status = status
        self.connection.getresponse.return_value = response

    def test_isolated_base_workflow(self):
        self.assertEqual(self.config["on"], {"pull_request_target": {"types": ["closed"], "branches": ["main"]}})
        self.assertEqual(self.config["permissions"], {})
        self.assertEqual(self.job["permissions"], {"actions": "write", "pull-requests": "read"})
        self.assertEqual(self.step["shell"], "python")
        self.assertNotIn("uses", self.step)
        self.assertNotIn("${{", self.step["run"])
        self.assertEqual(self.step["env"]["PR_NUMBER"], "${{ github.event.pull_request.number }}")

    def test_only_exact_ids_for_closed_pr_then_idempotent(self):
        self.assertIn("Confirmed removed: 3 (300 bytes)", self.execute())
        self.assertEqual(self.deleted, [1, 2, 3])
        self.assertEqual(len(self.caches), 8)
        self.assertIn("Confirmed removed: 0", self.execute())
        self.assertEqual(self.deleted, [1, 2, 3])

    def test_reads_all_pages_before_first_delete(self):
        self.caches = [cache(k) for k in range(1, 102)]
        self.execute()
        self.assertEqual(self.deleted, list(range(1, 102)))
        self.assertEqual(self.reads, 3)

    def test_incomplete_second_page_aborts_before_mutation(self):
        self.caches = [cache(k) for k in range(1, 102)]
        self.change_page = lambda page, body: body if page == 1 else {**body, "actions_caches": []}
        with self.assertRaisesRegex(RuntimeError, "Incomplete"):
            self.execute()
        self.assertFalse(self.deleted)

    def test_rejects_mixed_duplicate_or_malformed_records(self):
        for other in (cache(7, "refs/heads/main"), cache(1), cache(-1), cache("2")):
            self.change_page = lambda page, body: {"total_count": 2, "actions_caches": [cache(1), other]}
            with self.assertRaisesRegex(RuntimeError, "Unexpected cache"):
                self.execute()
            self.assertFalse(self.deleted)

    def test_wrong_pr_or_base(self):
        with self.assertRaises(ValueError):
            self.execute("332/../../main")
        self.base = "other"
        with self.assertRaisesRegex(RuntimeError, "identity"):
            self.execute()
        self.assertFalse(self.deleted)

    def test_stops_on_reopen_before_or_during_cleanup(self):
        self.reopen_after = 0
        self.assertIn("reopened", self.execute())
        self.assertFalse(self.deleted)
        self.reopen_after = 1
        self.assertIn("Cleanup stopped", self.execute())
        self.assertEqual(self.deleted, [1])

    def test_not_found_and_late_arrival_are_accounted_separately(self):
        self.status[1] = 404
        self.late = [cache(100)]
        result = self.execute()
        self.assertIn("Confirmed removed: 2 (200 bytes)", result)
        self.assertIn("Already absent: 1", result)
        self.assertIn("New IDs left untouched: 1", result)
        self.assertNotIn(100, self.deleted)

    def test_residual_id_fails_even_after_success_or_not_found(self):
        self.keep.add(1)
        for status in (204, 404):
            self.status[1] = status
            with self.assertRaisesRegex(RuntimeError, "still present"):
                self.execute()

    def test_api_failures_stop_after_partial_progress(self):
        for status in (403, 429, 500):
            self.caches = [cache(k) for k in range(1, 4)]
            self.deleted = []
            self.status[2] = status
            with self.assertRaisesRegex(RuntimeError, f"HTTP {status}"):
                self.execute()
            self.assertEqual(self.deleted, [1, 2])
            self.assertIn("Confirmed removed: 1", self.summary.read_text(encoding="utf-8"))
