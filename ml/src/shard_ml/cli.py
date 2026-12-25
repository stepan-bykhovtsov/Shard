"""Command-line interface for the Shard ML dataset pipeline."""

from __future__ import annotations

import argparse
from pathlib import Path
from typing import Sequence

from shard_ml.config import load_config
from shard_ml.pipeline import PipelineResult, run_pipeline


def _default_repo_root() -> Path:
    # ml/src/shard_ml/cli.py -> parents[3] == repository root
    return Path(__file__).resolve().parents[3]


def _print_summary(result: PipelineResult, mode: str) -> None:
    totals = result.metrics["totals"]
    dist = result.metrics["distributions"]
    cov = result.metrics["annotation_coverage"]
    qual = result.metrics["quality"]

    tok = result.metrics["token_counting"]
    tok_label = (
        f"exact ({tok['model_id']}, chat_template={tok['chat_template_used']}, "
        f"{tok['measured_chars_per_token']} chars/tok)"
        if tok["mode"] == "exact"
        else f"heuristic (chars/{tok.get('chars_per_token_param', 3.5)})"
    )
    tok_prefix = "" if tok["mode"] == "exact" else "~"
    sft_tok = tok["sft"]
    cpt_tok = tok["cpt"]
    print(f"=== Shard ML Dataset Pipeline ({mode}) ===")
    print(f"Target model : {result.metrics['target_model']}")
    print(f"Tokenizer    : {tok_label}")
    print(f"Guides       : {totals['guide_sections']} sections, {totals['guide_qa_pairs']} Q&A pairs")
    print(
        f"sys_tests    : {totals['sys_test_projects']} projects, "
        f"{cov['files_annotated']}/{cov['files_total']} files annotated ({cov['files_pct']}%), "
        f"{cov['declarations_annotated']}/{cov['declarations_total']} decls ({cov['declarations_pct']}%)"
    )
    print(
        f"Corpora      : examples={totals['example_files']} files, "
        f"std={totals['std_files']} files, "
        f"synthetic={totals['synthetic_files']} files (intrinsic stubs: {totals['intrinsic_stub_files']})"
    )
    print(
        f"CPT chunks   : {totals['cpt_chunks']} {dist['cpt_by_source_kind']} "
        f"(dropped dups: {totals['cpt_dropped_dups']}, {tok_prefix}{totals['cpt_tokens']:,} tokens, "
        f"p95={cpt_tok['p95']}, max={cpt_tok['max']}, >{tok['max_seq_length']}: {cpt_tok['over_max_seq']})"
    )
    print(
        f"SFT examples : {totals['sft_kept']} kept ({totals['sft_dropped_dups']} dropped dups), "
        f"{tok_prefix}{totals['sft_tokens']:,} tokens "
        f"(p50={sft_tok['p50']}, p95={sft_tok['p95']}, max={sft_tok['max']}, >{tok['max_seq_length']}: {sft_tok['over_max_seq']})"
    )
    print(f"Splits       : {dist['sft_by_split']}")
    print(f"Versions     : {dist['sft_by_version']}")
    print(f"Quality      : errors={qual['errors']}, warnings={qual['warnings']}, info={qual['info']}")

    print("\n--- Gap Analysis (actual / target / remaining) ---")
    for task_key, info in result.metrics["gap_analysis"].items():
        print(
            f"  {task_key:<22} {info['actual']:>4} / {info['target']:<4} "
            f"(need {info['remaining']:>4}, {info['coverage_pct']:>5.1f}%)"
        )

    if mode == "audit" and result.audit.issues:
        print("\n--- Quality Issues ---")
        for issue in result.audit.issues:
            loc = f"{issue.source_path}:{issue.line}" if issue.line else issue.source_path
            print(f"  [{issue.severity}] {issue.code} {loc} — {issue.message}")

    if mode == "build" and result.report_path is not None:
        print(f"\nReport   : {result.report_path}")
        print(f"Metrics  : {result.metrics_path}")
        print(f"Manifest : {result.manifest_path}")


def build_parser() -> argparse.ArgumentParser:
    repo_root = _default_repo_root()
    parser = argparse.ArgumentParser(
        prog="shard-ml",
        description="Сборка, аудит и статистика обучающего датасета для Shard.",
    )
    parser.add_argument(
        "mode",
        nargs="?",
        choices=("build", "audit", "stats"),
        default="build",
        help="Режим работы: build (полная сборка), audit (проверка разметки), stats (сводка без записи файлов).",
    )
    parser.add_argument(
        "--config",
        type=Path,
        default=repo_root / "ml" / "configs" / "dataset.toml",
        help="Путь к TOML-конфигурации датасета.",
    )
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=repo_root,
        help="Корневая директория репозитория Shard.",
    )
    parser.add_argument(
        "--output-dir",
        type=Path,
        default=None,
        help="Переопределить директорию выходных артефактов.",
    )
    parser.add_argument(
        "--versions",
        nargs="*",
        default=None,
        help="Переопределить фильтр версий sys_tests (например: --versions v0.2).",
    )
    parser.add_argument(
        "--tokenizer",
        choices=("auto", "hf", "heuristic"),
        default=None,
        help="Режим подсчёта токенов: auto, hf (требовать реальный токенизатор) или heuristic.",
    )
    parser.add_argument(
        "--tokenizer-model",
        default=None,
        help="Переопределить repo_id токенизатора Hugging Face (например: Qwen/Qwen3.5-9B).",
    )
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    cfg = load_config(args.config)
    versions_override = tuple(args.versions) if args.versions is not None else None
    result = run_pipeline(
        args.repo_root,
        cfg,
        write_outputs=(args.mode == "build"),
        output_dir_override=args.output_dir,
        versions_override=versions_override,
        tokenizer_mode_override=args.tokenizer,
        tokenizer_model_override=args.tokenizer_model,
    )
    _print_summary(result, args.mode)
    return 1 if (args.mode == "audit" and result.metrics["quality"]["errors"] > 0) else 0
