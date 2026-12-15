"""Offline contract checks for Actions workflows. Requires PyYAML."""
import unittest
from pathlib import Path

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
