"""Parser for Shard ML annotation comments (`// # ...`) and declaration spans."""

from __future__ import annotations

import hashlib
import re
from dataclasses import dataclass

from shard_ml.models import (
    AnnotatedSymbol,
    AnnotationTag,
    DeclarationSpan,
    FileAnnotation,
    QualityIssue,
    SysTestProject,
)
from shard_ml.parsers.guide_parser import detect_language

_TAG_LINE_RE = re.compile(r"^#\s*([A-Za-z][A-Za-z0-9 _\-/]*)\s*$")
_LINE_COMMENT_RE = re.compile(r"^\s*//(.*)$")

_FUN_DECL_RE = re.compile(r"^(?:inner\s+)?(?:mut\s+)?fun\s+([A-Za-z_][A-Za-z0-9_]*)")
_DATA_DECL_RE = re.compile(r"^data\s+([A-Za-z_][A-Za-z0-9_]*)")
_LIB_IFACE_RE = re.compile(r"^library\s+interface\s+([A-Za-z_][A-Za-z0-9_]*)")
_LIB_DECL_RE = re.compile(r"^library\s+([A-Za-z_][A-Za-z0-9_]*(?::[A-Za-z_][A-Za-z0-9_]*)?)")
_IFACE_DECL_RE = re.compile(r"^interface\s+([A-Za-z_][A-Za-z0-9_]*)")
_ERROR_DECL_RE = re.compile(r"^error\s+([A-Za-z_][A-Za-z0-9_]*)")
_IDENT_RE = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
_TEST_DECL_RE = re.compile(r'^test\s+"([^"]*)"')
_SKIP_KEYWORDS = ("import ", "use ", "select ", "revoke ", "return ", "val ", "var ", "mut val ", "mut var ")


def _match_impl_declaration(stripped: str) -> str | None:
    """Match `Impl[<balanced type params>]:Interface` headers, including nested generic bounds."""
    if stripped.startswith("mut "):
        return None
    m_impl = _IDENT_RE.match(stripped)
    if not m_impl:
        return None
    pos = m_impl.end()
    n = len(stripped)

    if pos < n and stripped[pos] == "<":
        depth = 0
        while pos < n:
            ch = stripped[pos]
            if ch == "<":
                depth += 1
            elif ch == ">":
                depth -= 1
                if depth == 0:
                    pos += 1
                    break
            pos += 1
        else:
            return None

    while pos < n and stripped[pos].isspace():
        pos += 1
    if pos >= n or stripped[pos] != ":" or (pos + 1 < n and stripped[pos + 1] == ":"):
        return None
    pos += 1
    while pos < n and stripped[pos].isspace():
        pos += 1

    m_iface = _IDENT_RE.match(stripped, pos)
    if not m_iface:
        return None
    return re.sub(r"\s+", "", stripped[: m_iface.end()])


@dataclass(frozen=True)
class ParsedShardFile:
    """Result of parsing annotations and declarations from a single `.shard` file."""

    symbols: tuple[AnnotatedSymbol, ...]
    file_annotations: tuple[FileAnnotation, ...]
    issues: tuple[QualityIssue, ...]
    total_declarations: int
    annotated_declarations: int


def _short_hash(*parts: str) -> str:
    return hashlib.sha256("\x1f".join(parts).encode("utf-8")).hexdigest()[:12]


def _classify_tag(raw_tag: str) -> str:
    norm = raw_tag.strip().lower()
    if "file" in norm and "shard" in norm:
        return "file_shard_analysis"
    if "shard" in norm:
        return "shard_analysis"
    if "description" in norm or norm.startswith("desc"):
        return "description"
    return "unknown"


