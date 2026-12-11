"""Check release artifacts without executing package contents (Python standard library)."""
import argparse
import hashlib
import io
import json
import os
import pathlib
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile


def require(condition, message):
    if not condition:
        raise ValueError(message)


def contents(archive):
    # NuGet adds a repository signature. Compare all other package entries.
    return {entry.filename: hashlib.sha256(archive.read(entry)).digest()
            for entry in archive.infolist() if entry.filename != ".signature.p7s"}


def public_copy(package_id, version):
    stem = f"{package_id.lower()}/{version.lower()}/{package_id.lower()}.{version.lower()}"
    try:
        with urllib.request.urlopen(f"https://api.nuget.org/v3-flatcontainer/{stem}.nupkg", timeout=45) as r:
            return io.BytesIO(r.read())
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["validate", "preflight", "public"])
    args = parser.parse_args()
    version = os.environ["VERSION"]
    ids = os.environ["PACKAGE_IDS"].split()
    output = pathlib.Path(os.environ["OUTPUT"])
    expected = {f"{i}.{version}.nupkg" for i in ids}
    require({p.name for p in output.glob("*.nupkg")} == expected, "Unexpected package set")
    to_push = []
    for package_id in ids:
        path = output / f"{package_id}.{version}.nupkg"
        with zipfile.ZipFile(path) as z:
            names = z.namelist()
            require(len(names) == len(set(names)), "Duplicate zip paths")
            manifest, = (n for n in names if n.endswith(".nuspec") and "/" not in n)
            meta = ET.fromstring(z.read(manifest)).find("{*}metadata")
            require(meta.findtext("{*}id") == package_id and meta.findtext("{*}version") == version,
                    f"Unexpected identity for {path.name}")
            tfm = os.environ["FRAMEWORK"]
            if package_id in ("CleanOldNuget", "Unlimotion.Cli"):
                require(any(t.get("name") == "DotnetTool" for t in meta.findall(".//{*}packageType"))
                        and f"tools/{tfm}/any/DotnetToolSettings.xml" in names, "Invalid dotnet tool")
            else:
                require(any(n.startswith(f"lib/{tfm}/") and n.endswith(".dll") for n in names),
                        f"Missing assemblies for {tfm}")
            deps = {d.get("id").lower(): d.get("version") for d in meta.findall(".//{*}dependency")}
            for other in ids:
                if other.lower() in deps:
                    require(deps[other.lower()] in (version, f"[{version}]"), "Inconsistent package reference")
            if package_id == "Topshelf.Squirrel.Windows":
                require("lib/net46/Topshelf.Squirrel.Windows.dll" in names and deps == {
                    "deltacompressiondotnet": "1.1.0", "mono.cecil": "0.9.6.4", "splat": "2.0.0",
                    "squirrel.windows": "1.5.0", "topshelf": "4.0.3"}, "Legacy package contract changed")
            if args.mode != "validate":
                for attempt in range(18 if args.mode == "public" else 1):
                    remote = public_copy(package_id, version)
                    if remote is not None:
                        with zipfile.ZipFile(remote) as signed:
                            require(contents(z) == contents(signed), f"Conflicting public copy of {path.name}")
                        break
                    if args.mode == "public" and attempt < 17:
                        time.sleep(10)
                if remote is None:
                    require(args.mode == "preflight", f"Missing public package {path.name}")
                    to_push.append(path.name)
            print(f"{args.mode}: {package_id} {version} ({tfm})")
    if args.mode == "preflight":
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as out:
            print("files=" + json.dumps(to_push, separators=(",", ":")), file=out)


if __name__ == "__main__":
    main()
