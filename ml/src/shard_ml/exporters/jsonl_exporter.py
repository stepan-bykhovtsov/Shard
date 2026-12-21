"""Deterministic UTF-8 JSONL exporters for raw, CPT, SFT, and split datasets."""

from __future__ import annotations

import json
from dataclasses import asdict
from pathlib import Path
from typing import Any, Iterable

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


def write_jsonl(path: Path, records: Iterable[dict[str, Any]]) -> int:
    """Write deterministic UTF-8 JSONL records with LF line endings and return row count."""
    path.parent.mkdir(parents=True, exist_ok=True)
    count = 0
    with path.open("w", encoding="utf-8", newline="\n") as fh:
        for record in records:
            fh.write(json.dumps(record, ensure_ascii=False, sort_keys=True))
            fh.write("\n")
            count += 1
    return count


def _project_to_raw_dict(project: SysTestProject) -> dict[str, Any]:
    data = asdict(project)
    # Omit full source blobs from the project index (stored per-symbol/file) to keep it compact.
    data["files"] = [
        {"is_test_file": f.is_test_file, "line_count": f.line_count, "rel_path": f.rel_path}
        for f in project.files
    ]
    return data


def _sft_to_meta_dict(ex: SftExample) -> dict[str, Any]:
    return {
        "approx_tokens": ex.approx_tokens,
        "dedup_key": ex.dedup_key,
        "expect": ex.expect,
        "id": ex.example_id,
        "lang": ex.lang,
        "language_version": ex.language_version,
        "messages": list(ex.messages),
        "metadata": ex.metadata,
        "source_group": ex.source_group,
        "source_kind": ex.source_kind,
        "source_path": ex.source_path,
        "split": ex.split,
        "task_type": ex.task_type,
    }


def _sft_to_train_dict(ex: SftExample) -> dict[str, Any]:
    # Clean OpenAI / HuggingFace / Qwen SFT chat format (`{"messages": [...]}`).
    return {"messages": list(ex.messages)}


def export_datasets(
    output_dir: Path,
    *,
    guide_sections: list[GuideSection],
    projects: list[SysTestProject],
    corpus_files: list[CorpusFileRecord],
    symbols: list[AnnotatedSymbol],
    file_annotations: list[FileAnnotation],
    cpt_chunks: list[CptChunk],
    sft_kept: list[SftExample],
    sft_dropped: list[SftExample],
    dup_pairs: list[DuplicatePair],
    group_split: dict[str, str],
    quality_issues: list[QualityIssue],
) -> dict[str, Path]:
    """Write all dataset artifacts under `output_dir` and return a map of artifact keys to paths."""
    raw_dir = output_dir / "raw"
    cpt_dir = output_dir / "cpt"
    sft_dir = output_dir / "sft"
    splits_dir = output_dir / "splits"
    reports_dir = output_dir / "reports"

    artifacts: dict[str, Path] = {}

    artifacts["raw_guides"] = raw_dir / "guide_sections.jsonl"
    write_jsonl(artifacts["raw_guides"], (asdict(s) for s in guide_sections))

    artifacts["raw_projects"] = raw_dir / "sys_test_projects.jsonl"
    write_jsonl(artifacts["raw_projects"], (_project_to_raw_dict(p) for p in projects))

    artifacts["raw_corpus_files"] = raw_dir / "corpus_files.jsonl"
    write_jsonl(artifacts["raw_corpus_files"], (asdict(cf) for cf in corpus_files))

    artifacts["raw_symbols"] = raw_dir / "annotated_symbols.jsonl"
    write_jsonl(artifacts["raw_symbols"], (asdict(s) for s in symbols if s.has_any_annotation))

    artifacts["raw_file_annotations"] = raw_dir / "file_annotations.jsonl"
    write_jsonl(artifacts["raw_file_annotations"], (asdict(fa) for fa in file_annotations))

    artifacts["cpt_chunks"] = cpt_dir / "cpt_chunks.jsonl"
    write_jsonl(artifacts["cpt_chunks"], (asdict(c) for c in cpt_chunks))

    artifacts["sft_all"] = sft_dir / "sft_all.jsonl"
    write_jsonl(artifacts["sft_all"], (_sft_to_meta_dict(ex) for ex in sft_kept))

    artifacts["sft_dropped_dups"] = sft_dir / "sft_dropped_dups.jsonl"
    write_jsonl(artifacts["sft_dropped_dups"], (_sft_to_meta_dict(ex) for ex in sft_dropped))

    for split_name in ("train", "val", "test"):
        split_path = splits_dir / f"{split_name}.jsonl"
        artifacts[f"split_{split_name}"] = split_path
        rows = (_sft_to_train_dict(ex) for ex in sft_kept if ex.split == split_name)
        write_jsonl(split_path, rows)

    split_index_path = splits_dir / "split_index.json"
    split_index_path.parent.mkdir(parents=True, exist_ok=True)
    split_index_path.write_text(
        json.dumps(group_split, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    artifacts["split_index"] = split_index_path

    artifacts["quality_issues"] = reports_dir / "quality_issues.jsonl"
    write_jsonl(artifacts["quality_issues"], (asdict(i) for i in quality_issues))

    artifacts["duplicates"] = reports_dir / "duplicates.jsonl"
    write_jsonl(artifacts["duplicates"], (asdict(d) for d in dup_pairs))

    return artifacts
