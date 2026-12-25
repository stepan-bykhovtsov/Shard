"""Transformers Trainer orchestration for CPT and SFT stages (works with Unsloth & pure PEFT)."""

from __future__ import annotations

import inspect
import os
import time
from pathlib import Path
from typing import Any

from shard_train.config import StageHyperparams, TrainConfig
from shard_train.data_prep import PreparedSplit, TokenizedSample
from shard_train.metrics_eval import compute_perplexity, resolve_report_to, write_json


class _ListCausalDataset:
    def __init__(self, samples: list[TokenizedSample]) -> None:
        self._samples = samples

    def __len__(self) -> int:
        return len(self._samples)

    def __getitem__(self, idx: int) -> dict[str, list[int]]:
        s = self._samples[idx]
        return {"input_ids": s.input_ids, "labels": s.labels}


class _PaddedCausalCollator:
    def __init__(self, pad_token_id: int) -> None:
        self._pad_token_id = pad_token_id

    def __call__(self, features: list[dict[str, list[int]]]) -> dict[str, Any]:
        import torch

        max_len = max(len(f["input_ids"]) for f in features)
        input_ids: list[list[int]] = []
        attention_mask: list[list[int]] = []
        labels: list[list[int]] = []
        for f in features:
            ids = f["input_ids"]
            lbl = f["labels"]
            pad_len = max_len - len(ids)
            input_ids.append(ids + [self._pad_token_id] * pad_len)
            attention_mask.append([1] * len(ids) + [0] * pad_len)
            labels.append(lbl + [-100] * pad_len)
        return {
            "input_ids": torch.tensor(input_ids, dtype=torch.long),
            "attention_mask": torch.tensor(attention_mask, dtype=torch.long),
            "labels": torch.tensor(labels, dtype=torch.long),
        }


def _build_training_args(
    *,
    output_dir: Path,
    tb_dir: Path,
    stage_name: str,
    hp: StageHyperparams,
    cfg: TrainConfig,
    precision: str,
    report_to: list[str],
    max_steps: int,
    smoke_test: bool,
    has_eval: bool,
) -> Any:
    from transformers import TrainingArguments

    sig = inspect.signature(TrainingArguments.__init__)
    supported = set(sig.parameters.keys())

    eval_mode = "steps" if has_eval else "no"
    save_mode = "no" if smoke_test else ("steps" if has_eval else "epoch")
    eval_steps = 1 if smoke_test else hp.eval_steps
    save_steps = hp.save_steps
    logging_steps = 1 if smoke_test else hp.logging_steps
    load_best = bool(hp.load_best_model_at_end and has_eval and not smoke_test)

    kwargs: dict[str, Any] = {
        "output_dir": str(output_dir),
        "run_name": f"{cfg.run.name}-{stage_name}",
        "seed": cfg.run.seed,
        "num_train_epochs": hp.num_train_epochs,
        "max_steps": max_steps,
        "learning_rate": hp.learning_rate,
        "per_device_train_batch_size": 1 if smoke_test else hp.per_device_train_batch_size,
        "per_device_eval_batch_size": 1 if smoke_test else hp.per_device_eval_batch_size,
        "gradient_accumulation_steps": 1 if smoke_test else hp.gradient_accumulation_steps,
        "weight_decay": hp.weight_decay,
        "lr_scheduler_type": hp.lr_scheduler_type,
        "logging_steps": logging_steps,
        "eval_steps": eval_steps,
        "save_steps": save_steps,
        "save_total_limit": hp.save_total_limit,
        "max_grad_norm": hp.max_grad_norm,
        "save_strategy": save_mode,
        "load_best_model_at_end": load_best,
        "metric_for_best_model": "eval_loss",
        "greater_is_better": False,
        "bf16": precision == "bf16",
        "fp16": precision == "fp16",
        "group_by_length": cfg.data.group_by_length,
        "remove_unused_columns": False,
        "report_to": report_to if report_to else "none",
        "logging_dir": str(tb_dir),
        "optim": "adamw_torch_fused" if precision in ("bf16", "fp16") else "adamw_torch",
        "dataloader_pin_memory": precision in ("bf16", "fp16"),
    }
    if "eval_strategy" in supported:
        kwargs["eval_strategy"] = eval_mode
    else:
        kwargs["evaluation_strategy"] = eval_mode

    if "warmup_ratio" in supported:
        kwargs["warmup_ratio"] = hp.warmup_ratio
    elif "warmup_steps" in supported:
        kwargs["warmup_steps"] = 0 if smoke_test else max(1, int(hp.warmup_ratio * 100))

    filtered = {k: v for k, v in kwargs.items() if k in supported}
    return TrainingArguments(**filtered)


