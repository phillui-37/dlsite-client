#!/usr/bin/env python3
"""Validate manifest version consistency and optional release tag alignment."""

from __future__ import annotations

import argparse
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

ROOT = pathlib.Path(__file__).resolve().parents[1]
FSPROJ_REL = pathlib.Path("src/DlsiteClient.App/DlsiteClient.App.fsproj")
WXS_REL = pathlib.Path("packaging/windows/Product.wxs")

SEMVER_RE = re.compile(
    r"^(?P<major>0|[1-9]\d*)\.(?P<minor>0|[1-9]\d*)\.(?P<patch>0|[1-9]\d*)"
    r"(?:-(?P<prerelease>(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)"
    r"(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?$"
)


def load_manifest_versions(repo_root: pathlib.Path = ROOT) -> tuple[str, str]:
    fsproj_path = repo_root / FSPROJ_REL
    wxs_path = repo_root / WXS_REL

    fsproj_root = ET.parse(fsproj_path).getroot()
    versions = [
        (el.text or "").strip()
        for el in fsproj_root.iter("Version")
        if (el.text or "").strip()
    ]
    if len(versions) != 1:
        raise ValueError(f"Expected exactly one <Version> in {FSPROJ_REL}, found {len(versions)}")
    app_version = versions[0]

    wxs_root = ET.parse(wxs_path).getroot()
    packages = [el for el in wxs_root.iter() if el.tag.endswith("}Package") or el.tag == "Package"]
    if len(packages) != 1:
        raise ValueError(f"Expected exactly one <Package> in {WXS_REL}, found {len(packages)}")
    wxs_version = (packages[0].attrib.get("Version") or "").strip()
    if not wxs_version:
        raise ValueError(f"Missing Version attribute on <Package> in {WXS_REL}")

    return app_version, wxs_version


def validate_versions(
    app_version: str,
    wxs_version: str,
    tag: str | None = None,
) -> tuple[dict[str, str], list[str]]:
    errors: list[str] = []
    match = SEMVER_RE.fullmatch(app_version)
    if not match:
        errors.append(
            f"{FSPROJ_REL}: invalid SemVer '{app_version}' (expected Major.Minor.Patch[-prerelease])"
        )
        return {}, errors

    major = int(match.group("major"))
    minor = int(match.group("minor"))
    patch = int(match.group("patch"))
    prerelease = match.group("prerelease")
    msi_version = f"{major}.{minor}.{patch}"

    if major > 255 or minor > 255 or patch > 65535:
        errors.append(
            f"{FSPROJ_REL}: core version '{msi_version}' exceeds Windows Installer limits (255.255.65535)"
        )

    if wxs_version != msi_version:
        errors.append(
            f"{WXS_REL}: Version='{wxs_version}' does not match {FSPROJ_REL} numeric core '{msi_version}'"
        )

    if tag is not None:
        normalized = tag.strip()
        if normalized.startswith("refs/tags/"):
            normalized = normalized[len("refs/tags/") :]
        if not normalized.startswith("v"):
            errors.append(f"Release tag '{tag}' must start with 'v'")
        else:
            tag_version = normalized[1:]
            if not SEMVER_RE.fullmatch(tag_version):
                errors.append(f"Release tag '{tag}' is not a valid vMajor.Minor.Patch[-prerelease] tag")
            elif tag_version != app_version:
                errors.append(
                    f"Release tag '{tag}' ({tag_version}) does not match {FSPROJ_REL} <Version>{app_version}</Version>"
                )

    metadata = {
        "app_version": app_version,
        "msi_version": msi_version,
        "is_prerelease": "true" if prerelease else "false",
        "msi_filename": f"DlsiteClient-{app_version}-win-x64.msi",
        "appimage_filename": f"DlsiteClient-{app_version}-linux-x64.AppImage",
        "dmg_filename": f"DlsiteClient-{app_version}-macos-arm64.dmg",
    }
    return metadata, errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate DLsite Client release version consistency.")
    parser.add_argument("--repo-root", type=pathlib.Path, default=ROOT)
    parser.add_argument("--tag", help="Release tag or ref (e.g. v1.0.0 or refs/tags/v1.0.0)")
    parser.add_argument("--github-output", type=pathlib.Path, help="Append step outputs to GITHUB_OUTPUT file")
    parser.add_argument("--print-version", action="store_true", help="Print only app_version to stdout")
    parser.add_argument("--print-core-version", action="store_true", help="Print only numeric core version (Major.Minor.Patch) to stdout")
    args = parser.parse_args(argv)

    try:
        app_version, wxs_version = load_manifest_versions(args.repo_root)
    except (OSError, ET.ParseError, ValueError) as exc:
        print(f"release-version: {exc}", file=sys.stderr)
        return 1

    metadata, errors = validate_versions(app_version, wxs_version, tag=args.tag)
    if errors:
        for err in errors:
            print(f"release-version: {err}", file=sys.stderr)
        return 1

    if args.github_output:
        with args.github_output.open("a", encoding="utf-8", newline="\n") as fh:
            for key, value in metadata.items():
                fh.write(f"{key}={value}\n")

    if args.print_version:
        print(metadata["app_version"])
    elif args.print_core_version:
        print(metadata["msi_version"])
    else:
        tag_note = f" matches tag {args.tag}" if args.tag else ""
        print(
            f"release-version: OK (app={metadata['app_version']}, msi={metadata['msi_version']}, "
            f"prerelease={metadata['is_prerelease']}{tag_note})"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
