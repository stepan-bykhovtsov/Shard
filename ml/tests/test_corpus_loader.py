"""Tests for loading and CPT-chunking `examples/` and `Shard.Cli/std/` corpora."""

from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

from shard_ml.config import load_config
from shard_ml.parsers.corpus_loader import (
    build_code_cpt_chunks,
    is_intrinsic_stub_file,
    load_corpus_projects,
)
from shard_ml.parsers.shard_annotations import parse_shard_file_annotations
from shard_ml.pipeline import run_pipeline


class CorpusLoaderTests(unittest.TestCase):
    def test_loads_examples_and_std_with_test_toggle_and_intrinsic_flag(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            order = root / "examples" / "order-engine" / "domain"
            order.mkdir(parents=True)
            (order / "models.shard").write_text("data Order { int id }\n", encoding="utf-8")
            (order / "domain.tests.shard").write_text('test "ok" {}\n', encoding="utf-8")

            std_str = root / "Shard.Cli" / "std" / "string"
            std_str.mkdir(parents=True)
            (std_str / "string.shard").write_text(
                'library String {\n    fun empty() -> string = "DONE BY COMPILER"\n}\n',
                encoding="utf-8",
            )

            examples_all = load_corpus_projects(
                root, "examples", source_kind="example", language_version="v0.2", include_test_files=True
            )
            self.assertEqual(len(examples_all), 1)
            self.assertEqual(examples_all[0].project_id, "example/order-engine")
            self.assertEqual(examples_all[0].source_kind, "example")
            self.assertEqual(examples_all[0].expect, "run")
            self.assertEqual(len(examples_all[0].files), 2)

            examples_no_tests = load_corpus_projects(
                root, "examples", source_kind="example", language_version="v0.2", include_test_files=False
            )
            self.assertEqual(len(examples_no_tests[0].files), 1)

            std_projects = load_corpus_projects(
                root, "Shard.Cli/std", source_kind="std", language_version="v0.2", include_test_files=True
            )
            self.assertEqual(len(std_projects), 1)
            self.assertEqual(std_projects[0].project_id, "std/string")
            self.assertEqual(std_projects[0].expect, "compile_pass")
            self.assertTrue(is_intrinsic_stub_file(std_projects[0].files[0].content))

            chunks = build_code_cpt_chunks(std_projects, max_chunk_chars=500)
            self.assertEqual(len(chunks), 1)
            self.assertIn("compiler-intrinsic-stub", chunks[0].text)
            self.assertEqual(chunks[0].text.count("```"), 2)

    def test_splits_large_code_file_on_line_boundaries(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            col = root / "Shard.Cli" / "std" / "collections"
            col.mkdir(parents=True)
            big_code = "\n".join(f"fun fn{i}(int x) -> int = x + {i}" for i in range(60))
            (col / "list.shard").write_text(big_code + "\n", encoding="utf-8")

            std = load_corpus_projects(
                root, "Shard.Cli/std", source_kind="std", language_version="v0.2"
            )
            chunks = build_code_cpt_chunks(std, max_chunk_chars=600)
            self.assertGreaterEqual(len(chunks), 3)
            for idx, chunk in enumerate(chunks, start=1):
                self.assertIn(f"[part {idx}/{len(chunks)}]", chunk.text)
                self.assertEqual(chunk.text.count("```"), 2)
                self.assertLessEqual(chunk.char_count, 600)

    def test_pipeline_dedups_identical_cpt_chunks_and_routes_inline_annotations(self) -> None:
        toml = """
[project]
name = "corpus-test"
schema_version = "1.0"
default_language_version = "v0.2"
target_model = "Qwen-3.5-Flash-9B"
seed = 1

[paths]
output_dir = "ml/data"

[guides]
roots = ["docs/guides"]
exclude_globs = ["**/README.md"]
language_version = "v0.2"
min_section_chars = 20
max_cpt_chunk_chars = 1000
approx_chars_per_token = 3.5

[sys_tests]
root = "sys_tests"
include_test_files = false
versions = []

[examples]
enabled = true
root = "examples"
language_version = "v0.2"
include_test_files = true
include_in_cpt = true
exclude_globs = []

[std]
enabled = true
root = "Shard.Cli/std"
language_version = "v0.2"
include_test_files = true
include_in_cpt = true
exclude_globs = []

[annotations]
require_at_least_one_tag = true
strip_annotation_comments_from_code = true

[dedup]
enabled = true
shingle_size = 4
near_dup_report_threshold = 0.70
near_dup_drop_threshold = 0.95

[split]
train_ratio = 0.80
val_ratio = 0.10
test_ratio = 0.10
min_groups_for_three_way = 3

[prompts]
system_ru = "SYS_RU"
system_en = "SYS_EN"
generate_description_to_code = true

[tokenizer]
mode = "heuristic"

[targets]
cpt_chunks = 10
"""
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cfg_path = root / "ml" / "configs" / "dataset.toml"
            cfg_path.parent.mkdir(parents=True)
            cfg_path.write_text(toml, encoding="utf-8")

            ex_dir = root / "examples" / "demo"
            ex_dir.mkdir(parents=True)
            shared_code = (
                "// # Description\n// Adds two integer values together.\n"
                "fun add(int a, int b) -> int = a + b\n"
            )
            (ex_dir / "math.shard").write_text(shared_code, encoding="utf-8")

            # Identical file in std/ should be deduplicated out of CPT chunks.
            std_dir = root / "Shard.Cli" / "std" / "math"
            std_dir.mkdir(parents=True)
            (std_dir / "math.shard").write_text(shared_code, encoding="utf-8")

            cfg = load_config(cfg_path)
            res = run_pipeline(root, cfg, output_dir_override=root / "out")

            self.assertEqual(res.metrics["totals"]["example_files"], 1)
            self.assertEqual(res.metrics["totals"]["std_files"], 1)
            self.assertEqual(res.metrics["totals"]["cpt_dropped_dups"], 1)
            self.assertEqual(res.metrics["totals"]["cpt_chunks"], 1)
            self.assertIn("raw_corpus_files", res.artifacts)
            self.assertTrue(res.artifacts["raw_corpus_files"].is_file())

            # Inline annotations keep their real `source_kind` (`example` / `std`).
            parsed_ex = parse_shard_file_annotations(
                shared_code,
                "examples/demo/math.shard",
                load_corpus_projects(root, "examples", source_kind="example", language_version="v0.2")[0],
            )
            self.assertEqual(parsed_ex.symbols[0].source_kind, "example")
            self.assertIn("example", {ex.source_kind for ex in res.sft_kept})

    def test_synthetic_examples_stay_in_train_split_only(self) -> None:
        toml = """
[project]
name = "synthetic-test"
schema_version = "1.0"
default_language_version = "v0.2"
target_model = "Qwen-3.5-Flash-9B"
seed = 42

[paths]
output_dir = "ml/data"

[guides]
roots = ["docs/guides"]
exclude_globs = ["**/README.md"]
language_version = "v0.2"
min_section_chars = 20
max_cpt_chunk_chars = 1000
approx_chars_per_token = 3.5

[sys_tests]
root = "sys_tests"
include_test_files = false
versions = []

[examples]
enabled = false
root = "examples"

[std]
enabled = false
root = "Shard.Cli/std"

[synthetic_examples]
enabled = true
root = "synthetic_examples"
language_version = "v0.2"
include_test_files = true
include_in_cpt = true
exclude_globs = []

[annotations]
require_at_least_one_tag = true
strip_annotation_comments_from_code = true

[dedup]
enabled = true
shingle_size = 4
near_dup_report_threshold = 0.70
near_dup_drop_threshold = 0.95

[split]
train_ratio = 0.80
val_ratio = 0.10
test_ratio = 0.10
min_groups_for_three_way = 3

[prompts]
system_ru = "SYS_RU"
system_en = "SYS_EN"
generate_description_to_code = true

[tokenizer]
mode = "heuristic"

[targets]
cpt_chunks = 10
"""
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cfg_path = root / "ml" / "configs" / "dataset.toml"
            cfg_path.parent.mkdir(parents=True)
            cfg_path.write_text(toml, encoding="utf-8")

            for idx in range(4):
                proj = root / "synthetic_examples" / f"proj_{idx}"
                proj.mkdir(parents=True)
                (proj / "main.shard").write_text(
                    f"// # Description\n// Computes value plus {idx} for synthetic project {idx}.\n"
                    f"fun calc{idx}(int x) -> int = x + {idx}\n",
                    encoding="utf-8",
                )

            cfg = load_config(cfg_path)
            res = run_pipeline(root, cfg, output_dir_override=root / "out")

            self.assertEqual(res.metrics["totals"]["synthetic_files"], 4)
            self.assertGreater(len(res.sft_kept), 0)
            self.assertEqual({ex.source_kind for ex in res.sft_kept}, {"synthetic"})
            self.assertEqual({ex.split for ex in res.sft_kept}, {"train"})


if __name__ == "__main__":
    unittest.main()
