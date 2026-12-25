"""Main CLI entrypoint for training Qwen3.5-2B / Qwen3.5-9B on the Shard dataset."""

from __future__ import annotations

import argparse
import json
import os
import sys
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
SRC_DIR = REPO_ROOT / "ml" / "src"
if str(SRC_DIR) not in sys.path:
    sys.path.insert(0, str(SRC_DIR))

from shard_train.config import TrainConfig, load_train_config  # noqa: E402
from shard_train.data_prep import (  # noqa: E402
    CachedQwenTokenizerAdapter,
    PreparedSplit,
    estimate_steps_per_epoch,
    find_cached_tokenizer_snapshot,
    load_jsonl,
    prepare_cpt_split,
    prepare_sft_split,
    split_cpt_rows,
)
from shard_train.metrics_eval import compare_ab_runs, resolve_report_to, write_json  # noqa: E402


def _resolve_path(path_str: str) -> Path:
    path = Path(path_str)
    return path if path.is_absolute() else (REPO_ROOT / path)


def _load_offline_tokenizer(cfg: TrainConfig) -> tuple[CachedQwenTokenizerAdapter, str]:
    cache_dir = _resolve_path(cfg.data.tokenizer_cache_dir)
    candidates = [cfg.model.model_id, cfg.data.tokenizer_fallback_id]
    snap = find_cached_tokenizer_snapshot(cache_dir, candidates)
    if snap is not None:
        return CachedQwenTokenizerAdapter(snap, enable_thinking=cfg.model.enable_thinking), str(snap)

    # Attempt downloading only tokenizer assets if nothing is cached yet.
    from huggingface_hub import hf_hub_download

    cache_dir.mkdir(parents=True, exist_ok=True)
    last_exc: Exception | None = None
    for model_id in candidates:
        try:
            tok_file = Path(hf_hub_download(model_id, "tokenizer.json", cache_dir=str(cache_dir)))
            for opt_file in ("tokenizer_config.json", "chat_template.jinja"):
                try:
                    hf_hub_download(model_id, opt_file, cache_dir=str(cache_dir))
                except Exception:
                    pass
            return CachedQwenTokenizerAdapter(tok_file.parent, enable_thinking=cfg.model.enable_thinking), str(
                tok_file.parent
            )
        except Exception as exc:
            last_exc = exc
    raise RuntimeError(
        f"No cached Qwen3.5 tokenizer found in {cache_dir} and download failed: {last_exc}"
    )


def _prepare_all_splits(
    cfg: TrainConfig,
    tokenizer: Any,
    *,
    smoke_test: bool,
) -> dict[str, PreparedSplit | None]:
    max_seq = cfg.smoke.max_seq_length if smoke_test else cfg.model.max_seq_length
    train_limit = cfg.smoke.train_samples if smoke_test else None
    val_limit = cfg.smoke.val_samples if smoke_test else None
    cpt_limit = cfg.smoke.cpt_samples if smoke_test else None

    result: dict[str, PreparedSplit | None] = {
        "cpt_train": None,
        "cpt_eval": None,
        "sft_train": None,
        "sft_val": None,
        "sft_test": None,
    }

    if cfg.run.stage in ("cpt", "all"):
        cpt_path = _resolve_path(cfg.data.cpt_path)
        cpt_rows = load_jsonl(cpt_path)
        cpt_train_rows, cpt_eval_rows = split_cpt_rows(
            cpt_rows,
            eval_ratio=cfg.data.cpt_eval_ratio,
            seed=cfg.run.seed,
        )
        result["cpt_train"] = prepare_cpt_split(
            cpt_train_rows,
            tokenizer,
            split_name="cpt_train",
            max_seq_length=max_seq,
            drop_over_max_seq=cfg.data.drop_over_max_seq,
            limit=cpt_limit,
        )
        if cpt_eval_rows:
            result["cpt_eval"] = prepare_cpt_split(
                cpt_eval_rows,
                tokenizer,
                split_name="cpt_eval",
                max_seq_length=max_seq,
                drop_over_max_seq=cfg.data.drop_over_max_seq,
                limit=val_limit,
            )

    if cfg.run.stage in ("sft", "all"):
        result["sft_train"] = prepare_sft_split(
            load_jsonl(_resolve_path(cfg.data.train_path)),
            tokenizer,
            split_name="sft_train",
            max_seq_length=max_seq,
            drop_over_max_seq=cfg.data.drop_over_max_seq,
            enable_thinking=cfg.model.enable_thinking,
            mask_empty_think=cfg.model.mask_empty_think,
            limit=train_limit,
        )
        val_path = _resolve_path(cfg.data.val_path)
        if val_path.is_file():
            result["sft_val"] = prepare_sft_split(
                load_jsonl(val_path),
                tokenizer,
                split_name="sft_val",
                max_seq_length=max_seq,
                drop_over_max_seq=cfg.data.drop_over_max_seq,
                enable_thinking=cfg.model.enable_thinking,
                mask_empty_think=cfg.model.mask_empty_think,
                limit=val_limit,
            )
        test_path = _resolve_path(cfg.data.test_path)
        if test_path.is_file() and not smoke_test:
            result["sft_test"] = prepare_sft_split(
                load_jsonl(test_path),
                tokenizer,
                split_name="sft_test",
                max_seq_length=max_seq,
                drop_over_max_seq=cfg.data.drop_over_max_seq,
                enable_thinking=cfg.model.enable_thinking,
                mask_empty_think=cfg.model.mask_empty_think,
            )

    return result


