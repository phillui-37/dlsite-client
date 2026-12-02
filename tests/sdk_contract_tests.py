import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
SDK = json.loads((ROOT / "global.json").read_text(encoding="utf-8"))["sdk"]
TFM = "net" + ".".join(SDK["version"].split(".")[:2])


class SdkContracts(unittest.TestCase):
    def test_build_and_publish_follow_repo_sdk(self):
        for name, aot in (("build.ps1", "false"), ("publish-aot.ps1", "true")):
            with self.subTest(script=name):
                script = (ROOT / "scripts" / name).read_text(encoding="utf-8")
                self.assertIn(f"-f {TFM}-windows", script)
                self.assertIn(f"-p:PublishAot={aot}", script)
        appimage = (ROOT / "scripts/publish-appimage.sh").read_text(encoding="utf-8")
        self.assertIn(f'TFM="{TFM}"', appimage)
        self.assertRegex(appimage, r'APPIMAGETOOL_VERSION="\d+\.\d+\.\d+"')
        self.assertIn('releases/download/${APPIMAGETOOL_VERSION}/', appimage)

    def test_both_ci_jobs_select_repo_sdk_before_running_dotnet(self):
        workflow = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        for job_name, next_job in (("windows", "linux"), ("linux", "release")):
            with self.subTest(job=job_name):
                job = workflow.split(f"\n  {job_name}:\n", 1)[1].split(f"\n  {next_job}:\n", 1)[0]
                self.assertLess(job.index("global-json-file: global.json"), job.index("dotnet run"))

    @staticmethod
    def _extract_windows_check_sdk(windows_job: str) -> str:
        after = windows_job.split("      - name: Check SDK\n", 1)[1]
        return after.split("\n      - ", 1)[0]

    @classmethod
    def _extract_windows_check_sdk_script(cls, windows_job: str) -> str:
        check_sdk = cls._extract_windows_check_sdk(windows_job)
        lines = check_sdk.splitlines()
        run_idx = None
        run_indent = 0
        for i, line in enumerate(lines):
            if re.match(r"^\s*run:\s*\|[-+]?(?:\s+#[^\r\n]*)?\s*$", line):
                run_idx = i
                run_indent = len(line) - len(line.lstrip(" "))
                break
        if run_idx is None:
            raise AssertionError("Check SDK step must define a literal block `run: |` script")
        body: list[str] = []
        for line in lines[run_idx + 1 :]:
            if line.strip() and (len(line) - len(line.lstrip(" "))) <= run_indent:
                break
            body.append(line)
        return "\n".join(body).lstrip("\r\n")

    def test_windows_ci_exports_selected_sdk_sdks_path(self):
        workflow = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        windows_job = workflow.split("\n  windows:\n", 1)[1].split("\n  linux:\n", 1)[0]

        # Ensure extraction terminates at sibling keys (`shell:`) or subsequent steps and accepts `run: |- # comment`.
        sample = (
            "      - name: Check SDK\n"
            "        run: |- # PowerShell\n"
            "          echo ok\n"
            "        shell: pwsh\n"
            "      - run: echo next\n"
        )
        self.assertEqual("echo ok", self._extract_windows_check_sdk_script(sample).strip())

        check_sdk = self._extract_windows_check_sdk(windows_job)
        check_sdk_script = self._extract_windows_check_sdk_script(windows_job)
        check_sdk_lines = [
            line.strip()
            for line in check_sdk_script.splitlines()
            if line.strip() and not line.strip().startswith("#")
        ]
        other_windows_text = windows_job.replace(check_sdk, "", 1)
        # Separate YAML `env:` mapping keys from `run:` script bodies so read-only logs or env values
        # mentioning `MSBuildSDKsPath` are never misclassified as overrides.
        def has_msbuild_env_key(entry: str) -> bool:
            text = entry.strip()
            inline = re.match(r"^(?:-\s+)?env\s*:\s*\{(.*)\}\s*(?:#.*)?$", text)
            if inline:
                body = inline.group(1)
                # Walk top-level flow-mapping entries (ignoring quoted strings).
                quote = ""
                part: list[str] = []
                entries: list[str] = []
                for ch in body:
                    if quote:
                        if ch == quote:
                            quote = ""
                        part.append(ch)
                    elif ch in ("'", '"'):
                        quote = ch
                        part.append(ch)
                    elif ch == ",":
                        entries.append("".join(part))
                        part = []
                    else:
                        part.append(ch)
                entries.append("".join(part))
                return any(has_msbuild_env_key(item) for item in entries if item.strip())
            if ":" not in text:
                return False
            key = text.split(":", 1)[0].strip()
            if len(key) >= 2 and key[0] == key[-1] and key[0] in ("'", '"'):
                key = key[1:-1]
            return key.casefold() == "msbuildsdkspath"

        ps_write_re = re.compile(
            r"(?i)(?:\$\{?env:MSBuildSDKsPath\}?\s*=|"
            r"(?:^|['\"(])MSBuildSDKsPath\s*(?:=|<<)[^\r\n]*(?:>>?|\b(?:Add-Content|Set-Content|Out-File)\b)[^\r\n]*GITHUB_ENV|"
            r"\b(?:Remove-Item|Set-Item|Clear-Item|ri|si|rm|del)\s+(?:-(?:LiteralPath|Path)\s+)?['\"]?Env:\\?MSBuildSDKsPath['\"]?(?=\s|$)|"
            r"SetEnvironmentVariable\s*\(\s*['\"]MSBuildSDKsPath['\"])"
        )
        empty_export_re = re.compile(
            r"(?i)(?:^|['\"(])MSBuildSDKsPath=(?:['\"]|\s|$)[^\r\n]*(?:>>?|\b(?:Add-Content|Set-Content|Out-File)\b)[^\r\n]*GITHUB_ENV"
        )

        for sample in ("env: { 'MSBuildSDKsPath': '' }", 'env: { "MSBuildSDKsPath": "" }', "MSBuildSDKsPath: ''"):
            self.assertTrue(has_msbuild_env_key(sample), f"YAML env-key check must match {sample}")
        for allowed_env in (
            "SDK_DIAGNOSTIC: 'Selected MSBuildSDKsPath: verified'",
            "env: { SDK_DIAGNOSTIC: 'MSBuildSDKsPath: ok' }",
        ):
            self.assertFalse(has_msbuild_env_key(allowed_env), f"YAML env-key check must allow {allowed_env}")
        for sample in (
            '"MSBuildSDKsPath=$null" >> $env:GITHUB_ENV',
            "@('MSBuildSDKsPath<<EOF', 'EOF') >> $env:GITHUB_ENV",
            "$env:MSBuildSDKsPath = ''",
            "${env:MSBuildSDKsPath} = ''",
            "Remove-Item Env:MSBuildSDKsPath",
            "Set-Item Env:MSBuildSDKsPath ''",
        ):
            self.assertIsNotNone(ps_write_re.search(sample), f"PowerShell pattern must match {sample}")
        for allowed in (
            'Write-Host "MSBuildSDKsPath=$env:MSBuildSDKsPath"',
            'Write-Host "Selected MSBuildSDKsPath: $env:MSBuildSDKsPath"',
            'Set-Item Env:SDK_PATH_FOR_DIAGNOSTICS $env:MSBuildSDKsPath',
            "Select-String -Pattern '^MSBuildSDKsPath=' -Path $env:GITHUB_ENV",
            '"SDK_DIAGNOSTIC=MSBuildSDKsPath=$env:MSBuildSDKsPath" >> $env:GITHUB_ENV',
        ):
            self.assertIsNone(ps_write_re.search(allowed), f"PowerShell pattern must allow read-only {allowed}")

        in_env_indent: int | None = None
        in_run_indent: int | None = None
        for raw_line in other_windows_text.splitlines():
            stripped = raw_line.strip()
            if not stripped or stripped.startswith("#"):
                continue
            indent = len(raw_line) - len(raw_line.lstrip(" "))
            if in_env_indent is not None and indent <= in_env_indent:
                in_env_indent = None
            if in_run_indent is not None and indent <= in_run_indent:
                in_run_indent = None

            if in_run_indent is not None:
                self.assertIsNone(ps_write_re.search(stripped), f"Only Check SDK may write MSBuildSDKsPath: {stripped}")
                continue
            if in_env_indent is not None:
                self.assertFalse(has_msbuild_env_key(stripped), f"YAML MSBuildSDKsPath override forbidden: {stripped}")
                continue

            if re.match(r"^(?:-\s+)?env\s*:", stripped):
                if re.match(r"^(?:-\s+)?env\s*:\s*(?:#.*)?$", stripped):
                    in_env_indent = indent
                else:
                    self.assertFalse(has_msbuild_env_key(stripped), f"YAML MSBuildSDKsPath override forbidden: {stripped}")
            elif re.match(r"^(?:-\s+)?run\s*:", stripped):
                if re.match(r"^(?:-\s+)?run\s*:\s*[|>][-+]?(?:\s+#.*)?\s*$", stripped):
                    in_run_indent = indent
                else:
                    self.assertIsNone(ps_write_re.search(stripped), f"Only Check SDK may write MSBuildSDKsPath: {stripped}")

        for line in check_sdk_lines:
            self.assertIsNone(
                empty_export_re.search(line),
                f"Empty MSBuildSDKsPath export forbidden: {line}",
            )
        self.assertTrue(
            any(re.search(r"(?i)MSBuildSDKsPath=\S+", line) for line in check_sdk_lines),
            "Check SDK must export a non-empty MSBuildSDKsPath value",
        )
        self.assertLess(windows_job.index("actions/setup-dotnet@"), windows_job.index("      - name: Check SDK\n"))
        self.assertLess(windows_job.index("      - name: Check SDK\n"), windows_job.index("dotnet run"))

    @unittest.skipUnless(os.name == "nt", "Windows Check SDK step runs in pwsh on Windows")
    def test_windows_ci_check_sdk_script_behavior(self):
        pwsh = shutil.which("pwsh")
        self.assertIsNotNone(pwsh, "pwsh is required on Windows to run the Check SDK contract")
        winps = shutil.which("powershell.exe")
        self.assertIsNotNone(winps, "powershell.exe is required on Windows to compile the dotnet.exe test stub")
        workflow = (ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        windows_job = workflow.split("\n  windows:\n", 1)[1].split("\n  linux:\n", 1)[0]
        check_sdk_script = self._extract_windows_check_sdk_script(windows_job)

        major, minor, _ = SDK["version"].split(".", 2)
        rolled_version = f"{major}.{minor}.200"
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            dotnet_root = tmp_path / "dotnet"
            expected_sdks = dotnet_root / "sdk" / rolled_version / "Sdks"
            expected_sdks.mkdir(parents=True)
            stub_cs = tmp_path / "dotnet_stub.cs"
            stub_cs.write_text(
                "using System;\n"
                "class Program {\n"
                "  static int Main(string[] args) {\n"
                '    if (args.Length == 1 && args[0] == "--version") {\n'
                '      Console.WriteLine(Environment.GetEnvironmentVariable("STUB_SDK_VERSION"));\n'
                '      return int.Parse(Environment.GetEnvironmentVariable("STUB_EXIT_CODE") ?? "0");\n'
                "    }\n"
                "    return 1;\n"
                "  }\n"
                "}\n",
                encoding="utf-8",
            )
            stub_exe = dotnet_root / "dotnet.exe"
            stub_cs_ps = str(stub_cs).replace("'", "''")
            stub_exe_ps = str(stub_exe).replace("'", "''")
            compile_res = subprocess.run(
                [
                    winps,
                    "-NoLogo",
                    "-NoProfile",
                    "-Command",
                    f"Add-Type -Path '{stub_cs_ps}' -OutputType ConsoleApplication -OutputAssembly '{stub_exe_ps}'",
                ],
                text=True,
                capture_output=True,
            )
            self.assertEqual(0, compile_res.returncode, compile_res.stderr + compile_res.stdout)
            github_env = tmp_path / "github.env"
            github_env.write_text("", encoding="utf-8")

            # Point DOTNET_ROOT to a decoy dir to prove paths derive from the resolved dotnet.exe binary.
            decoy_root = tmp_path / "decoy-dotnet"
            (decoy_root / "sdk" / rolled_version / "Sdks").mkdir(parents=True)
            override_keys = {"dotnet_root", "dotnet_root_x64", "msbuildsdkspath", "github_env", "path"}
            env = {k: v for k, v in os.environ.items() if k.casefold() not in override_keys}
            env["DOTNET_ROOT"] = str(decoy_root)
            env["GITHUB_ENV"] = str(github_env)
            env["MSBUILDSDKSPATH"] = str(tmp_path / "stale-10-sdks")
            env["STUB_SDK_VERSION"] = rolled_version
            env["STUB_EXIT_CODE"] = "0"
            env["PATH"] = f"{dotnet_root};{os.environ.get('PATH', '')}"

            def run_check_sdk():
                wrapped = "& {\n$ErrorActionPreference = 'Stop'\n" + check_sdk_script + "\n}"
                return subprocess.run(
                    [pwsh, "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", wrapped],
                    env=env,
                    text=True,
                    capture_output=True,
                )

            res = run_check_sdk()
            self.assertEqual(0, res.returncode, res.stderr + res.stdout)
            def parse_github_env(content: str) -> dict[str, list[str]]:
                parsed: dict[str, list[str]] = {}
                lines = content.splitlines()
                idx = 0
                while idx < len(lines):
                    line = lines[idx]
                    idx += 1
                    if not line:
                        continue
                    eq = line.find("=")
                    heredoc = line.find("<<")
                    if heredoc > 0 and (eq < 0 or heredoc < eq):
                        key, delim = line[:heredoc], line[heredoc + 2 :]
                        val_lines: list[str] = []
                        while idx < len(lines) and lines[idx] != delim:
                            val_lines.append(lines[idx])
                            idx += 1
                        if idx >= len(lines):
                            raise AssertionError(f"Unterminated GITHUB_ENV delimiter '{delim}' for {key}")
                        idx += 1
                        parsed.setdefault(key.casefold(), []).append("\n".join(val_lines))
                    elif eq > 0:
                        key, val = line[:eq], line[eq + 1 :]
                        parsed.setdefault(key.casefold(), []).append(val)
                return parsed

            by_key = parse_github_env(github_env.read_text(encoding="utf-8"))
            for key, expected_dir in (
                ("DOTNET_ROOT", dotnet_root),
                ("DOTNET_ROOT_X64", dotnet_root),
                ("MSBuildSDKsPath", expected_sdks),
            ):
                values = by_key.get(key.casefold(), [])
                self.assertEqual(1, len(values), f"Expected exactly one export for {key}, got {values}")
                self.assertTrue(Path(values[0]).samefile(expected_dir))

            # Non-zero exit code from dotnet --version must fail even when Sdks exists.
            env["STUB_EXIT_CODE"] = "1"
            github_env.write_text("", encoding="utf-8")
            failed_cmd = run_check_sdk()
            self.assertNotEqual(0, failed_cmd.returncode)
            self.assertEqual("", github_env.read_text(encoding="utf-8").strip())

            # Missing Sdks directory must fail before exporting.
            env["STUB_EXIT_CODE"] = "0"
            shutil.rmtree(expected_sdks)
            github_env.write_text("", encoding="utf-8")
            bad = run_check_sdk()
            self.assertNotEqual(0, bad.returncode)
            self.assertEqual("", github_env.read_text(encoding="utf-8").strip())


if __name__ == "__main__":
    unittest.main()
