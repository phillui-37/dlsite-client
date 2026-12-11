from __future__ import annotations

import hashlib
import importlib.util
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = pathlib.Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / "scripts"
WORKFLOW = ROOT / ".github" / "workflows" / "ci.yml"


def _load_version_checker():
    prev = sys.dont_write_bytecode
    sys.dont_write_bytecode = True
    try:
        spec = importlib.util.spec_from_file_location("check_release_version", SCRIPTS / "check-release-version.py")
        assert spec and spec.loader
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        return module
    finally:
        sys.dont_write_bytecode = prev


def _extract_workflow_step_script(workflow_text: str, job_name: str, step_name: str) -> str:
    job_body = workflow_text.split(f"\n  {job_name}:\n", 1)[1]
    next_job = re.search(r"\n  [a-zA-Z0-9_-]+:\n", job_body)
    if next_job:
        job_body = job_body[: next_job.start()]
    after = job_body.split(f"      - name: {step_name}\n", 1)[1]
    step = after.split("\n      - ", 1)[0]
    lines = step.splitlines()
    run_idx = None
    run_indent = 0
    for i, line in enumerate(lines):
        if re.match(r"^\s*run:\s*\|[-+]?(?:\s+#[^\r\n]*)?\s*$", line):
            run_idx = i
            run_indent = len(line) - len(line.lstrip(" "))
            break
    assert run_idx is not None, f"Step '{step_name}' in job '{job_name}' must use a literal run block"
    body: list[str] = []
    for line in lines[run_idx + 1 :]:
        if line.strip() and (len(line) - len(line.lstrip(" "))) <= run_indent:
            break
        body.append(line)
    return "\n".join(body).lstrip("\r\n")


