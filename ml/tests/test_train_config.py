"""Unit tests for shard_train configuration loading, validation, and model_loader pure helpers."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from shard_train.config import load_train_config
from shard_train.metrics_eval import compare_ab_runs, compute_perplexity, resolve_report_to
from shard_train.model_loader import discover_lora_targets, resolve_backend, resolve_precision

REPO_ROOT = Path(__file__).resolve().parents[2]


class TrainConfigAndHelpersTests(unittest.TestCase):
    def test_load_real_2b_and_9b_configs(self) -> None:
        cfg_2b = load_train_config(REPO_ROOT / "ml" / "configs" / "train_qwen35_2b.toml")
        cfg_9b = load_train_config(REPO_ROOT / "ml" / "configs" / "train_qwen35_9b.toml")

        self.assertEqual(cfg_2b.model.model_id, "Qwen/Qwen3.5-2B")
        self.assertFalse(cfg_2b.model.load_in_4bit)
        self.assertEqual(cfg_2b.model.max_seq_length, 4096)
        self.assertIn("in_proj_qkv", cfg_2b.lora.target_suffixes)
        self.assertIn("in_proj_a", cfg_2b.lora.target_suffixes)
        self.assertIn("in_proj_b", cfg_2b.lora.target_suffixes)
        self.assertIn("out_proj", cfg_2b.lora.target_suffixes)

        self.assertEqual(cfg_9b.model.model_id, "Qwen/Qwen3.5-9B")
        self.assertEqual(cfg_9b.model.precision, "bf16")
        self.assertEqual(cfg_9b.lora.r, 32)
        self.assertEqual(cfg_9b.export.gguf_quant, "q4_k_m")

    def test_config_overrides_and_validation(self) -> None:
        cfg = load_train_config(REPO_ROOT / "ml" / "configs" / "train_qwen35_2b.toml")
        updated = cfg.with_overrides(stage="all", sft_epochs=2.0, save_gguf=False, wandb_mode="offline")
        self.assertEqual(updated.run.stage, "all")
        self.assertEqual(updated.sft.num_train_epochs, 2.0)
        self.assertFalse(updated.export.save_gguf)
        self.assertEqual(updated.tracking.wandb_mode, "offline")

        with self.assertRaises(ValueError):
            cfg.with_overrides(stage="invalid")
        with self.assertRaises(ValueError):
            cfg.with_overrides(max_seq_length=0)

    def test_discover_lora_targets_uses_short_names_when_no_vision_collision(self) -> None:
        names = [
            "model.language_model.layers.0.self_attn.q_proj",
            "model.language_model.layers.0.linear_attn.in_proj_qkv",
            "model.language_model.layers.0.linear_attn.out_proj",
            "model.visual.blocks.0.attn.qkv",
            "model.visual.blocks.0.attn.proj",
            "lm_head",
        ]
        res = discover_lora_targets(names, ("q_proj", "in_proj_qkv", "out_proj"))
        self.assertTrue(res.use_short_names)
        self.assertEqual(res.target_modules, ["in_proj_qkv", "out_proj", "q_proj"])
        self.assertEqual(res.excluded_collisions, [])

    def test_discover_lora_targets_excludes_colliding_vision_modules(self) -> None:
        names = [
            "model.language_model.layers.0.self_attn.q_proj",
            "model.language_model.layers.0.linear_attn.out_proj",
            "model.vision_tower.blocks.0.attn.q_proj",
            "model.visual.blocks.0.attn.out_proj",
        ]
        res = discover_lora_targets(names, ("q_proj", "out_proj"))
        self.assertFalse(res.use_short_names)
        self.assertEqual(
            res.target_modules,
            [
                "model.language_model.layers.0.self_attn.q_proj",
                "model.language_model.layers.0.linear_attn.out_proj",
            ],
        )
        self.assertEqual(len(res.excluded_collisions), 2)

    def test_discover_lora_targets_raises_when_empty(self) -> None:
        with self.assertRaises(RuntimeError):
            discover_lora_targets(["model.visual.blocks.0.q_proj"], ("q_proj",))

    def test_precision_and_backend_resolution(self) -> None:
        self.assertEqual(resolve_precision("auto", cuda_available=False, bf16_supported=False), "fp32")
        self.assertEqual(resolve_precision("auto", cuda_available=True, bf16_supported=False), "fp16")
        self.assertEqual(resolve_precision("auto", cuda_available=True, bf16_supported=True), "bf16")
        self.assertEqual(resolve_precision("bf16", cuda_available=True, bf16_supported=False), "fp16")

        self.assertEqual(resolve_backend("auto", cuda_available=False, unsloth_available=True), "transformers")
        self.assertEqual(resolve_backend("auto", cuda_available=True, unsloth_available=True), "unsloth")
        self.assertEqual(resolve_backend("auto", cuda_available=True, unsloth_available=False), "transformers")
        with self.assertRaises(RuntimeError):
            resolve_backend("unsloth", cuda_available=False, unsloth_available=False)

    def test_metrics_perplexity_and_ab_comparison(self) -> None:
        self.assertAlmostEqual(compute_perplexity(0.0) or -1.0, 1.0, places=4)
        self.assertIsNone(compute_perplexity(None))
        self.assertEqual(compute_perplexity(25.0), float("inf"))

        with tempfile.TemporaryDirectory() as tmp:
            p_sft = Path(tmp) / "sft.json"
            p_cpt = Path(tmp) / "cpt.json"
            p_sft.write_text(json.dumps({"sft": {"val_metrics": {"eval_loss": 1.20}}}), encoding="utf-8")
            p_cpt.write_text(json.dumps({"sft": {"val_metrics": {"eval_loss": 1.12}}}), encoding="utf-8")
            diff = compare_ab_runs(p_sft, p_cpt)
            self.assertAlmostEqual(diff["val_loss_delta_cpt_minus_sft"], -0.08, places=5)
            self.assertIn("помог", diff["verdict"])

    def test_resolve_report_to_disables_wandb_without_hanging(self) -> None:
        active, mode, _ = resolve_report_to(("wandb",), wandb_mode="disabled")
        self.assertEqual(active, [])
        self.assertIsNone(mode)


if __name__ == "__main__":
    unittest.main()
