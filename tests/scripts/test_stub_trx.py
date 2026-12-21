import unittest
import xml.etree.ElementTree as ET

from test_stub_mutations import validate_report


class StubReportTests(unittest.TestCase):
    def setUp(self):
        self.root = ET.fromstring("""
            <TestRun xmlns="urn:fixture">
              <Results><UnitTestResult testName="session" outcome="Passed"/></Results>
              <ResultSummary outcome="Completed">
                <Counters total="1" executed="1" passed="1" failed="0"/>
              </ResultSummary>
            </TestRun>""")
        self.summary = self.root.find("{*}ResultSummary")

    def test_complete_run(self):
        self.assertEqual((["session"], []), validate_report(self.root, 0))

    def test_failed_run_requires_matching_exit_code(self):
        self.summary.set("outcome", "Failed")
        self.summary.find("{*}Counters").attrib.update(passed="0", failed="1")
        row = self.root.find(".//{*}UnitTestResult")
        row.set("outcome", "Failed")
        self.assertEqual((["session"], [row]), validate_report(self.root, 1))
        with self.assertRaises(RuntimeError):
            validate_report(self.root, 0)

    def test_incomplete_counters(self):
        self.summary.find("{*}Counters").set("total", "2")
        with self.assertRaises(RuntimeError):
            validate_report(self.root, 0)

    def test_aborted_run(self):
        self.summary.set("outcome", "Aborted")
        with self.assertRaises(RuntimeError):
            validate_report(self.root, 0)

    def test_runner_error_despite_passing_results(self):
        ET.SubElement(self.summary, "RunInfo", outcome="Error")
        with self.assertRaises(RuntimeError):
            validate_report(self.root, 0)


if __name__ == "__main__":
    unittest.main()
