"""Typed TOML configuration loader and validator for Shard LLM training."""

from __future__ import annotations

import tomllib
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any

VALID_STAGES = ("sft", "cpt", "all")
VALID_BACKENDS = ("auto", "unsloth", "transformers")
VALID_PRECISIONS = ("auto", "bf16", "fp16", "fp32")
VALID_WANDB_MODES = ("auto", "online", "offline", "disabled")


@dataclass(frozen=True)
class RunConfig:
    name: str
    stage: str
    seed: int
    output_dir: str


@dataclass(frozen=True)
class ModelConfig:
    model_id: str
    backend: str
    precision: str
    load_in_4bit: bool
    max_seq_length: int
    enable_thinking: bool
    mask_empty_think: bool
    gradient_checkpointing: bool
    attn_implementation: str


@dataclass(frozen=True)
class DataConfig:
    train_path: str
    val_path: str
    test_path: str
    cpt_path: str
    tokenizer_cache_dir: str
    tokenizer_fallback_id: str
    drop_over_max_seq: bool
    group_by_length: bool
    cpt_eval_ratio: float


@dataclass(frozen=True)
class LoraConfigSpec:
    r: int
    lora_alpha: int
    lora_dropout: float
    bias: str
    target_suffixes: tuple[str, ...]


@dataclass(frozen=True)
class StageHyperparams:
    num_train_epochs: float
    learning_rate: float
    per_device_train_batch_size: int
    per_device_eval_batch_size: int
    gradient_accumulation_steps: int
    warmup_ratio: float
    weight_decay: float
    lr_scheduler_type: str
    logging_steps: int
    eval_steps: int
    save_steps: int
    save_total_limit: int
    max_grad_norm: float
    load_best_model_at_end: bool = False


@dataclass(frozen=True)
class TrackingConfig:
    report_to: tuple[str, ...]
    tensorboard_dir: str
    wandb_project: str
    wandb_mode: str


@dataclass(frozen=True)
class ExportConfig:
    save_lora: bool
    save_merged: bool
    save_gguf: bool
    gguf_quant: str
    export_dir: str


@dataclass(frozen=True)
class SmokeConfig:
    train_samples: int
    val_samples: int
    cpt_samples: int
    max_steps: int
    max_seq_length: int


@dataclass(frozen=True)
class TrainConfig:
    run: RunConfig
    model: ModelConfig
    data: DataConfig
    lora: LoraConfigSpec
    cpt: StageHyperparams
    sft: StageHyperparams
    tracking: TrackingConfig
    export: ExportConfig
    smoke: SmokeConfig

    def with_overrides(
        self,
        *,
        stage: str | None = None,
        output_dir: str | None = None,
        model_id: str | None = None,
        backend: str | None = None,
        precision: str | None = None,
        load_in_4bit: bool | None = None,
        max_seq_length: int | None = None,
        report_to: tuple[str, ...] | None = None,
        wandb_mode: str | None = None,
        save_gguf: bool | None = None,
        sft_epochs: float | None = None,
        cpt_epochs: float | None = None,
    ) -> TrainConfig:
        cfg = self
        if stage is not None:
            if stage not in VALID_STAGES:
                raise ValueError(f"Unsupported stage '{stage}'; expected one of {VALID_STAGES}")
            cfg = replace(cfg, run=replace(cfg.run, stage=stage))
        if output_dir is not None:
            cfg = replace(cfg, run=replace(cfg.run, output_dir=output_dir))
        if model_id is not None:
            cfg = replace(cfg, model=replace(cfg.model, model_id=model_id))
        if backend is not None:
            if backend not in VALID_BACKENDS:
                raise ValueError(f"Unsupported backend '{backend}'; expected one of {VALID_BACKENDS}")
            cfg = replace(cfg, model=replace(cfg.model, backend=backend))
        if precision is not None:
            if precision not in VALID_PRECISIONS:
                raise ValueError(f"Unsupported precision '{precision}'; expected one of {VALID_PRECISIONS}")
            cfg = replace(cfg, model=replace(cfg.model, precision=precision))
        if load_in_4bit is not None:
            cfg = replace(cfg, model=replace(cfg.model, load_in_4bit=load_in_4bit))
        if max_seq_length is not None:
            if max_seq_length <= 0:
                raise ValueError("max_seq_length must be > 0")
            cfg = replace(cfg, model=replace(cfg.model, max_seq_length=max_seq_length))
        if report_to is not None:
            cfg = replace(cfg, tracking=replace(cfg.tracking, report_to=report_to))
        if wandb_mode is not None:
            if wandb_mode not in VALID_WANDB_MODES:
                raise ValueError(f"Unsupported wandb_mode '{wandb_mode}'; expected one of {VALID_WANDB_MODES}")
            cfg = replace(cfg, tracking=replace(cfg.tracking, wandb_mode=wandb_mode))
        if save_gguf is not None:
            cfg = replace(cfg, export=replace(cfg.export, save_gguf=save_gguf))
        if sft_epochs is not None:
            if sft_epochs <= 0:
                raise ValueError("sft_epochs must be > 0")
            cfg = replace(cfg, sft=replace(cfg.sft, num_train_epochs=sft_epochs))
        if cpt_epochs is not None:
            if cpt_epochs <= 0:
                raise ValueError("cpt_epochs must be > 0")
            cfg = replace(cfg, cpt=replace(cfg.cpt, num_train_epochs=cpt_epochs))
        return cfg


