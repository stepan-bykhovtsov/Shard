"""Exact Hugging Face (`tokenizers` + Jinja2 chat template) and heuristic token counters."""

from __future__ import annotations

import hashlib
import json
import math
import os
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Protocol, Sequence

from shard_ml.config import TokenizerConfig


class TokenCounter(Protocol):
    """Protocol for counting tokens in plain text and chat-formatted message lists."""

    def count_text(self, text: str) -> int: ...

    def count_messages(self, messages: Sequence[dict[str, str]]) -> int: ...

    def describe(self) -> dict[str, Any]: ...


@dataclass(frozen=True)
class HeuristicTokenCounter:
    """Fallback character-ratio token estimator requiring no third-party packages."""

    chars_per_token: float = 3.5
    fallback_reason: str | None = None

    def count_text(self, text: str) -> int:
        if not text:
            return 0
        return max(1, int(math.ceil(len(text) / self.chars_per_token)))

    def count_messages(self, messages: Sequence[dict[str, str]]) -> int:
        joined = "\n".join(m.get("content", "") for m in messages)
        return self.count_text(joined)

    def describe(self) -> dict[str, Any]:
        return {
            "mode": "heuristic",
            "model_id": None,
            "vocab_size": None,
            "tokenizer_sha256": None,
            "chat_template_used": False,
            "eos_token": None,
            "pad_token": None,
            "chars_per_token_param": self.chars_per_token,
            "fallback_reason": self.fallback_reason,
        }


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        for block in iter(lambda: fh.read(65536), b""):
            digest.update(block)
    return digest.hexdigest()


def _resolve_tokenizer_files(
    cfg: TokenizerConfig,
    repo_root: Path,
    model_id: str,
) -> tuple[Path, Path | None, Path | None]:
    """Return `(tokenizer.json, tokenizer_config.json?, chat_template.jinja?)`."""
    if cfg.local_dir.strip():
        base = Path(cfg.local_dir)
        if not base.is_absolute():
            base = (repo_root / base).resolve()
        tok_path = base / "tokenizer.json"
        if not tok_path.is_file():
            raise FileNotFoundError(f"tokenizer.json not found in local_dir: {base}")
        cfg_path = base / "tokenizer_config.json"
        jinja_path = base / "chat_template.jinja"
        return (
            tok_path,
            cfg_path if cfg_path.is_file() else None,
            jinja_path if jinja_path.is_file() else None,
        )

    os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")
    from huggingface_hub import hf_hub_download

    cache_dir: str | None = None
    if cfg.cache_dir.strip():
        cache_path = Path(cfg.cache_dir)
        if not cache_path.is_absolute():
            cache_path = (repo_root / cache_path).resolve()
        cache_path.mkdir(parents=True, exist_ok=True)
        cache_dir = str(cache_path)

    def fetch(filename: str, required: bool = False) -> Path | None:
        # Prefer local cache first so repeated runs stay 100% offline and quiet.
        try:
            return Path(
                hf_hub_download(
                    repo_id=model_id,
                    filename=filename,
                    cache_dir=cache_dir,
                    local_files_only=True,
                )
            )
        except Exception:
            pass
        try:
            return Path(
                hf_hub_download(
                    repo_id=model_id,
                    filename=filename,
                    cache_dir=cache_dir,
                )
            )
        except Exception:
            if required:
                raise
            return None

    tok_path = fetch("tokenizer.json", required=True)
    assert tok_path is not None
    cfg_path = fetch("tokenizer_config.json", required=False)
    jinja_path = fetch("chat_template.jinja", required=False)
    return tok_path, cfg_path, jinja_path


def _extract_token_str(value: Any) -> str | None:
    if isinstance(value, str):
        return value
    if isinstance(value, dict) and isinstance(value.get("content"), str):
        return value["content"]
    return None


def _compile_chat_template(
    jinja_path: Path | None,
    tok_config: dict[str, Any],
) -> Any | None:
    template_text: str | None = None
    if jinja_path is not None and jinja_path.is_file():
        template_text = jinja_path.read_text(encoding="utf-8")
    elif isinstance(tok_config.get("chat_template"), str):
        template_text = tok_config["chat_template"]
    if not template_text:
        return None

    from jinja2.sandbox import ImmutableSandboxedEnvironment

    env = ImmutableSandboxedEnvironment(trim_blocks=True, lstrip_blocks=True)

    def raise_exception(message: str) -> None:
        raise ValueError(message)

    env.globals["raise_exception"] = raise_exception
    return env.from_string(template_text)


