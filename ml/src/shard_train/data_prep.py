"""Dataset loading, Qwen3.5 chat-template tokenization, assistant masking, and length filtering."""

from __future__ import annotations

import json
import math
import random
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Protocol, Sequence

EMPTY_THINK_BLOCK = "<think>\n\n</think>\n\n"
IM_END_TOKEN = "<|im_end|>"
ENDOFTEXT_TOKEN = "<|endoftext|>"


class TokenizerLike(Protocol):
    """Minimal tokenizer interface shared by HF PreTrainedTokenizer and local cache adapters."""

    pad_token_id: int | None
    eos_token_id: int | None

    def encode(self, text: str, add_special_tokens: bool = False) -> list[int]: ...

    def apply_chat_template(
        self,
        messages: list[dict[str, str]],
        *,
        tokenize: bool = False,
        add_generation_prompt: bool = False,
        enable_thinking: bool = False,
    ) -> str: ...

    def convert_tokens_to_ids(self, token: str) -> int | None: ...


class CachedQwenTokenizerAdapter:
    """Offline tokenizer adapter backed by `tokenizers` + `chat_template.jinja` (no torch/transformers)."""

    def __init__(self, snapshot_dir: Path, *, enable_thinking: bool = False) -> None:
        from jinja2.sandbox import ImmutableSandboxedEnvironment
        from tokenizers import Tokenizer

        tok_json = snapshot_dir / "tokenizer.json"
        if not tok_json.is_file():
            raise FileNotFoundError(f"tokenizer.json not found in {snapshot_dir}")
        raw_tok = Tokenizer.from_file(str(tok_json))
        self._tok = raw_tok.compile() if hasattr(raw_tok, "compile") else raw_tok
        self._enable_thinking = enable_thinking

        cfg_path = snapshot_dir / "tokenizer_config.json"
        cfg: dict[str, Any] = json.loads(cfg_path.read_text(encoding="utf-8")) if cfg_path.is_file() else {}
        eos_str = _extract_token_str(cfg.get("eos_token")) or IM_END_TOKEN
        pad_str = _extract_token_str(cfg.get("pad_token")) or ENDOFTEXT_TOKEN
        self.eos_token_id = self._tok.token_to_id(eos_str)
        self.pad_token_id = self._tok.token_to_id(pad_str)

        jinja_path = snapshot_dir / "chat_template.jinja"
        template_text = (
            jinja_path.read_text(encoding="utf-8")
            if jinja_path.is_file()
            else cfg.get("chat_template", "")
        )
        if not isinstance(template_text, str) or not template_text.strip():
            raise ValueError(f"No chat_template found in {snapshot_dir}")

        env = ImmutableSandboxedEnvironment(trim_blocks=True, lstrip_blocks=True)

        def raise_exception(message: str) -> None:
            raise ValueError(message)

        env.globals["raise_exception"] = raise_exception
        self._template = env.from_string(template_text)

    def encode(self, text: str, add_special_tokens: bool = False) -> list[int]:
        if not text:
            return []
        return list(self._tok.encode(text, add_special_tokens=add_special_tokens).ids)

    def apply_chat_template(
        self,
        messages: list[dict[str, str]],
        *,
        tokenize: bool = False,
        add_generation_prompt: bool = False,
        enable_thinking: bool = False,
    ) -> str:
        if tokenize:
            raise NotImplementedError("CachedQwenTokenizerAdapter only supports tokenize=False")
        return self._template.render(
            messages=messages,
            add_generation_prompt=add_generation_prompt,
            tools=None,
            enable_thinking=enable_thinking,
        )

    def convert_tokens_to_ids(self, token: str) -> int | None:
        return self._tok.token_to_id(token)


def _extract_token_str(value: Any) -> str | None:
    if isinstance(value, str):
        return value
    if isinstance(value, dict) and isinstance(value.get("content"), str):
        return value["content"]
    return None


def find_cached_tokenizer_snapshot(cache_dir: Path, model_ids: Sequence[str]) -> Path | None:
    """Locate a cached Hugging Face tokenizer snapshot directory for any candidate model ID."""
    for model_id in model_ids:
        repo_dir = cache_dir / f"models--{model_id.replace('/', '--')}" / "snapshots"
        if not repo_dir.is_dir():
            continue
        for snap in sorted(repo_dir.iterdir(), reverse=True):
            if (snap / "tokenizer.json").is_file():
                return snap
    return None


@dataclass(frozen=True)
class TokenizedSample:
    input_ids: list[int]
    labels: list[int]
    length: int
    supervised_tokens: int


@dataclass(frozen=True)
class DroppedSample:
    split: str
    index: int
    length: int
    reason: str
    preview: str


