"""Loader for black-box Shard mini-projects under `sys_tests/`."""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any, Iterable

from shard_ml.models import SysTestFile, SysTestProject


def _read_normalized_text(path: Path) -> str | None:
    if not path.is_file():
        return None
    return path.read_text(encoding="utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")


def _format_diagnostic_matcher(matcher: Any) -> str:
    if isinstance(matcher, str):
        return matcher.strip()
    if not isinstance(matcher, dict):
        return str(matcher)
    parts: list[str] = []
    if matcher.get("code"):
        parts.append(f"[{matcher['code']}]")
    loc_bits: list[str] = []
    if matcher.get("file"):
        loc_bits.append(str(matcher["file"]))
    if matcher.get("line") is not None:
        loc_bits.append(str(matcher["line"]))
    if matcher.get("column") is not None:
        loc_bits.append(str(matcher["column"]))
    if loc_bits:
        parts.append(":".join(loc_bits))
    for field_name in ("message", "messageContains", "messageRegex"):
        if matcher.get(field_name):
            parts.append(str(matcher[field_name]))
            break
    return " ".join(parts).strip()


def _format_panic_matcher(value: Any, fallback_text: str | None) -> str | None:
    if isinstance(value, str) and value.strip():
        return value.strip()
    if isinstance(value, dict):
        for field_name in ("message", "messageContains", "messageRegex"):
            if value.get(field_name):
                return str(value[field_name]).strip()
    if fallback_text:
        text = fallback_text.strip()
        if text.lower().startswith("panic:"):
            return text[6:].strip()
        return text
    return None


def _discover_project_dirs(root: Path) -> list[Path]:
    """Find mini-project directories containing `test.json` or `*.shard` without nesting duplicates."""
    candidate_dirs: set[Path] = set()
    for path in root.rglob("*"):
        if not path.is_file():
            continue
        if path.name == "test.json" or path.suffix.lower() == ".shard":
            candidate_dirs.add(path.parent)

    # Walk upward: if an ancestor directory has `test.json`, keep the ancestor as project root
    # (handles multi-file projects like `multi_file_project/math/calc.shard`).
    manifest_dirs = {d for d in candidate_dirs if (d / "test.json").is_file()}
    roots: set[Path] = set()
    for d in candidate_dirs:
        owner = d
        cur = d
        while cur != root and cur.parent != cur:
            if cur in manifest_dirs:
                owner = cur
            cur = cur.parent
        # Without test.json, treat depth-4 directories under sys_tests as project root
        if owner == d and d not in manifest_dirs:
            rel_parts = d.relative_to(root).parts
            if len(rel_parts) >= 4:
                owner = root.joinpath(*rel_parts[:4])
        roots.add(owner)

    return sorted(roots, key=lambda p: p.as_posix().lower())


def load_sys_test_projects(
    repo_root: Path,
    sys_tests_root: str = "sys_tests",
    versions: Iterable[str] = (),
    include_test_files: bool = False,
) -> list[SysTestProject]:
    """Load mini-projects and sidecar expectations from `sys_tests/`."""
    root = (repo_root / sys_tests_root).resolve()
    if not root.exists():
        return []

    allowed_versions = {v.strip() for v in versions if v.strip()}
    projects: list[SysTestProject] = []

    for proj_dir in _discover_project_dirs(root):
        rel_dir = proj_dir.relative_to(root).as_posix()
        parts = proj_dir.relative_to(root).parts
        version = parts[0] if len(parts) >= 1 else "unknown"
        if allowed_versions and version not in allowed_versions:
            continue

        group = parts[1] if len(parts) >= 2 else ""
        subgroup = parts[2] if len(parts) >= 3 else ""
        test_name = parts[3] if len(parts) >= 4 else proj_dir.name

        manifest_path = proj_dir / "test.json"
        has_manifest = manifest_path.is_file()
        manifest: dict[str, Any] = {}
        if has_manifest:
            manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))

        errors_txt = _read_normalized_text(proj_dir / "errors.txt")
        panic_txt = _read_normalized_text(proj_dir / "panic.txt")
        stdin_txt = _read_normalized_text(proj_dir / "stdin.txt")
        stdout_txt = _read_normalized_text(proj_dir / "stdout.txt")
        stderr_txt = _read_normalized_text(proj_dir / "stderr.txt")

        if manifest.get("expect"):
            expect = str(manifest["expect"])
        elif errors_txt is not None:
            expect = "compile_fail"
        elif panic_txt is not None:
            expect = "panic"
        else:
            expect = "run"

        expected_errors: list[str] = []
        if isinstance(manifest.get("errors"), list):
            expected_errors.extend(_format_diagnostic_matcher(e) for e in manifest["errors"])
        elif errors_txt:
            expected_errors.extend(line.strip() for line in errors_txt.splitlines() if line.strip())

        expected_warnings: list[str] = []
        if isinstance(manifest.get("warnings"), list):
            expected_warnings.extend(_format_diagnostic_matcher(w) for w in manifest["warnings"])

        panic_msg = _format_panic_matcher(manifest.get("panic"), panic_txt)

        shard_files: list[SysTestFile] = []
        for shard_path in sorted(proj_dir.rglob("*.shard"), key=lambda p: p.as_posix().lower()):
            is_test = shard_path.name.endswith(".tests.shard")
            if is_test and not include_test_files:
                continue
            text = _read_normalized_text(shard_path) or ""
            rel_file = shard_path.relative_to(repo_root.resolve()).as_posix()
            shard_files.append(
                SysTestFile(
                    rel_path=rel_file,
                    is_test_file=is_test,
                    content=text,
                    line_count=len(text.splitlines()),
                )
            )

        if not shard_files:
            continue

        projects.append(
            SysTestProject(
                project_id=rel_dir,
                language_version=version,
                group=group,
                subgroup=subgroup,
                test_name=test_name,
                dir_path=proj_dir.relative_to(repo_root.resolve()).as_posix(),
                expect=expect,
                exit_code=int(manifest["exitCode"]) if manifest.get("exitCode") is not None else None,
                description=str(manifest["description"]).strip() if manifest.get("description") else None,
                has_manifest=has_manifest,
                stdin_text=stdin_txt if stdin_txt is not None else manifest.get("stdin"),
                stdout_text=stdout_txt if stdout_txt is not None else manifest.get("stdout"),
                stderr_text=stderr_txt if stderr_txt is not None else manifest.get("stderr"),
                expected_errors=tuple(e for e in expected_errors if e),
                expected_warnings=tuple(w for w in expected_warnings if w),
                panic_message=panic_msg,
                files=tuple(shard_files),
            )
        )

    return projects
