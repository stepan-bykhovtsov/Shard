"""End-to-end orchestrator for collecting, processing, auditing, and exporting datasets."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Any

from shard_ml.config import DatasetConfig
from shard_ml.exporters import compute_metrics, export_datasets, write_manifest, write_reports
from shard_ml.models import (
    AnnotatedSymbol,
    CptChunk,
    DuplicatePair,
    FileAnnotation,
    GuideSection,
    QualityIssue,
    SftExample,
    SysTestProject,
)
from shard_ml.parsers import (
    build_cpt_chunks,
    collect_guide_files,
    load_sys_test_projects,
    parse_guide_file,
    parse_shard_file_annotations,
)
from shard_ml.processing import (
    AuditSummary,
    assign_grouped_splits,
    audit_dataset,
    build_file_annotation_examples,
    build_guide_examples,
    build_symbol_examples,
    deduplicate_examples,
)


@dataclass(frozen=True)
class PipelineResult:
    """Outputs and metrics produced by a single pipeline run."""

    guide_sections: list[GuideSection]
    projects: list[SysTestProject]
    symbols: list[AnnotatedSymbol]
    file_annotations: list[FileAnnotation]
    cpt_chunks: list[CptChunk]
    sft_kept: list[SftExample]
    sft_dropped: list[SftExample]
    dup_pairs: list[DuplicatePair]
    audit: AuditSummary
    metrics: dict[str, Any]
    artifacts: dict[str, Path]
    report_path: Path | None
    metrics_path: Path | None
    manifest_path: Path | None


def run_pipeline(
    repo_root: Path,
    cfg: DatasetConfig,
    *,
    write_outputs: bool = True,
    output_dir_override: Path | None = None,
    versions_override: tuple[str, ...] | None = None,
) -> PipelineResult:
    """Execute the full Shard ML dataset pipeline."""
    resolved_root = repo_root.resolve()
    output_dir = (
        output_dir_override.resolve()
        if output_dir_override is not None
        else (resolved_root / cfg.paths.output_dir).resolve()
    )
    versions = versions_override if versions_override is not None else cfg.sys_tests.versions

    # 1. Collect and parse Markdown guides
    guide_files = collect_guide_files(
        resolved_root,
        cfg.guides.roots,
        exclude_globs=cfg.guides.exclude_globs,
    )
    guide_sections: list[GuideSection] = []
    for gf in guide_files:
        guide_sections.extend(
            parse_guide_file(
                gf,
                resolved_root,
                language_version=cfg.guides.language_version,
                min_section_chars=cfg.guides.min_section_chars,
                chars_per_token=cfg.guides.approx_chars_per_token,
            )
        )
    cpt_chunks = build_cpt_chunks(
        guide_sections,
        max_chunk_chars=cfg.guides.max_cpt_chunk_chars,
        chars_per_token=cfg.guides.approx_chars_per_token,
    )

    # 2. Load sys_tests projects and parse inline ML annotations
    projects = load_sys_test_projects(
        resolved_root,
        sys_tests_root=cfg.sys_tests.root,
        versions=versions,
        include_test_files=cfg.sys_tests.include_test_files,
    )
    symbols: list[AnnotatedSymbol] = []
    file_annotations: list[FileAnnotation] = []
    parser_issues: list[QualityIssue] = []

    for proj in projects:
        for sf in proj.files:
            parsed = parse_shard_file_annotations(
                sf.content,
                sf.rel_path,
                proj,
                strip_comments=cfg.annotations.strip_annotation_comments_from_code,
            )
            symbols.extend(parsed.symbols)
            file_annotations.extend(parsed.file_annotations)
            parser_issues.extend(parsed.issues)

    # 3. Build chat SFT examples from guides and annotated code
    raw_examples: list[SftExample] = []
    for sec in guide_sections:
        raw_examples.extend(
            build_guide_examples(sec, cfg.prompts, chars_per_token=cfg.guides.approx_chars_per_token)
        )
    for sym in symbols:
        if sym.has_any_annotation:
            raw_examples.extend(
                build_symbol_examples(sym, cfg.prompts, chars_per_token=cfg.guides.approx_chars_per_token)
            )
    for fa in file_annotations:
        raw_examples.extend(
            build_file_annotation_examples(fa, cfg.prompts, chars_per_token=cfg.guides.approx_chars_per_token)
        )

    # 4. Deduplicate and split atomically by source group
    kept_examples, dropped_examples, dup_pairs = deduplicate_examples(
        raw_examples,
        enabled=cfg.dedup.enabled,
        shingle_size=cfg.dedup.shingle_size,
        near_dup_report_threshold=cfg.dedup.near_dup_report_threshold,
        near_dup_drop_threshold=cfg.dedup.near_dup_drop_threshold,
    )
    assigned_examples, group_split = assign_grouped_splits(
        kept_examples,
        cfg.split,
        seed=cfg.project.seed,
    )

    # 5. Audit quality and compute gap-analysis metrics
    audit = audit_dataset(
        guide_sections=guide_sections,
        projects=projects,
        symbols=symbols,
        file_annotations=file_annotations,
        parser_issues=parser_issues,
    )
    metrics = compute_metrics(
        cfg=cfg,
        guide_sections=guide_sections,
        projects=projects,
        cpt_chunks=cpt_chunks,
        sft_kept=assigned_examples,
        sft_dropped=dropped_examples,
        dup_pairs=dup_pairs,
        audit=audit,
    )

    artifacts: dict[str, Path] = {}
    report_path: Path | None = None
    metrics_path: Path | None = None
    manifest_path: Path | None = None

    if write_outputs:
        artifacts = export_datasets(
            output_dir,
            guide_sections=guide_sections,
            projects=projects,
            symbols=symbols,
            file_annotations=file_annotations,
            cpt_chunks=cpt_chunks,
            sft_kept=assigned_examples,
            sft_dropped=dropped_examples,
            dup_pairs=dup_pairs,
            group_split=group_split,
            quality_issues=list(audit.issues),
        )
        report_path, metrics_path = write_reports(output_dir, metrics, audit, dup_pairs)
        all_artifacts = {**artifacts, "report_md": report_path, "metrics_json": metrics_path}
        manifest_path = write_manifest(output_dir, resolved_root, cfg, all_artifacts, metrics)

    return PipelineResult(
        guide_sections=guide_sections,
        projects=projects,
        symbols=symbols,
        file_annotations=file_annotations,
        cpt_chunks=cpt_chunks,
        sft_kept=assigned_examples,
        sft_dropped=dropped_examples,
        dup_pairs=dup_pairs,
        audit=audit,
        metrics=metrics,
        artifacts=artifacts,
        report_path=report_path,
        metrics_path=metrics_path,
        manifest_path=manifest_path,
    )
