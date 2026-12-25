"""End-to-end orchestrator for collecting, processing, auditing, and exporting datasets."""

from __future__ import annotations

from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any

from shard_ml.config import DatasetConfig
from shard_ml.exporters import compute_metrics, export_datasets, write_manifest, write_reports
from shard_ml.models import (
    AnnotatedSymbol,
    CorpusFileRecord,
    CptChunk,
    DuplicatePair,
    FileAnnotation,
    GuideSection,
    QualityIssue,
    SftExample,
    SysTestProject,
)
from shard_ml.parsers import (
    build_code_cpt_chunks,
    build_cpt_chunks,
    collect_guide_files,
    is_intrinsic_stub_file,
    load_corpus_projects,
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
from shard_ml.tokenization import create_token_counter


@dataclass(frozen=True)
class PipelineResult:
    """Outputs and metrics produced by a single pipeline run."""

    guide_sections: list[GuideSection]
    projects: list[SysTestProject]
    corpus_files: list[CorpusFileRecord]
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


def _dedup_cpt_chunks(chunks: list[CptChunk]) -> tuple[list[CptChunk], int]:
    """Drop exact duplicate CPT chunks ignoring the `# Source:` provenance header."""
    import hashlib
    import re

    seen: set[str] = set()
    kept: list[CptChunk] = []
    dropped = 0
    for chunk in chunks:
        # Strip the first header line so identical files across sources deduplicate cleanly.
        body = chunk.text.split("\n", 1)[1] if "\n" in chunk.text else chunk.text
        norm = re.sub(r"\s+", " ", body.strip())
        digest = hashlib.sha256(norm.encode("utf-8")).hexdigest()
        if digest in seen:
            dropped += 1
            continue
        seen.add(digest)
        kept.append(chunk)
    return kept, dropped


def run_pipeline(
    repo_root: Path,
    cfg: DatasetConfig,
    *,
    write_outputs: bool = True,
    output_dir_override: Path | None = None,
    versions_override: tuple[str, ...] | None = None,
    tokenizer_mode_override: str | None = None,
    tokenizer_model_override: str | None = None,
) -> PipelineResult:
    """Execute the full Shard ML dataset pipeline."""
    resolved_root = repo_root.resolve()
    token_counter = create_token_counter(
        cfg.tokenizer,
        resolved_root,
        chars_per_token=cfg.guides.approx_chars_per_token,
        mode_override=tokenizer_mode_override,
        model_id_override=tokenizer_model_override,
    )
    tokenizer_info = token_counter.describe()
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

    # 2. Load sys_tests, examples, and std projects and parse inline ML annotations
    projects = load_sys_test_projects(
        resolved_root,
        sys_tests_root=cfg.sys_tests.root,
        versions=versions,
        include_test_files=cfg.sys_tests.include_test_files,
    )
    corpus_projects: list[SysTestProject] = []
    corpus_cpt_projects: list[SysTestProject] = []
    for source_kind, src_cfg in (
        ("example", cfg.examples),
        ("std", cfg.std),
        ("synthetic", cfg.synthetic_examples),
    ):
        if not src_cfg.enabled:
            continue
        loaded = load_corpus_projects(
            resolved_root,
            src_cfg.root,
            source_kind=source_kind,
            language_version=src_cfg.language_version,
            include_test_files=src_cfg.include_test_files,
            exclude_globs=src_cfg.exclude_globs,
        )
        corpus_projects.extend(loaded)
        if src_cfg.include_in_cpt:
            corpus_cpt_projects.extend(loaded)

    cpt_chunks.extend(
        build_code_cpt_chunks(
            corpus_cpt_projects,
            max_chunk_chars=cfg.guides.max_cpt_chunk_chars,
            chars_per_token=cfg.guides.approx_chars_per_token,
        )
    )
    cpt_chunks, cpt_dropped_dups = _dedup_cpt_chunks(cpt_chunks)
    cpt_chunks = [replace(c, token_count=token_counter.count_text(c.text)) for c in cpt_chunks]

    symbols: list[AnnotatedSymbol] = []
    file_annotations: list[FileAnnotation] = []
    parser_issues: list[QualityIssue] = []
    corpus_files: list[CorpusFileRecord] = []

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

    for proj in corpus_projects:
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
            rel_parts = Path(sf.rel_path).parent.as_posix()
            corpus_files.append(
                CorpusFileRecord(
                    file_path=sf.rel_path,
                    source_kind=proj.source_kind,
                    project_id=proj.project_id,
                    namespace=rel_parts,
                    language_version=proj.language_version,
                    is_test_file=sf.is_test_file,
                    is_intrinsic_stub=is_intrinsic_stub_file(sf.content),
                    line_count=sf.line_count,
                    char_count=len(sf.content),
                    total_declarations=parsed.total_declarations,
                    annotated_declarations=parsed.annotated_declarations,
                )
            )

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
    assigned_examples = [
        replace(ex, token_count=token_counter.count_messages(ex.messages))
        for ex in assigned_examples
    ]

    # 5. Audit quality (sys_tests coverage kept separate from examples/std corpus) and compute metrics
    sys_test_symbols = [s for s in symbols if s.source_kind == "sys_test"]
    sys_test_file_anns = [fa for fa in file_annotations if fa.source_kind == "sys_test"]
    audit = audit_dataset(
        guide_sections=guide_sections,
        projects=projects,
        symbols=sys_test_symbols,
        file_annotations=sys_test_file_anns,
        parser_issues=parser_issues,
    )
    metrics = compute_metrics(
        cfg=cfg,
        guide_sections=guide_sections,
        projects=projects,
        corpus_files=corpus_files,
        cpt_chunks=cpt_chunks,
        cpt_dropped_dups=cpt_dropped_dups,
        sft_kept=assigned_examples,
        sft_dropped=dropped_examples,
        dup_pairs=dup_pairs,
        audit=audit,
        tokenizer_info=tokenizer_info,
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
            corpus_files=corpus_files,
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
        corpus_files=corpus_files,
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
