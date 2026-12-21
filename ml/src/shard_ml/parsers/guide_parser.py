"""Markdown parser for Shard documentation guides (`docs/guides/`)."""

from __future__ import annotations

import hashlib
import math
import re
from pathlib import Path, PurePosixPath
from typing import Iterable

from shard_ml.models import CptChunk, GuideQaPair, GuideSection

_FENCE_RE = re.compile(r"^\s*(?:\d+\.\s+)?(`{3,}|~{3,})(.*)$")
_HEADING_RE = re.compile(r"^(#{1,6})\s+(.+?)\s*$")
_NAV_LINE_RE = re.compile(r"^\s*>\s*\[.+\]\([^)]+\)\s*(?:·.*)?$")
_SEPARATOR_RE = re.compile(r"^\s*---\s*$")
_DETAILS_RE = re.compile(
    r"<details>\s*<summary>.*?</summary>\s*(.*?)\s*</details>",
    re.DOTALL | re.IGNORECASE,
)
_NUMBERED_ITEM_RE = re.compile(r"^\s*(\d+)\.\s+(.*)$")
_SHARD_BLOCK_RE = re.compile(r"```shard[^\n]*\n(.*?)```", re.DOTALL | re.IGNORECASE)
_CYRILLIC_RE = re.compile(r"[А-Яа-яЁё]")
_LATIN_RE = re.compile(r"[A-Za-z]")


def estimate_tokens(text: str, chars_per_token: float = 3.5) -> int:
    """Heuristically estimate token count for mixed Russian/English/code text."""
    if not text:
        return 0
    return max(1, int(math.ceil(len(text) / chars_per_token)))


def detect_language(text: str) -> str:
    """Detect whether natural language text is predominantly Russian ('ru') or English ('en')."""
    cyr = len(_CYRILLIC_RE.findall(text))
    lat = len(_LATIN_RE.findall(text))
    total = cyr + lat
    if total == 0:
        return "en"
    return "ru" if (cyr / total) >= 0.20 else "en"


def _natural_sort_key(path_str: str) -> list[int | str]:
    return [int(part) if part.isdigit() else part.lower() for part in re.split(r"(\d+)", path_str)]


def _is_excluded(rel_posix: str, exclude_globs: Iterable[str]) -> bool:
    pure = PurePosixPath(rel_posix)
    for pattern in exclude_globs:
        if pure.match(pattern):
            return True
        if pattern.startswith("**/") and pure.name == pattern[3:]:
            return True
    return False


def collect_guide_files(
    repo_root: Path,
    roots: Iterable[str],
    exclude_globs: Iterable[str] = (),
) -> list[Path]:
    """Collect Markdown files from configured guide roots, deterministically sorted."""
    found: dict[str, Path] = {}
    for raw_root in roots:
        target = (repo_root / raw_root).resolve()
        if not target.exists():
            continue
        if target.is_file():
            if target.suffix.lower() == ".md":
                rel = target.relative_to(repo_root.resolve()).as_posix()
                if not _is_excluded(rel, exclude_globs):
                    found[rel] = target
        else:
            for path in target.rglob("*.md"):
                if not path.is_file():
                    continue
                rel = path.relative_to(repo_root.resolve()).as_posix()
                if _is_excluded(rel, exclude_globs):
                    continue
                found[rel] = path
    return [found[key] for key in sorted(found.keys(), key=_natural_sort_key)]


def _infer_guide_kind(rel_path: str) -> str:
    lower = rel_path.lower()
    if "/book/" in lower or lower.startswith("docs/guides/book/"):
        return "book"
    if "/cheatsheet/" in lower or lower.startswith("docs/guides/cheatsheet/"):
        return "cheatsheet"
    if "/intro/" in lower or lower.startswith("docs/guides/intro/"):
        return "intro"
    if "checkpoint-" in lower:
        return "checkpoint"
    return "other"


def _short_hash(*parts: str) -> str:
    digest = hashlib.sha256("\x1f".join(parts).encode("utf-8")).hexdigest()
    return digest[:12]


def _clean_section_markdown(text: str) -> str:
    lines = text.splitlines()
    cleaned: list[str] = []
    in_fence = False
    fence_char = ""
    fence_len = 0

    for line in lines:
        fence_match = _FENCE_RE.match(line)
        if fence_match:
            marker = fence_match.group(1)
            if not in_fence:
                in_fence = True
                fence_char = marker[0]
                fence_len = len(marker)
            elif marker[0] == fence_char and len(marker) >= fence_len and not fence_match.group(2).strip():
                in_fence = False
            cleaned.append(line)
            continue

        if not in_fence:
            if _NAV_LINE_RE.match(line) or _SEPARATOR_RE.match(line):
                continue
        cleaned.append(line)

    result = "\n".join(cleaned)
    result = re.sub(r"\n{3,}", "\n\n", result).strip()
    return result


