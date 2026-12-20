import io
import json
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import patch
import xml.etree.ElementTree as ET

from full_coverage import APP, DOMAINS, PROXY, main, summarize


class FullCoverageTests(unittest.TestCase):
    def setUp(self):
        self.data = {}
        for module, extension in DOMAINS:
            method = {"Lines": {"1": 2}, "Branches": [{"Hits": 2}, {"Hits": int(extension == ".cs")}]}
            self.data.setdefault(module, {})["Sample" + extension] = {"Class": {"Method": method}}
        self.totals = {"lines-covered": "4", "lines-valid": "4", "branches-covered": "7", "branches-valid": "8"}

    def test_keeps_razor_misses_and_counts_branches_not_executions(self):
        rows = summarize(self.data, self.totals)
        self.assertEqual(1, rows["Razor"]["branches-covered"])
        self.assertEqual(2, rows["Aplicação C#"]["branches-covered"])
        self.assertEqual(7, rows["Total .NET"]["branches-covered"])
        self.assertEqual(8, rows["Total .NET"]["branches-valid"])

    def test_rejects_missing_module(self):
        del self.data[PROXY]
        with self.assertRaisesRegex(ValueError, "módulos"):
            summarize(self.data, self.totals)

    def test_rejects_empty_razor(self):
        del self.data[APP]["Sample.cshtml"]
        with self.assertRaisesRegex(ValueError, "Razor"):
            summarize(self.data, self.totals)

    def test_rejects_mismatched_totals(self):
        for key in self.totals:
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "divergentes"):
                summarize(self.data, {**self.totals, key: "100"})

    def test_rejects_unknown_source(self):
        self.data[APP]["Sample.other"] = {}
        with self.assertRaisesRegex(ValueError, "classificada"):
            summarize(self.data, self.totals)

    def test_rejects_invalid_hits(self):
        self.data[APP]["Sample.cs"]["Class"]["Method"]["Lines"]["1"] = -1
        with self.assertRaisesRegex(ValueError, "inválida"):
            summarize(self.data, self.totals)

    def test_rejects_non_integer_or_negative_branch_hits(self):
        for value in (True, 1.5, -1):
            self.data[APP]["Sample.cs"]["Class"]["Method"]["Branches"][0]["Hits"] = value
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, "inválida"):
                summarize(self.data, self.totals)

    def test_strict_cli_rejects_each_kind_of_miss_and_accepts_complete_reports(self):
        with tempfile.TemporaryDirectory() as directory, patch("sys.argv", ["full_coverage.py", directory, "--require-complete"]):
            root = Path(directory)
            method = self.data[APP]["Sample.cshtml"]["Class"]["Method"]
            for line, branch in [(1, 0), (0, 1), (1, 1)]:
                with self.subTest(line=line, branch=branch), redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
                    method["Lines"]["1"] = line
                    method["Branches"][1]["Hits"] = branch
                    self.totals["lines-covered"] = str(3 + line)
                    self.totals["branches-covered"] = str(7 + branch)
                    (root / "coverage.json").write_text(json.dumps(self.data), encoding="utf-8")
                    ET.ElementTree(ET.Element("coverage", self.totals)).write(root / "coverage.cobertura.xml")
                    if line and branch:
                        main()
                    else:
                        with self.assertRaises(SystemExit) as error:
                            main()
                        self.assertEqual(1, error.exception.code)

    def test_cli_requires_both_reports_and_prints_pending_counts(self):
        with tempfile.TemporaryDirectory() as directory, patch("sys.argv", ["full_coverage.py", directory]):
            root = Path(directory)
            (root / "coverage.json").write_text(json.dumps(self.data), encoding="utf-8-sig")
            with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                main()
            self.assertEqual(2, error.exception.code)

            (root / "coverage.cobertura.xml").write_text("<coverage", encoding="utf-8")
            with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as malformed:
                main()
            self.assertEqual(2, malformed.exception.code)

            ET.ElementTree(ET.Element("coverage", self.totals)).write(root / "coverage.cobertura.xml")
            with redirect_stdout(io.StringIO()) as output:
                main()
            self.assertIn("Razor: 1/1 linhas; 1/2 ramificações", output.getvalue())
            self.assertIn("Total .NET: 4/4 linhas; 7/8 ramificações", output.getvalue())


if __name__ == "__main__":
    unittest.main()
