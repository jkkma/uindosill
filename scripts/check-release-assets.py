#!/usr/bin/env python3
"""Record local release digests or verify them against GitHub release metadata."""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import re


ASSET_LIMIT = 2 * 1024**3
RELEASE_ASSETS = (
    "UindosillDesktop-win-Setup.exe",
    "UindosillDesktop-win-cuda-Setup.exe",
    "uindosill-cli-win-x64.zip",
    "uindosill-python-win-x64.zip",
)
REPORT_NAME = "release-verification.json"
NUMBER = r"(?:0|[1-9][0-9]*)"
IDENTIFIER = rf"(?:{NUMBER}|[0-9]*[A-Za-z-][0-9A-Za-z-]*)"
VERSION = rf"{NUMBER}\.{NUMBER}\.{NUMBER}(?:-{IDENTIFIER}(?:\.{IDENTIFIER})*)?"
CUDA_PART = r"uindosill-python-cuda-win-x64\.zip\.[0-9]{3}"


def validate_version(version: str) -> None:
    if not re.fullmatch(VERSION, version):
        raise ValueError("Expected a release version such as 1.0.0 or 1.0.0-rc.1.")
    if any(len(part) > 5 or int(part) > 65535 for part in version.split("-")[0].split(".")):
        raise ValueError("Numeric version components must fit in Windows version resources (0 through 65535).")


def verify(root: Path, version: str, commit: str) -> dict:
    validate_version(version)
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise ValueError("Expected the full Git commit SHA.")

    assets = []
    for name in sorted(RELEASE_ASSETS):
        path = root / name
        if not path.is_file():
            raise ValueError(f"{name}: required release file is missing.")
        size = path.stat().st_size
        if not 0 < size < ASSET_LIMIT:
            raise ValueError(f"{name}: {size} bytes; expected a nonempty file below 2 GiB.")
        sha1, sha256 = hashlib.sha1(), hashlib.sha256()
        with path.open("rb") as stream:
            while chunk := stream.read(4 * 1024**2):
                sha1.update(chunk)
                sha256.update(chunk)
        assets.append({
            "name": name,
            "sizeBytes": size,
            "sha1": sha1.hexdigest(),
            "sha256": sha256.hexdigest(),
        })

    return {"schema": 1, "version": version, "commit": commit, "assets": assets}


def load_report(root: Path, version: str, commit: str) -> dict[str, dict]:
    report_path = root / REPORT_NAME
    contents = report_path.read_bytes()
    report = json.loads(contents)
    if (report["schema"], report["version"], report["commit"]) != (1, version, commit):
        raise ValueError("The local asset report belongs to a different version, commit, or schema.")
    entries = report["assets"]
    if sorted(entry["name"] for entry in entries) != sorted(RELEASE_ASSETS):
        raise ValueError("The local report does not contain the required release files exactly once.")
    expected = {entry["name"]: entry for entry in entries}
    expected[REPORT_NAME] = {"sizeBytes": len(contents), "sha256": hashlib.sha256(contents).hexdigest()}
    return expected


def verify_remote(
    state: dict, expected: dict[str, dict], repo: str, version: str, commit: str, draft: bool,
    cuda_manifest: Path | None = None,
) -> None:
    tag = f"v{version}"
    if (state["draft"] is not draft or state["tag_name"] != tag or state["target_commitish"] != commit
            or state["prerelease"] is not ("-" in version)):
        raise ValueError(f"GitHub release {tag} has the wrong state, version, channel or commit.")

    entries = state["assets"]
    assets = {entry["name"]: entry for entry in entries}
    if len(assets) != len(entries):
        raise ValueError(f"GitHub release {tag} contains duplicate asset names.")

    expected = expected.copy()
    if cuda_manifest is not None:
        contents = cuda_manifest.read_bytes()
        parts = json.loads(contents)["parts"]
        part_names = [part["fileName"] for part in parts]
        if (not parts or len(set(part_names)) != len(parts)
                or any(not re.fullmatch(CUDA_PART, name) for name in part_names)):
            raise ValueError("The CUDA manifest has invalid part names.")
        expected.update(zip(part_names, parts))
        expected["manifest.json"] = {"sizeBytes": len(contents), "sha256": hashlib.sha256(contents).hexdigest()}

    missing = sorted(expected.keys() - assets.keys())
    unexpected = sorted(assets.keys() - expected.keys())
    if missing or unexpected:
        raise ValueError(f"GitHub release {tag} has missing assets {missing} or unexpected assets {unexpected}.")

    browser_base = f"https://github.com/{repo}/releases/download/"
    api_base = f"https://api.github.com/repos/{repo}/releases/assets/"
    for name, entry in sorted(expected.items()):
        asset = assets[name]
        url = asset["browser_download_url"]
        expected_url = f"{browser_base}{tag}/{name}"
        # Draft download links can use GitHub's temporary untagged identifier.
        draft_url = rf"{re.escape(browser_base)}untagged-[0-9a-f]+/{re.escape(name)}"
        if (asset["url"] != f'{api_base}{asset["id"]}'
                or not (url == expected_url or (draft and re.fullmatch(draft_url, url)))):
            raise ValueError(f"{name}: GitHub reported an unexpected download URL.")
        if asset["state"] != "uploaded":
            raise ValueError(f"{name}: GitHub upload is incomplete.")
        size = entry["sizeBytes"]
        if not 0 < size < ASSET_LIMIT or asset["size"] != size:
            raise ValueError(f"{name}: GitHub uploaded size does not match the manifest.")
        if asset["digest"] != f'sha256:{entry["sha256"]}':
            raise ValueError(f"{name}: GitHub uploaded SHA-256 does not match the manifest.")
        print(f'{name}: {size} bytes; SHA256 {entry["sha256"]}')


