"""Tests for exact HF tokenization (when installed) and heuristic fallback."""

from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

from shard_ml.config import TokenizerConfig
from shard_ml.tokenization import (
    HeuristicTokenCounter,
    create_token_counter,
    summarize_token_lengths,
)

try:
    import tokenizers  # noqa: F401
    import huggingface_hub  # noqa: F401
    import jinja2  # noqa: F401

    _HAS_TOKENIZER_DEPS = True
except ImportError:
    _HAS_TOKENIZER_DEPS = False


class TokenizationTests(unittest.TestCase):
    def test_heuristic_counter_and_summary(self) -> None:
        counter = HeuristicTokenCounter(chars_per_token=4.0)
        self.assertEqual(counter.count_text(""), 0)
        self.assertEqual(counter.count_text("abcdefgh"), 2)
        self.assertEqual(counter.describe()["mode"], "heuristic")

        summary = summarize_token_lengths([10, 20, 30, 40, 100], max_seq_length=50)
        self.assertEqual(summary["total"], 200)
        self.assertEqual(summary["min"], 10)
        self.assertEqual(summary["p50"], 30)
        self.assertEqual(summary["p95"], 100)
        self.assertEqual(summary["max"], 100)
        self.assertEqual(summary["over_max_seq"], 1)

    def test_auto_mode_falls_back_when_local_dir_missing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cfg = TokenizerConfig(
                mode="auto",
                model_id="Qwen/Qwen3.5-9B",
                local_dir=str(root / "missing-dir"),
                cache_dir="",
                use_chat_template=True,
                enable_thinking=False,
                max_seq_length=4096,
            )
            counter = create_token_counter(cfg, root, chars_per_token=3.5)
            info = counter.describe()
            self.assertEqual(info["mode"], "heuristic")
            self.assertIsNotNone(info["fallback_reason"])

            strict_cfg = TokenizerConfig(**{**cfg.__dict__, "mode": "hf"})
            with self.assertRaises(RuntimeError):
                create_token_counter(strict_cfg, root)

    @unittest.skipUnless(_HAS_TOKENIZER_DEPS, "Optional tokenizer dependencies not installed")
    def test_exact_qwen35_tokenizer_counts_chat_template_tokens(self) -> None:
        repo_root = Path(__file__).resolve().parents[2]
        cache_dir = repo_root / "ml" / "data" / "cache" / "tokenizer"
        if not cache_dir.exists():
            self.skipTest("Qwen/Qwen3.5-9B tokenizer cache not present")

        cfg = TokenizerConfig(
            mode="hf",
            model_id="Qwen/Qwen3.5-9B",
            local_dir="",
            cache_dir="ml/data/cache/tokenizer",
            use_chat_template=True,
            enable_thinking=False,
            max_seq_length=4096,
        )
        counter = create_token_counter(cfg, repo_root)
        info = counter.describe()
        self.assertEqual(info["mode"], "exact")
        self.assertTrue(info["chat_template_used"])
        self.assertEqual(info["vocab_size"], 248070)
        self.assertEqual(info["eos_token"], "<|im_end|>")
        self.assertTrue(info["tokenizer_sha256"])

        messages = [
            {"role": "system", "content": "Ты — эксперт по языку Shard."},
            {"role": "user", "content": "Что делает `val`?"},
            {"role": "assistant", "content": "`val` создаёт неизменяемую привязку."},
        ]
        raw_count = counter.count_text("\n".join(m["content"] for m in messages))
        chat_count = counter.count_messages(messages)
        self.assertGreater(chat_count, raw_count)


if __name__ == "__main__":
    unittest.main()