def _parse_numbered_items(block: str) -> dict[int, str]:
    items: dict[int, list[str]] = {}
    current_num: int | None = None
    in_fence = False
    fence_char = ""
    fence_len = 0

    for line in block.splitlines():
        item_fence_match = (not in_fence) and _NUMBERED_ITEM_RE.match(line)
        if item_fence_match:
            rest = item_fence_match.group(2).strip()
            fence_after_num = _FENCE_RE.match(rest)
            current_num = int(item_fence_match.group(1))
            items[current_num] = [rest]
            if fence_after_num:
                marker = fence_after_num.group(1)
                in_fence = True
                fence_char = marker[0]
                fence_len = len(marker)
            continue

        fence_match = _FENCE_RE.match(line)
        if fence_match:
            marker = fence_match.group(1)
            if not in_fence:
                in_fence = True
                fence_char = marker[0]
                fence_len = len(marker)
            elif marker[0] == fence_char and len(marker) >= fence_len and not fence_match.group(2).strip():
                in_fence = False
            if current_num is not None:
                items[current_num].append(line)
            continue

        if current_num is not None:
            items[current_num].append(line)

    return {num: "\n".join(lines).strip() for num, lines in items.items() if "\n".join(lines).strip()}


def _extract_qa_pairs(
    body_markdown: str,
    rel_path: str,
    guide_kind: str,
    language_version: str,
    heading_path: tuple[str, ...],
) -> tuple[str, tuple[GuideQaPair, ...]]:
    pairs: list[GuideQaPair] = []
    details_matches = list(_DETAILS_RE.finditer(body_markdown))
    if not details_matches:
        return body_markdown, ()

    cursor = 0
    prose_parts: list[str] = []
    for idx, match in enumerate(details_matches):
        before = body_markdown[cursor : match.start()].strip()
        answer_block = match.group(1).strip()
        cursor = match.end()

        questions = _parse_numbered_items(before)
        answers = _parse_numbered_items(answer_block)

        if questions and answers and set(questions.keys()) & set(answers.keys()):
            for num in sorted(set(questions.keys()) & set(answers.keys())):
                q_text = questions[num]
                a_text = answers[num]
                lang = detect_language(f"{q_text}\n{a_text}")
                pair_id = f"qa:{_short_hash(rel_path, '|'.join(heading_path), str(idx), str(num))}"
                pairs.append(
                    GuideQaPair(
                        pair_id=pair_id,
                        source_path=rel_path,
                        guide_kind=guide_kind,
                        language_version=language_version,
                        heading_path=heading_path,
                        question=q_text,
                        answer=a_text,
                        lang=lang,
                    )
                )
        elif before and answer_block:
            lang = detect_language(f"{before}\n{answer_block}")
            pair_id = f"qa:{_short_hash(rel_path, '|'.join(heading_path), str(idx), 'block')}"
            pairs.append(
                GuideQaPair(
                    pair_id=pair_id,
                    source_path=rel_path,
                    guide_kind=guide_kind,
                    language_version=language_version,
                    heading_path=heading_path,
                    question=before,
                    answer=answer_block,
                    lang=lang,
                )
            )
        else:
            prose_parts.append(before)

    tail = body_markdown[cursor:].strip()
    if tail:
        prose_parts.append(tail)

    cleaned_body = "\n\n".join(part for part in prose_parts if part).strip()
    return cleaned_body, tuple(pairs)


def _split_into_raw_sections(text: str) -> list[tuple[int, str, tuple[str, ...], str]]:
    """Split Markdown by headings outside fenced code blocks into (level, heading, path, body)."""
    sections: list[tuple[int, str, tuple[str, ...], str]] = []
    heading_stack: list[tuple[int, str]] = []
    current_level = 0
    current_heading = ""
    current_path: tuple[str, ...] = ()
    current_lines: list[str] = []

    in_fence = False
    fence_char = ""
    fence_len = 0

    def flush() -> None:
        body = "\n".join(current_lines).strip()
        if current_heading or body:
            sections.append((current_level, current_heading, current_path, body))

    for line in text.splitlines():
        fence_match = _FENCE_RE.match(line)
        if fence_match:
            marker = fence_match.group(1)
            if not in_fence:
                in_fence = True
                fence_char = marker[0]
                fence_len = len(marker)
            elif marker[0] == fence_char and len(marker) >= fence_len and not fence_match.group(2).strip():
                in_fence = False
            current_lines.append(line)
            continue

        if not in_fence:
            heading_match = _HEADING_RE.match(line)
            if heading_match:
                flush()
                level = len(heading_match.group(1))
                title = heading_match.group(2).strip()
                while heading_stack and heading_stack[-1][0] >= level:
                    heading_stack.pop()
                heading_stack.append((level, title))
                current_level = level
                current_heading = title
                current_path = tuple(item[1] for item in heading_stack)
                current_lines = []
                continue

        current_lines.append(line)

    flush()
    return sections