class HfTokenCounter:
    """Exact token counter backed by Hugging Face `tokenizers` and optional Jinja2 chat template."""

    def __init__(
        self,
        *,
        model_id: str,
        tokenizer_json_path: Path,
        tokenizer_config_path: Path | None = None,
        chat_template_path: Path | None = None,
        use_chat_template: bool = True,
        enable_thinking: bool = False,
    ) -> None:
        from tokenizers import Tokenizer

        raw_tok = Tokenizer.from_file(str(tokenizer_json_path))
        # Support both `tokenizers >= 1.0` (`compile()` required) and legacy `0.x` APIs.
        self._tokenizer = raw_tok.compile() if hasattr(raw_tok, "compile") else raw_tok
        self._model_id = model_id
        self._tokenizer_sha256 = _sha256_file(tokenizer_json_path)
        self._vocab_size = int(self._tokenizer.get_vocab_size())
        self._enable_thinking = enable_thinking

        tok_config: dict[str, Any] = {}
        if tokenizer_config_path is not None and tokenizer_config_path.is_file():
            tok_config = json.loads(tokenizer_config_path.read_text(encoding="utf-8"))
        self._eos_token = _extract_token_str(tok_config.get("eos_token"))
        self._pad_token = _extract_token_str(tok_config.get("pad_token"))

        self._chat_template = (
            _compile_chat_template(chat_template_path, tok_config) if use_chat_template else None
        )

    @classmethod
    def from_config(
        cls,
        cfg: TokenizerConfig,
        repo_root: Path,
        model_id_override: str | None = None,
    ) -> HfTokenCounter:
        model_id = model_id_override or cfg.model_id
        tok_path, cfg_path, jinja_path = _resolve_tokenizer_files(cfg, repo_root, model_id)
        return cls(
            model_id=model_id,
            tokenizer_json_path=tok_path,
            tokenizer_config_path=cfg_path,
            chat_template_path=jinja_path,
            use_chat_template=cfg.use_chat_template,
            enable_thinking=cfg.enable_thinking,
        )

    def render_messages(self, messages: Sequence[dict[str, str]]) -> str:
        if self._chat_template is None:
            return "\n".join(m.get("content", "") for m in messages)
        return self._chat_template.render(
            messages=list(messages),
            add_generation_prompt=False,
            tools=None,
            enable_thinking=self._enable_thinking,
        )

    def count_text(self, text: str) -> int:
        if not text:
            return 0
        return len(self._tokenizer.encode(text, add_special_tokens=False).ids)

    def count_messages(self, messages: Sequence[dict[str, str]]) -> int:
        rendered = self.render_messages(messages)
        return self.count_text(rendered)

    def describe(self) -> dict[str, Any]:
        return {
            "mode": "exact",
            "model_id": self._model_id,
            "vocab_size": self._vocab_size,
            "tokenizer_sha256": self._tokenizer_sha256,
            "chat_template_used": self._chat_template is not None,
            "enable_thinking": self._enable_thinking if self._chat_template is not None else None,
            "eos_token": self._eos_token,
            "pad_token": self._pad_token,
            "fallback_reason": None,
        }


def create_token_counter(
    cfg: TokenizerConfig,
    repo_root: Path,
    *,
    chars_per_token: float = 3.5,
    mode_override: str | None = None,
    model_id_override: str | None = None,
) -> TokenCounter:
    """Create a token counter honoring `mode` (`auto`, `hf`, or `heuristic`)."""
    mode = (mode_override or cfg.mode).lower()
    if mode not in ("auto", "hf", "heuristic"):
        raise ValueError(f"Unsupported tokenizer mode: '{mode}'")

    if mode == "heuristic":
        return HeuristicTokenCounter(chars_per_token=chars_per_token)

    try:
        return HfTokenCounter.from_config(cfg, repo_root, model_id_override=model_id_override)
    except Exception as exc:
        if mode == "hf":
            raise RuntimeError(
                f"Failed to load Hugging Face tokenizer '{model_id_override or cfg.model_id}': {exc}. "
                "Install optional dependencies with: uv pip install '.[tokenizer]'"
            ) from exc
        reason = f"{type(exc).__name__}: {exc}"
        print(
            f"[warn] Real tokenizer unavailable ({reason}); falling back to heuristic estimator.",
            file=sys.stderr,
        )
        return HeuristicTokenCounter(chars_per_token=chars_per_token, fallback_reason=reason)


def _percentile(sorted_vals: list[int], q: float) -> int:
    if not sorted_vals:
        return 0
    idx = min(len(sorted_vals) - 1, max(0, int(math.ceil(q * len(sorted_vals))) - 1))
    return sorted_vals[idx]


def summarize_token_lengths(counts: Sequence[int], max_seq_length: int) -> dict[str, Any]:
    """Return total, min, p50, p95, max, and count exceeding `max_seq_length`."""
    if not counts:
        return {
            "total": 0,
            "min": 0,
            "p50": 0,
            "p95": 0,
            "max": 0,
            "over_max_seq": 0,
        }
    ordered = sorted(counts)
    return {
        "total": sum(ordered),
        "min": ordered[0],
        "p50": _percentile(ordered, 0.50),
        "p95": _percentile(ordered, 0.95),
        "max": ordered[-1],
        "over_max_seq": sum(1 for c in ordered if c > max_seq_length),
    }
