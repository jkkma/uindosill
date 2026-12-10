#!/usr/bin/env python3
"""Check the full installer and CLI release assets and record their measured digests."""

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


def verify(root: Path, version: str, commit: str) -> dict:
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?", version):
        raise ValueError("Expected a release version such as 1.0.0 or 1.0.0-rc.1.")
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

    suite = unittest.defaultTestLoader.loadTestsFromTestCase(ReleaseAssetsTests)
    return unittest.TextTestRunner(verbosity=2).run(suite).wasSuccessful()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path)
    parser.add_argument("--version")
    parser.add_argument("--commit")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--self-check", action="store_true", help="Run isolated release-asset checks.")
    args = parser.parse_args()
    if args.self_check:
        return 0 if self_check() else 1
    if any(getattr(args, name) is None for name in ("root", "version", "commit", "output")):
        parser.error("--root, --version, --commit and --output are required unless --self-check is used")
    try:
        report = verify(args.root, args.version, args.commit)
        args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")
    for asset in report["assets"]:
        print(f'{asset["name"]}: {asset["sizeBytes"]} bytes; SHA256 {asset["sha256"]}')
    print(f'Checked {len(report["assets"])} release assets.')
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
