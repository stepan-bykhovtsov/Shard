"""Tests for prompt routing, deduplication, leakage-free splitting, and quality audit."""

from __future__ import annotations

import unittest

from shard_ml.config import PromptsConfig, SplitConfig
from shard_ml.models import AnnotatedSymbol, FileAnnotation, SftExample, SysTestFile, SysTestProject
from shard_ml.processing.dedup import deduplicate_examples
from shard_ml.processing.prompt_templates import (
    build_file_annotation_examples,
    build_symbol_examples,
)
from shard_ml.processing.quality import audit_dataset
from shard_ml.processing.splitting import assign_grouped_splits

_PROMPTS = PromptsConfig(
    system_ru="SYS_RU",
    system_en="SYS_EN",
    generate_description_to_code=True,
)


def _symbol(expect: str, errors: tuple[str, ...] = (), panic_message: str | None = None) -> AnnotatedSymbol:
    return AnnotatedSymbol(
        symbol_id="sym:1",
        project_id=f"v0.2/g/s/{expect}",
        language_version="v0.2",
        group="g",
        subgroup="s",
        test_name=expect,
        file_path="sys_tests/main.shard",
        expect=expect,
        expected_errors=errors,
        expected_warnings=(),
        panic_message=panic_message,
        decl_kind="fun",
        name="demo",
        parent_symbol=None,
        signature="fun demo() -> int",
        start_line=3,
        end_line=3,
        code_clean="fun demo() -> int = 42",
        description="Returns the answer 42 as an integer.",
        shard_analysis="Expression-body function syntax uses `=` instead of braces.",
        raw_tags=("Description", "Shard analysis"),
        has_any_annotation=True,
        lang="en",
    )


class ProcessingTests(unittest.TestCase):
    def test_outcome_aware_prompt_routing(self) -> None:
        valid = build_symbol_examples(_symbol("run"), _PROMPTS)
        self.assertEqual(
            {e.task_type for e in valid},
            {"code_to_description", "description_to_code", "shard_explain"},
        )

        failing = build_symbol_examples(
            _symbol("compile_fail", errors=("error[E_COMPILE]: main.shard:3: boom",)),
            _PROMPTS,
        )
        self.assertEqual([e.task_type for e in failing], ["diagnostic_explain"])
        self.assertIn("E_COMPILE", failing[0].messages[1]["content"])

        panicking = build_symbol_examples(_symbol("panic", panic_message="boom"), _PROMPTS)
        self.assertNotIn("description_to_code", {e.task_type for e in panicking})
        self.assertIn("shard_explain", {e.task_type for e in panicking})

        file_warn = build_file_annotation_examples(
            FileAnnotation(
                annotation_id="fa:1",
                project_id="v0.2/g/s/warn",
                language_version="v0.2",
                group="g",
                subgroup="s",
                test_name="warn",
                file_path="sys_tests/warn/main.shard",
                expect="compile_pass",
                expected_errors=(),
                expected_warnings=("[W_COMPILE] main.shard pick",),
                panic_message=None,
                analysis_text="First-match overload shadows `pick(int)`.",
                file_code_clean="fun pick(int? x) -> int = x ?: 0",
                raw_tag="File shard-analysis",
                lang="en",
            ),
            _PROMPTS,
        )
        self.assertEqual(file_warn[0].task_type, "warning_explain")
        self.assertIn("W_COMPILE", file_warn[0].messages[1]["content"])

    def test_dedup_exact_and_near_overlap(self) -> None:
        def make(ex_id: str, user: str, assistant: str, src: str) -> SftExample:
            return SftExample(
                example_id=ex_id,
                task_type="code_to_description",
                source_kind="sys_test",
                source_group=src,
                source_path=src,
                language_version="v0.2",
                lang="en",
                expect="run",
                messages=(
                    {"role": "system", "content": "SYS"},
                    {"role": "user", "content": user},
                    {"role": "assistant", "content": assistant},
                ),
            )

        base = "This function computes a sum of two integer values and returns the resulting integer value safely."
        slightly_changed = "This function computes a sum of two integer values and returns the resulting integer value cleanly."
        examples = [
            make("1", "Describe A", base, "a.shard"),
            make("2", "Describe A", base, "b.shard"),  # exact dup
            make("3", "Describe C", slightly_changed, "c.shard"),  # near dup
        ]
        kept, dropped, pairs = deduplicate_examples(
            examples,
            enabled=True,
            shingle_size=4,
            near_dup_report_threshold=0.50,
            near_dup_drop_threshold=0.95,
        )
        self.assertEqual(len(dropped), 1)
        self.assertEqual(len(kept), 2)
        kinds = {p.kind for p in pairs}
        self.assertIn("exact", kinds)
        self.assertIn("near_report", kinds)

    def test_grouped_split_has_no_leakage_and_is_deterministic(self) -> None:
        examples: list[SftExample] = []
        for idx in range(10):
            group = f"proj_{idx}"
            for suffix in ("a", "b"):
                examples.append(
                    SftExample(
                        example_id=f"{group}_{suffix}",
                        task_type="code_to_description",
                        source_kind="sys_test",
                        source_group=group,
                        source_path=f"{group}/main.shard",
                        language_version="v0.2",
                        lang="en",
                        expect="run",
                        messages=({"role": "system", "content": "S"}, {"role": "user", "content": "U"}, {"role": "assistant", "content": "A"}),
                    )
                )

        cfg = SplitConfig(train_ratio=0.8, val_ratio=0.1, test_ratio=0.1, min_groups_for_three_way=3)
        assigned_1, map_1 = assign_grouped_splits(examples, cfg, seed=42)
        assigned_2, map_2 = assign_grouped_splits(examples, cfg, seed=42)
        self.assertEqual(map_1, map_2)
        self.assertEqual([e.split for e in assigned_1], [e.split for e in assigned_2])

        # Every group lives exclusively in one split, and all three splits are populated.
        self.assertEqual(set(map_1.values()), {"train", "val", "test"})
        per_group: dict[str, set[str | None]] = {}
        for ex in assigned_1:
            per_group.setdefault(ex.source_group, set()).add(ex.split)
        for splits in per_group.values():
            self.assertEqual(len(splits), 1)

    def test_audit_reports_missing_errors_and_prioritizes_backlog(self) -> None:
        proj = SysTestProject(
            project_id="v0.2/g/s/fail",
            language_version="v0.2",
            group="g",
            subgroup="s",
            test_name="fail",
            dir_path="sys_tests/v0.2/g/s/fail",
            expect="compile_fail",
            exit_code=None,
            description=None,
            has_manifest=True,
            stdin_text=None,
            stdout_text=None,
            stderr_text=None,
            expected_errors=(),
            expected_warnings=(),
            panic_message=None,
            files=(SysTestFile("a.shard", False, "x\n" * 10, 10), SysTestFile("big.shard", False, "x\n" * 50, 50)),
        )
        summary = audit_dataset(
            guide_sections=[],
            projects=[proj],
            symbols=[],
            file_annotations=[],
            parser_issues=[],
        )
        codes = {i.code for i in summary.issues}
        self.assertIn("compile_fail_missing_errors", codes)
        self.assertIn("no_guide_sections", codes)
        self.assertEqual(summary.unannotated_backlog[0].file_path, "big.shard")


if __name__ == "__main__":
    unittest.main()
