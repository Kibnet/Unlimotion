import json, os, re, subprocess
from urllib.parse import quote

def fail(msg):
    raise SystemExit(msg)

def api(path):
    return json.loads(subprocess.check_output(["gh", "api", f"repos/{repo}/{path}"]))

event = json.load(open(os.environ["GITHUB_EVENT_PATH"], encoding="utf-8"))
repo = os.environ["GITHUB_REPOSITORY"]
branch = event["repository"]["default_branch"]
mode, tag = "validate", ""
release_id, prerelease = "", ""
version, sha = "0.0.0-ci." + os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_SHA"]
if os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch":
    mode = event["inputs"]["mode"]
    if mode not in ("validate", "verify") or os.environ["GITHUB_REF"] != "refs/heads/" + branch:
        fail("Manual runs require the default branch and a non-publishing mode")
elif os.environ["GITHUB_EVENT_NAME"] == "workflow_run":
    run = event["workflow_run"]
    marker = ".github/workflows/nuget-release.yml"
    if (run["event"] != "release" or run["conclusion"] != "success"
        or run["head_repository"]["id"] != event["repository"]["id"]
        or run["path"] != marker or run["workflow_id"] != api("actions/workflows/nuget-release.yml")["id"]
        or os.environ["GITHUB_REF"] != "refs/heads/" + branch):
        fail("Invalid release workflow run")
    tag, sha = run["head_branch"], run["head_sha"]
    # Also disallows shell metacharacters, leading zeroes, and non-canonical NuGet versions.
    numeric = r"(?:0|[1-9][0-9]*)"
    part = r"(?:0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)"
    match = re.fullmatch(r"v?(" + numeric + r"\." + numeric + r"\." + numeric
                         + r"(?:-" + part + r"(?:\." + part + r")*)?)", tag)
    if not match or not re.fullmatch(r"[a-f0-9]{40}", sha):
        fail("Unsupported release tag or SHA")
    version = match[1]
    release = api("releases/tags/" + quote(tag, safe=""))
    if release["draft"] or not release["published_at"] or release["prerelease"] != ("-" in version):
        fail("Release and version disagree")
    if os.environ["STABLE_V_ONLY"] == "true" and (not tag.startswith("v") or release["prerelease"]):
        fail("Only stable vX.Y.Z releases are eligible")
    if api("commits/" + quote("refs/tags/" + tag, safe=""))["sha"] != sha:
        fail("Release tag moved")
    if api("compare/" + sha + "..." + quote(branch, safe=""))["status"] not in ("ahead", "identical"):
        fail("Release commit is not on the default branch")
    if api(f"contents/{marker}?ref={sha}")["sha"] != api(f"contents/{marker}?ref=" + os.environ["GITHUB_SHA"])["sha"]:
        fail("Tag predates the accepted release trigger")
    release_id, prerelease = str(release["id"]), str(release["prerelease"]).lower()
    mode = "publish"
with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as out:
    for k, v in dict(mode=mode, version=version, sha=sha, tag=tag, release_id=release_id, prerelease=prerelease).items():
        print(f"{k}={v}", file=out)
