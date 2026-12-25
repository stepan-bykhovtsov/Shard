"""Metrics formatting, tracking backend resolution, and CPT-vs-SFT A/B comparison helpers."""

from __future__ import annotations

import importlib.util
import json
import math
import os
from pathlib import Path
from typing import Any, Sequence


def compute_perplexity(loss: float | None) -> float | None:
    """Safely convert cross-entropy loss to perplexity."""
    if loss is None or math.isnan(loss) or math.isinf(loss):
        return None
    if loss > 20.0:
        return float("inf")
    return round(math.exp(loss), 4)


def _has_wandb_credentials() -> bool:
    if os.environ.get("WANDB_API_KEY", "").strip():
        return True
    netrc = Path.home() / ".netrc"
    if netrc.is_file():
        text = netrc.read_text(encoding="utf-8", errors="ignore")
        if "api.wandb.ai" in text:
            return True
    return False


def resolve_report_to(
    requested: Sequence[str],
    *,
    wandb_mode: str = "auto",
) -> tuple[list[str], str | None, list[str]]:
    """Return `(effective_report_to, effective_wandb_mode, warnings)` without hanging on login prompts."""
    active: list[str] = []
    warnings: list[str] = []
    effective_wandb_mode: str | None = None

    for name in requested:
        key = name.strip().lower()
        if not key or key == "none":
            continue
        if key == "tensorboard":
            if importlib.util.find_spec("tensorboard") is not None:
                active.append("tensorboard")
            else:
                warnings.append("tensorboard is not installed; skipping TensorBoard logging.")
        elif key == "wandb":
            if wandb_mode == "disabled":
                continue
            if importlib.util.find_spec("wandb") is None:
                warnings.append("wandb is not installed; skipping W&B logging.")
                continue
            if wandb_mode == "offline":
                effective_wandb_mode = "offline"
                active.append("wandb")
            elif wandb_mode == "online" or _has_wandb_credentials():
                if not _has_wandb_credentials():
                    warnings.append(
                        "WANDB_API_KEY not found with wandb_mode='online'; switching W&B to offline mode."
                    )
                    effective_wandb_mode = "offline"
                else:
                    effective_wandb_mode = "online"
                active.append("wandb")
            else:
                warnings.append(
                    "W&B credentials (WANDB_API_KEY) not found; skipping W&B (set WANDB_API_KEY or --wandb-mode offline)."
                )
        else:
            active.append(key)

    return active, effective_wandb_mode, warnings


def write_json(path: Path, payload: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload, indent=2, ensure_ascii=False, sort_keys=True) + "\n", encoding="utf-8")


def compare_ab_runs(sft_only_summary_path: Path, cpt_sft_summary_path: Path) -> dict[str, Any]:
    """Compare SFT-only vs CPT->SFT runs using their saved `metrics_summary.json` files."""
    sft_only = json.loads(sft_only_summary_path.read_text(encoding="utf-8"))
    cpt_sft = json.loads(cpt_sft_summary_path.read_text(encoding="utf-8"))

    def _loss(summary: dict[str, Any], split: str) -> float | None:
        node = summary.get("sft", {}).get(f"{split}_metrics", {})
        val = node.get("eval_loss")
        return float(val) if isinstance(val, (int, float)) else None

    val_sft = _loss(sft_only, "val")
    val_cpt = _loss(cpt_sft, "val")
    test_sft = _loss(sft_only, "test")
    test_cpt = _loss(cpt_sft, "test")

    val_delta = round(val_cpt - val_sft, 5) if (val_sft is not None and val_cpt is not None) else None
    test_delta = round(test_cpt - test_sft, 5) if (test_sft is not None and test_cpt is not None) else None

    if val_delta is None:
        verdict = "Недостаточно данных val eval_loss для сравнения."
    elif val_delta < -0.01:
        verdict = f"CPT помог: val_loss ниже на {abs(val_delta):.4f}."
    elif val_delta > 0.01:
        verdict = f"CPT ухудшил результат: val_loss выше на {val_delta:.4f}. Лучше оставить SFT-only."
    else:
        verdict = f"Эффект CPT в пределах шума (Δ val_loss = {val_delta:+.4f}). Можно пропустить CPT для скорости."

    return {
        "sft_only_path": str(sft_only_summary_path),
        "cpt_sft_path": str(cpt_sft_summary_path),
        "val_loss_sft_only": val_sft,
        "val_loss_cpt_sft": val_cpt,
        "val_loss_delta_cpt_minus_sft": val_delta,
        "val_ppl_sft_only": compute_perplexity(val_sft),
        "val_ppl_cpt_sft": compute_perplexity(val_cpt),
        "test_loss_sft_only": test_sft,
        "test_loss_cpt_sft": test_cpt,
        "test_loss_delta_cpt_minus_sft": test_delta,
        "verdict": verdict,
    }
