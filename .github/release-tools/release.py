"""Fail-closed release contracts; standard library only, no hosting writes."""
import argparse
import hashlib
import json
import re
import stat
import zipfile
from pathlib import Path, PurePosixPath

SHA_RE = r"[a-f0-9]{40}"
SHA256_RE = r"[a-f0-9]{64}"
APP_VERSION_RE = r"(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)"
RELEASE_VERSION_RE = rf"v{APP_VERSION_RE}(-rc\.[1-9]\d*)?"
FUNCTION_EXTENSIONS = (".js", ".mjs", ".cjs", ".ts")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha256(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def _validate_archive_path(filename):
    require(isinstance(filename, str) and filename != "", "Unsafe archive path")
    require("\\" not in filename and not filename.endswith("/"), "Unsafe archive path")
    p = PurePosixPath(filename)
    require(
        not p.is_absolute()
        and ".." not in p.parts
        and "." not in p.parts
        and p.as_posix() == filename
        and (not p.parts or ":" not in p.parts[0]),
        "Unsafe archive path",
    )


def _is_routable_function_path(arcname):
    parts = PurePosixPath(arcname).parts
    return (
        len(parts) >= 2
        and parts[0] == "functions"
        and arcname.endswith(FUNCTION_EXTENSIONS)
        and not any(part.startswith("_") for part in parts[1:])
    )


def _collect_files(directory, prefix=None):
    directory = Path(directory)
    require(directory.is_dir() and not directory.is_symlink(), f"Expected directory: {directory}")
    entries = list(directory.rglob("*"))
    require(not any(p.is_symlink() for p in entries), "Symlinks are forbidden")
    files = sorted(p for p in entries if p.is_file())
    collected = []
    for p in files:
        rel = p.relative_to(directory).as_posix()
        arcname = f"{prefix}/{rel}" if prefix else rel
        _validate_archive_path(arcname)
        collected.append((p, arcname))
    return collected


def package(site, output, commit, run_id, app_version, functions=None):
    site, output = Path(site), Path(output)
    require(re.fullmatch(SHA_RE, commit), "Expected full commit SHA")
    require(str(run_id).isdigit(), "Expected numeric CI run ID")
    require(re.fullmatch(APP_VERSION_RE, app_version), "Expected app MAJOR.MINOR.PATCH version")
    require(site.is_dir() and not site.is_symlink(), "Missing site directory")
    require((site / "index.html").is_file(), "Missing index.html")
    require((site / "_framework/blazor.webassembly.js").is_file(), "Missing Blazor runtime")

    if functions is None:
        site_files = _collect_files(site)
        manifest = {
            "schema": 1,
            "commit": commit,
            "run_id": str(run_id),
            "app_version": app_version,
            "files": {arcname: sha256(p) for p, arcname in site_files},
        }
        require("release-manifest.json" not in manifest["files"], "Reserved manifest filename")
        manifest_text = json.dumps(manifest, sort_keys=True, indent=2)
        output.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(output / "spellbook-site.zip", "w", zipfile.ZIP_DEFLATED) as archive:
            for p, arcname in site_files:
                archive.write(p, arcname)
            archive.writestr("release-manifest.json", manifest_text)
    else:
        functions = Path(functions)
        require(functions.is_dir() and not functions.is_symlink(), "Missing functions directory")
        site_resolved, functions_resolved = site.resolve(), functions.resolve()
        require(
            not functions_resolved.is_relative_to(site_resolved)
            and not site_resolved.is_relative_to(functions_resolved),
            "Site and functions directories must be separate",
        )
        site_files = _collect_files(site, prefix="site")
        function_files = _collect_files(functions, prefix="functions")
        require(len(function_files) > 0, "Pages Functions directory is empty")
        require(
            any(
                _is_routable_function_path(arcname) and p.stat().st_size > 0 and bool(p.read_bytes().strip())
                for p, arcname in function_files
            ),
            "Missing non-empty routable Pages Function handler",
        )
        site_digests = {arcname: sha256(p) for p, arcname in site_files}
        function_digests = {arcname: sha256(p) for p, arcname in function_files}
        require("site/release-manifest.json" not in site_digests, "Reserved manifest filename")
        require(
            not any(k == "site/_worker.js" or k.startswith("site/_worker.js/") for k in site_digests),
            "site/_worker.js conflicts with Pages Functions",
        )
        manifest = {
            "schema": 2,
            "commit": commit,
            "run_id": str(run_id),
            "app_version": app_version,
            "files": site_digests,
            "functions": function_digests,
        }
        manifest_text = json.dumps(manifest, sort_keys=True, indent=2)
        output.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(output / "spellbook-site.zip", "w", zipfile.ZIP_DEFLATED) as archive:
            for p, arcname in site_files:
                archive.write(p, arcname)
            for p, arcname in function_files:
                archive.write(p, arcname)
            archive.writestr("release-manifest.json", manifest_text)
            archive.writestr("site/release-manifest.json", manifest_text)

    digest = sha256(output / "spellbook-site.zip")
    (output / "SHA256SUMS").write_text(f"{digest}  spellbook-site.zip\n")


def verify(archive_path, expected_sha, expected_digest=None, destination=None, version=None, require_functions=False):
    require(isinstance(expected_sha, str) and re.fullmatch(SHA_RE, expected_sha), "Expected full commit SHA")
    if expected_digest:
        require(sha256(archive_path) == expected_digest.removeprefix("sha256:"), "Archive checksum mismatch")
    with zipfile.ZipFile(archive_path) as archive:
        names = archive.namelist()
        require(len(names) == len(set(names)), "Duplicate archive paths")
        require(len(names) < 10000 and sum(i.file_size for i in archive.infolist()) < 500_000_000,
                "Archive exceeds static site limits")
        for info in archive.infolist():
            _validate_archive_path(info.filename)
            require(stat.S_IFMT(info.external_attr >> 16) != stat.S_IFLNK, "Archive symlink")
        require("release-manifest.json" in names, "Missing release-manifest.json")
        manifest_raw = archive.read("release-manifest.json")
        manifest = json.loads(manifest_raw)
        require(isinstance(manifest, dict), "Invalid manifest")
        schema = manifest.get("schema")
        require(type(schema) is int and schema in {1, 2}, "Manifest commit/schema mismatch")
        if require_functions:
            require(schema == 2, "Release archive must include packaged Pages Functions (schema 2)")
        require(manifest.get("commit") == expected_sha, "Manifest commit/schema mismatch")
        require(str(manifest.get("run_id", "")).isdigit(), "Missing source CI run")
        require(isinstance(manifest.get("app_version"), str) and re.fullmatch(APP_VERSION_RE, manifest["app_version"]),
                "Missing app version")
        if version:
            require(re.fullmatch(RELEASE_VERSION_RE, version), "Invalid release version")
            require(version.removeprefix("v").split("-rc.")[0] == manifest["app_version"],
                    "Release tag must match compiled app version")

        files = manifest.get("files")
        require(
            isinstance(files, dict)
            and all(isinstance(k, str) and isinstance(v, str) and re.fullmatch(SHA256_RE, v) for k, v in files.items()),
            "Invalid manifest file digests",
        )

        if schema == 1:
            require("functions" not in manifest, "Unexpected functions in schema 1 manifest")
            require(set(names) == set(files) | {"release-manifest.json"}, "Untracked/missing files")
            require({"index.html", "_framework/blazor.webassembly.js"} <= set(files), "Missing app entry points")
            tracked = files
        else:
            functions = manifest.get("functions")
            require(
                isinstance(functions, dict)
                and len(functions) > 0
                and all(isinstance(k, str) and isinstance(v, str) and re.fullmatch(SHA256_RE, v) for k, v in functions.items()),
                "Missing or invalid Pages Functions manifest",
            )
            require(
                all(k.startswith("site/") and k != "site/release-manifest.json" for k in files),
                "Invalid static site path in manifest",
            )
            require(
                not any(k == "site/_worker.js" or k.startswith("site/_worker.js/") for k in files),
                "site/_worker.js conflicts with Pages Functions",
            )
            require(all(k.startswith("functions/") for k in functions), "Invalid Pages Functions path in manifest")
            require(
                any(_is_routable_function_path(k) for k in functions),
                "Missing non-empty routable Pages Function handler",
            )
            require(
                {"site/index.html", "site/_framework/blazor.webassembly.js"} <= set(files),
                "Missing app entry points",
            )
            require("site/release-manifest.json" in names, "Missing site/release-manifest.json")
            require(archive.read("site/release-manifest.json") == manifest_raw, "Site manifest copy mismatch")
            expected_names = set(files) | set(functions) | {"release-manifest.json", "site/release-manifest.json"}
            require(set(names) == expected_names, "Untracked/missing files")
            tracked = {**files, **functions}

        has_routable_function = False
        for name, digest in tracked.items():
            data = archive.read(name)
            require(hashlib.sha256(data).hexdigest() == digest, f"File checksum mismatch: {name}")
            if schema == 2 and _is_routable_function_path(name) and len(data) > 0 and bool(data.strip()):
                has_routable_function = True
        if schema == 2:
            require(has_routable_function, "Missing non-empty routable Pages Function handler")
        if destination:
            destination = Path(destination)
            require(not destination.exists(), "Extraction destination must be new")
            dest_resolved = destination.resolve()
            for name in names:
                target = (destination / name).resolve()
                require(target.is_relative_to(dest_resolved), "Unsafe extraction target")
            archive.extractall(destination)
    return manifest


def candidate(run, checks, version):
    require(re.fullmatch(r"v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-rc\.[1-9]\d*)?", version), "Use vMAJOR.MINOR.PATCH or -rc.N")
    require(run["name"] == "Build Spellbook" and run["path"] == ".github/workflows/build.yml", "Wrong build workflow")
    require(run["head_branch"] == "main" and run["event"] in {"push", "workflow_dispatch"}, "Candidate must be a real main build")
    require(run["head_repository"]["full_name"] == run["repository"]["full_name"], "Fork build is not a release source")
    require(run["status"] == "completed" and run["conclusion"] == "success", "Build/tests must pass")
    require(re.fullmatch(r"[a-f0-9]{40}", run["head_sha"]), "Missing commit SHA")
    # GitHub's aggregate can be skipped/absent while its dynamic security
    # workflow succeeds. Verify that workflow's actual analysis provenance;
    # Code Quality has similarly named jobs and must not substitute for it.
    security = [c for c in checks["check_runs"] if c["name"] == "CodeQL" and c["app"]["id"] == 57789]
    require(all(c["status"] == "completed" and c["conclusion"] in {"success", "skipped"} for c in security), "CodeQL summary is failing/pending")
    analysis = checks["security_run"]
    require(analysis["path"] == "dynamic/github-code-scanning/codeql" and
            analysis["head_branch"] == "main" and analysis["head_sha"] == run["head_sha"] and
            analysis["repository"]["full_name"] == run["repository"]["full_name"] and
            analysis["head_repository"]["full_name"] == run["repository"]["full_name"] and
            analysis["status"] == "completed" and analysis["conclusion"] == "success", "Trusted main security workflow must pass")
    jobs = checks["security_jobs"]["jobs"]
    required = {"Analyze (csharp)", "Analyze (javascript-typescript)", "Analyze (actions)"}
    require(required <= {j["name"] for j in jobs} and
            all(j["status"] == "completed" and j["conclusion"] == "success" for j in jobs),
            "All security language analyses must pass")
    return run["head_sha"]


def production_environment(environment, policies):
    approvals = [r for r in environment["protection_rules"] if r["type"] == "required_reviewers"]
    configured_reviewers = any(
        any(
            reviewer.get("type") in {"User", "Team"} and
            isinstance(reviewer.get("reviewer"), dict) and
            type(reviewer["reviewer"].get("id")) is int
            for reviewer in rule.get("reviewers", []))
        for rule in approvals
    )
    require(configured_reviewers, "Production requires at least one configured required reviewer")
    require(environment.get("deployment_branch_policy", {}).get("custom_branch_policies"), "Production must restrict deployment branches")
    require([(p["name"], p.get("type", "branch")) for p in policies["branch_policies"]] == [("main", "branch")], "Only main may deploy to production")


def hosting(project):
    require(project.get("success") is True, "Cannot verify Cloudflare project")
    project = project["result"]
    require(project["production_branch"] == "release-production", "Production branch must be release-production")
    require(project["source"]["config"]["production_deployments_enabled"] is False,
            "Disable Git production auto-deploy before promotion")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("package")
    for name in ("site", "output", "commit", "run_id", "app_version"):
        p.add_argument(name)
    p.add_argument("--functions")
    p = sub.add_parser("verify")
    p.add_argument("archive"); p.add_argument("commit")
    p.add_argument("--digest"); p.add_argument("--destination")
    p.add_argument("--version")
    p.add_argument("--require-functions", action="store_true")
    p = sub.add_parser("candidate")
    p.add_argument("run"); p.add_argument("checks"); p.add_argument("version")
    p = sub.add_parser("environment")
    p.add_argument("environment"); p.add_argument("policies")
    p = sub.add_parser("hosting"); p.add_argument("project")
    args = vars(parser.parse_args()); command = args.pop("command")
    if command == "package":
        package(**args)
    elif command == "verify":
        print(json.dumps(verify(
            args["archive"],
            args["commit"],
            args["digest"],
            args["destination"],
            args["version"],
            args["require_functions"],
        )))
    elif command == "candidate":
        print(candidate(json.loads(Path(args["run"]).read_text()), json.loads(Path(args["checks"]).read_text()), args["version"]))
    elif command == "environment":
        production_environment(json.loads(Path(args["environment"]).read_text()), json.loads(Path(args["policies"]).read_text()))
    else:
        hosting(json.loads(Path(args["project"]).read_text()))


if __name__ == "__main__":
    main()
