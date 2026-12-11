from __future__ import annotations

import json
import pathlib
import re
import unittest
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[1]
SRC = ROOT / "src"
APP_SRC = SRC / "DlsiteClient.App"
LOCALES_DIR = ROOT / "locales"


def _strip_fsharp_comments_and_strings(source: str) -> str:
    """Remove F# comments and string literals while preserving line count."""
    out: list[str] = []
    i = 0
    n = len(source)
    block_depth = 0
    in_line_comment = False
    in_string = False
    in_verbatim = False
    while i < n:
        ch = source[i]
        nxt = source[i + 1] if i + 1 < n else ""
        if in_line_comment:
            if ch == "\n":
                in_line_comment = False
                out.append("\n")
            i += 1
        elif block_depth > 0:
            if ch == "(" and nxt == "*":
                block_depth += 1
                i += 2
            elif ch == "*" and nxt == ")":
                block_depth -= 1
                i += 2
            else:
                if ch == "\n":
                    out.append("\n")
                i += 1
        elif in_verbatim:
            if ch == '"' and nxt == '"':
                i += 2
            elif ch == '"':
                in_verbatim = False
                out.append('""')
                i += 1
            else:
                if ch == "\n":
                    out.append("\n")
                i += 1
        elif in_string:
            if ch == "\\" and i + 1 < n:
                i += 2
            elif ch == '"':
                in_string = False
                out.append('""')
                i += 1
            else:
                if ch == "\n":
                    out.append("\n")
                i += 1
        else:
            if ch == "/" and nxt == "/":
                in_line_comment = True
                i += 2
            elif ch == "(" and nxt == "*":
                block_depth = 1
                i += 2
            elif ch == "@" and nxt == '"':
                in_verbatim = True
                i += 2
            elif ch == '"':
                in_string = True
                i += 1
            else:
                out.append(ch)
                i += 1
    return "".join(out)


def _strip_csharp_comments(source: str) -> str:
    """Remove // and /* */ comments from C# source while preserving newlines."""
    source = re.sub(r"/\*.*?\*/", lambda m: "\n" * m.group(0).count("\n"), source, flags=re.S)
    return re.sub(r"//[^\n]*", "", source)


def _load_json_no_duplicates(path: pathlib.Path) -> tuple[dict[str, str], list[str]]:
    duplicates: list[str] = []

    def hook(pairs: list[tuple[str, object]]) -> dict[str, str]:
        result: dict[str, str] = {}
        for k, v in pairs:
            if k in result:
                duplicates.append(k)
            result[k] = str(v) if v is not None else ""
        return result

    data = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=hook)
    return data, duplicates


