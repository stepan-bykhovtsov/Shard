"""Dataset statistics, gap-analysis metrics, and Markdown report generation."""

from __future__ import annotations

import json
from collections import Counter
from pathlib import Path
from typing import Any

from shard_ml.config import DatasetConfig
from shard_ml.models import (
    CorpusFileRecord,
    CptChunk,
    DuplicatePair,
    GuideSection,
    SftExample,
    SysTestProject,
)
from shard_ml.processing.quality import AuditSummary
from shard_ml.tokenization import summarize_token_lengths


def compute_metrics(
    *,
    cfg: DatasetConfig,
    guide_sections: list[GuideSection],
    projects: list[SysTestProject],
    corpus_files: list[CorpusFileRecord],
    cpt_chunks: list[CptChunk],
    cpt_dropped_dups: int,
    sft_kept: list[SftExample],
    sft_dropped: list[SftExample],
    dup_pairs: list[DuplicatePair],
    audit: AuditSummary,
    tokenizer_info: dict[str, Any],
) -> dict[str, Any]:
    """Compute structured dataset counts, coverage, quality totals, and target gaps."""
    by_task = Counter(ex.task_type for ex in sft_kept)
    by_split = Counter(ex.split or "unassigned" for ex in sft_kept)
    by_version = Counter(ex.language_version for ex in sft_kept)
    by_source_kind = Counter(ex.source_kind for ex in sft_kept)
    by_lang = Counter(ex.lang for ex in sft_kept)
    by_expect = Counter(p.expect for p in projects)
    by_guide_kind = Counter(sec.guide_kind for sec in guide_sections)
    cpt_by_source_kind = Counter(c.source_kind for c in cpt_chunks)
    corpus_by_kind = Counter(cf.source_kind for cf in corpus_files)
    corpus_decls_by_kind: Counter[str] = Counter()
    corpus_ann_by_kind: Counter[str] = Counter()
    corpus_stubs = 0
    for cf in corpus_files:
        corpus_decls_by_kind[cf.source_kind] += cf.total_declarations
        corpus_ann_by_kind[cf.source_kind] += cf.annotated_declarations
        if cf.is_intrinsic_stub:
            corpus_stubs += 1
    issues_by_sev = Counter(i.severity for i in audit.issues)
    issues_by_code = Counter(i.code for i in audit.issues)
    dups_by_kind = Counter(d.kind for d in dup_pairs)

    actual_counts = dict(by_task)
    actual_counts["cpt_chunks"] = len(cpt_chunks)

    gap_analysis: dict[str, dict[str, Any]] = {}
    for task_key, target in sorted(cfg.targets.items()):
        actual = actual_counts.get(task_key, 0)
        remaining = max(0, target - actual)
        pct = round((actual / target) * 100.0, 1) if target > 0 else 100.0
        gap_analysis[task_key] = {
            "actual": actual,
            "target": target,
            "remaining": remaining,
            "coverage_pct": pct,
        }

    file_cov_pct = (
        round((audit.annotated_files / audit.total_files) * 100.0, 1) if audit.total_files else 0.0
    )
    decl_cov_pct = (
        round((audit.annotated_declarations / audit.total_declarations) * 100.0, 1)
        if audit.total_declarations
        else 0.0
    )

    sft_token_stats = summarize_token_lengths(
        [ex.token_count for ex in sft_kept],
        cfg.tokenizer.max_seq_length,
    )
    cpt_token_stats = summarize_token_lengths(
        [c.token_count for c in cpt_chunks],
        cfg.tokenizer.max_seq_length,
    )
    sft_chars = sum(sum(len(m.get("content", "")) for m in ex.messages) for ex in sft_kept)
    cpt_chars = sum(c.char_count for c in cpt_chunks)
    total_tokens = sft_token_stats["total"] + cpt_token_stats["total"]
    measured_cpt = round((sft_chars + cpt_chars) / total_tokens, 3) if total_tokens > 0 else None

    return {
        "project_name": cfg.project.name,
        "target_model": cfg.project.target_model,
        "token_counting": {
            **tokenizer_info,
            "max_seq_length": cfg.tokenizer.max_seq_length,
            "measured_chars_per_token": measured_cpt,
            "sft": sft_token_stats,
            "cpt": cpt_token_stats,
        },
        "totals": {
            "guide_sections": len(guide_sections),
            "guide_qa_pairs": sum(len(s.qa_pairs) for s in guide_sections),
            "sys_test_projects": len(projects),
            "example_files": corpus_by_kind.get("example", 0),
            "stl_files": corpus_by_kind.get("stl", 0),
            "synthetic_files": corpus_by_kind.get("synthetic", 0),
            "intrinsic_stub_files": corpus_stubs,
            "sft_raw": len(sft_kept) + len(sft_dropped),
            "sft_kept": len(sft_kept),
            "sft_dropped_dups": len(sft_dropped),
            "cpt_chunks": len(cpt_chunks),
            "cpt_dropped_dups": cpt_dropped_dups,
            "sft_tokens": sft_token_stats["total"],
            "cpt_tokens": cpt_token_stats["total"],
        },
        "distributions": {
            "sft_by_task": dict(sorted(by_task.items())),
            "sft_by_split": dict(sorted(by_split.items())),
            "sft_by_version": dict(sorted(by_version.items())),
            "sft_by_source_kind": dict(sorted(by_source_kind.items())),
            "sft_by_lang": dict(sorted(by_lang.items())),
            "cpt_by_source_kind": dict(sorted(cpt_by_source_kind.items())),
            "corpus_declarations": {
                kind: {
                    "annotated": corpus_ann_by_kind.get(kind, 0),
                    "total": corpus_decls_by_kind.get(kind, 0),
                }
                for kind in sorted(corpus_by_kind.keys())
            },
            "projects_by_expect": dict(sorted(by_expect.items())),
            "guide_sections_by_kind": dict(sorted(by_guide_kind.items())),
            "duplicates_by_kind": dict(sorted(dups_by_kind.items())),
        },
        "annotation_coverage": {
            "files_annotated": audit.annotated_files,
            "files_total": audit.total_files,
            "files_pct": file_cov_pct,
            "declarations_annotated": audit.annotated_declarations,
            "declarations_total": audit.total_declarations,
            "declarations_pct": decl_cov_pct,
            "symbols_missing_shard_analysis": audit.symbols_missing_shard_analysis,
        },
        "quality": {
            "errors": issues_by_sev.get("error", 0),
            "warnings": issues_by_sev.get("warning", 0),
            "info": issues_by_sev.get("info", 0),
            "by_code": dict(sorted(issues_by_code.items())),
        },
        "gap_analysis": gap_analysis,
        "backlog_count": len(audit.unannotated_backlog),
    }


