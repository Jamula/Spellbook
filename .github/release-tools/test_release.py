import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile
from pathlib import Path
from release import candidate, hosting, package, production_environment, sha256, verify

SHA = "a" * 40
RELEASE_SCRIPT = Path(__file__).resolve().with_name("release.py")


def _write_sample_site(site):
    (site / "_framework").mkdir(parents=True)
    (site / "index.html").write_text("old known-good UI")
    (site / "_framework/blazor.webassembly.js").write_text("runtime")


def _write_sample_functions(functions):
    for rel, body in (
        ("api/feedback.js", "export const onRequest = () => new Response('ok');\n"),
        ("api/feedback-media/[key].js", "export const onRequestGet = () => new Response('media');\n"),
        ("api/auth/config.js", "export const onRequestGet = () => Response.json({ enabled: false });\n"),
        ("api/decks/index.js", "export const onRequest = () => new Response('decks');\n"),
        ("api/decks/[id].js", "export const onRequest = () => new Response('deck');\n"),
        ("api/account/export.js", "export const onRequestGet = () => new Response('{}');\n"),
        ("api/account/data.js", "export const onRequestDelete = () => new Response('{}');\n"),
        ("api/deck-import.js", "export const onRequestGet = () => Response.json({ proxyEnabled: false });\n"),
        ("_lib/auth-boundary.js", "export const verifyToken = () => false;\n"),
    ):
        target = functions / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(body)


def _rewrite_zip(source_path, target_path, mutate=None, extra_entries=()):
    with zipfile.ZipFile(source_path) as source, zipfile.ZipFile(target_path, "w") as target:
        for info in source.infolist():
            payload = source.read(info.filename)
            if mutate:
                outcome = mutate(info, payload)
                if outcome is None:
                    continue
                info, payload = outcome
            target.writestr(info, payload)
        for name, payload in extra_entries:
            with warnings.catch_warnings():
                warnings.simplefilter("ignore", UserWarning)
                target.writestr(name, payload)