def _parse_comment_block(comment_lines: list[tuple[int, str]]) -> list[AnnotationTag]:
    """Split a contiguous `//` block into tagged sections per docs/ml/README.md rules."""
    tags: list[AnnotationTag] = []
    active_raw_tag: str | None = None
    active_kind: str | None = None
    active_start: int | None = None
    active_end: int | None = None
    active_lines: list[str] = []

    def flush() -> None:
        if active_raw_tag is not None and active_kind is not None and active_start is not None:
            text = "\n".join(active_lines).strip()
            tags.append(
                AnnotationTag(
                    raw_tag=active_raw_tag,
                    kind=active_kind,
                    text=text,
                    start_line=active_start,
                    end_line=active_end or active_start,
                )
            )

    for line_no, raw_comment in comment_lines:
        stripped = raw_comment.strip()
        tag_match = _TAG_LINE_RE.match(stripped)
        if tag_match and len(tag_match.group(1)) <= 45 and len(tag_match.group(1).split()) <= 5:
            flush()
            active_raw_tag = tag_match.group(1).strip()
            active_kind = _classify_tag(active_raw_tag)
            active_start = line_no
            active_end = line_no
            active_lines = []
            continue

        if active_raw_tag is not None:
            active_lines.append(stripped)
            active_end = line_no

    flush()
    return tags


def _match_declaration(line: str) -> tuple[str, str] | None:
    """Return (decl_kind, symbol_name) if `line` starts a Shard declaration."""
    stripped = line.strip()
    if not stripped or stripped.startswith("//") or stripped.startswith("/*"):
        return None
    if any(stripped.startswith(kw) for kw in _SKIP_KEYWORDS):
        return None

    for decl_kind, pattern in (
        ("fun", _FUN_DECL_RE),
        ("data", _DATA_DECL_RE),
        ("library_interface", _LIB_IFACE_RE),
        ("library", _LIB_DECL_RE),
        ("interface", _IFACE_DECL_RE),
        ("error", _ERROR_DECL_RE),
        ("test", _TEST_DECL_RE),
    ):
        match = pattern.match(stripped)
        if match:
            name = re.sub(r"\s+", "", match.group(1))
            return decl_kind, name

    impl_name = _match_impl_declaration(stripped)
    if impl_name is not None:
        return "impl", impl_name
    return None


def _scan_line_syntax(
    line: str,
    brace_depth: int,
    paren_depth: int,
    in_block_comment: bool,
    interp_stack: list[int],
) -> tuple[int, int, bool, list[int], bool, bool]:
    """Scan one Shard source line tracking braces, parens, strings, interpolation, and comments.

    Returns:
        (new_brace_depth, new_paren_depth, new_in_block_comment, new_interp_stack,
         saw_top_brace_open, saw_top_eq)
    """
    i = 0
    n = len(line)
    in_string = False
    in_char = False
    saw_top_brace_open = False
    saw_top_eq = False
    base_depth = brace_depth

    # Shard wildcard imports (`import stl/*`) contain `/*` which is not a block comment.
    if not in_block_comment and line.lstrip().startswith("import "):
        return brace_depth, paren_depth, in_block_comment, interp_stack, False, False

    while i < n:
        ch = line[i]
        nxt = line[i + 1] if i + 1 < n else ""

        if in_block_comment:
            if ch == "*" and nxt == "/":
                in_block_comment = False
                i += 2
                continue
            i += 1
            continue

        if in_string:
            if ch == "\\":
                i += 2
                continue
            if ch == "{":
                interp_stack.append(brace_depth)
                brace_depth += 1
                in_string = False
                i += 1
                continue
            if ch == '"':
                in_string = False
                i += 1
                continue
            i += 1
            continue

        if in_char:
            if ch == "\\":
                i += 2
                continue
            if ch == "'":
                in_char = False
                i += 1
                continue
            i += 1
            continue

        if ch == "/" and nxt == "/":
            break
        if ch == "/" and nxt == "*":
            in_block_comment = True
            i += 2
            continue
        if ch == '"':
            in_string = True
            i += 1
            continue
        if ch == "'":
            in_char = True
            i += 1
            continue

        if ch == "(":
            paren_depth += 1
        elif ch == ")":
            paren_depth = max(0, paren_depth - 1)
        elif ch == "{":
            if brace_depth == base_depth and paren_depth == 0:
                saw_top_brace_open = True
            brace_depth += 1
        elif ch == "}":
            brace_depth = max(0, brace_depth - 1)
            if interp_stack and brace_depth == interp_stack[-1]:
                interp_stack.pop()
                in_string = True
        elif ch == "=" and brace_depth == base_depth and paren_depth == 0:
            # Exclude ==, !=, <=, >=
            prev = line[i - 1] if i > 0 else ""
            if nxt != "=" and prev not in ("=", "!", "<", ">"):
                saw_top_eq = True
        i += 1

    return brace_depth, paren_depth, in_block_comment, interp_stack, saw_top_brace_open, saw_top_eq


