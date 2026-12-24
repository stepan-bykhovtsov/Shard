"""Tests for Shard ML inline comment annotation parsing."""

from __future__ import annotations

import unittest

from shard_ml.models import SysTestProject
from shard_ml.parsers.shard_annotations import parse_shard_file_annotations


def _make_project(expect: str = "run") -> SysTestProject:
    return SysTestProject(
        project_id="v0.2/sample/group/demo",
        language_version="v0.2",
        group="sample",
        subgroup="group",
        test_name="demo",
        dir_path="sys_tests/v0.2/sample/group/demo",
        expect=expect,
        exit_code=0,
        description=None,
        has_manifest=True,
        stdin_text=None,
        stdout_text=None,
        stderr_text=None,
        expected_errors=(),
        expected_warnings=(),
        panic_message=None,
        files=(),
    )


class ShardAnnotationsTests(unittest.TestCase):
    def test_parses_nested_library_members_and_mut_fun(self) -> None:
        source = """import stl/*

// # Description
// Util library for formatting
// # Shard
// Libraries group immutable static helpers.
library StringManip {
    // #Description
    // Escapes a string with interpolation {str}.
    //
    // # Shard-explanation
    // Uses SerializationOptions capability via `with`.
    mut fun escapeString(string str) -> string with SerializationOptions opt {
        val x = String::fromInt(42)
        return "{x}:{str}"
    }

    fun helper(int a) -> int = a + 1
}
"""
        parsed = parse_shard_file_annotations(source, "util.shard", _make_project())
        by_name = {s.name: s for s in parsed.symbols}
        self.assertIn("StringManip", by_name)
        self.assertIn("escapeString", by_name)
        self.assertIn("helper", by_name)

        lib = by_name["StringManip"]
        self.assertEqual(lib.decl_kind, "library")
        self.assertIsNone(lib.parent_symbol)
        self.assertEqual(lib.description, "Util library for formatting")
        self.assertIn("Libraries group", lib.shard_analysis or "")
        self.assertNotIn("# Description", lib.code_clean)

        esc = by_name["escapeString"]
        self.assertEqual(esc.decl_kind, "fun")
        self.assertEqual(esc.parent_symbol, "StringManip")
        self.assertIn("Escapes a string", esc.description or "")
        self.assertIn("SerializationOptions", esc.shard_analysis or "")
        self.assertIn("String::fromInt(42)", esc.code_clean)
        self.assertNotIn("#Description", esc.code_clean)
        self.assertNotIn("helper", esc.code_clean)

        helper = by_name["helper"]
        self.assertFalse(helper.has_any_annotation)
        self.assertEqual(parsed.total_declarations, 3)
        self.assertEqual(parsed.annotated_declarations, 2)

    def test_parses_file_shard_analysis_and_expression_body(self) -> None:
        source = """
// # File shard-analysis
// First overload shadows the second one.

fun pick(int? x) -> int = x ?: 0
fun pick(int x) -> int = x
"""
        parsed = parse_shard_file_annotations(source, "main.shard", _make_project("compile_pass"))
        self.assertEqual(len(parsed.file_annotations), 1)
        fa = parsed.file_annotations[0]
        self.assertIn("First overload shadows", fa.analysis_text)
        self.assertNotIn("# File shard-analysis", fa.file_code_clean)
        self.assertEqual(len(parsed.symbols), 2)
        self.assertEqual(parsed.symbols[0].code_clean, "fun pick(int? x) -> int = x ?: 0")

    def test_reports_duplicate_description_unknown_tag_and_unattached(self) -> None:
        source = """// # Description
// Returns hello string for demo purposes.
fun first() -> string = "hello"

// # Description
// Returns hello string for demo purposes.
fun second() -> string = "hello"

// # AuthorNote
// Unknown custom tag.
fun third() -> void {
}

// # Description
// Trailing orphaned comment.
"""
        parsed = parse_shard_file_annotations(source, "main.shard", _make_project())
        codes = {issue.code for issue in parsed.issues}
        self.assertIn("duplicate_description_in_file", codes)
        self.assertIn("unknown_annotation_tag", codes)
        self.assertIn("unattached_annotation", codes)

    def test_does_not_treat_double_colon_or_braces_in_strings_as_decls(self) -> None:
        source = """fun demo(string name) -> string {
    val msg = "brace } inside {name}"
    val num = String::fromInt(1)
    return "{msg}:{num}"
}
"""
        parsed = parse_shard_file_annotations(source, "demo.shard", _make_project())
        self.assertEqual(len(parsed.symbols), 1)
        self.assertEqual(parsed.symbols[0].end_line, 5)
        self.assertIn('return "{msg}:{num}"', parsed.symbols[0].code_clean)

    def test_parses_nested_generic_impl_bounds_and_ignores_block_comment_decls(self) -> None:
        source = """// # Description
// Default implementation of IterableExpectation with nested generic constraint.
// # Shard
// Uses constrained type parameter `<V, T : Iterable<V>>`.
Default<V, T : Iterable<V>>:IterableExpectation<V, T>(T actual) {
    // # Description
    // Checks whether actual contains expected item.
    fun toContain(V expected) -> bool = true
}

/*
interface CommentedOut {
    fun fake() -> int
}
*/
"""
        parsed = parse_shard_file_annotations(source, "exp.shard", _make_project("compile_pass"))
        self.assertEqual(parsed.issues, ())
        self.assertEqual(parsed.total_declarations, 2)
        self.assertEqual(parsed.annotated_declarations, 2)
        by_name = {s.name: s for s in parsed.symbols}
        self.assertIn("Default<V,T:Iterable<V>>:IterableExpectation", by_name)
        self.assertIn("toContain", by_name)
        self.assertEqual(
            by_name["toContain"].parent_symbol,
            "Default<V,T:Iterable<V>>:IterableExpectation",
        )
        self.assertNotIn("CommentedOut", by_name)
        self.assertNotIn("fake", by_name)


if __name__ == "__main__":
    unittest.main()