def self_check() -> bool:
    import tempfile
    import unittest
    from unittest.mock import patch

    class ReleaseAssetsTests(unittest.TestCase):
        version = "1.0.1-rc.2"
        commit = "0123456789abcdef0123456789abcdef01234567"

        def setUp(self):
            scratch = tempfile.TemporaryDirectory(prefix="uindosill-release-assets-")
            self.addCleanup(scratch.cleanup)
            self.root = Path(scratch.name)
            for name in RELEASE_ASSETS:
                (self.root / name).write_bytes(name.encode())

        def test_records_the_exact_release_assets_and_their_bytes(self):
            (self.root / "UindosillDesktop-1.0.0-full.nupkg").touch()
            (self.root / "releases.win.json").touch()
            report = verify(self.root, self.version, self.commit)
            self.assertEqual(report["version"], self.version)
            self.assertEqual(report["commit"], self.commit)
            self.assertEqual([asset["name"] for asset in report["assets"]], sorted(RELEASE_ASSETS))
            for asset in report["assets"]:
                payload = asset["name"].encode()
                self.assertEqual(asset["sizeBytes"], len(payload))
                self.assertEqual(asset["sha1"], hashlib.sha1(payload).hexdigest())
                self.assertEqual(asset["sha256"], hashlib.sha256(payload).hexdigest())

        def test_missing_installer_cannot_be_replaced_with_a_stale_name(self):
            (self.root / RELEASE_ASSETS[0]).rename(self.root / "UindosillDesktop-Setup.exe")
            with self.assertRaisesRegex(ValueError, "required release file is missing"):
                verify(self.root, self.version, self.commit)

        def test_empty_files_are_rejected(self):
            (self.root / RELEASE_ASSETS[0]).write_bytes(b"")
            with self.assertRaisesRegex(ValueError, "expected a nonempty file"):
                verify(self.root, self.version, self.commit)

        def test_limit_is_exclusive(self):
            limit = max(map(len, RELEASE_ASSETS))
            with patch.dict(verify.__globals__, ASSET_LIMIT=limit):
                with self.assertRaisesRegex(ValueError, "expected a nonempty file below 2 GiB"):
                    verify(self.root, self.version, self.commit)

        def test_invalid_provenance_is_rejected(self):
            with self.assertRaisesRegex(ValueError, "Expected a release version"):
                verify(self.root, "../1.0.1", self.commit)
            with self.assertRaisesRegex(ValueError, "Expected the full Git commit SHA"):
                verify(self.root, self.version, "abcdef")

        def test_version_uses_semver_without_build_metadata(self):
            for version in ("0.0.0", "1.0.0-rc.10", "1.0.0-01a", "65535.0.0"):
                validate_version(version)
            for version in ("01.0.0", "1.0.0-", "1.0.0-rc..1", "1.0.0-rc.01",
                            "1.0.0+local", "1.0.0\nlatest", "65536.0.0"):
                with self.subTest(version=version), self.assertRaises(ValueError):
                    validate_version(version)

        def remote_fixture(self):
            report = verify(self.root, self.version, self.commit)
            (self.root / REPORT_NAME).write_text(json.dumps(report), encoding="utf-8")
            expected = load_report(self.root, self.version, self.commit)
            tag = f"v{self.version}"
            repo = "owner/repo"
            state = {"draft": True, "tag_name": tag, "target_commitish": self.commit,
                     "prerelease": True, "assets": []}
            for asset_id, (name, entry) in enumerate(expected.items(), start=10):
                state["assets"].append({
                    "name": name, "id": asset_id, "state": "uploaded", "size": entry["sizeBytes"],
                    "digest": f'sha256:{entry["sha256"]}',
                    "url": f"https://api.github.com/repos/{repo}/releases/assets/{asset_id}",
                    "browser_download_url": f"https://github.com/{repo}/releases/download/{tag}/{name}",
                })
            return state, expected, repo

        def test_verifies_every_asset_including_report(self):
            state, expected, repo = self.remote_fixture()
            verify_remote(state, expected, repo, self.version, self.commit, draft=True)
            state["assets"][-1]["digest"] = "sha256:" + "0" * 64
            with self.assertRaisesRegex(ValueError, r"release-verification\.json: .*SHA-256"):
                verify_remote(state, expected, repo, self.version, self.commit, draft=True)

        def test_rejects_wrong_release_and_upload_metadata(self):
            state, expected, repo = self.remote_fixture()
            with self.assertRaisesRegex(ValueError, "wrong state"):
                verify_remote(state, expected, repo, self.version, self.commit, draft=False)
            asset = state["assets"][0]
            for attribute, bad in (("state", "starter"), ("size", 0), ("digest", None),
                                   ("browser_download_url", "https://github.com/other/repo/asset"),
                                   ("url", "https://api.github.com/repos/owner/repo/releases/assets/0")):
                with self.subTest(attribute=attribute), patch.dict(asset, {attribute: bad}):
                    with self.assertRaises(ValueError):
                        verify_remote(state, expected, repo, self.version, self.commit, draft=True)
            state["assets"].pop()
            with self.assertRaisesRegex(ValueError, "missing assets"):
                verify_remote(state, expected, repo, self.version, self.commit, draft=True)

        def test_prepared_cuda_parts_need_their_manifest(self):
            state, expected, repo = self.remote_fixture()
            part_name = "uindosill-python-cuda-win-x64.zip.001"
            payload = b"part of a prepared CUDA pack"
            part = {"fileName": part_name, "sizeBytes": len(payload), "sha256": hashlib.sha256(payload).hexdigest()}
            manifest = self.root / "manifest.json"
            manifest.write_text(json.dumps({"parts": [part]}), encoding="utf-8")
            for i, (name, content) in enumerate(((part_name, payload), (manifest.name, manifest.read_bytes())), 100):
                state["assets"].append({
                    "name": name, "id": i, "state": "uploaded", "size": len(content),
                    "digest": f"sha256:{hashlib.sha256(content).hexdigest()}",
                    "url": f"https://api.github.com/repos/{repo}/releases/assets/{i}",
                    "browser_download_url": f"https://github.com/{repo}/releases/download/untagged-0123/{name}",
                })
            with self.assertRaisesRegex(ValueError, "unexpected assets"):
                verify_remote(state, expected, repo, self.version, self.commit, draft=True)
            verify_remote(state, expected, repo, self.version, self.commit, draft=True, cuda_manifest=manifest)
            state["assets"][-2]["size"] += 1
            with self.assertRaisesRegex(ValueError, "does not match the manifest"):
                verify_remote(state, expected, repo, self.version, self.commit, draft=True, cuda_manifest=manifest)

    suite = unittest.defaultTestLoader.loadTestsFromTestCase(ReleaseAssetsTests)
    return unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path)
    parser.add_argument("--version")
    parser.add_argument("--commit")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--output", type=Path, help="Write a report for the local build.")
    mode.add_argument("--release-state", type=Path, help="Verify the REST release response against the local report.")
    mode.add_argument("--self-check", action="store_true", help="Run isolated release-asset checks.")
    mode.add_argument("--validate-version", help="Validate a version before starting the build.")
    parser.add_argument("--repo", help="GitHub owner/repository for REST verification.")
    parser.add_argument("--published", action="store_true", help="Expect a published release instead of a draft.")
    parser.add_argument("--cuda-manifest", type=Path, help="Read-back manifest for a separately prepared CUDA pack.")
    args = parser.parse_args()
    if args.self_check:
        return 0 if self_check() else 1
    try:
        if args.validate_version is not None:
            validate_version(args.validate_version)
            return 0
        if not all((args.root, args.version, args.commit)):
            parser.error("--root, --version and --commit are required to check release assets")
        if args.release_state:
            if not args.repo:
                parser.error("--repo is required to check the assets on GitHub")
            state = json.loads(args.release_state.read_text(encoding="utf-8-sig"))
            verify_remote(state, load_report(args.root, args.version, args.commit), args.repo,
                          args.version, args.commit, not args.published, args.cuda_manifest)
            return 0
        report = verify(args.root, args.version, args.commit)
        args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    except (OSError, ValueError, KeyError, TypeError) as error:
        parser.exit(1, f"{error}\n")
    for asset in report["assets"]:
        print(f'{asset["name"]}: {asset["sizeBytes"]} bytes; SHA256 {asset["sha256"]}')
    print(f'Checked {len(report["assets"])} release assets.')
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