class LintAndArchitectureContracts(unittest.TestCase):
    def test_fsharp_forbids_printf_sprintf_under_native_aot(self):
        """ADR-011: F# sprintf/printf/failwithf crash Native AOT via PrintfImpl reflection."""
        banned = re.compile(
            r"\b(sprintf|bprintf|kprintf|ksprintf|printf|printfn|eprintf|eprintfn|fprintf|fprintfn|failwithf)\b"
        )
        violations: list[str] = []
        for path in sorted(APP_SRC.rglob("*.fs")):
            cleaned = _strip_fsharp_comments_and_strings(path.read_text(encoding="utf-8"))
            for lineno, line in enumerate(cleaned.splitlines(), start=1):
                match = banned.search(line)
                if match:
                    rel = path.relative_to(ROOT).as_posix()
                    violations.append(f"{rel}:{lineno}: forbidden '{match.group(1)}' (use DlsiteClient.App.Fmt / String.Format)")
        self.assertEqual([], violations, "ADR-011 Native AOT printf violations:\n" + "\n".join(violations))

    def test_no_reflection_json_serializer_in_src(self):
        """ADR-001: All JsonSerializer calls in src/ must pass AppJsonContext.Default.* for Native AOT."""
        call_re = re.compile(r"JsonSerializer\.(Serialize|Deserialize|DeserializeAsync)\s*\(")
        violations: list[str] = []
        for path in sorted(list(SRC.rglob("*.cs")) + list(SRC.rglob("*.fs"))):
            raw = path.read_text(encoding="utf-8")
            text = _strip_csharp_comments(raw) if path.suffix == ".cs" else _strip_fsharp_comments_and_strings(raw)
            for match in call_re.finditer(text):
                # Capture the argument list (balanced parentheses up to 400 chars).
                start = match.end()
                depth = 1
                idx = start
                while idx < len(text) and depth > 0 and idx - start < 400:
                    if text[idx] == "(":
                        depth += 1
                    elif text[idx] == ")":
                        depth -= 1
                    idx += 1
                args = text[start:idx]
                if "AppJsonContext.Default" not in args:
                    lineno = text[: match.start()].count("\n") + 1
                    rel = path.relative_to(ROOT).as_posix()
                    violations.append(
                        f"{rel}:{lineno}: JsonSerializer.{match.group(1)} missing AppJsonContext.Default"
                    )
        self.assertEqual([], violations, "ADR-001 Native AOT reflection JSON violations:\n" + "\n".join(violations))

    def test_ui_views_never_block_ui_thread(self):
        """ADR-013 / ADR-016: Views, OAuthLogin, and ThumbCache must never block the Avalonia UI thread."""
        banned = re.compile(r"\.GetResult\s*\(|\.Wait\s*\(|\bThread\.Sleep\b")
        targets = list((APP_SRC / "Views").rglob("*.fs")) + [
            APP_SRC / "Dialogs.fs",
            APP_SRC / "UpdatePreflight.fs",
            APP_SRC / "GamepadNavigation.fs",
            APP_SRC / "OAuthLogin.fs",
            APP_SRC / "ThumbCache.fs",
        ]
        violations: list[str] = []
        for path in sorted(targets):
            cleaned = _strip_fsharp_comments_and_strings(path.read_text(encoding="utf-8"))
            for lineno, line in enumerate(cleaned.splitlines(), start=1):
                match = banned.search(line)
                if match:
                    rel = path.relative_to(ROOT).as_posix()
                    violations.append(
                        f"{rel}:{lineno}: blocking call '{match.group(0)}' on UI layer (use DlsiteClient.App.UiAsync)"
                    )
        self.assertEqual([], violations, "ADR-016 UI-thread blocking violations:\n" + "\n".join(violations))

    def test_program_main_has_sta_thread_attribute(self):
        """ADR-013: Program.main requires [<STAThread>] for Windows WebView2 OIDC dialog."""
        source = (APP_SRC / "Program.fs").read_text(encoding="utf-8")
        self.assertRegex(
            source,
            r"\[<STAThread>\]\s*\[<EntryPoint>\]\s*let\s+main\b",
            "Program.fs must annotate main with [<STAThread>] directly above [<EntryPoint>]",
        )

    def test_locale_files_have_no_duplicate_keys_and_match_schema(self):
        """ADR-009: ja.json and zh-TW.json must have no duplicate keys, exact key parity, and matching placeholders."""
        locale_files = sorted(LOCALES_DIR.glob("*.json"))
        self.assertEqual({"ja.json", "zh-TW.json"}, {p.name for p in locale_files})

        loaded: dict[str, dict[str, str]] = {}
        for path in locale_files:
            data, duplicates = _load_json_no_duplicates(path)
            self.assertEqual([], duplicates, f"Duplicate JSON keys in {path.name}: {duplicates}")
            empty = [k for k, v in data.items() if not v.strip()]
            self.assertEqual([], empty, f"Empty locale values in {path.name}: {empty}")
            loaded[path.name] = data

        ja = loaded["ja.json"]
        zh = loaded["zh-TW.json"]
        self.assertEqual(set(), set(ja) - set(zh), "Keys in ja.json missing from zh-TW.json")
        self.assertEqual(set(), set(zh) - set(ja), "Keys in zh-TW.json missing from ja.json")

        placeholder_re = re.compile(r"\{(\d+)(?::[^}]+)?\}")
        mismatches: list[str] = []
        for key in sorted(ja):
            ja_ph = set(placeholder_re.findall(ja[key]))
            zh_ph = set(placeholder_re.findall(zh[key]))
            if ja_ph != zh_ph:
                mismatches.append(f"{key}: ja={sorted(ja_ph)} vs zh-TW={sorted(zh_ph)}")
        self.assertEqual([], mismatches, "Format placeholder mismatches between locales:\n" + "\n".join(mismatches))

    def test_all_referenced_locale_keys_exist_in_all_locales(self):
        """ADR-009: Every static locale key referenced by App views must exist in both ja.json and zh-TW.json."""
        ja, _ = _load_json_no_duplicates(LOCALES_DIR / "ja.json")
        zh, _ = _load_json_no_duplicates(LOCALES_DIR / "zh-TW.json")

        key_patterns = [
            re.compile(r'\b(?:t|tf)\s+"([a-zA-Z0-9_.-]+)"'),
            re.compile(r'\b(?:sectionCard|settingRow|cardTitle|metaRow)\s+"([a-zA-Z0-9_.-]+)"'),
            re.compile(r'\btab\s+Page\.\w+\s+"([a-zA-Z0-9_.-]+)"'),
            re.compile(r'"((?:app|nav|auth|library|detail|downloads|launcher|settings|common|rating|update|appUpdate)\.[a-zA-Z0-9_.-]+)"'),
        ]
        # Exclude code-level error identifiers (not locale keys) and format prefixes.
        ignore = {
            "library.col.",
            "workType.",
        }

        missing: list[str] = []
        for path in sorted(APP_SRC.rglob("*.fs")):
            source = path.read_text(encoding="utf-8")
            # Remove // comments so commented examples don't false-positive.
            source_no_comments = re.sub(r"//[^\n]*", "", source)
            rel = path.relative_to(ROOT).as_posix()
            for pattern in key_patterns:
                for match in pattern.finditer(source_no_comments):
                    key = match.group(1)
                    if key in ignore or key.endswith("."):
                        continue
                    if key not in ja or key not in zh:
                        lineno = source_no_comments[: match.start()].count("\n") + 1
                        missing.append(f"{rel}:{lineno}: missing locale key '{key}'")
        self.assertEqual([], sorted(set(missing)), "Missing locale keys:\n" + "\n".join(sorted(set(missing))))

    def test_linux_target_excludes_windows_and_nest_import(self):
        """ADR-022: Linux target must not compile NestImportPrompt.fs or reference Platform.Windows."""
        fsproj = ET.parse(APP_SRC / "DlsiteClient.App.fsproj").getroot()

        nest_nodes = [
            el for el in fsproj.iter("Compile") if el.attrib.get("Include") == "NestImportPrompt.fs"
        ]
        self.assertEqual(1, len(nest_nodes), "NestImportPrompt.fs must appear once in DlsiteClient.App.fsproj")
        self.assertIn("net11.0-windows", nest_nodes[0].attrib.get("Condition", ""))

        win_refs = [
            el for el in fsproj.iter("ProjectReference")
            if "DlsiteClient.Platform.Windows" in el.attrib.get("Include", "")
        ]
        self.assertEqual(1, len(win_refs))
        self.assertIn("net11.0-windows", win_refs[0].attrib.get("Condition", ""))

        for platform_dir in (SRC / "DlsiteClient.Platform.Linux", SRC / "DlsiteClient.Platform.MacOS"):
            for path in sorted(platform_dir.rglob("*.cs")):
                source = path.read_text(encoding="utf-8")
                self.assertNotIn("DlsiteClient.Platform.Windows", source, path.name)
                self.assertNotIn("INestSettingsImporter", source, path.name)
                self.assertNotIn("settings.xml", source, path.name)

        mac_refs = [
            el for el in fsproj.iter("ProjectReference")
            if "DlsiteClient.Platform.MacOS" in el.attrib.get("Include", "")
        ]
        self.assertEqual(1, len(mac_refs))
        self.assertIn("'net11.0'", mac_refs[0].attrib.get("Condition", ""))

    def test_nest_importer_never_reads_credentials(self):
        """ADR-004: Nest settings.xml import reads libraryDirectory/cacheDirectory only, never credentials."""
        win_platform = (SRC / "DlsiteClient.Platform.Windows" / "WindowsPlatform.cs").read_text(encoding="utf-8")
        start = win_platform.index("class WindowsNestSettingsImporter")
        end = win_platform.index("class WindowsProtocolHandler", start)
        importer_code = _strip_csharp_comments(win_platform[start:end])

        self.assertIn('"libraryDirectory"', importer_code)
        self.assertIn('"cacheDirectory"', importer_code)
        for forbidden in ("session", "token", "password", "cookie", "__DLsite_SID"):
            self.assertNotIn(
                forbidden.lower(),
                importer_code.lower(),
                f"WindowsNestSettingsImporter must never touch '{forbidden}'",
            )

    def test_no_material_avalonia_references(self):
        """ADR-014: Material.Avalonia was replaced by Avalonia Simple + WabiSabi.fs."""
        for path in sorted(list(SRC.rglob("*.*proj")) + list(SRC.rglob("*.fs"))):
            text = path.read_text(encoding="utf-8")
            self.assertNotIn("Material.Avalonia", text, f"Unexpected Material.Avalonia in {path.relative_to(ROOT)}")
            self.assertNotIn("MaterialTheme", text, f"Unexpected MaterialTheme in {path.relative_to(ROOT)}")

    def test_app_json_context_registers_required_aot_types(self):
        """ADR-001: AppJsonContext must register all Core DTOs and AppSettings."""
        ctx = (SRC / "DlsiteClient.Core" / "Serialization" / "AppJsonContext.cs").read_text(encoding="utf-8")
        for expected in (
            "typeof(AppSettings)",
            "typeof(string[])",
            "typeof(List<string>)",
            "typeof(LoginResponseDto)",
            "typeof(PurchaseListResponseDto)",
            "typeof(ProductDetailEnvelopeDto)",
            "typeof(List<ProductDetailDto>)",
            "typeof(WorkTypeResponseDto)",
            "typeof(BackupMetadata)",
            "typeof(GitHubReleaseDto)",
        ):
            self.assertIn(expected, ctx, f"AppJsonContext missing [JsonSerializable({expected})]")

    def test_packaging_icon_and_msi_discoverability_contracts(self):
        """ADR-035: Real app icon assets and MSI ARP discoverability properties must stay wired."""
        import struct

        ico_path = ROOT / "packaging" / "assets" / "dlsite-client.ico"
        png_path = ROOT / "packaging" / "assets" / "dlsite-client.png"
        self.assertTrue(ico_path.is_file(), "Missing packaging/assets/dlsite-client.ico")
        self.assertTrue(png_path.is_file(), "Missing packaging/assets/dlsite-client.png")

        ico = ico_path.read_bytes()
        reserved, ico_type, count = struct.unpack("<HHH", ico[:6])
        self.assertEqual((0, 1), (reserved, ico_type))
        self.assertGreaterEqual(count, 4)
        dims = [(ico[6 + i * 16], ico[6 + i * 16 + 1]) for i in range(count)]
        self.assertIn((0, 0), dims, "ICO must contain a 256x256 frame (0x00)")

        png = png_path.read_bytes()
        self.assertTrue(png.startswith(b"\x89PNG\r\n\x1a\n"))
        w, h = struct.unpack(">II", png[16:24])
        self.assertEqual((256, 256), (w, h))

        wxs = (ROOT / "packaging" / "windows" / "Product.wxs").read_text(encoding="utf-8")
        self.assertIn('Manufacturer="Phil Lui"', wxs)
        self.assertIn('Id="AppIcon.ico"', wxs)
        self.assertIn('Id="ARPPRODUCTICON" Value="AppIcon.ico"', wxs)
        self.assertIn('Id="WixUI_InstallDir"', wxs)
        self.assertNotIn(
            'Id="ARPNOMODIFY"',
            wxs,
            "WixUI_InstallDir already defines ARPNOMODIFY=1; duplicating triggers WiX error WIX0091",
        )
        self.assertIn('Id="ARPURLINFOABOUT"', wxs)
        self.assertGreaterEqual(wxs.count('Icon="AppIcon.ico"'), 2)

        fsproj = (APP_SRC / "DlsiteClient.App.fsproj").read_text(encoding="utf-8")
        self.assertIn("<ApplicationIcon>", fsproj)
        self.assertIn("dlsite-client.ico", fsproj)

        appimage = (ROOT / "scripts" / "publish-appimage.sh").read_text(encoding="utf-8")
        self.assertIn('packaging/assets/dlsite-client.png', appimage)
        self.assertNotIn("1x1 PNG placeholder", appimage)

        macos = (ROOT / "scripts" / "publish-macos.sh").read_text(encoding="utf-8")
        self.assertIn('packaging/assets/dlsite-client.png', macos)
        self.assertIn('iconutil', macos)

        test_msi = (ROOT / "scripts" / "test-msi.ps1").read_text(encoding="utf-8")
        for prop in ("ARPPRODUCTICON", "ARPNOMODIFY", "Manufacturer", "AppIcon.ico"):
            self.assertIn(prop, test_msi)


if __name__ == "__main__":
    unittest.main(verbosity=2)
