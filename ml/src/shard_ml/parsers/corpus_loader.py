"""Loader and CPT chunker for Shard source corpora (`examples/` and `Shard.Cli/stl/`)."""

from __future__ import annotations

import hashlib
from pathlib import Path, PurePosixPath
from typing import Iterable

from shard_ml.models import CptChunk, SysTestFile, SysTestProject
from shard_ml.parsers.guide_parser import estimate_tokens

_INTRINSIC_MARKER = '"DONE BY COMPILER"'


def _short_hash(*parts: str) -> str:
    return hashlib.sha256("\x1f".join(parts).encode("utf-8")).hexdigest()[:12]


def _is_excluded(rel_posix: str, exclude_globs: Iterable[str]) -> bool:
    pure = PurePosixPath(rel_posix)
    for pattern in exclude_globs:
        if pure.match(pattern):
            return True
        if pattern.startswith("**/") and pure.name == pattern[3:]:
            return True
    return False


def _read_normalized_text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")


def is_intrinsic_stub_file(content: str) -> bool:
    """Return True if a `.shard` file contains compiler-provided intrinsic stubs."""
    return _INTRINSIC_MARKER in content


def load_corpus_projects(
    repo_root: Path,
    source_root: str,
    *,
    source_kind: str,
    language_version: str,
    include_test_files: bool = True,
    exclude_globs: Iterable[str] = (),
) -> list[SysTestProject]:
    """Load `.shard` files from `examples/` or `Shard.Cli/stl/` grouped by top-level directory.

    Reuses `SysTestProject` so annotation parsing, quality auditing, and SFT formatting
    operate uniformly across `sys_tests`, `examples`, and `stl` without duplicating logic.
    """
    resolved_repo = repo_root.resolve()
    root = (resolved_repo / source_root).resolve()
    if not root.exists():
        return []

    grouped_files: dict[str, list[SysTestFile]] = {}
    group_dirs: dict[str, Path] = {}

    for shard_path in sorted(root.rglob("*.shard"), key=lambda p: p.as_posix().lower()):
        if not shard_path.is_file():
            continue
        rel_repo = shard_path.relative_to(resolved_repo).as_posix()
        if _is_excluded(rel_repo, exclude_globs):
            continue
        is_test = shard_path.name.endswith(".tests.shard")
        if is_test and not include_test_files:
            continue

        rel_to_root = shard_path.relative_to(root)
        unit_name = rel_to_root.parts[0] if len(rel_to_root.parts) > 1 else "_root"
        content = _read_normalized_text(shard_path)
        grouped_files.setdefault(unit_name, []).append(
            SysTestFile(
                rel_path=rel_repo,
                is_test_file=is_test,
                content=content,
                line_count=len(content.splitlines()),
            )
        )
        group_dirs[unit_name] = root / unit_name if unit_name != "_root" else root

    projects: list[SysTestProject] = []
    for unit_name in sorted(grouped_files.keys(), key=str.lower):
        proj_id = f"{source_kind}/{unit_name}"
        dir_rel = group_dirs[unit_name].relative_to(resolved_repo).as_posix()
        # STL files are library-only (no `main`); examples may be runnable projects.
        expect = "compile_pass" if source_kind == "stl" else "run"
        projects.append(
            SysTestProject(
                project_id=proj_id,
                language_version=language_version,
                group=source_kind,
                subgroup=unit_name,
                test_name=unit_name,
                dir_path=dir_rel,
                expect=expect,
                exit_code=0 if expect == "run" else None,
                description=f"Shard {source_kind} module '{unit_name}'",
                has_manifest=False,
                stdin_text=None,
                stdout_text=None,
                stderr_text=None,
                expected_errors=(),
                expected_warnings=(),
                panic_message=None,
                files=tuple(grouped_files[unit_name]),
                source_kind=source_kind,
            )
        )

    return projects


def _split_code_by_lines(code: str, max_body_chars: int) -> list[str]:
    """Split source code into chunks up to `max_body_chars` strictly on line boundaries."""
    if len(code) <= max_body_chars:
        return [code]

    chunks: list[str] = []
    buf: list[str] = []
    buf_len = 0
    for line in code.splitlines():
        added = len(line) + (1 if buf else 0)
        if buf and buf_len + added > max_body_chars:
            chunks.append("\n".join(buf))
            buf = [line]
            buf_len = len(line)
        else:
            buf.append(line)
            buf_len += added

    if buf:
        chunks.append("\n".join(buf))
    return chunks


def build_code_cpt_chunks(
    projects: Iterable[SysTestProject],
    *,
    max_chunk_chars: int = 3500,
    chars_per_token: float = 3.5,
) -> list[CptChunk]:
    """Convert Shard source files from `examples/` or `stl/` into fenced CPT chunks."""
    chunks: list[CptChunk] = []
    for proj in projects:
        for sf in proj.files:
            content = sf.content.strip()
            if not content:
                continue
            notes: list[str] = []
            if sf.is_test_file:
                notes.append("tests")
            if is_intrinsic_stub_file(content):
                notes.append("compiler-intrinsic-stub")
            note_suffix = f" ({', '.join(notes)})" if notes else ""

            # Reserve room for the provenance header and markdown fence markers.
            header_template = (
                f"# Source: {sf.rel_path} | Kind: {proj.source_kind} | "
                f"Shard {proj.language_version}{note_suffix}\n\n"
            )
            overhead = len(header_template) + len("```shard\n\n```") + 24
            max_body = max(400, max_chunk_chars - overhead)
            parts = _split_code_by_lines(content, max_body)
            total_parts = len(parts)

            for idx, part in enumerate(parts):
                part_label = f" [part {idx + 1}/{total_parts}]" if total_parts > 1 else ""
                header = (
                    f"# Source: {sf.rel_path} | Kind: {proj.source_kind} | "
                    f"Shard {proj.language_version}{note_suffix}{part_label}\n\n"
                )
                text = f"{header}```shard\n{part}\n```"
                chunk_id = f"cpt:{_short_hash(proj.source_kind, sf.rel_path, str(idx))}"
                chunks.append(
                    CptChunk(
                        chunk_id=chunk_id,
                        source_kind=proj.source_kind,
                        source_path=sf.rel_path,
                        language_version=proj.language_version,
                        title=sf.rel_path,
                        text=text,
                        char_count=len(text),
                        approx_tokens=estimate_tokens(text, chars_per_token),
                    )
                )

    return chunks
