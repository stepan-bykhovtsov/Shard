"""Dataset quality auditing and annotation backlog calculation."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Iterable

from shard_ml.models import (
    AnnotatedSymbol,
    FileAnnotation,
    GuideSection,
    QualityIssue,
    SysTestProject,
)


@dataclass(frozen=True)
class BacklogItem:
    """An unannotated Shard file prioritized for future manual labeling."""

    file_path: str
    project_id: str
    language_version: str
    expect: str
    line_count: int
    total_declarations: int
    annotated_declarations: int


@dataclass(frozen=True)
class AuditSummary:
    """Aggregated quality findings and coverage metrics."""

    issues: tuple[QualityIssue, ...]
    total_files: int
    annotated_files: int
    total_declarations: int
    annotated_declarations: int
    symbols_missing_shard_analysis: int
    unannotated_backlog: tuple[BacklogItem, ...]


def audit_dataset(
    *,
    guide_sections: Iterable[GuideSection],
    projects: Iterable[SysTestProject],
    symbols: Iterable[AnnotatedSymbol],
    file_annotations: Iterable[FileAnnotation],
    parser_issues: Iterable[QualityIssue],
) -> AuditSummary:
    """Combine parser findings with higher-level hygiene checks and coverage backlog."""
    issues: list[QualityIssue] = list(parser_issues)
    guide_list = list(guide_sections)
    symbol_list = list(symbols)
    file_ann_list = list(file_annotations)

    if not guide_list:
        issues.append(
            QualityIssue(
                severity="warning",
                code="no_guide_sections",
                source_path="docs/guides",
                line=None,
                message="No guide sections were extracted from configured roots.",
            )
        )

    symbols_by_file: dict[str, list[AnnotatedSymbol]] = {}
    missing_shard = 0
    for sym in symbol_list:
        symbols_by_file.setdefault(sym.file_path, []).append(sym)
        if sym.description and len(sym.description.strip()) < 15:
            issues.append(
                QualityIssue(
                    severity="info",
                    code="short_description",
                    source_path=sym.file_path,
                    line=sym.start_line,
                    message=f"Short '# Description' ({len(sym.description.strip())} chars) on '{sym.name}'",
                )
            )
        if sym.has_any_annotation and not sym.shard_analysis:
            missing_shard += 1

    file_ann_paths = {fa.file_path for fa in file_ann_list}
    total_files = 0
    annotated_files = 0
    backlog: list[BacklogItem] = []

    for proj in projects:
        if proj.expect == "compile_fail" and not proj.expected_errors:
            issues.append(
                QualityIssue(
                    severity="warning",
                    code="compile_fail_missing_errors",
                    source_path=proj.dir_path,
                    line=None,
                    message=f"Project '{proj.project_id}' expects compile_fail but has no errors list.",
                )
            )
        if proj.expect == "panic" and not proj.panic_message:
            issues.append(
                QualityIssue(
                    severity="info",
                    code="panic_missing_message",
                    source_path=proj.dir_path,
                    line=None,
                    message=f"Project '{proj.project_id}' expects panic but has no panic message.",
                )
            )

        for sf in proj.files:
            total_files += 1
            file_syms = symbols_by_file.get(sf.rel_path, [])
            ann_count = sum(1 for s in file_syms if s.has_any_annotation)
            has_file_ann = sf.rel_path in file_ann_paths
            if ann_count > 0 or has_file_ann:
                annotated_files += 1
            if ann_count < len(file_syms) or (ann_count == 0 and not has_file_ann):
                backlog.append(
                    BacklogItem(
                        file_path=sf.rel_path,
                        project_id=proj.project_id,
                        language_version=proj.language_version,
                        expect=proj.expect,
                        line_count=sf.line_count,
                        total_declarations=len(file_syms),
                        annotated_declarations=ann_count,
                    )
                )

    backlog.sort(key=lambda item: (-item.line_count, item.file_path))
    severity_order = {"error": 0, "warning": 1, "info": 2}
    issues.sort(key=lambda i: (severity_order.get(i.severity, 9), i.code, i.source_path, i.line or 0))

    return AuditSummary(
        issues=tuple(issues),
        total_files=total_files,
        annotated_files=annotated_files,
        total_declarations=len(symbol_list),
        annotated_declarations=sum(1 for s in symbol_list if s.has_any_annotation),
        symbols_missing_shard_analysis=missing_shard,
        unannotated_backlog=tuple(backlog),
    )
