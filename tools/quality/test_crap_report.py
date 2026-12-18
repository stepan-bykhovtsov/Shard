#!/usr/bin/env python3
"""Unit tests for tools/quality/crap_report.py."""

from __future__ import annotations

import contextlib
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import crap_report  # noqa: E402


SAMPLE_OPENCOVER = """<?xml version="1.0" encoding="utf-8"?>
<CoverageSession>
  <Modules>
    <Module hash="AAA">
      <ModuleName>Shard.Compiler</ModuleName>
      <Classes>
        <Class>
          <FullName>Shard.Compiler.Foo</FullName>
          <Methods>
            <Method cyclomaticComplexity="10" sequenceCoverage="100">
              <Summary numSequencePoints="10" visitedSequencePoints="10" sequenceCoverage="100" />
              <Name>System.Void Shard.Compiler.Foo::Covered()</Name>
            </Method>
            <Method cyclomaticComplexity="10" sequenceCoverage="0">
              <Summary numSequencePoints="5" visitedSequencePoints="0" sequenceCoverage="0" />
              <Name>System.Void Shard.Compiler.Foo::Uncovered()</Name>
            </Method>
            <Method cyclomaticComplexity="4" sequenceCoverage="50">
              <Name>System.Void Shard.Compiler.Foo::HalfNoSummary()</Name>
            </Method>
            <Method skippedDueTo="Filter" cyclomaticComplexity="99" sequenceCoverage="0">
              <Name>System.Void Shard.Compiler.Foo::Skipped()</Name>
            </Method>
          </Methods>
        </Class>
      </Classes>
    </Module>
  </Modules>
</CoverageSession>
"""

SAMPLE_JACOCO = """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<report name="Shard.IntelliJ">
  <package name="dev/shard/intellij/psi">
    <class name="dev/shard/intellij/psi/ShardParser" sourcefilename="ShardParser.kt">
      <method name="parseFile" desc="()V" line="10">
        <counter type="INSTRUCTION" missed="0" covered="20"/>
        <counter type="LINE" missed="0" covered="5"/>
        <counter type="COMPLEXITY" missed="0" covered="3"/>
      </method>
      <method name="parseComplex" desc="(I)Z" line="30">
        <counter type="INSTRUCTION" missed="30" covered="10"/>
        <counter type="LINE" missed="6" covered="2"/>
        <counter type="COMPLEXITY" missed="4" covered="2"/>
      </method>
      <method name="instructionFallback" desc="()V" line="50">
        <counter type="INSTRUCTION" missed="2" covered="2"/>
        <counter type="COMPLEXITY" missed="2" covered="0"/>
      </method>
    </class>
  </package>
</report>
"""


class CrapReportTests(unittest.TestCase):
    def test_compute_crap_exact_formula(self) -> None:
        self.assertAlmostEqual(crap_report.compute_crap(10, 1.0), 10.0)
        self.assertAlmostEqual(crap_report.compute_crap(10, 0.0), 110.0)
        self.assertAlmostEqual(crap_report.compute_crap(1, 0.0), 2.0)
        # comp=4, cov=0.5 -> 16 * 0.125 + 4 = 6.0
        self.assertAlmostEqual(crap_report.compute_crap(4, 0.5), 6.0)
        # Out-of-bounds coverage gets clamped to [0, 1]
        self.assertAlmostEqual(crap_report.compute_crap(5, 1.5), 5.0)
        self.assertAlmostEqual(crap_report.compute_crap(5, -0.5), 30.0)

    def test_parse_opencover_xml(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "coverage.opencover.xml"
            xml_path.write_text(SAMPLE_OPENCOVER, encoding="utf-8")

            metrics = crap_report.parse_opencover_xml(xml_path)
            self.assertEqual(len(metrics), 3)
            by_name = {m.name: m for m in metrics}
            self.assertAlmostEqual(by_name["System.Void Shard.Compiler.Foo::Covered()"].crap, 10.0)
            self.assertAlmostEqual(by_name["System.Void Shard.Compiler.Foo::Uncovered()"].crap, 110.0)
            self.assertAlmostEqual(by_name["System.Void Shard.Compiler.Foo::HalfNoSummary()"].crap, 6.0)

    def test_parse_jacoco_xml(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            xml_path = Path(tmp) / "jacocoTestReport.xml"
            xml_path.write_text(SAMPLE_JACOCO, encoding="utf-8")

            metrics = crap_report.parse_jacoco_xml(xml_path)
            self.assertEqual(len(metrics), 3)
            by_name = {m.name: m for m in metrics}

            m1 = by_name["dev.shard.intellij.psi.ShardParser::parseFile()V"]
            self.assertEqual(m1.module, "dev.shard.intellij.psi")
            self.assertEqual(m1.complexity, 3)
            self.assertAlmostEqual(m1.coverage, 1.0)
            self.assertAlmostEqual(m1.crap, 3.0)

            # comp = 4+2 = 6, line cov = 2/8 = 0.25 -> 36 * (0.75^3) + 6 = 36 * 0.421875 + 6 = 21.1875
            m2 = by_name["dev.shard.intellij.psi.ShardParser::parseComplex(I)Z"]
            self.assertEqual(m2.complexity, 6)
            self.assertAlmostEqual(m2.coverage, 0.25)
            self.assertAlmostEqual(m2.crap, 21.1875)

            # comp = 2, instruction cov = 2/4 = 0.5 -> 4 * 0.125 + 2 = 2.5
            m3 = by_name["dev.shard.intellij.psi.ShardParser::instructionFallback()V"]
            self.assertEqual(m3.complexity, 2)
            self.assertAlmostEqual(m3.coverage, 0.5)
            self.assertAlmostEqual(m3.crap, 2.5)

    def test_cli_combined_and_threshold_exit_codes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            oc_path = Path(tmp) / "coverage.opencover.xml"
            jc_path = Path(tmp) / "jacocoTestReport.xml"
            json_out = Path(tmp) / "out.json"
            oc_path.write_text(SAMPLE_OPENCOVER, encoding="utf-8")
            jc_path.write_text(SAMPLE_JACOCO, encoding="utf-8")

            buf_out = io.StringIO()
            buf_err = io.StringIO()
            with contextlib.redirect_stdout(buf_out), contextlib.redirect_stderr(buf_err):
                rc_ok = crap_report.main(
                    [
                        "--opencover",
                        str(oc_path),
                        "--jacoco",
                        str(jc_path),
                        "--threshold",
                        "200",
                        "--fail-on-threshold",
                        "--json-out",
                        str(json_out),
                    ]
                )
            self.assertEqual(rc_ok, 0)
            self.assertIn("Summary (all): methods=6, CRAP>=10=3, CRAP>=30=1, CRAP>=200=0", buf_out.getvalue())

            data = json.loads(json_out.read_text(encoding="utf-8"))
            self.assertEqual(data["summary"]["total_methods"], 6)
            self.assertEqual(data["summary"]["count_ge_10"], 3)
            self.assertAlmostEqual(data["summary"]["max_crap"], 110.0)

            buf_out2 = io.StringIO()
            buf_err2 = io.StringIO()
            with contextlib.redirect_stdout(buf_out2), contextlib.redirect_stderr(buf_err2):
                rc_fail = crap_report.main(
                    [
                        "--opencover",
                        str(oc_path),
                        "--jacoco",
                        str(jc_path),
                        "--threshold",
                        "30",
                        "--fail-on-threshold",
                    ]
                )
            self.assertEqual(rc_fail, 1)
            self.assertIn("1 method(s) have CRAP >= 30", buf_err2.getvalue())


if __name__ == "__main__":
    unittest.main()