@dataclass(frozen=True)
class PreparedSplit:
    split: str
    samples: list[TokenizedSample]
    dropped: list[DroppedSample]

    def summary(self, max_seq_length: int) -> dict[str, Any]:
        lengths = sorted(s.length for s in self.samples)
        total_tokens = sum(lengths)
        supervised = sum(s.supervised_tokens for s in self.samples)
        return {
            "split": self.split,
            "kept": len(self.samples),
            "dropped": len(self.dropped),
            "dropped_over_max_seq": sum(1 for d in self.dropped if d.reason == "over_max_seq_length"),
            "total_tokens": total_tokens,
            "supervised_tokens": supervised,
            "supervised_ratio": round(supervised / total_tokens, 4) if total_tokens else 0.0,
            "min_len": lengths[0] if lengths else 0,
            "p50_len": _percentile(lengths, 0.50),
            "p95_len": _percentile(lengths, 0.95),
            "max_len": lengths[-1] if lengths else 0,
            "max_seq_length": max_seq_length,
        }


def _percentile(sorted_values: Sequence[int], q: float) -> int:
    if not sorted_values:
        return 0
    idx = min(len(sorted_values) - 1, max(0, int(math.ceil(q * len(sorted_values))) - 1))
    return sorted_values[idx]


def load_jsonl(path: Path) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    with path.open("r", encoding="utf-8") as fh:
        for line_no, raw in enumerate(fh, start=1):
            stripped = raw.strip()
            if not stripped:
                continue
            item = json.loads(stripped)
            if not isinstance(item, dict):
                raise ValueError(f"{path}:{line_no}: expected JSON object")
            rows.append(item)
    return rows


def unwrap_text_tokenizer(tokenizer_or_processor: Any) -> Any:
    """Extract the underlying text tokenizer when a multimodal processor (e.g. Qwen3VLProcessor) is returned."""
    if not hasattr(tokenizer_or_processor, "encode") and hasattr(tokenizer_or_processor, "tokenizer"):
        return tokenizer_or_processor.tokenizer
    return tokenizer_or_processor


def _render_sft_pair(
    tokenizer: TokenizerLike,
    messages: list[dict[str, str]],
    *,
    enable_thinking: bool,
    mask_empty_think: bool,
) -> tuple[str, str]:
    if len(messages) < 2 or messages[-1].get("role") != "assistant":
        raise ValueError("SFT sample must end with an assistant message and contain at least one prompt message")

    prompt_text = tokenizer.apply_chat_template(
        messages[:-1],
        tokenize=False,
        add_generation_prompt=True,
        enable_thinking=enable_thinking,
    )
    full_text = tokenizer.apply_chat_template(
        messages,
        tokenize=False,
        add_generation_prompt=False,
        enable_thinking=enable_thinking,
    )
    if not enable_thinking and not mask_empty_think and prompt_text.endswith(EMPTY_THINK_BLOCK):
        # Train the model to emit the empty <think>\n\n</think>\n\n block right after the assistant header
        # so inference works cleanly both with enable_thinking=False and in Ollama/LM Studio defaults.
        prompt_text = prompt_text[: -len(EMPTY_THINK_BLOCK)]

    if not full_text.startswith(prompt_text):
        raise ValueError(
            "Chat template mismatch: full rendered conversation does not start with rendered prompt prefix."
        )
    return prompt_text, full_text


def tokenize_sft_messages(
    tokenizer: TokenizerLike,
    messages: list[dict[str, str]],
    *,
    enable_thinking: bool = False,
    mask_empty_think: bool = False,
) -> TokenizedSample:
    """Tokenize a chat example and mask all prompt tokens with `-100` in `labels`."""
    tokenizer = unwrap_text_tokenizer(tokenizer)
    prompt_text, full_text = _render_sft_pair(
        tokenizer,
        messages,
        enable_thinking=enable_thinking,
        mask_empty_think=mask_empty_think,
    )
    prompt_ids = list(tokenizer.encode(prompt_text, add_special_tokens=False))
    full_ids = list(tokenizer.encode(full_text, add_special_tokens=False))

    if len(full_ids) >= len(prompt_ids) and full_ids[: len(prompt_ids)] == prompt_ids:
        input_ids = full_ids
    else:
        # Rare BPE boundary merge fallback: concatenate prompt and completion token IDs explicitly.
        completion_text = full_text[len(prompt_text) :]
        completion_ids = list(tokenizer.encode(completion_text, add_special_tokens=False))
        input_ids = prompt_ids + completion_ids

    prompt_len = len(prompt_ids)
    labels = [-100] * prompt_len + input_ids[prompt_len:]
    supervised = len(input_ids) - prompt_len
    return TokenizedSample(
        input_ids=input_ids,
        labels=labels,
        length=len(input_ids),
        supervised_tokens=supervised,
    )