def _print_split_summary(label: str, split: PreparedSplit | None, max_seq: int, bs: int, grad_accum: int) -> dict[str, Any] | None:
    if split is None:
        return None
    s = split.summary(max_seq)
    steps = estimate_steps_per_epoch(s["kept"], bs, grad_accum)
    s["estimated_steps_per_epoch"] = steps
    print(
        f"  {label:<10}: kept={s['kept']:>4}, dropped={s['dropped']:>2} "
        f"(>{max_seq}: {s['dropped_over_max_seq']}), tokens={s['total_tokens']:>9,}, "
        f"supervised={s['supervised_tokens']:>9,} ({s['supervised_ratio'] * 100:5.1f}%), "
        f"p50/p95/max={s['p50_len']}/{s['p95_len']}/{s['max_len']}, steps/ep={steps}"
    )
    if split.dropped:
        for d in split.dropped[:10]:
            print(f"    [drop] {d.split}[{d.index}] len={d.length} reason={d.reason} :: {d.preview}")
        if len(split.dropped) > 10:
            print(f"    ... +{len(split.dropped) - 10} more dropped items")
    return s


def _run_dry_run(cfg: TrainConfig, *, smoke_test: bool) -> int:
    tokenizer, source = _load_offline_tokenizer(cfg)
    max_seq = cfg.smoke.max_seq_length if smoke_test else cfg.model.max_seq_length
    splits = _prepare_all_splits(cfg, tokenizer, smoke_test=smoke_test)
    report_to, wandb_mode, track_warnings = resolve_report_to(
        cfg.tracking.report_to,
        wandb_mode=cfg.tracking.wandb_mode,
    )

    print(f"=== Shard Training Dry Run ({cfg.run.name}) ===")
    print(f"Model      : {cfg.model.model_id} (backend={cfg.model.backend}, precision={cfg.model.precision}, 4bit={cfg.model.load_in_4bit})")
    print(f"Stage      : {cfg.run.stage} | max_seq_length={max_seq} | drop_over_max_seq={cfg.data.drop_over_max_seq}")
    print(f"Thinking   : enable_thinking={cfg.model.enable_thinking}, mask_empty_think={cfg.model.mask_empty_think}")
    print(f"LoRA       : r={cfg.lora.r}, alpha={cfg.lora.lora_alpha}, targets={list(cfg.lora.target_suffixes)}")
    print(f"Tokenizer  : {source}")
    print(f"Tracking   : active={report_to or ['none']} (wandb_mode={wandb_mode})")
    for warn in track_warnings:
        print(f"  [warn] {warn}")

    print("\n--- Prepared Splits ---")
    summaries: dict[str, Any] = {}
    if splits["cpt_train"] is not None:
        summaries["cpt_train"] = _print_split_summary(
            "cpt_train", splits["cpt_train"], max_seq, cfg.cpt.per_device_train_batch_size, cfg.cpt.gradient_accumulation_steps
        )
        summaries["cpt_eval"] = _print_split_summary(
            "cpt_eval", splits["cpt_eval"], max_seq, cfg.cpt.per_device_eval_batch_size, 1
        )
    if splits["sft_train"] is not None:
        summaries["sft_train"] = _print_split_summary(
            "sft_train", splits["sft_train"], max_seq, cfg.sft.per_device_train_batch_size, cfg.sft.gradient_accumulation_steps
        )
        summaries["sft_val"] = _print_split_summary(
            "sft_val", splits["sft_val"], max_seq, cfg.sft.per_device_eval_batch_size, 1
        )
        summaries["sft_test"] = _print_split_summary(
            "sft_test", splits["sft_test"], max_seq, cfg.sft.per_device_eval_batch_size, 1
        )

    out_dir = _resolve_path(cfg.run.output_dir)
    report_path = out_dir / "dry_run_report.json"
    write_json(
        report_path,
        {
            "run_name": cfg.run.name,
            "model_id": cfg.model.model_id,
            "stage": cfg.run.stage,
            "max_seq_length": max_seq,
            "tokenizer_source": source,
            "report_to": report_to,
            "splits": summaries,
            "dropped": {
                k: [d.__dict__ for d in v.dropped]
                for k, v in splits.items()
                if v is not None and v.dropped
            },
        },
    )
    print(f"\nDry-run report saved -> {report_path}")
    return 0


