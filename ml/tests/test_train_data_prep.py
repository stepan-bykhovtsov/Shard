"""Unit tests for shard_train tokenization, assistant masking, CPT splitting, and length filtering."""

from __future__ import annotations

import unittest
from pathlib import Path

from shard_train.data_prep import (
    CachedQwenTokenizerAdapter,
    EMPTY_THINK_BLOCK,
    estimate_steps_per_epoch,
    find_cached_tokenizer_snapshot,
    prepare_cpt_split,
    prepare_sft_split,
    split_cpt_rows,
    tokenize_sft_messages,
    unwrap_text_tokenizer,
)

REPO_ROOT = Path(__file__).resolve().parents[2]


class _FakeTokenizer:
    """Simple character-level tokenizer modeling Qwen3.5's chat template for deterministic unit tests."""

    def __init__(self) -> None:
        self.pad_token_id = 0
        self.eos_token_id = 1

    def encode(self, text: str, add_special_tokens: bool = False) -> list[int]:
        return [ord(ch) + 10 for ch in text]

    def apply_chat_template(
        self,
        messages: list[dict[str, str]],
        *,
        tokenize: bool = False,
        add_generation_prompt: bool = False,
        enable_thinking: bool = False,
    ) -> str:
        parts: list[str] = []
        for msg in messages:
            role = msg["role"]
            content = msg["content"].strip()
            if role == "assistant":
                parts.append(f"<|im_start|>assistant\n{EMPTY_THINK_BLOCK}{content}<|im_end|>\n")
            else:
                parts.append(f"<|im_start|>{role}\n{content}<|im_end|>\n")
        if add_generation_prompt:
            parts.append("<|im_start|>assistant\n")
            parts.append(EMPTY_THINK_BLOCK if not enable_thinking else "<think>\n")
        return "".join(parts)

    def convert_tokens_to_ids(self, token: str) -> int | None:
        return 2 if token == "<|endoftext|>" else None


class TrainDataPrepTests(unittest.TestCase):
    def test_sft_masking_with_and_without_empty_think(self) -> None:
        tok = _FakeTokenizer()
        messages = [
            {"role": "system", "content": "SYS"},
            {"role": "user", "content": "USR"},
            {"role": "assistant", "content": "ANS"},
        ]

        s_train_think = tokenize_sft_messages(tok, messages, enable_thinking=False, mask_empty_think=False)
        s_mask_think = tokenize_sft_messages(tok, messages, enable_thinking=False, mask_empty_think=True)

        self.assertEqual(s_train_think.input_ids, s_mask_think.input_ids)
        self.assertEqual(
            s_train_think.supervised_tokens - s_mask_think.supervised_tokens,
            len(EMPTY_THINK_BLOCK),
        )
        self.assertTrue(all(x == -100 for x in s_mask_think.labels[: s_mask_think.length - s_mask_think.supervised_tokens]))
        self.assertTrue(all(x != -100 for x in s_mask_think.labels[-s_mask_think.supervised_tokens :]))

    def test_prepare_sft_split_drops_over_max_seq_without_truncating(self) -> None:
        tok = _FakeTokenizer()
        rows = [
            {"messages": [{"role": "user", "content": "hi"}, {"role": "assistant", "content": "ok"}]},
            {"messages": [{"role": "user", "content": "hi"}, {"role": "assistant", "content": "x" * 500}]},
        ]
        prepared = prepare_sft_split(
            rows,
            tok,
            split_name="train",
            max_seq_length=150,
            drop_over_max_seq=True,
        )
        self.assertEqual(len(prepared.samples), 1)
        self.assertEqual(len(prepared.dropped), 1)
        self.assertEqual(prepared.dropped[0].reason, "over_max_seq_length")

    def test_prepare_cpt_split_and_deterministic_eval_carveout(self) -> None:
        tok = _FakeTokenizer()
        rows = [{"text": f"chunk {i}"} for i in range(10)]
        tr1, ev1 = split_cpt_rows(rows, eval_ratio=0.2, seed=42)
        tr2, ev2 = split_cpt_rows(rows, eval_ratio=0.2, seed=42)
        self.assertEqual(tr1, tr2)
        self.assertEqual(ev1, ev2)
        self.assertEqual(len(ev1), 2)
        self.assertEqual(len(tr1), 8)

        prepared = prepare_cpt_split(tr1, tok, split_name="cpt_train", max_seq_length=128)
        self.assertEqual(len(prepared.samples), 8)
        # Boundary token <|endoftext|> (id 2) appended and all tokens supervised.
        self.assertEqual(prepared.samples[0].input_ids[-1], 2)
        self.assertEqual(prepared.samples[0].labels, prepared.samples[0].input_ids)
        self.assertEqual(estimate_steps_per_epoch(4561, 2, 8), 286)

    def test_cached_real_qwen35_tokenizer_masking_if_available(self) -> None:
        cache_dir = REPO_ROOT / "ml" / "data" / "cache" / "tokenizer"
        snap = find_cached_tokenizer_snapshot(cache_dir, ("Qwen/Qwen3.5-9B",))
        if snap is None:
            self.skipTest("Cached Qwen3.5 tokenizer snapshot not present")

        tok = CachedQwenTokenizerAdapter(snap, enable_thinking=False)
        messages = [
            {"role": "system", "content": "You are a Shard expert."},
            {"role": "user", "content": "What is val?"},
            {"role": "assistant", "content": "`val` declares an immutable binding."},
        ]
        sample_keep = tokenize_sft_messages(tok, messages, enable_thinking=False, mask_empty_think=False)
        sample_mask = tokenize_sft_messages(tok, messages, enable_thinking=False, mask_empty_think=True)
        self.assertGreater(sample_keep.supervised_tokens, sample_mask.supervised_tokens)
        self.assertGreater(sample_mask.supervised_tokens, 0)
        # <|im_end|> must be supervised so the model learns to stop cleanly.
        im_end_id = tok.convert_tokens_to_ids("<|im_end|>")
        self.assertIn(im_end_id, sample_mask.labels)

    def test_unwrap_text_tokenizer_handles_multimodal_processor(self) -> None:
        tok = _FakeTokenizer()

        class _FakeProcessor:
            def __init__(self, inner: _FakeTokenizer) -> None:
                self.tokenizer = inner

        proc = _FakeProcessor(tok)
        self.assertIs(unwrap_text_tokenizer(proc), tok)
        self.assertIs(unwrap_text_tokenizer(tok), tok)

        sample = tokenize_sft_messages(
            proc,
            [{"role": "user", "content": "hi"}, {"role": "assistant", "content": "ok"}],
        )
        self.assertGreater(sample.supervised_tokens, 0)


if __name__ == "__main__":
    unittest.main()