def prepare_sft_split(
    rows: Sequence[dict[str, Any]],
    tokenizer: TokenizerLike,
    *,
    split_name: str,
    max_seq_length: int,
    drop_over_max_seq: bool = True,
    enable_thinking: bool = False,
    mask_empty_think: bool = False,
    limit: int | None = None,
) -> PreparedSplit:
    """Tokenize SFT rows, mask prompts, and filter examples exceeding `max_seq_length`."""
    samples: list[TokenizedSample] = []
    dropped: list[DroppedSample] = []

    for idx, row in enumerate(rows):
        if limit is not None and len(samples) >= limit:
            break
        messages = row.get("messages")
        if not isinstance(messages, list) or not messages:
            dropped.append(DroppedSample(split_name, idx, 0, "invalid_messages", ""))
            continue

        sample = tokenize_sft_messages(
            tokenizer,
            messages,
            enable_thinking=enable_thinking,
            mask_empty_think=mask_empty_think,
        )
        preview = _preview_text(messages)
        if sample.supervised_tokens <= 0:
            dropped.append(DroppedSample(split_name, idx, sample.length, "empty_completion", preview))
            continue
        if sample.length > max_seq_length:
            if drop_over_max_seq:
                dropped.append(DroppedSample(split_name, idx, sample.length, "over_max_seq_length", preview))
                continue
            truncated_ids = sample.input_ids[:max_seq_length]
            truncated_labels = sample.labels[:max_seq_length]
            supervised = sum(1 for x in truncated_labels if x != -100)
            if supervised <= 0:
                dropped.append(DroppedSample(split_name, idx, sample.length, "truncated_empty_label", preview))
                continue
            sample = TokenizedSample(truncated_ids, truncated_labels, len(truncated_ids), supervised)
        samples.append(sample)

    return PreparedSplit(split=split_name, samples=samples, dropped=dropped)


def _resolve_cpt_boundary_token_id(tokenizer: TokenizerLike) -> int | None:
    doc_eos = tokenizer.convert_tokens_to_ids(ENDOFTEXT_TOKEN)
    if isinstance(doc_eos, int) and doc_eos >= 0:
        return doc_eos
    return tokenizer.eos_token_id


def split_cpt_rows(
    rows: Sequence[dict[str, Any]],
    *,
    eval_ratio: float,
    seed: int,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """Deterministically split CPT chunks into `(train_rows, eval_rows)`."""
    items = list(rows)
    if not items or eval_ratio <= 0.0 or len(items) < 2:
        return items, []
    rng = random.Random(seed)
    rng.shuffle(items)
    eval_count = max(1, int(round(len(items) * eval_ratio)))
    eval_count = min(eval_count, len(items) - 1)
    return items[eval_count:], items[:eval_count]


def prepare_cpt_split(
    rows: Sequence[dict[str, Any]],
    tokenizer: TokenizerLike,
    *,
    split_name: str,
    max_seq_length: int,
    drop_over_max_seq: bool = True,
    limit: int | None = None,
) -> PreparedSplit:
    """Tokenize CPT text chunks with full causal LM labels (`labels == input_ids`)."""
    tokenizer = unwrap_text_tokenizer(tokenizer)
    samples: list[TokenizedSample] = []
    dropped: list[DroppedSample] = []
    boundary_id = _resolve_cpt_boundary_token_id(tokenizer)

    for idx, row in enumerate(rows):
        if limit is not None and len(samples) >= limit:
            break
        text = row.get("text")
        if not isinstance(text, str) or not text.strip():
            dropped.append(DroppedSample(split_name, idx, 0, "empty_text", ""))
            continue
        ids = list(tokenizer.encode(text, add_special_tokens=False))
        if boundary_id is not None:
            ids.append(boundary_id)
        preview = text.splitlines()[0][:120]
        if not ids:
            dropped.append(DroppedSample(split_name, idx, 0, "empty_tokens", preview))
            continue
        if len(ids) > max_seq_length:
            if drop_over_max_seq:
                dropped.append(DroppedSample(split_name, idx, len(ids), "over_max_seq_length", preview))
                continue
            ids = ids[:max_seq_length]
        samples.append(TokenizedSample(input_ids=ids, labels=list(ids), length=len(ids), supervised_tokens=len(ids)))

    return PreparedSplit(split=split_name, samples=samples, dropped=dropped)


def _preview_text(messages: Sequence[dict[str, str]]) -> str:
    for msg in messages:
        if msg.get("role") == "user" and isinstance(msg.get("content"), str):
            return msg["content"].replace("\n", " ")[:120]
    return ""


def estimate_steps_per_epoch(num_samples: int, per_device_bs: int, grad_accum: int) -> int:
    if num_samples <= 0:
        return 0
    eff_bs = max(1, per_device_bs * grad_accum)
    return int(math.ceil(num_samples / eff_bs))