def _extract_declaration_span(
    lines: list[str],
    start_idx: int,
    decl_kind: str,
    name: str,
    parent_symbol: str | None,
) -> DeclarationSpan:
    """Extract full source lines for a declaration starting at `start_idx` (0-based)."""
    brace_depth = 0
    paren_depth = 0
    in_block_comment = False
    interp_stack: list[int] = []
    opened_block = False
    saw_expr_eq = False
    end_idx = start_idx

    for idx in range(start_idx, len(lines)):
        line = lines[idx]
        prev_brace = brace_depth
        (
            brace_depth,
            paren_depth,
            in_block_comment,
            interp_stack,
            saw_top_open,
            saw_top_eq,
        ) = _scan_line_syntax(line, brace_depth, paren_depth, in_block_comment, interp_stack)
        if prev_brace == 0 and saw_top_open:
            opened_block = True
        if prev_brace == 0 and not opened_block and saw_top_eq:
            saw_expr_eq = True

        end_idx = idx

        if opened_block and brace_depth == 0:
            break
        if saw_expr_eq and paren_depth == 0 and not opened_block:
            break
        # Interface method signature without body (single line or multi-line params closing paren)
        if (
            not opened_block
            and not saw_expr_eq
            and paren_depth == 0
            and idx > start_idx
            and not line.strip().endswith(("->", ","))
        ):
            next_stripped = lines[idx + 1].strip() if idx + 1 < len(lines) else ""
            if not next_stripped.startswith("{"):
                end_idx = idx - 1
                break
        if (
            not opened_block
            and not saw_expr_eq
            and paren_depth == 0
            and idx == start_idx
            and decl_kind == "fun"
        ):
            next_stripped = lines[idx + 1].strip() if idx + 1 < len(lines) else ""
            if not next_stripped.startswith("{") and not next_stripped.startswith("with "):
                break

    code = "\n".join(lines[start_idx : end_idx + 1]).rstrip()
    signature = lines[start_idx].strip()
    if signature.endswith("{"):
        signature = signature[:-1].strip()
    return DeclarationSpan(
        decl_kind=decl_kind,
        name=name,
        signature=signature,
        start_line=start_idx + 1,
        end_line=end_idx + 1,
        parent_symbol=parent_symbol,
        code=code,
    )


def _strip_annotation_comments(content: str) -> str:
    """Remove `// # ...` ML annotation comment blocks from source text."""
    lines = content.splitlines()
    drop_indices: set[int] = set()
    i = 0
    while i < len(lines):
        match = _LINE_COMMENT_RE.match(lines[i])
        if not match:
            i += 1
            continue
        start = i
        block: list[tuple[int, str]] = []
        while i < len(lines):
            m = _LINE_COMMENT_RE.match(lines[i])
            if not m:
                break
            block.append((i + 1, m.group(1)))
            i += 1
        if _parse_comment_block(block):
            drop_indices.update(range(start, i))
    return "\n".join(line for idx, line in enumerate(lines) if idx not in drop_indices).strip()


def _merge_tag_texts(tags: list[AnnotationTag], kind: str) -> str | None:
    parts = [t.text.strip() for t in tags if t.kind == kind and t.text.strip()]
    if not parts:
        return None
    return "\n\n".join(parts)