def _run_training(cfg: TrainConfig, args: argparse.Namespace) -> int:
    from export import export_model_artifacts
    from shard_train.model_loader import load_model_and_tokenizer
    from shard_train.trainer_runner import run_stage

    os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")
    max_seq = cfg.smoke.max_seq_length if args.smoke_test else cfg.model.max_seq_length
    out_dir = _resolve_path(cfg.run.output_dir)
    tb_dir = out_dir / cfg.tracking.tensorboard_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    print(f"=== Loading model: {cfg.model.model_id} (stage={cfg.run.stage}, smoke={args.smoke_test}) ===")
    model, tokenizer, runtime_info = load_model_and_tokenizer(
        cfg,
        max_seq_length=max_seq,
        is_cpu_smoke=args.cpu_smoke,
    )
    print(json.dumps(runtime_info, indent=2, ensure_ascii=False))

    splits = _prepare_all_splits(cfg, tokenizer, smoke_test=args.smoke_test)
    if splits["cpt_train"] is not None:
        _print_split_summary("cpt_train", splits["cpt_train"], max_seq, cfg.cpt.per_device_train_batch_size, cfg.cpt.gradient_accumulation_steps)
    if splits["sft_train"] is not None:
        _print_split_summary("sft_train", splits["sft_train"], max_seq, cfg.sft.per_device_train_batch_size, cfg.sft.gradient_accumulation_steps)

    summary: dict[str, Any] = {
        "run_name": cfg.run.name,
        "model_id": cfg.model.model_id,
        "stage": cfg.run.stage,
        "smoke_test": args.smoke_test,
        "runtime": runtime_info,
        "cpt": None,
        "sft": None,
        "export": None,
    }

    if cfg.run.stage in ("cpt", "all"):
        assert splits["cpt_train"] is not None
        print("\n=== Stage 1: CPT (Continued Pre-Training) ===")
        summary["cpt"] = run_stage(
            stage_name="cpt",
            model=model,
            tokenizer=tokenizer,
            train_split=splits["cpt_train"],
            eval_split=splits["cpt_eval"],
            test_split=None,
            hp=cfg.cpt,
            cfg=cfg,
            precision=runtime_info["precision"],
            stage_out_dir=out_dir / "cpt",
            tb_dir=tb_dir,
            smoke_test=args.smoke_test,
            resume_from_checkpoint=args.resume if cfg.run.stage == "cpt" else None,
        )

    if cfg.run.stage in ("sft", "all"):
        assert splits["sft_train"] is not None
        print("\n=== Stage 2: SFT (Supervised Fine-Tuning) ===")
        summary["sft"] = run_stage(
            stage_name="sft",
            model=model,
            tokenizer=tokenizer,
            train_split=splits["sft_train"],
            eval_split=splits["sft_val"],
            test_split=splits["sft_test"],
            hp=cfg.sft,
            cfg=cfg,
            precision=runtime_info["precision"],
            stage_out_dir=out_dir / "sft",
            tb_dir=tb_dir,
            smoke_test=args.smoke_test,
            resume_from_checkpoint=args.resume if cfg.run.stage == "sft" else None,
        )

    if not args.smoke_test and not args.no_export:
        print("\n=== Exporting artifacts ===")
        summary["export"] = export_model_artifacts(
            model=model,
            tokenizer=tokenizer,
            backend=runtime_info["backend"],
            export_root=out_dir / cfg.export.export_dir,
            save_lora=cfg.export.save_lora,
            save_merged=cfg.export.save_merged,
            save_gguf=cfg.export.save_gguf,
            gguf_quant=cfg.export.gguf_quant,
            llama_cpp_dir=args.llama_cpp_dir,
        )

    metrics_path = out_dir / "metrics_summary.json"
    write_json(metrics_path, summary)
    print(f"\nDone! Metrics summary -> {metrics_path}")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="shard-train",
        description="Пайплайн BF16 LoRA обучения Qwen3.5-2B / Qwen3.5-9B на датасете Shard.",
    )
    parser.add_argument("--config", type=Path, default=REPO_ROOT / "ml" / "configs" / "train_qwen35_2b.toml")
    parser.add_argument("--stage", choices=("sft", "cpt", "all"), default=None)
    parser.add_argument("--output-dir", default=None)
    parser.add_argument("--model-id", default=None)
    parser.add_argument("--backend", choices=("auto", "unsloth", "transformers"), default=None)
    parser.add_argument("--precision", choices=("auto", "bf16", "fp16", "fp32"), default=None)
    parser.add_argument("--load-in-4bit", action="store_true", help="Экспериментально включить 4-bit QLoRA (не рекомендуется для Qwen3.5)")
    parser.add_argument("--max-seq-length", type=int, default=None)
    parser.add_argument("--epochs", type=float, default=None, help="Переопределить число эпох SFT")
    parser.add_argument("--cpt-epochs", type=float, default=None, help="Переопределить число эпох CPT")
    parser.add_argument("--report-to", nargs="*", default=None, help="tensorboard wandb none")
    parser.add_argument("--wandb-mode", choices=("auto", "online", "offline", "disabled"), default=None)
    parser.add_argument("--no-gguf", action="store_true", help="Не конвертировать модель в GGUF")
    parser.add_argument("--no-export", action="store_true", help="Не сохранять merged/GGUF (только LoRA и метрики)")
    parser.add_argument("--llama-cpp-dir", type=Path, default=None, help="Путь к llama.cpp для fallback-экспорта GGUF")
    parser.add_argument("--resume", default=None, help="Путь к checkpoint-* для продолжения обучения")
    parser.add_argument("--dry-run", action="store_true", help="Только офлайн-токенизация, фильтрация и отчёт (без GPU)")
    parser.add_argument("--smoke-test", action="store_true", help="Короткий тест на 16 примерах и 3 шагах")
    parser.add_argument("--cpu-smoke", action="store_true", help="Принудительно запустить --smoke-test на CPU")
    parser.add_argument(
        "--compare-ab",
        nargs=2,
        type=Path,
        metavar=("SFT_ONLY_JSON", "CPT_SFT_JSON"),
        default=None,
        help="Сравнить val/test loss между SFT-only и CPT->SFT прогонами",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)

    if args.compare_ab is not None:
        report = compare_ab_runs(args.compare_ab[0], args.compare_ab[1])
        print(json.dumps(report, indent=2, ensure_ascii=False))
        return 0

    cfg = load_train_config(args.config).with_overrides(
        stage=args.stage,
        output_dir=args.output_dir,
        model_id=args.model_id,
        backend=args.backend,
        precision=args.precision,
        load_in_4bit=True if args.load_in_4bit else None,
        max_seq_length=args.max_seq_length,
        report_to=tuple(args.report_to) if args.report_to is not None else None,
        wandb_mode=args.wandb_mode,
        save_gguf=False if args.no_gguf else None,
        sft_epochs=args.epochs,
        cpt_epochs=args.cpt_epochs,
    )

    if args.dry_run:
        return _run_dry_run(cfg, smoke_test=args.smoke_test)
    return _run_training(cfg, args)


if __name__ == "__main__":
    raise SystemExit(main())