class ScriptContracts(unittest.TestCase):
    def test_inventory_is_exactly_eight_scripts(self):
        self.assertEqual(8, len(list(SCRIPTS.iterdir())))
        self.assertEqual(
            {
                "build.ps1", "publish-aot.ps1", "publish-msi.ps1", "test-msi.ps1",
                "bundle-webkit.py", "publish-appimage.sh", "publish-macos.sh", "check-release-version.py",
            },
            {p.name for p in SCRIPTS.iterdir()},
        )

    def test_bundle_webkit_rejects_wrong_platform_before_touching_app(self):
        import runpy

        app = pathlib.Path(tempfile.gettempdir()) / "must-not-be-created-by-contract-test"
        with mock.patch.object(pathlib.Path, "read_text", return_value='VERSION_ID="22.04"'):
            with mock.patch.object(sys, "argv", [str(SCRIPTS / "bundle-webkit.py"), str(app)]):
                with self.assertRaisesRegex(SystemExit, "Ubuntu 24.04"):
                    runpy.run_path(str(SCRIPTS / "bundle-webkit.py"), run_name="__main__")
        self.assertFalse(app.exists())

    def test_bundle_webkit_encodes_dependency_license_and_relocation_contracts(self):
        source = (SCRIPTS / "bundle-webkit.py").read_text(encoding="utf-8")
        self.assertIn("if 'VERSION_ID=\"24.04\"'", source)
        self.assertIn("'not found' in result.stdout", source)
        self.assertIn("packages.tsv", source)
        self.assertIn("copyright", source)
        self.assertIn("for old, new in", source)
        self.assertIn("len(new) > len(old)", source)
        self.assertIn("return value + b'\\0'", source)

    def test_bash_scripts_parse_with_git_bash(self):
        git_core = subprocess.run(["git", "--exec-path"], text=True, capture_output=True, check=True).stdout.strip()
        bash = str(pathlib.Path(git_core).parents[2] / "bin" / "bash.exe")
        if not pathlib.Path(bash).is_file():
            self.skipTest("Git Bash unavailable; no shell syntax claim")
        for name in ("publish-appimage.sh", "publish-macos.sh"):
            with self.subTest(script=name):
                win_path = str(SCRIPTS / name)
                if len(win_path) > 1 and win_path[1] == ":":
                    win_path = "/" + win_path[0].lower() + win_path[2:].replace("\\", "/")
                result = subprocess.run([bash, "-n", win_path], text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)

    def test_powerShell_scripts_parse_without_execution(self):
        pwsh = shutil.which("pwsh")
        if not pwsh:
            self.skipTest("PowerShell 7 unavailable; no parser claim")
        for path in sorted(SCRIPTS.glob("*.ps1")):
            with self.subTest(script=path.name):
                # Parser API only: no script body is invoked and no publisher is run.
                command = (
                    "$e=$null; [System.Management.Automation.Language.Parser]::ParseFile('',"
                    "[ref]$null,[ref]$e) | Out-Null; if($e.Count){$e | ForEach-Object {Write-Error $_}; exit 1}"
                ).replace("\u001f", str(path).replace("'", "''"))
                result = subprocess.run([pwsh, "-NoProfile", "-Command", command], text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)

    def test_powershell_publishers_have_process_failure_guards(self):
        for name in ("build.ps1", "publish-aot.ps1", "publish-msi.ps1", "test-msi.ps1"):
            source = (SCRIPTS / name).read_text(encoding="utf-8")
            with self.subTest(script=name):
                self.assertIn("ErrorActionPreference", source)
                if name != "test-msi.ps1":
                    self.assertIn("$LASTEXITCODE", source)
                else:
                    self.assertIn("$process.ExitCode", source)

    def test_appimage_script_requires_existing_payload_for_skip_publish(self):
        source = (SCRIPTS / "publish-appimage.sh").read_text(encoding="utf-8")
        self.assertIn('test -f "${OUT}/DlsiteClient.App"', source)
        self.assertIn("--skip-publish)", source)
        self.assertIn("sha256sum --check --status", source)
        self.assertIn("trap 'rm -f \"$TEMP_IMAGE\"' EXIT", source)

    def test_macos_script_encodes_bundle_signing_and_dmg_contracts(self):
        source = (SCRIPTS / "publish-macos.sh").read_text(encoding="utf-8")
        raw_bytes = (SCRIPTS / "publish-macos.sh").read_bytes()
        self.assertNotIn(b"\r", raw_bytes, "publish-macos.sh must use LF line endings for macOS bash")
        self.assertIn('test -f "${OUT}/DlsiteClient.App"', source)
        self.assertIn("--skip-publish)", source)
        self.assertIn("shasum -a 256 -c -s", source)
        self.assertIn("b6f17920b4240940461dac8ef4009891881ac44d2a5ead625ede2ec8472185dd", source)
        self.assertIn('plutil -lint "${APP_BUNDLE}/Contents/Info.plist"', source)
        self.assertIn('codesign --verify --deep --strict "${APP_BUNDLE}"', source)
        self.assertIn("hdiutil create", source)
        self.assertIn("hdiutil verify", source)
        self.assertIn('trap \'rm -rf "${TEMP_DMG}" "${DMG_STAGE}" "${ICONSET_DIR}"\' EXIT', source)
        self.assertIn("check-release-version.py", source)
        self.assertIn("DlsiteClient-${APP_VERSION}-macos-arm64.dmg", source)
        self.assertIn("DlsiteClient-*-macos-arm64.dmg", source)

    def test_msi_maintenance_script_scopes_mutations_to_test_install(self):
        source = (SCRIPTS / "test-msi.ps1").read_text(encoding="utf-8")
        self.assertIn('"artifacts\\msi-test-install"', source)
        self.assertIn("RelatedProducts", source)
        self.assertIn("SkipIfInstalled", source)
        self.assertIn("finally", source)
        self.assertIn('Run-Msi "/x $product"', source)
        self.assertIn("ProductVersion", source)
        self.assertNotIn("0.1.2", source)

    def test_packaging_scripts_derive_version_dynamically_and_clean_stale_outputs(self):
        publish_msi = (SCRIPTS / "publish-msi.ps1").read_text(encoding="utf-8")
        self.assertNotIn("0.1.2", publish_msi)
        self.assertIn("DlsiteClient.App.fsproj", publish_msi)
        self.assertIn("DlsiteClient-*-win-x64.msi", publish_msi)
        self.assertIn("DlsiteClient-$appVersion-win-x64.msi", publish_msi)

        publish_appimage = (SCRIPTS / "publish-appimage.sh").read_text(encoding="utf-8")
        self.assertIn("check-release-version.py", publish_appimage)
        self.assertIn("DlsiteClient-${APP_VERSION}-linux-x64.AppImage", publish_appimage)
        self.assertIn("DlsiteClient-*.AppImage", publish_appimage)

    def test_check_release_version_validates_manifests_and_tags(self):
        mod = _load_version_checker()
        app_ver, wxs_ver = mod.load_manifest_versions(ROOT)
        meta, errors = mod.validate_versions(app_ver, wxs_ver)
        self.assertEqual([], errors)
        self.assertEqual(app_ver, meta["app_version"])
        self.assertEqual(wxs_ver, meta["msi_version"])

        meta_100, errs_100 = mod.validate_versions("1.0.0", "1.0.0", tag="refs/tags/v1.0.0")
        self.assertEqual([], errs_100)
        self.assertEqual("false", meta_100["is_prerelease"])
        self.assertEqual("DlsiteClient-1.0.0-win-x64.msi", meta_100["msi_filename"])
        self.assertEqual("DlsiteClient-1.0.0-linux-x64.AppImage", meta_100["appimage_filename"])
        self.assertEqual("DlsiteClient-1.0.0-macos-arm64.dmg", meta_100["dmg_filename"])

        meta_rc, errs_rc = mod.validate_versions("1.0.0-rc.1", "1.0.0", tag="v1.0.0-rc.1")
        self.assertEqual([], errs_rc)
        self.assertEqual("true", meta_rc["is_prerelease"])
        self.assertEqual("1.0.0", meta_rc["msi_version"])
        self.assertEqual("DlsiteClient-1.0.0-rc.1-win-x64.msi", meta_rc["msi_filename"])
        self.assertEqual("DlsiteClient-1.0.0-rc.1-linux-x64.AppImage", meta_rc["appimage_filename"])
        self.assertEqual("DlsiteClient-1.0.0-rc.1-macos-arm64.dmg", meta_rc["dmg_filename"])

        for bad_app, bad_wxs, bad_tag in (
            ("1.0.0", "0.1.2", None),
            ("0.1.2", "0.1.2", "v1.0.0"),
            ("1.0.0", "1.0.0", "1.0.0"),
            ("1.0.0", "1.0.0", "v1.0"),
            ("256.0.0", "256.0.0", None),
            ("1.0.65536", "1.0.65536", None),
            ("01.0.0", "01.0.0", None),
            ("1.0.0+meta", "1.0.0", None),
        ):
            with self.subTest(app=bad_app, wxs=bad_wxs, tag=bad_tag):
                _, errs = mod.validate_versions(bad_app, bad_wxs, tag=bad_tag)
                self.assertNotEqual([], errs)

        with tempfile.TemporaryDirectory() as tmp:
            out_file = pathlib.Path(tmp) / "github_output.txt"
            res = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPTS / "check-release-version.py"),
                    "--tag",
                    f"v{app_ver}",
                    "--github-output",
                    str(out_file),
                ],
                text=True,
                capture_output=True,
            )
            self.assertEqual(0, res.returncode, res.stderr + res.stdout)
            pairs = dict(line.split("=", 1) for line in out_file.read_text(encoding="utf-8").splitlines())
            self.assertEqual(app_ver, pairs["app_version"])
            self.assertEqual(wxs_ver, pairs["msi_version"])
            self.assertEqual(f"DlsiteClient-{app_ver}-win-x64.msi", pairs["msi_filename"])
            self.assertEqual(f"DlsiteClient-{app_ver}-linux-x64.AppImage", pairs["appimage_filename"])
            self.assertEqual(f"DlsiteClient-{app_ver}-macos-arm64.dmg", pairs["dmg_filename"])
            core_res = subprocess.run(
                [sys.executable, str(SCRIPTS / "check-release-version.py"), "--print-core-version"],
                text=True,
                capture_output=True,
            )
            self.assertEqual(0, core_res.returncode, core_res.stderr)
            self.assertEqual(wxs_ver, core_res.stdout.strip())

    def test_ci_workflow_uses_only_ai_infra_self_hosted_runners_and_guards_releases(self):
        wf = WORKFLOW.read_text(encoding="utf-8")
        runs_on = re.findall(r"^\s*runs-on:\s*(.+)$", wf, flags=re.M)
        self.assertEqual(5, len(runs_on), f"Expected 5 jobs in ci.yml, found runs-on: {runs_on}")
        for runner in runs_on:
            self.assertIn("self-hosted", runner, f"All CI/release jobs must use self-hosted ai-infra runners: {runner}")
        for hosted in ("ubuntu-latest", "windows-latest", "windows-2025", "macos-latest", "macos-15", "macos-14"):
            self.assertNotIn(hosted, wf)
        self.assertIn("needs: [verify-version, windows, linux, macos]", wf)
        self.assertIn("name: macos-dmg", wf)
        self.assertIn("Clean release staging directory", wf)
        self.assertIn("Cleanup release staging directory", wf)

    @unittest.skipUnless(os.name == "nt", "Release publish step runs in pwsh on Windows self-hosted runner")
    def test_release_publish_step_behavior(self):
        pwsh = shutil.which("pwsh")
        self.assertIsNotNone(pwsh, "pwsh is required on Windows to verify the release publish step")
        script = _extract_workflow_step_script(
            WORKFLOW.read_text(encoding="utf-8"),
            "release",
            "Verify release assets, generate checksums, and publish",
        )

        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = pathlib.Path(tmp)
            bin_dir = tmp_path / "bin"
            bin_dir.mkdir()
            calls_log = tmp_path / "gh_calls.log"
            gh_py = bin_dir / "gh_stub.py"
            gh_py.write_text(
                "import os, pathlib, sys\n"
                "args = sys.argv[1:]\n"
                "pathlib.Path(os.environ['GH_CALLS_LOG']).open('a', encoding='utf-8').write(' '.join(args) + '\\n')\n"
                "if args[:2] == ['release', 'view']:\n"
                "    mode = os.environ['GH_VIEW_MODE']\n"
                "    if mode == 'missing':\n"
                "        sys.stderr.write('release not found\\n')\n"
                "        raise SystemExit(1)\n"
                "    if mode == 'draft':\n"
                "        sys.stdout.write('{\"isDraft\":true}\\n')\n"
                "        raise SystemExit(0)\n"
                "    if mode == 'published':\n"
                "        sys.stdout.write('{\"isDraft\":false}\\n')\n"
                "        raise SystemExit(0)\n"
                "    sys.stderr.write('HTTP 500 internal error\\n')\n"
                "    raise SystemExit(1)\n"
                "raise SystemExit(0)\n",
                encoding="utf-8",
            )
            (bin_dir / "gh.cmd").write_text(
                f'@"{sys.executable}" "{gh_py}" %*\r\n',
                encoding="utf-8",
            )

            def run_publish(tag: str, app_ver: str, is_pre: str, view_mode: str, files: dict[str, bytes]):
                work = tmp_path / f"case-{tag}-{view_mode}-{len(files)}"
                if work.exists():
                    shutil.rmtree(work)
                staging = work / "release-assets"
                staging.mkdir(parents=True)
                for name, data in files.items():
                    (staging / name).write_bytes(data)
                calls_log.write_text("", encoding="utf-8")
                env = os.environ.copy()
                env["PATH"] = f"{bin_dir};{env.get('PATH', '')}"
                env["GH_CALLS_LOG"] = str(calls_log)
                env["GH_VIEW_MODE"] = view_mode
                env["GH_TOKEN"] = "stub-token"
                env["GITHUB_REF_NAME"] = tag
                env["GITHUB_REPOSITORY"] = "phillui-37/dlsite-client"
                env["EXPECTED_MSI"] = f"DlsiteClient-{app_ver}-win-x64.msi"
                env["EXPECTED_APPIMAGE"] = f"DlsiteClient-{app_ver}-linux-x64.AppImage"
                env["EXPECTED_DMG"] = f"DlsiteClient-{app_ver}-macos-arm64.dmg"
                env["IS_PRERELEASE"] = is_pre
                res = subprocess.run(
                    [pwsh, "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script],
                    cwd=work,
                    env=env,
                    text=True,
                    capture_output=True,
                )
                return res, staging, calls_log.read_text(encoding="utf-8").splitlines()

            msi_bytes = b"fake-msi-payload"
            appimage_bytes = b"fake-appimage-payload"
            dmg_bytes = b"fake-dmg-payload"

            # 1) Final v1.0.0 release creates release without --prerelease and writes UTF-8 no-BOM LF SHA256SUMS.txt.
            res, staging, calls = run_publish(
                "v1.0.0", "1.0.0", "false", "missing",
                {
                    "DlsiteClient-1.0.0-win-x64.msi": msi_bytes,
                    "DlsiteClient-1.0.0-linux-x64.AppImage": appimage_bytes,
                    "DlsiteClient-1.0.0-macos-arm64.dmg": dmg_bytes,
                },
            )
            self.assertEqual(0, res.returncode, res.stderr + res.stdout)
            sums_raw = (staging / "SHA256SUMS.txt").read_bytes()
            self.assertFalse(sums_raw.startswith(b"\xef\xbb\xbf"))
            self.assertNotIn(b"\r", sums_raw)
            expected_sums = (
                f"{hashlib.sha256(appimage_bytes).hexdigest()}  DlsiteClient-1.0.0-linux-x64.AppImage\n"
                f"{hashlib.sha256(dmg_bytes).hexdigest()}  DlsiteClient-1.0.0-macos-arm64.dmg\n"
                f"{hashlib.sha256(msi_bytes).hexdigest()}  DlsiteClient-1.0.0-win-x64.msi\n"
            ).encode("utf-8")
            self.assertEqual(expected_sums, sums_raw)
            self.assertEqual(2, len(calls))
            self.assertIn("release create v1.0.0", calls[1])
            self.assertNotIn("--prerelease", calls[1])

            # 2) Prerelease v1.0.0-rc.1 passes --prerelease.
            res_rc, _, calls_rc = run_publish(
                "v1.0.0-rc.1", "1.0.0-rc.1", "true", "missing",
                {
                    "DlsiteClient-1.0.0-rc.1-win-x64.msi": msi_bytes,
                    "DlsiteClient-1.0.0-rc.1-linux-x64.AppImage": appimage_bytes,
                    "DlsiteClient-1.0.0-rc.1-macos-arm64.dmg": dmg_bytes,
                },
            )
            self.assertEqual(0, res_rc.returncode, res_rc.stderr + res_rc.stdout)
            self.assertIn("--prerelease", calls_rc[1])

            # 3) Existing draft release uploads assets with --clobber without creating a duplicate release.
            res_draft, _, calls_draft = run_publish(
                "v1.0.0", "1.0.0", "false", "draft",
                {
                    "DlsiteClient-1.0.0-win-x64.msi": msi_bytes,
                    "DlsiteClient-1.0.0-linux-x64.AppImage": appimage_bytes,
                    "DlsiteClient-1.0.0-macos-arm64.dmg": dmg_bytes,
                },
            )
            self.assertEqual(0, res_draft.returncode, res_draft.stderr + res_draft.stdout)
            self.assertIn("release upload v1.0.0", calls_draft[1])
            self.assertIn("--clobber", calls_draft[1])

            # 4) Already-published release refuses to overwrite assets.
            res_pub, _, calls_pub = run_publish(
                "v1.0.0", "1.0.0", "false", "published",
                {
                    "DlsiteClient-1.0.0-win-x64.msi": msi_bytes,
                    "DlsiteClient-1.0.0-linux-x64.AppImage": appimage_bytes,
                    "DlsiteClient-1.0.0-macos-arm64.dmg": dmg_bytes,
                },
            )
            self.assertNotEqual(0, res_pub.returncode)
            self.assertEqual(1, len(calls_pub))

            # 5) Unexpected stale file in release-assets fails before calling gh.
            res_stale, _, calls_stale = run_publish(
                "v1.0.0", "1.0.0", "false", "missing",
                {
                    "DlsiteClient-1.0.0-win-x64.msi": msi_bytes,
                    "DlsiteClient-1.0.0-linux-x64.AppImage": appimage_bytes,
                    "DlsiteClient-1.0.0-macos-arm64.dmg": dmg_bytes,
                    "DlsiteClient-0.1.2-win-x64.msi": b"stale",
                },
            )
            self.assertNotEqual(0, res_stale.returncode)
            self.assertEqual([], calls_stale)

            # 6) Missing macOS DMG fails before calling gh.
            res_missing_dmg, _, calls_missing_dmg = run_publish(
                "v1.0.0", "1.0.0", "false", "missing",
                {
                    "DlsiteClient-1.0.0-win-x64.msi": msi_bytes,
                    "DlsiteClient-1.0.0-linux-x64.AppImage": appimage_bytes,
                },
            )
            self.assertNotEqual(0, res_missing_dmg.returncode)
            self.assertEqual([], calls_missing_dmg)

            # 7) Empty binary asset fails before calling gh.
            res_empty, _, calls_empty = run_publish(
                "v1.0.0", "1.0.0", "false", "missing",
                {
                    "DlsiteClient-1.0.0-win-x64.msi": b"",
                    "DlsiteClient-1.0.0-linux-x64.AppImage": appimage_bytes,
                    "DlsiteClient-1.0.0-macos-arm64.dmg": dmg_bytes,
                },
            )
            self.assertNotEqual(0, res_empty.returncode)
            self.assertEqual([], calls_empty)


if __name__ == "__main__":
    unittest.main(verbosity=2)
