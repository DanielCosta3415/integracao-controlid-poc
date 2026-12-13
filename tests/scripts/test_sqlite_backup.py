"""Run with python tests/scripts/test_sqlite_backup.py (requires a Debug build).

--protected additionally exercises EFS and CurrentUser DPAPI on a disposable
Windows profile already configured for EFS. No EF migrations or real key ring.
"""

import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing


ROOT = Path(__file__).resolve().parents[2]
TOOLS = ROOT / "tools"
PROTECTED = __name__ == "__main__" and "--protected" in sys.argv


class BackupTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="sqlite fixture ")
        self.addCleanup(temp.cleanup)
        self.work = Path(temp.name).resolve()
        self.source = self.work / "fixture.db"
        self.output = self.work / "generations"
        self.output.mkdir()

    def powershell(self, script, *args):
        subprocess.run(
            [shutil.which("pwsh.exe") or "powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy",
             "Bypass", "-File", script, *args],
            cwd=self.work, check=True, timeout=60,
            env=dict(os.environ, TEMP=str(self.work), TMP=str(self.work),
                     DOTNET_CLI_HOME=str(self.work), DOTNET_GENERATE_ASPNET_CERTIFICATE="false",
                     DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false", DOTNET_NOLOGO="1",
                     DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true",
                     CONTROLID_BACKUP_MIRROR_DIRECTORY=""),
        )

    def test_retention_decision(self):
        self.powershell(Path(__file__).with_name("sqlite-retention.ps1").resolve(), self.output)

    def snapshot(self, protected=False):
        with closing(sqlite3.connect(self.source)) as writer:
            self.assertEqual(writer.execute("PRAGMA journal_mode=WAL").fetchone(), ("wal",))
            writer.execute("PRAGMA wal_autocheckpoint=0")
            writer.execute("CREATE TABLE sample(id INTEGER PRIMARY KEY)")
            writer.execute("INSERT INTO sample VALUES (1)")
            writer.commit()
            writer.execute("BEGIN IMMEDIATE")
            writer.execute("INSERT INTO sample VALUES (2)")
            self.assertGreater(Path(str(self.source) + "-wal").stat().st_size, 0)
            self.powershell(TOOLS / "backup-sqlite.ps1", "-DatabasePath", self.source,
                            "-OutputDirectory", self.output, *([] if protected else ["-Unprotected"]))
            self.assertTrue(writer.in_transaction)
            writer.commit()
            self.assertEqual(writer.execute("SELECT count(*) FROM sample").fetchone(), (2,))

        generation, = self.output.glob("sqlite-*")
        manifest = (generation / "backup-manifest.txt").read_text(encoding="utf-8-sig").splitlines()
        self.assertIn(f"Generation={generation.name}", manifest)
        self.assertIn(f"Protected={protected}", manifest)
        self.assertIn(f"SourceDatabase={self.source}", manifest)
        return generation

    def check_copy(self, path):
        with closing(sqlite3.connect(path.as_uri() + "?immutable=1", uri=True)) as copy:
            self.assertEqual(copy.execute("PRAGMA integrity_check").fetchall(), [("ok",)])
            self.assertEqual(copy.execute("SELECT id FROM sample").fetchall(), [(1,)])

    def test_online_backup_with_pending_writer(self):
        self.check_copy(self.snapshot() / self.source.name)

    def test_dpapi_round_trip_for_synthetic_key_ring(self):
        keys = self.work / "keys"
        keys.mkdir()
        (keys / "fixture.xml").write_bytes(b"<synthetic/>")
        with closing(sqlite3.connect(self.source)) as db:
            db.execute("CREATE TABLE sample(id INTEGER PRIMARY KEY)")
        self.powershell(TOOLS / "backup-sqlite.ps1", "-DatabasePath", self.source,
                        "-OutputDirectory", self.output, "-Unprotected", "-KeyRingPath", keys)
        generation, = self.output.glob("sqlite-*")
        protected = generation / "key-ring" / "fixture.xml.protected"
        self.assertNotIn(b"<synthetic/>", protected.read_bytes())
        self.powershell(Path(__file__).with_name("sqlite-dpapi.ps1").resolve(), protected)

    @unittest.skipUnless(PROTECTED, "requires explicit --protected and EFS")
    def test_protected_round_trip(self):
        generation = self.snapshot(protected=True)
        self.assertEqual({p.name for p in generation.iterdir()},
                         {"fixture.db.protected", "backup-manifest.txt"})
        self.assertFalse(list(self.work.glob("controlid-backup-*")))
        self.powershell(Path(__file__).with_name("sqlite-protected.ps1").resolve(), generation)
        self.check_copy(self.work / "restore" / "copy.db")


if __name__ == "__main__":
    if PROTECTED:
        sys.argv.remove("--protected")
    unittest.main(verbosity=2)