def run_stage(
    *,
    stage_name: str,
    model: Any,
    tokenizer: Any,
    train_split: PreparedSplit,
    eval_split: PreparedSplit | None,
    test_split: PreparedSplit | None,
    hp: StageHyperparams,
    cfg: TrainConfig,
    precision: str,
    stage_out_dir: Path,
    tb_dir: Path,
    smoke_test: bool = False,
    resume_from_checkpoint: str | None = None,
) -> dict[str, Any]:
    """Execute a single CPT or SFT training stage and save its LoRA adapter + metrics."""
    from transformers import Trainer

    report_to, wandb_mode, track_warnings = resolve_report_to(
        cfg.tracking.report_to,
        wandb_mode=cfg.tracking.wandb_mode,
    )
    for warn in track_warnings:
        print(f"[warn] {warn}")
    if wandb_mode is not None:
        os.environ["WANDB_MODE"] = wandb_mode
        os.environ.setdefault("WANDB_PROJECT", cfg.tracking.wandb_project)
    if "tensorboard" in report_to:
        os.environ.setdefault("TENSORBOARD_LOGGING_DIR", str(tb_dir))

    pad_token_id = tokenizer.pad_token_id if tokenizer.pad_token_id is not None else (tokenizer.eos_token_id or 0)
    collator = _PaddedCausalCollator(int(pad_token_id))
    has_eval = eval_split is not None and len(eval_split.samples) > 0
    max_steps = cfg.smoke.max_steps if smoke_test else -1

    args = _build_training_args(
        output_dir=stage_out_dir / "checkpoints",
        tb_dir=tb_dir / stage_name,
        stage_name=stage_name,
        hp=hp,
        cfg=cfg,
        precision=precision,
        report_to=report_to,
        max_steps=max_steps,
        smoke_test=smoke_test,
        has_eval=has_eval,
    )

    trainer_sig = inspect.signature(Trainer.__init__).parameters
    trainer_kwargs: dict[str, Any] = {
        "model": model,
        "args": args,
        "train_dataset": _ListCausalDataset(train_split.samples),
        "eval_dataset": _ListCausalDataset(eval_split.samples) if has_eval and eval_split is not None else None,
        "data_collator": collator,
    }
    if "processing_class" in trainer_sig:
        trainer_kwargs["processing_class"] = tokenizer
    else:
        trainer_kwargs["tokenizer"] = tokenizer

    trainer = Trainer(**trainer_kwargs)

    t0 = time.monotonic()
    train_result = trainer.train(resume_from_checkpoint=resume_from_checkpoint)
    elapsed_sec = round(time.monotonic() - t0, 2)

    val_metrics: dict[str, Any] = {}
    if has_eval and eval_split is not None:
        raw_val = trainer.evaluate(eval_dataset=_ListCausalDataset(eval_split.samples))
        val_metrics = dict(raw_val)
        val_metrics["eval_perplexity"] = compute_perplexity(raw_val.get("eval_loss"))

    test_metrics: dict[str, Any] = {}
    if test_split is not None and len(test_split.samples) > 0 and not smoke_test:
        raw_test = trainer.evaluate(
            eval_dataset=_ListCausalDataset(test_split.samples),
            metric_key_prefix="eval",
        )
        test_metrics = dict(raw_test)
        test_metrics["eval_perplexity"] = compute_perplexity(raw_test.get("eval_loss"))

    adapter_dir = stage_out_dir / "adapter"
    adapter_dir.mkdir(parents=True, exist_ok=True)
    model.save_pretrained(str(adapter_dir))
    tokenizer.save_pretrained(str(adapter_dir))

    summary = {
        "stage": stage_name,
        "smoke_test": smoke_test,
        "elapsed_sec": elapsed_sec,
        "global_step": int(getattr(train_result, "global_step", 0)),
        "train_loss": float(getattr(train_result, "training_loss", 0.0)),
        "report_to": report_to,
        "adapter_dir": str(adapter_dir),
        "val_metrics": val_metrics,
        "test_metrics": test_metrics,
        "train_data": train_split.summary(cfg.smoke.max_seq_length if smoke_test else cfg.model.max_seq_length),
        "eval_data": (
            eval_split.summary(cfg.smoke.max_seq_length if smoke_test else cfg.model.max_seq_length)
            if eval_split is not None
            else None
        ),
    }
    write_json(stage_out_dir / f"{stage_name}_metrics.json", summary)
    return summary
