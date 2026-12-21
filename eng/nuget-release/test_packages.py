"""Offline tests for NuGet publish visibility. No requests or real delays."""
import io
import unittest
import urllib.error
from unittest.mock import patch

import packages


class PublicVisibility(unittest.TestCase):
    def setUp(self):
        self.now = 0

        def sleep(seconds):
            self.now += seconds

        for name, effect in (("sleep", sleep), ("monotonic", lambda: self.now)):
            mock = patch.object(packages.time, name, side_effect=effect)
            mock.start()
            self.addCleanup(mock.stop)
        request = patch.object(packages.urllib.request, "urlopen")
        self.request = request.start()
        self.addCleanup(request.stop)

    def http(self, code):
        return urllib.error.HTTPError("fixture", code, "", {}, None)

    def wait(self):
        return packages.wait_for_public("Example.Cli", "1.2.3", budget=65)

    def test_waits_for_exact_version_without_downloading_again(self):
        self.request.side_effect = [
            self.http(404), io.BytesIO(b"package"), self.http(404),
            io.BytesIO(b'{"versions":["1.2.30"]}'), io.BytesIO(b'{"versions":["1.2.3"]}')]
        self.assertEqual(self.wait().read(), b"package")
        self.assertEqual(self.now, 30)
        urls = [call.args[0] for call in self.request.call_args_list]
        self.assertEqual(sum(u.endswith(".nupkg") for u in urls), 2)
        self.assertTrue(urls[-1].endswith("/example.cli/index.json"))

    def test_retries_temporary_failures_when_index_already_ready(self):
        self.request.side_effect = [
            self.http(503), TimeoutError(), io.BytesIO(b"package"),
            self.http(429), io.BytesIO(b'{"versions":["1.2.3"]}')]
        self.assertEqual(self.wait().read(), b"package")
        self.assertEqual(self.now, 30)

    def test_missing_package_has_one_bounded_deadline(self):
        self.request.side_effect = self.http(404)
        with self.assertRaisesRegex(TimeoutError, "package unavailable"):
            self.wait()
        self.assertEqual(self.now, 65)

    def test_missing_index_shares_the_package_deadline(self):
        self.request.side_effect = [self.http(404), io.BytesIO(b"package")] + [self.http(404)] * 6
        with self.assertRaisesRegex(TimeoutError, "version index unavailable"):
            self.wait()
        self.assertEqual(self.now, 65)

    def test_invalid_index_and_forbidden_fail_immediately(self):
        self.request.side_effect = [io.BytesIO(b"package"), io.BytesIO(b'{"versions":"1.2.3"}')]
        with self.assertRaises(ValueError):
            self.wait()
        self.request.side_effect = self.http(403)
        with self.assertRaises(urllib.error.HTTPError):
            self.wait()
        self.assertEqual(self.now, 0)

    def test_preflight_still_reads_once(self):
        self.request.side_effect = self.http(404)
        self.assertIsNone(packages.public_copy("Example.Cli", "1.2.3"))
        self.request.assert_called_once()