def parse_guide_file(
    file_path: Path,
    repo_root: Path,
    language_version: str,
    min_section_chars: int = 80,
    chars_per_token: float = 3.5,
) -> list[GuideSection]:
    """Parse a single Markdown guide file into structured sections with optional Q&A pairs."""
    rel_path = file_path.resolve().relative_to(repo_root.resolve()).as_posix()
    guide_kind = _infer_guide_kind(rel_path)
    raw_text = file_path.read_text(encoding="utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")

    raw_sections = _split_into_raw_sections(raw_text)
    parsed: list[GuideSection] = []

    for level, heading, heading_path, raw_body in raw_sections:
        cleaned = _clean_section_markdown(raw_body)
        cleaned_no_qa, qa_pairs = _extract_qa_pairs(
            cleaned, rel_path, guide_kind, language_version, heading_path
        )
        # Keep sections that either have enough prose/code or extracted Q&A pairs.
        if len(cleaned_no_qa) < min_section_chars and not qa_pairs:
            continue

        code_blocks = tuple(m.group(1).strip() for m in _SHARD_BLOCK_RE.finditer(cleaned_no_qa) if m.group(1).strip())
        heading_lower = heading.lower()
        is_idiom = (
            "8_idioms.md" in rel_path.lower()
            or "идиом" in heading_lower
            or "антипаттерн" in heading_lower
            or "idiom" in heading_lower
        )
        lang = detect_language(f"{heading}\n{cleaned_no_qa}")
        section_id = f"sec:{_short_hash(rel_path, str(level), '|'.join(heading_path))}"
        parsed.append(
            GuideSection(
                section_id=section_id,
                source_path=rel_path,
                guide_kind=guide_kind,
                language_version=language_version,
                heading=heading or Path(rel_path).stem,
                heading_path=heading_path or (Path(rel_path).stem,),
                level=level or 1,
                body_markdown=cleaned_no_qa,
                shard_code_blocks=code_blocks,
                qa_pairs=qa_pairs,
                is_idiom_section=is_idiom,
                lang=lang,
                char_count=len(cleaned_no_qa),
                approx_tokens=estimate_tokens(cleaned_no_qa, chars_per_token),
            )
        )

    return parsed


def _split_markdown_keeping_fences(text: str, max_chars: int) -> list[str]:
    """Split text into chunks up to `max_chars` without breaking fenced code blocks."""
    if len(text) <= max_chars:
        return [text]

    blocks: list[str] = []
    current_block: list[str] = []
    in_fence = False
    fence_char = ""
    fence_len = 0

    for line in text.splitlines():
        fence_match = _FENCE_RE.match(line)
        if fence_match:
            marker = fence_match.group(1)
            if not in_fence:
                in_fence = True
                fence_char = marker[0]
                fence_len = len(marker)
            elif marker[0] == fence_char and len(marker) >= fence_len and not fence_match.group(2).strip():
                in_fence = False
            current_block.append(line)
            continue

        if not in_fence and not line.strip():
            if current_block:
                blocks.append("\n".join(current_block))
                current_block = []
            continue

        current_block.append(line)

    if current_block:
        blocks.append("\n".join(current_block))

    chunks: list[str] = []
    buf: list[str] = []
    buf_len = 0
    for block in blocks:
        added_len = len(block) + (2 if buf else 0)
        if buf and buf_len + added_len > max_chars:
            chunks.append("\n\n".join(buf))
            buf = [block]
            buf_len = len(block)
        else:
            buf.append(block)
            buf_len += added_len

    if buf:
        chunks.append("\n\n".join(buf))
    return chunks


def build_cpt_chunks(
    sections: Iterable[GuideSection],
    max_chunk_chars: int = 3500,
    chars_per_token: float = 3.5,
) -> list[CptChunk]:
    """Pack consecutive guide sections from the same document into CPT chunks."""
    grouped: dict[str, list[GuideSection]] = {}
    for sec in sections:
        if sec.body_markdown.strip():
            grouped.setdefault(sec.source_path, []).append(sec)

    chunks: list[CptChunk] = []
    for source_path, doc_sections in grouped.items():
        language_version = doc_sections[0].language_version
        doc_title = doc_sections[0].heading_path[0]
        parts: list[str] = []
        current_len = 0
        chunk_idx = 0

        def emit_chunk() -> None:
            nonlocal parts, current_len, chunk_idx
            if not parts:
                return
            header = f"# Source: {source_path} | Shard {language_version}\n"
            body = "\n\n".join(parts).strip()
            text = f"{header}\n{body}"
            chunk_id = f"cpt:{_short_hash(source_path, str(chunk_idx))}"
            chunks.append(
                CptChunk(
                    chunk_id=chunk_id,
                    source_kind="guide",
                    source_path=source_path,
                    language_version=language_version,
                    title=doc_title,
                    text=text,
                    char_count=len(text),
                    approx_tokens=estimate_tokens(text, chars_per_token),
                )
            )
            chunk_idx += 1
            parts = []
            current_len = 0

        for sec in doc_sections:
            heading_prefix = "#" * max(1, min(6, sec.level)) + " " + sec.heading
            rendered = f"{heading_prefix}\n\n{sec.body_markdown}".strip()
            for sub in _split_markdown_keeping_fences(rendered, max_chunk_chars):
                added = len(sub) + (2 if parts else 0)
                if parts and current_len + added > max_chunk_chars:
                    emit_chunk()
                parts.append(sub)
                current_len += len(sub) + (2 if len(parts) > 1 else 0)

        emit_chunk()

    return chunks
