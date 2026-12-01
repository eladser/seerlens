import hashlib
import io
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

from seerlens import cli


def make_zip(exe):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        z.writestr(exe, "bin")
    return buf.getvalue()


class CliTests(unittest.TestCase):
    def pick(self, system, machine):
        with mock.patch("platform.system", return_value=system), mock.patch("platform.machine", return_value=machine):
            return cli.pick_zip()

    def test_platform_pick(self):
        self.assertEqual(self.pick("Windows", "AMD64"), "seerlens-win-x64.zip")
        self.assertEqual(self.pick("Linux", "x86_64"), "seerlens-linux-x64.zip")
        self.assertEqual(self.pick("Darwin", "arm64"), "seerlens-osx-arm64.zip")
        self.assertIsNone(self.pick("Linux", "aarch64"))

    def test_unsupported_platform_exits_with_hint(self):
        with mock.patch("platform.system", return_value="Linux"), mock.patch("platform.machine", return_value="aarch64"):
            with self.assertRaises(SystemExit) as e:
                cli.main()
        self.assertIn("dotnet tool install", str(e.exception))
        self.assertIn("ghcr.io/eladser/seerlens", str(e.exception))

    def run_ensure(self, sums):
        data = make_zip("seerlens")
        files = {"seerlens-linux-x64.zip": data, "SHA256SUMS": sums(data).encode()}
        with tempfile.TemporaryDirectory() as home, \
                mock.patch("pathlib.Path.home", return_value=Path(home)), \
                mock.patch.object(cli, "fetch", side_effect=lambda u: files[u.rsplit("/", 1)[1]]):
            path = cli.ensure("9.9.9", "seerlens-linux-x64.zip")
            return path, home, path.exists()

    def test_checksum_mismatch_aborts(self):
        with self.assertRaises(SystemExit) as e:
            self.run_ensure(lambda d: "0" * 64 + "  seerlens-linux-x64.zip\n")
        self.assertIn("checksum mismatch", str(e.exception))

    def test_good_checksum_extracts(self):
        path, home, there = self.run_ensure(lambda d: hashlib.sha256(d).hexdigest() + "  seerlens-linux-x64.zip\n")
        self.assertEqual(path, Path(home) / ".seerlens" / "bin" / "9.9.9" / "seerlens")
        self.assertTrue(there)