def _section(raw: dict[str, Any], name: str) -> dict[str, Any]:
    value = raw.get(name)
    if not isinstance(value, dict):
        raise ValueError(f"Missing or invalid table [{name}] in training config")
    return value


def _str_tuple(value: Any, field_name: str) -> tuple[str, ...]:
    if not isinstance(value, list) or not all(isinstance(item, str) and item.strip() for item in value):
        raise ValueError(f"{field_name} must be a list of non-empty strings")
    return tuple(item.strip() for item in value)


def _load_stage_hp(sec: dict[str, Any], *, default_load_best: bool = False) -> StageHyperparams:
    eval_steps = int(sec["eval_steps"])
    save_steps = int(sec["save_steps"])
    load_best = bool(sec.get("load_best_model_at_end", default_load_best))
    if load_best and save_steps % eval_steps != 0:
        raise ValueError(
            f"save_steps ({save_steps}) must be a multiple of eval_steps ({eval_steps}) "
            "when load_best_model_at_end is true"
        )
    hp = StageHyperparams(
        num_train_epochs=float(sec["num_train_epochs"]),
        learning_rate=float(sec["learning_rate"]),
        per_device_train_batch_size=int(sec["per_device_train_batch_size"]),
        per_device_eval_batch_size=int(sec["per_device_eval_batch_size"]),
        gradient_accumulation_steps=int(sec["gradient_accumulation_steps"]),
        warmup_ratio=float(sec["warmup_ratio"]),
        weight_decay=float(sec["weight_decay"]),
        lr_scheduler_type=str(sec["lr_scheduler_type"]),
        logging_steps=int(sec["logging_steps"]),
        eval_steps=eval_steps,
        save_steps=save_steps,
        save_total_limit=int(sec["save_total_limit"]),
        max_grad_norm=float(sec["max_grad_norm"]),
        load_best_model_at_end=load_best,
    )
    if hp.num_train_epochs <= 0 or hp.learning_rate <= 0:
        raise ValueError("num_train_epochs and learning_rate must be > 0")
    if hp.per_device_train_batch_size <= 0 or hp.gradient_accumulation_steps <= 0:
        raise ValueError("batch sizes and gradient_accumulation_steps must be > 0")
    if not (0.0 <= hp.warmup_ratio < 1.0):
        raise ValueError("warmup_ratio must be in [0, 1)")
    return hp


