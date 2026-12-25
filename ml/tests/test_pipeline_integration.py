"""End-to-end integration tests for the Shard ML dataset pipeline."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from shard_ml.cli import main as cli_main
from shard_ml.config import load_config
from shard_ml.pipeline import run_pipeline

_CONFIG_TOML = """
[project]
name = "test-dataset"
schema_version = "1.0"
default_language_version = "v0.2"
target_model = "Qwen-3.5-Flash-9B"
seed = 7

[paths]
output_dir = "ml/data"

[guides]
roots = ["docs/guides/book"]
exclude_globs = ["**/README.md"]
language_version = "v0.2"
min_section_chars = 30
max_cpt_chunk_chars = 1000
approx_chars_per_token = 3.5

[sys_tests]
root = "sys_tests"
include_test_files = false
versions = []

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
guide_explain = 10
code_to_description = 10
"""


class PipelineIntegrationTests(unittest.TestCase):
    def test_end_to_end_exports_and_reproducibility(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cfg_path = root / "ml" / "configs" / "dataset.toml"
            cfg_path.parent.mkdir(parents=True)
            cfg_path.write_text(_CONFIG_TOML, encoding="utf-8")

            guide = root / "docs" / "guides" / "book" / "1_Basics.md"
            guide.parent.mkdir(parents=True)
            guide.write_text(
                "# Основы\n\n## Переменные\n\nВ Shard по умолчанию используется неизменяемая привязка `val`, а `var` разрешает переприсваивание.\n",
                encoding="utf-8",
            )

            proj = root / "sys_tests" / "v0.2" / "basic" / "pass" / "hello"
            proj.mkdir(parents=True)
            (proj / "test.json").write_text('{"expect":"run"}\n', encoding="utf-8")
            (proj / "main.shard").write_text(
                "// # Description\n// Classic hello world function printing greeting.\n// # Shard analysis\n// Uses `use sys.console` capability injection.\nfun main(System sys) {\n    use sys.console\n    Console.writeLine(\"Hello\")\n}\n",
                encoding="utf-8",
            )

            cfg = load_config(cfg_path)
            out1 = root / "out1"
            out2 = root / "out2"
            res1 = run_pipeline(root, cfg, output_dir_override=out1)
            res2 = run_pipeline(root, cfg, output_dir_override=out2)

            self.assertIsNotNone(res1.manifest_path)
            self.assertIsNotNone(res1.report_path)
            self.assertGreater(res1.metrics["totals"]["sft_kept"], 0)
            self.assertGreater(res1.metrics["totals"]["cpt_chunks"], 0)

            # JSONL outputs must be byte-identical across repeated runs.
            for key in ("sft_all", "cpt_chunks", "split_train", "split_val", "split_test"):
                self.assertEqual(
                    res1.artifacts[key].read_bytes(),
                    res2.artifacts[key].read_bytes(),
                    f"Non-deterministic output in {key}",
                )

            # Split JSONL rows must contain clean `{"messages": [...]}` schema only.
            train_rows = [
                json.loads(line)
                for line in res1.artifacts["split_train"].read_text(encoding="utf-8").splitlines()
                if line.strip()
            ]
            self.assertTrue(train_rows)
            for row in train_rows:
                self.assertEqual(list(row.keys()), ["messages"])
                self.assertEqual([m["role"] for m in row["messages"]], ["system", "user", "assistant"])

            # Verify CLI audit mode runs cleanly without writing outputs.
            exit_code = cli_main(["audit", "--repo-root", str(root), "--config", str(cfg_path)])
            self.assertEqual(exit_code, 0)


if __name__ == "__main__":
    unittest.main()