def _md_table(headers: list[str], rows: list[list[str]]) -> str:
    lines = [
        "| " + " | ".join(headers) + " |",
        "| " + " | ".join("---" for _ in headers) + " |",
    ]
    for row in rows:
        lines.append("| " + " | ".join(row) + " |")
    return "\n".join(lines)


def render_markdown_report(
    metrics: dict[str, Any],
    audit: AuditSummary,
    dup_pairs: list[DuplicatePair],
) -> str:
    """Render a concise Russian Markdown dashboard for dataset review and planning."""
    totals = metrics["totals"]
    dist = metrics["distributions"]
    cov = metrics["annotation_coverage"]
    qual = metrics["quality"]

    tok = metrics["token_counting"]
    if tok["mode"] == "exact":
        tpl_note = "с `chat_template`" if tok["chat_template_used"] else "без `chat_template`"
        tok_banner = (
            f"Точный подсчёт токенов: **`{tok['model_id']}`** "
            f"(vocab `{tok['vocab_size']:,}`, {tpl_note}, "
            f"фактически `{tok['measured_chars_per_token']}` симв./ток.)"
        )
        tok_prefix = ""
    else:
        tok_banner = (
            f"Оценка токенов: **эвристическая** (`chars / {tok.get('chars_per_token_param', 3.5)}`, "
            "без точного токенизатора модели)"
        )
        tok_prefix = "~"

    sft_tok = tok["sft"]
    cpt_tok = tok["cpt"]
    parts: list[str] = [
        f"# Отчёт по датасету `{metrics['project_name']}`",
        "",
        f"Целевая модель: **`{metrics['target_model']}`** · {tok_banner}.",
        "",
        "## 1. Сводка",
        "",
        _md_table(
            ["Метрика", "Значение"],
            [
                ["Секции пособий (`docs/guides`)", str(totals["guide_sections"])],
                ["Q&A пары из `<details>` в учебнике", str(totals["guide_qa_pairs"])],
                ["Мини-проекты `sys_tests`", str(totals["sys_test_projects"])],
                [
                    "Файлы `examples/` / `Shard.Cli/stl/` / `synthetic_examples/`",
                    f"{totals['example_files']} / {totals['stl_files']} / {totals['synthetic_files']} (intrinsic stubs: {totals['intrinsic_stub_files']})",
                ],
                ["CPT-чанки (Continued Pre-Training)", f"{totals['cpt_chunks']} ({tok_prefix}{totals['cpt_tokens']:,} ток., отброшено дублей: {totals['cpt_dropped_dups']})"],
                ["SFT-примеры (всего до дедупликации)", str(totals["sft_raw"])],
                ["SFT-примеры (уникальные, оставлены)", f"{totals['sft_kept']} ({tok_prefix}{totals['sft_tokens']:,} ток.)"],
                [
                    f"Длина SFT (min / p50 / p95 / max, >{tok['max_seq_length']})",
                    f"{sft_tok['min']} / {sft_tok['p50']} / {sft_tok['p95']} / {sft_tok['max']} (свыше лимита: {sft_tok['over_max_seq']})",
                ],
                [
                    f"Длина CPT (min / p50 / p95 / max, >{tok['max_seq_length']})",
                    f"{cpt_tok['min']} / {cpt_tok['p50']} / {cpt_tok['p95']} / {cpt_tok['max']} (свыше лимита: {cpt_tok['over_max_seq']})",
                ],
                ["Отброшено дубликатов (exact / near_drop)", str(totals["sft_dropped_dups"])],
                ["Покрытие файлов `sys_tests` разметкой", f"{cov['files_annotated']}/{cov['files_total']} ({cov['files_pct']}%)"],
                ["Покрытие объявлений разметкой", f"{cov['declarations_annotated']}/{cov['declarations_total']} ({cov['declarations_pct']}%)"],
                ["Размеченных символов без `# Shard` анализа", str(cov["symbols_missing_shard_analysis"])],
                ["Замечания качества (error / warning / info)", f"{qual['errors']} / {qual['warnings']} / {qual['info']}"],
            ],
        ),
        "",
        "## 2. Gap-анализ: натуральные данные vs целевой бюджет",
        "",
        "> Значения `Цель` задаются в `ml/configs/dataset.toml` (`[targets]`) как стартовые эвристики для планирования баланса натуральных и синтетических данных.",
        "",
    ]

    gap_rows: list[list[str]] = []
    for key, info in metrics["gap_analysis"].items():
        gap_rows.append(
            [
                f"`{key}`",
                str(info["actual"]),
                str(info["target"]),
                str(info["remaining"]),
                f"{info['coverage_pct']}%",
            ]
        )
    parts.append(_md_table(["Тип задачи", "Есть", "Цель", "Нужно ещё", "Выполнение"], gap_rows))

    parts.extend(
        [
            "",
            "## 3. Распределения",
            "",
            "### Сплиты (stratified grouped split без утечек)",
            "",
            _md_table(
                ["Split", "Примеров"],
                [[f"`{k}`", str(v)] for k, v in dist["sft_by_split"].items()] or [["—", "0"]],
            ),
            "",
            "### CPT-чанки по источнику",
            "",
            _md_table(
                ["Источник", "Чанков"],
                [[f"`{k}`", str(v)] for k, v in dist["cpt_by_source_kind"].items()] or [["—", "0"]],
            ),
            "",
            "### Версии языка в SFT",
            "",
            _md_table(
                ["Версия", "Примеров"],
                [[f"`{k}`", str(v)] for k, v in dist["sft_by_version"].items()] or [["—", "0"]],
            ),
            "",
            "### Язык ответов (RU/EN)",
            "",
            _md_table(
                ["Язык", "Примеров"],
                [[f"`{k}`", str(v)] for k, v in dist["sft_by_lang"].items()] or [["—", "0"]],
            ),
            "",
            "### Проекты `sys_tests` по режиму `expect`",
            "",
            _md_table(
                ["`expect`", "Проектов"],
                [[f"`{k}`", str(v)] for k, v in dist["projects_by_expect"].items()] or [["—", "0"]],
            ),
            "",
            "## 4. Замечания по качеству разметки",
            "",
        ]
    )

    if audit.issues:
        issue_rows = [
            [
                f"`{i.severity}`",
                f"`{i.code}`",
                f"`{i.source_path}`" + (f":{i.line}" if i.line else ""),
                i.message.replace("|", "\\|"),
            ]
            for i in audit.issues[:30]
        ]
        parts.append(_md_table(["Уровень", "Код", "Источник", "Описание"], issue_rows))
        if len(audit.issues) > 30:
            parts.append(f"\n_Показаны первые 30 из {len(audit.issues)} замечаний; полный список в `reports/quality_issues.jsonl`._")
    else:
        parts.append("Замечаний не обнаружено.")

    parts.extend(["", "## 5. Дубликаты и похожие примеры", ""])
    if dup_pairs:
        dup_rows = [
            [
                f"`{d.kind}`",
                f"{d.similarity:.2f}",
                f"`{d.kept_source}`",
                f"`{d.other_source}`",
            ]
            for d in dup_pairs[:20]
        ]
        parts.append(_md_table(["Тип", "Jaccard", "Оставлен", "Второй источник"], dup_rows))
        if len(dup_pairs) > 20:
            parts.append(f"\n_Показаны первые 20 из {len(dup_pairs)} пар; полный список в `reports/duplicates.jsonl`._")
    else:
        parts.append("Точных и похожих дубликатов выше порога отчёта не найдено.")

    parts.extend(["", "## 6. Приоритетный бэклог разметки (самые крупные неразмеченные файлы)", ""])
    if audit.unannotated_backlog:
        backlog_rows = [
            [
                f"`{b.file_path}`",
                f"`{b.language_version}`",
                f"`{b.expect}`",
                str(b.line_count),
                f"{b.annotated_declarations}/{b.total_declarations}",
            ]
            for b in audit.unannotated_backlog[:20]
        ]
        parts.append(_md_table(["Файл", "Версия", "`expect`", "Строк", "Размечено объявлений"], backlog_rows))
    else:
        parts.append("Все файлы в `sys_tests/` полностью размечены.")

    parts.append("")
    return "\n".join(parts)


def write_reports(
    output_dir: Path,
    metrics: dict[str, Any],
    audit: AuditSummary,
    dup_pairs: list[DuplicatePair],
) -> tuple[Path, Path]:
    """Write `reports/metrics.json` and `reports/dataset_report.md`."""
    reports_dir = output_dir / "reports"
    reports_dir.mkdir(parents=True, exist_ok=True)

    metrics_path = reports_dir / "metrics.json"
    metrics_path.write_text(
        json.dumps(metrics, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
        newline="\n",
    )

    report_path = reports_dir / "dataset_report.md"
    report_path.write_text(
        render_markdown_report(metrics, audit, dup_pairs),
        encoding="utf-8",
        newline="\n",
    )
    return report_path, metrics_path