def load_train_config(path: Path) -> TrainConfig:
    """Parse and validate a training TOML configuration file."""
    with path.open("rb") as fh:
        raw = tomllib.load(fh)

    run_raw = _section(raw, "run")
    model_raw = _section(raw, "model")
    data_raw = _section(raw, "data")
    lora_raw = _section(raw, "lora")
    cpt_raw = _section(raw, "cpt")
    sft_raw = _section(raw, "sft")
    track_raw = _section(raw, "tracking")
    export_raw = _section(raw, "export")
    smoke_raw = _section(raw, "smoke")

    stage = str(run_raw["stage"]).lower()
    if stage not in VALID_STAGES:
        raise ValueError(f"run.stage must be one of {VALID_STAGES}, got '{stage}'")

    backend = str(model_raw["backend"]).lower()
    if backend not in VALID_BACKENDS:
        raise ValueError(f"model.backend must be one of {VALID_BACKENDS}, got '{backend}'")

    precision = str(model_raw["precision"]).lower()
    if precision not in VALID_PRECISIONS:
        raise ValueError(f"model.precision must be one of {VALID_PRECISIONS}, got '{precision}'")

    wandb_mode = str(track_raw["wandb_mode"]).lower()
    if wandb_mode not in VALID_WANDB_MODES:
        raise ValueError(f"tracking.wandb_mode must be one of {VALID_WANDB_MODES}, got '{wandb_mode}'")

    max_seq_length = int(model_raw["max_seq_length"])
    if max_seq_length <= 0:
        raise ValueError("model.max_seq_length must be > 0")

    cpt_eval_ratio = float(data_raw["cpt_eval_ratio"])
    if not (0.0 <= cpt_eval_ratio < 0.5):
        raise ValueError("data.cpt_eval_ratio must be in [0, 0.5)")

    target_suffixes = _str_tuple(lora_raw["target_suffixes"], "lora.target_suffixes")
    if not target_suffixes:
        raise ValueError("lora.target_suffixes must not be empty")

    report_to_raw = track_raw.get("report_to", ["tensorboard"])
    if not isinstance(report_to_raw, list) or not all(isinstance(x, str) for x in report_to_raw):
        raise ValueError("tracking.report_to must be a list of strings")
    report_to = tuple(x.strip().lower() for x in report_to_raw if x.strip())

    lora_r = int(lora_raw["r"])
    lora_alpha = int(lora_raw["lora_alpha"])
    if lora_r <= 0 or lora_alpha <= 0:
        raise ValueError("lora.r and lora.lora_alpha must be > 0")

    return TrainConfig(
        run=RunConfig(
            name=str(run_raw["name"]),
            stage=stage,
            seed=int(run_raw["seed"]),
            output_dir=str(run_raw["output_dir"]),
        ),
        model=ModelConfig(
            model_id=str(model_raw["model_id"]),
            backend=backend,
            precision=precision,
            load_in_4bit=bool(model_raw["load_in_4bit"]),
            max_seq_length=max_seq_length,
            enable_thinking=bool(model_raw["enable_thinking"]),
            mask_empty_think=bool(model_raw["mask_empty_think"]),
            gradient_checkpointing=bool(model_raw["gradient_checkpointing"]),
            attn_implementation=str(model_raw["attn_implementation"]),
        ),
        data=DataConfig(
            train_path=str(data_raw["train_path"]),
            val_path=str(data_raw["val_path"]),
            test_path=str(data_raw["test_path"]),
            cpt_path=str(data_raw["cpt_path"]),
            tokenizer_cache_dir=str(data_raw["tokenizer_cache_dir"]),
            tokenizer_fallback_id=str(data_raw["tokenizer_fallback_id"]),
            drop_over_max_seq=bool(data_raw["drop_over_max_seq"]),
            group_by_length=bool(data_raw["group_by_length"]),
            cpt_eval_ratio=cpt_eval_ratio,
        ),
        lora=LoraConfigSpec(
            r=lora_r,
            lora_alpha=lora_alpha,
            lora_dropout=float(lora_raw["lora_dropout"]),
            bias=str(lora_raw["bias"]),
            target_suffixes=target_suffixes,
        ),
        cpt=_load_stage_hp(cpt_raw, default_load_best=False),
        sft=_load_stage_hp(sft_raw, default_load_best=True),
        tracking=TrackingConfig(
            report_to=report_to,
            tensorboard_dir=str(track_raw["tensorboard_dir"]),
            wandb_project=str(track_raw["wandb_project"]),
            wandb_mode=wandb_mode,
        ),
        export=ExportConfig(
            save_lora=bool(export_raw["save_lora"]),
            save_merged=bool(export_raw["save_merged"]),
            save_gguf=bool(export_raw["save_gguf"]),
            gguf_quant=str(export_raw["gguf_quant"]),
            export_dir=str(export_raw["export_dir"]),
        ),
        smoke=SmokeConfig(
            train_samples=int(smoke_raw["train_samples"]),
            val_samples=int(smoke_raw["val_samples"]),
            cpt_samples=int(smoke_raw["cpt_samples"]),
            max_steps=int(smoke_raw["max_steps"]),
            max_seq_length=int(smoke_raw["max_seq_length"]),
        ),
    )