class ReleaseContracts(unittest.TestCase):
    def test_exact_artifact_survives_promotion_and_rollback_and_rejects_tampering(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp); site = root / "site"
            _write_sample_site(site)
            package(site, root / "release", SHA, 123, "0.1.0")
            archive = root / "release/spellbook-site.zip"; digest = sha256(archive)
            for operation in ("promotion", "rollback"):
                manifest = verify(archive, SHA, digest, root / operation, "v0.1.0-rc.1")
                self.assertEqual(1, manifest["schema"])
                self.assertEqual("123", manifest["run_id"])
                self.assertEqual("0.1.0", manifest["app_version"])
                self.assertEqual("old known-good UI", (root / operation / "index.html").read_text())
            # Schema 1 static-only archives stay readable for backward compatibility,
            # but are rejected when Pages Functions are required.
            with self.assertRaises(ValueError):
                verify(archive, SHA, digest, version="v0.1.0-rc.1", require_functions=True)
            with self.assertRaises(ValueError): verify(archive, "b" * 40)
            with self.assertRaises(ValueError): verify(archive, SHA, "0" * 64)
            with self.assertRaises(ValueError): verify(archive, SHA, version="v0.2.0")
            original = archive.read_bytes()
            for corruption in ("checksum", "symlink", "duplicate"):
                altered = root / f"{corruption}.zip"
                def mutate(info, payload, kind=corruption):
                    if info.filename == "index.html":
                        if kind == "checksum": payload = b"changed UI"
                        if kind == "symlink": info.external_attr = 0o120777 << 16
                    return info, payload
                extras = [("index.html", "duplicate")] if corruption == "duplicate" else ()
                _rewrite_zip(archive, altered, mutate=mutate, extra_entries=extras)
                with self.subTest(corruption=corruption), self.assertRaises(ValueError): verify(altered, SHA)
            self.assertEqual(original, archive.read_bytes())
            with zipfile.ZipFile(archive, "a") as z: z.writestr("../escape", "evil")
            with self.assertRaises(ValueError): verify(archive, SHA)
            self.assertFalse((root / "escape").exists())

    def test_schema2_packages_and_verifies_site_and_pages_functions(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            site = root / "wwwroot"
            functions = root / "functions"
            _write_sample_site(site)
            _write_sample_functions(functions)

            package(site, root / "release", SHA, 456, "0.1.0", functions=functions)
            archive = root / "release/spellbook-site.zip"
            digest = sha256(archive)

            for operation in ("promotion", "rollback"):
                dest = root / operation
                manifest = verify(archive, SHA, digest, dest, "v0.1.0-rc.2", require_functions=True)
                self.assertEqual(2, manifest["schema"])
                self.assertEqual("456", manifest["run_id"])
                self.assertEqual("0.1.0", manifest["app_version"])
                self.assertIn("site/index.html", manifest["files"])
                self.assertIn("functions/api/feedback.js", manifest["functions"])
                self.assertIn("functions/api/feedback-media/[key].js", manifest["functions"])
                self.assertIn("functions/api/auth/config.js", manifest["functions"])
                self.assertIn("functions/api/decks/index.js", manifest["functions"])
                self.assertIn("functions/api/decks/[id].js", manifest["functions"])
                self.assertIn("functions/api/account/export.js", manifest["functions"])
                self.assertIn("functions/api/account/data.js", manifest["functions"])
                self.assertIn("functions/api/deck-import.js", manifest["functions"])
                self.assertIn("functions/_lib/auth-boundary.js", manifest["functions"])
                # Static site and Pages Functions stay cleanly separated while
                # /release-manifest.json is served from site/ with identical bytes.
                self.assertEqual("old known-good UI", (dest / "site/index.html").read_text())
                self.assertFalse((dest / "site/functions").exists())
                self.assertEqual((dest / "release-manifest.json").read_bytes(), (dest / "site/release-manifest.json").read_bytes())
                self.assertEqual("export const verifyToken = () => false;\n", (dest / "functions/_lib/auth-boundary.js").read_text())

    def test_schema2_rejects_function_tampering_missing_files_and_path_traversal(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            site = root / "wwwroot"
            functions = root / "functions"
            _write_sample_site(site)
            _write_sample_functions(functions)
            package(site, root / "release", SHA, 789, "0.1.0", functions=functions)
            archive = root / "release/spellbook-site.zip"

            cases = {
                "modified-route": (lambda i, p: (i, b"tampered route") if i.filename == "functions/api/feedback.js" else (i, p), ()),
                "modified-helper": (lambda i, p: (i, b"tampered helper") if i.filename == "functions/_lib/auth-boundary.js" else (i, p), ()),
                "missing-function": (lambda i, p: None if i.filename == "functions/api/deck-import.js" else (i, p), ()),
                "extra-function": (None, [("functions/api/backdoor.js", "export const onRequest = () => {};")]),
                "symlink-function": (lambda i, p: (setattr(i, "external_attr", 0o120777 << 16) or i, p) if i.filename == "functions/api/auth/config.js" else (i, p), ()),
                "duplicate-function": (None, [("functions/api/feedback.js", "duplicate")]),
                "missing-site-manifest": (lambda i, p: None if i.filename == "site/release-manifest.json" else (i, p), ()),
                "diverged-site-manifest": (lambda i, p: (i, b'{"schema":2}') if i.filename == "site/release-manifest.json" else (i, p), ()),
                "boolean-schema": (lambda i, p: (i, json.dumps(json.loads(p) | {"schema": True}).encode()) if i.filename in {"release-manifest.json", "site/release-manifest.json"} else (i, p), ()),
            }
            for name, (mutate, extras) in cases.items():
                altered = root / f"{name}.zip"
                _rewrite_zip(archive, altered, mutate=mutate, extra_entries=extras)
                with self.subTest(case=name), self.assertRaises(ValueError):
                    verify(altered, SHA, require_functions=True)

            traversal_paths = (
                "../escape.js",
                "functions/../../escape.js",
                "functions/../site/index.html",
                "/etc/passwd",
                "C:evil.js",
                "functions\\evil.js",
                "./functions/api/evil.js",
            )
            for idx, bad_path in enumerate(traversal_paths):
                altered = root / f"traversal-{idx}.zip"
                _rewrite_zip(archive, altered, extra_entries=[(bad_path, "evil")])
                dest = root / f"extract-{idx}"
                with self.subTest(bad_path=bad_path), self.assertRaises(ValueError):
                    verify(altered, SHA, destination=dest, require_functions=True)
                self.assertFalse(dest.exists())
                self.assertFalse((root / "escape.js").exists())

    def test_schema2_package_rejects_invalid_functions_and_worker_shadowing(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            site = root / "wwwroot"
            _write_sample_site(site)

            # Missing functions directory
            with self.assertRaises(ValueError):
                package(site, root / "out1", SHA, 1, "0.1.0", functions=root / "missing")

            # Empty functions directory
            empty_fn = root / "empty-fn"; empty_fn.mkdir()
            with self.assertRaises(ValueError):
                package(site, root / "out2", SHA, 1, "0.1.0", functions=empty_fn)

            # Non-handler files only
            readme_fn = root / "readme-fn"; readme_fn.mkdir()
            (readme_fn / "README.md").write_text("not a function")
            with self.assertRaises(ValueError):
                package(site, root / "out3", SHA, 1, "0.1.0", functions=readme_fn)

            # Helper-only (_lib/) or underscore-prefixed files are not routable Pages handlers
            for label, rel, content in (
                ("helper-only", "_lib/auth-boundary.js", "export const verifyToken = () => false;\n"),
                ("private-handler", "api/_helper.js", "export const helper = () => 1;\n"),
                ("zero-byte-handler", "api/feedback.js", ""),
                ("whitespace-handler", "api/feedback.js", "   \n\t  "),
            ):
                bad_fn = root / f"fn-{label}"
                target = bad_fn / rel
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(content)
                with self.subTest(case=label), self.assertRaises(ValueError):
                    package(site, root / f"out-{label}", SHA, 1, "0.1.0", functions=bad_fn)

            # Overlapping functions inside site
            nested_fn = site / "nested-functions"
            _write_sample_functions(nested_fn)
            with self.assertRaises(ValueError):
                package(site, root / "out4", SHA, 1, "0.1.0", functions=nested_fn)

            # site/_worker.js would silently disable Pages Functions in Wrangler
            clean_site = root / "clean-site"
            _write_sample_site(clean_site)
            (clean_site / "_worker.js").write_text("export default {};")
            valid_fn = root / "valid-fn"
            _write_sample_functions(valid_fn)
            with self.assertRaises(ValueError):
                package(clean_site, root / "out5", SHA, 1, "0.1.0", functions=valid_fn)

            # Symlink inside functions directory (skip only if platform denies symlink creation)
            sym_fn = root / "sym-fn"
            _write_sample_functions(sym_fn)
            try:
                os.symlink(valid_fn / "api/feedback.js", sym_fn / "api/link.js")
            except OSError:
                pass
            else:
                clean_site2 = root / "clean-site-2"
                _write_sample_site(clean_site2)
                with self.assertRaises(ValueError):
                    package(clean_site2, root / "out6", SHA, 1, "0.1.0", functions=sym_fn)

    def test_schema2_verify_rejects_helper_only_and_empty_handlers(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            site_entries = {
                "site/index.html": b"old known-good UI",
                "site/_framework/blazor.webassembly.js": b"runtime",
            }
            cases = {
                "helper-only": {
                    "functions/_lib/auth-boundary.js": b"export const verifyToken = () => false;\n",
                },
                "private-handler": {
                    "functions/api/_helper.js": b"export const helper = () => 1;\n",
                },
                "zero-byte-handler": {
                    "functions/_lib/auth-boundary.js": b"export const verifyToken = () => false;\n",
                    "functions/api/feedback.js": b"",
                },
                "whitespace-handler": {
                    "functions/api/feedback.js": b"   \n\t  ",
                },
            }
            for name, fn_entries in cases.items():
                archive = root / f"{name}.zip"
                manifest = {
                    "schema": 2,
                    "commit": SHA,
                    "run_id": "321",
                    "app_version": "0.1.0",
                    "files": {k: hashlib.sha256(v).hexdigest() for k, v in site_entries.items()},
                    "functions": {k: hashlib.sha256(v).hexdigest() for k, v in fn_entries.items()},
                }
                manifest_text = json.dumps(manifest, sort_keys=True, indent=2)
                with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
                    for k, v in {**site_entries, **fn_entries}.items():
                        z.writestr(k, v)
                    z.writestr("release-manifest.json", manifest_text)
                    z.writestr("site/release-manifest.json", manifest_text)
                dest = root / f"dest-{name}"
                with self.subTest(case=name), self.assertRaises(ValueError):
                    verify(archive, SHA, destination=dest, require_functions=True)
                self.assertFalse(dest.exists())

    def test_cli_packages_and_verifies_functions_end_to_end(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            site = root / "wwwroot"
            functions = root / "functions"
            bundle = root / "bundle"
            extracted = root / "extracted"
            _write_sample_site(site)
            _write_sample_functions(functions)

            subprocess.run(
                [sys.executable, str(RELEASE_SCRIPT), "package", str(site), str(bundle), SHA, "999", "0.1.0", "--functions", str(functions)],
                check=True, capture_output=True, text=True,
            )
            verified = subprocess.run(
                [sys.executable, str(RELEASE_SCRIPT), "verify", str(bundle / "spellbook-site.zip"), SHA, "--version", "v0.1.0", "--require-functions", "--destination", str(extracted)],
                check=True, capture_output=True, text=True,
            )
            manifest = json.loads(verified.stdout)
            self.assertEqual(2, manifest["schema"])
            self.assertTrue((extracted / "site/index.html").is_file())
            self.assertTrue((extracted / "site/release-manifest.json").is_file())
            self.assertTrue((extracted / "functions/api/feedback.js").is_file())
            self.assertTrue((extracted / "functions/api/decks/[id].js").is_file())

    def test_failed_or_untrusted_gates_never_qualify_candidate(self):
        run = dict(name="Build Spellbook", path=".github/workflows/build.yml", head_branch="main", event="push", status="completed", conclusion="success", head_sha=SHA, repository={"full_name": "Jamula/Spellbook"}, head_repository={"full_name": "Jamula/Spellbook"})
        analysis = run | {"path": "dynamic/github-code-scanning/codeql"}
        jobs = {"jobs": [dict(name=n, status="completed", conclusion="success") for n in ("Analyze (csharp)", "Analyze (actions)", "Analyze (javascript-typescript)")]}
        checks = {"check_runs": [dict(name="CodeQL", app={"id": 57789}, status="completed", conclusion="success")], "security_run": analysis, "security_jobs": jobs}
        self.assertEqual(SHA, candidate(run, checks, "v1.2.3-rc.1"))
        for field, value in (("event", "pull_request"), ("conclusion", "failure"), ("status", "in_progress"), ("head_branch", "feature"), ("path", "other.yml"), ("head_repository", {"full_name": "fork/Spellbook"})):
            with self.subTest(field=field), self.assertRaises(ValueError): candidate(run | {field: value}, checks, "v1.2.3")
        for version in ("v01.2.3", "main", "v1.2.3/evil", "v1.2.3-rc.0"):
            with self.subTest(version=version), self.assertRaises(ValueError): candidate(run, checks, version)
        # Skipped summary is acceptable ONLY with successful actual analyses.
        self.assertEqual(SHA, candidate(run, checks | {"check_runs": [checks["check_runs"][0] | {"conclusion": "skipped"}]}, "v1.2.3"))
        for bad in ({"check_runs": [checks["check_runs"][0] | {"conclusion": "failure"}]}, {"security_jobs": {"jobs": []}}, {"security_jobs": {"jobs": [jobs["jobs"][0] | {"conclusion": "skipped"}]}}):
            with self.subTest(bad=bad), self.assertRaises(ValueError): candidate(run, checks | bad, "v1.2.3")
        for field, value in (("head_sha", "b" * 40), ("head_branch", "feature"), ("path", "dynamic/github-code-quality/codeql"), ("repository", {"full_name": "fork/Spellbook"}), ("head_repository", {"full_name": "fork/Spellbook"}), ("conclusion", "failure")):
            with self.subTest(field=field), self.assertRaises(ValueError): candidate(run, checks | {"security_run": analysis | {field: value}}, "v1.2.3")

    def test_production_requires_manual_review_and_no_competing_git_deploy(self):
        env = dict(protection_rules=[dict(type="required_reviewers", prevent_self_review=False, reviewers=[{"type": "User", "reviewer": {"id": 1, "login": "release-owner"}}])], deployment_branch_policy={"custom_branch_policies": True})
        policies = {"branch_policies": [{"name": "main", "type": "branch"}]}
        production_environment(env, policies)
        team_env = env | {"protection_rules": [dict(type="required_reviewers", reviewers=[{"type": "Team", "reviewer": {"id": 2, "name": "Release approvers", "slug": "release-approvers"}}])]}
        production_environment(team_env, policies)
        for bad in (env | {"protection_rules": []}, env | {"deployment_branch_policy": {}}, env | {"protection_rules": [dict(type="required_reviewers", reviewers=[])]}, env | {"protection_rules": [dict(type="required_reviewers", reviewers=[{"id": 1, "type": "User"}])]}, env | {"protection_rules": [dict(type="required_reviewers", reviewers=[{"type": "Bot", "reviewer": {"id": 1}}])]}, env | {"protection_rules": [dict(type="required_reviewers", reviewers=[{"type": "User", "reviewer": {"id": True}}])] }):
            with self.subTest(env=bad), self.assertRaises(ValueError): production_environment(bad, policies)
        with self.assertRaises(ValueError): production_environment(env, {"branch_policies": [{"name": "*"}]})
        project = {"success": True, "result": {"production_branch": "release-production", "source": {"config": {"production_deployments_enabled": False}}}}
        hosting(project)
        for bad in ({"success": False}, {"success": True, "result": project["result"] | {"production_branch": "main"}}):
            with self.assertRaises(ValueError): hosting(bad)
        project["result"]["source"]["config"]["production_deployments_enabled"] = True
        with self.assertRaises(ValueError): hosting(project)


if __name__ == "__main__": unittest.main()