def parse_shard_file_annotations(
    content: str,
    file_path: str,
    project: SysTestProject,
    strip_comments: bool = True,
) -> ParsedShardFile:
    """Parse ML annotation blocks and associate them with declarations or the whole file."""
    normalized = content.replace("\r\n", "\n").replace("\r", "\n")
    lines = normalized.splitlines()

    symbols: list[AnnotatedSymbol] = []
    file_annotations: list[FileAnnotation] = []
    issues: list[QualityIssue] = []

    brace_depth = 0
    paren_depth = 0
    in_block_comment = False
    interp_stack: list[int] = []
    # Stack of (decl_kind, name, open_depth) for container declarations whose members we inspect
    container_stack: list[tuple[str, str, int]] = []

    pending_tags: list[AnnotationTag] = []
    pending_separated = False
    seen_descriptions: dict[str, tuple[str, int]] = {}
    total_declarations = 0
    annotated_declarations = 0

    clean_file_code = _strip_annotation_comments(normalized) if strip_comments else normalized.strip()

    def current_parent() -> tuple[str | None, bool]:
        """Return (parent_symbol_name, is_direct_member_scope)."""
        if not container_stack:
            return None, True
        parent_kind, parent_name, open_depth = container_stack[-1]
        if parent_kind in ("library", "library_interface", "interface", "impl"):
            return parent_name, (brace_depth == open_depth)
        return parent_name, False

    i = 0
    while i < len(lines):
        line = lines[i]
        stripped = line.strip()

        parent_name, is_member_scope = current_parent()

        # Collect contiguous `//` comment blocks only at top level or direct container member scope
        if not in_block_comment and is_member_scope and _LINE_COMMENT_RE.match(line):
            block_lines: list[tuple[int, str]] = []
            while i < len(lines):
                cm = _LINE_COMMENT_RE.match(lines[i])
                if not cm:
                    break
                block_lines.append((i + 1, cm.group(1)))
                i += 1
            parsed_tags = _parse_comment_block(block_lines)
            if parsed_tags:
                for tag in parsed_tags:
                    if tag.kind == "unknown":
                        issues.append(
                            QualityIssue(
                                severity="warning",
                                code="unknown_annotation_tag",
                                source_path=file_path,
                                line=tag.start_line,
                                message=f"Unrecognized annotation tag '# {tag.raw_tag}'",
                                details={"raw_tag": tag.raw_tag},
                            )
                        )
                    elif tag.kind == "file_shard_analysis":
                        if tag.text:
                            lang = detect_language(tag.text)
                            ann_id = f"file_ann:{_short_hash(project.project_id, file_path, str(tag.start_line))}"
                            file_annotations.append(
                                FileAnnotation(
                                    annotation_id=ann_id,
                                    project_id=project.project_id,
                                    language_version=project.language_version,
                                    group=project.group,
                                    subgroup=project.subgroup,
                                    test_name=project.test_name,
                                    file_path=file_path,
                                    expect=project.expect,
                                    expected_errors=project.expected_errors,
                                    expected_warnings=project.expected_warnings,
                                    panic_message=project.panic_message,
                                    analysis_text=tag.text,
                                    file_code_clean=clean_file_code,
                                    raw_tag=tag.raw_tag,
                                    lang=lang,
                                    source_kind=project.source_kind,
                                )
                            )
                        else:
                            issues.append(
                                QualityIssue(
                                    severity="warning",
                                    code="empty_annotation_tag",
                                    source_path=file_path,
                                    line=tag.start_line,
                                    message=f"Annotation tag '# {tag.raw_tag}' has empty body",
                                )
                            )
                    else:
                        pending_tags.append(tag)
                pending_separated = False
            continue

        if not stripped:
            if pending_tags:
                pending_separated = True
            i += 1
            continue

        # Check declarations at top-level or direct member scope of library/interface/impl
        decl_match = _match_declaration(line) if (not in_block_comment and is_member_scope) else None
        if decl_match is not None:
            decl_kind, name = decl_match
            span = _extract_declaration_span(lines, i, decl_kind, name, parent_name)
            total_declarations += 1

            desc_text = _merge_tag_texts(pending_tags, "description")
            shard_text = _merge_tag_texts(pending_tags, "shard_analysis")
            raw_tag_names = tuple(t.raw_tag for t in pending_tags if t.kind != "file_shard_analysis")
            has_ann = bool(desc_text or shard_text)

            if has_ann:
                annotated_declarations += 1
                if pending_separated:
                    issues.append(
                        QualityIssue(
                            severity="info",
                            code="annotation_separated_by_blank_line",
                            source_path=file_path,
                            line=pending_tags[0].start_line,
                            message=(
                                f"Annotation for '{name}' is separated from declaration by a blank line"
                            ),
                        )
                    )
                if desc_text:
                    norm_desc = re.sub(r"\s+", " ", desc_text.strip().lower())
                    if norm_desc in seen_descriptions:
                        prev_name, prev_line = seen_descriptions[norm_desc]
                        issues.append(
                            QualityIssue(
                                severity="warning",
                                code="duplicate_description_in_file",
                                source_path=file_path,
                                line=span.start_line,
                                message=(
                                    f"Duplicate '# Description' on '{name}' matches '{prev_name}' "
                                    f"(line {prev_line}); possible copy-paste error"
                                ),
                                details={"other_symbol": prev_name, "other_line": prev_line},
                            )
                        )
                    else:
                        seen_descriptions[norm_desc] = (name, span.start_line)

            code_clean = _strip_annotation_comments(span.code) if strip_comments else span.code
            lang_sample = "\n".join(filter(None, [desc_text, shard_text]))
            symbol_id = f"sym:{_short_hash(project.project_id, file_path, parent_name or '', name, str(span.start_line))}"
            symbols.append(
                AnnotatedSymbol(
                    symbol_id=symbol_id,
                    project_id=project.project_id,
                    language_version=project.language_version,
                    group=project.group,
                    subgroup=project.subgroup,
                    test_name=project.test_name,
                    file_path=file_path,
                    expect=project.expect,
                    expected_errors=project.expected_errors,
                    expected_warnings=project.expected_warnings,
                    panic_message=project.panic_message,
                    decl_kind=decl_kind,
                    name=name,
                    parent_symbol=parent_name,
                    signature=span.signature,
                    start_line=span.start_line,
                    end_line=span.end_line,
                    code_clean=code_clean,
                    description=desc_text,
                    shard_analysis=shard_text,
                    raw_tags=raw_tag_names,
                    has_any_annotation=has_ann,
                    lang=detect_language(lang_sample) if lang_sample else "en",
                    source_kind=project.source_kind,
                )
            )
            pending_tags = []
            pending_separated = False

            # If this declaration opens a container body, step line-by-line into it
            # so member annotations inside `library`/`interface`/`impl` are also extracted.
            prev_brace = brace_depth
            (
                brace_depth,
                paren_depth,
                in_block_comment,
                interp_stack,
                saw_top_open,
                _,
            ) = _scan_line_syntax(line, brace_depth, paren_depth, in_block_comment, interp_stack)
            if saw_top_open or brace_depth > prev_brace:
                container_stack.append((decl_kind, name, brace_depth))
            i += 1
            continue

        # Any non-declaration line (e.g., `import ...`) invalidates pending symbol annotations.
        if pending_tags and not in_block_comment and is_member_scope and not stripped.startswith("import "):
            for tag in pending_tags:
                issues.append(
                    QualityIssue(
                        severity="warning",
                        code="unattached_annotation",
                        source_path=file_path,
                        line=tag.start_line,
                        message=f"Annotation '# {tag.raw_tag}' could not be attached to a declaration",
                    )
                )
            pending_tags = []
            pending_separated = False

        (
            brace_depth,
            paren_depth,
            in_block_comment,
            interp_stack,
            _,
            _,
        ) = _scan_line_syntax(line, brace_depth, paren_depth, in_block_comment, interp_stack)

        while container_stack and brace_depth < container_stack[-1][2]:
            container_stack.pop()
        i += 1

    if pending_tags:
        for tag in pending_tags:
            issues.append(
                QualityIssue(
                    severity="warning",
                    code="unattached_annotation",
                    source_path=file_path,
                    line=tag.start_line,
                    message=f"Trailing annotation '# {tag.raw_tag}' at EOF has no declaration",
                )
            )

    return ParsedShardFile(
        symbols=tuple(symbols),
        file_annotations=tuple(file_annotations),
        issues=tuple(issues),
        total_declarations=total_declarations,
        annotated_declarations=annotated_declarations,
    )
