"""Dataset manifest generation with SHA-256 checksums and git provenance."""

from __future__ import annotations

import hashlib
import json
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from shard_ml.config import DatasetConfig


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def _detect_git_state(repo_root: Path) -> dict[str, Any]:
    def run_git(args: list[str]) -> str | None:
        try:
            proc = subprocess.run(
                ["git", *args],
                cwd=repo_root,
                capture_output=True,
                text=True,
                timeout=5,
                check=False,
            )
        except (OSError, subprocess.TimeoutExpired):
            return None
        if proc.returncode != 0:
            return None
        return proc.stdout.strip()

    commit = run_git(["rev-parse", "HEAD"])
    branch = run_git(["branch", "--show-current"])
    status_out = run_git(["status", "--porcelain"])
    return {
        "branch": branch or None,
        "commit": commit or None,
        "dirty": bool(status_out) if status_out is not None else None,
    }


def write_manifest(
    output_dir: Path,
    repo_root: Path,
    cfg: DatasetConfig,
    artifacts: dict[str, Path],
    metrics: dict[str, Any],
) -> Path:
    """Write `reports/dataset_manifest.json` capturing provenance and file checksums."""
    reports_dir = output_dir / "reports"
    reports_dir.mkdir(parents=True, exist_ok=True)
    manifest_path = reports_dir / "dataset_manifest.json"

    artifact_entries: dict[str, dict[str, Any]] = {}
    for key, path in sorted(artifacts.items()):
        if not path.is_file():
            continue
        rel = path.resolve().relative_to(repo_root.resolve()).as_posix()
        entry: dict[str, Any] = {
            "bytes": path.stat().st_size,
            "path": rel,
            "sha256": _sha256_file(path),
        }
        if path.suffix == ".jsonl":
            with path.open("r", encoding="utf-8") as fh:
                entry["rows"] = sum(1 for _ in fh)
        artifact_entries[key] = entry

    config_rel = cfg.config_path.resolve().relative_to(repo_root.resolve()).as_posix()
    manifest = {
        "schema_version": cfg.project.schema_version,
        "project_name": cfg.project.name,
        "target_model": cfg.project.target_model,
        "seed": cfg.project.seed,
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "python_version": sys.version.split()[0],
        "git": _detect_git_state(repo_root),
        "config": {
            "path": config_rel,
            "sha256": _sha256_file(cfg.config_path),
        },
        "token_counting": metrics["token_counting"],
        "summary": {
            "sft_kept": metrics["totals"]["sft_kept"],
            "sft_dropped_dups": metrics["totals"]["sft_dropped_dups"],
            "cpt_chunks": metrics["totals"]["cpt_chunks"],
            "sft_tokens": metrics["totals"]["sft_tokens"],
            "cpt_tokens": metrics["totals"]["cpt_tokens"],
            "quality_errors": metrics["quality"]["errors"],
            "quality_warnings": metrics["quality"]["warnings"],
        },
        "artifacts": artifact_entries,
    }

    manifest_path.write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    return manifest_path
