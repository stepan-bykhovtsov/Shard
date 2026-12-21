"""Tests for `sys_tests/` mini-project loading and sidecar inference."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from shard_ml.parsers.sys_tests_loader import load_sys_test_projects


class SysTestsLoaderTests(unittest.TestCase):
    def test_infers_expect_from_sidecars_and_handles_multi_file_projects(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            # 1. Multi-file project with test.json and *.tests.shard
            mf = root / "sys_tests" / "v0.2" / "basic" / "pass" / "multi"
            (mf / "math").mkdir(parents=True)
            (mf / "test.json").write_text(
                json.dumps({"expect": "run", "description": "Multi-file sample"}),
                encoding="utf-8",
            )
            (mf / "main.shard").write_text("fun main() {}\n", encoding="utf-8")
            (mf / "math" / "calc.shard").write_text("fun add(int a, int b) -> int = a + b\n", encoding="utf-8")
            (mf / "math" / "calc.tests.shard").write_text('test "t" {}\n', encoding="utf-8")

            # 2. Inferred compile_fail from errors.txt
            cf = root / "sys_tests" / "v0.2" / "basic" / "fails" / "err"
            cf.mkdir(parents=True)
            (cf / "main.shard").write_text("fun main() { nope() }\n", encoding="utf-8")
            (cf / "errors.txt").write_text("error[E_COMPILE]: main.shard:1: Unknown 'nope'\n", encoding="utf-8")

            # 3. Inferred panic in v0.3
            pn = root / "sys_tests" / "v0.3" / "basic" / "panics" / "boom"
            pn.mkdir(parents=True)
            (pn / "main.shard").write_text('fun main() { panic("boom") }\n', encoding="utf-8")
            (pn / "panic.txt").write_text("panic: boom\n", encoding="utf-8")

            all_projects = load_sys_test_projects(root, include_test_files=False)
            self.assertEqual(len(all_projects), 3)

            by_id = {p.project_id: p for p in all_projects}
            multi = by_id["v0.2/basic/pass/multi"]
            self.assertEqual(multi.expect, "run")
            self.assertEqual(len(multi.files), 2)

            err_proj = by_id["v0.2/basic/fails/err"]
            self.assertEqual(err_proj.expect, "compile_fail")
            self.assertEqual(len(err_proj.expected_errors), 1)

            panic_proj = by_id["v0.3/basic/panics/boom"]
            self.assertEqual(panic_proj.expect, "panic")
            self.assertEqual(panic_proj.panic_message, "boom")

            only_v02 = load_sys_test_projects(root, versions=("v0.2",), include_test_files=True)
            self.assertEqual(len(only_v02), 2)
            multi_v02 = next(p for p in only_v02 if p.test_name == "multi")
            self.assertEqual(len(multi_v02.files), 3)


if __name__ == "__main__":
    unittest.main()
