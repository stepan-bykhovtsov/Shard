"""Typed data models for the Shard ML dataset pipeline."""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any


@dataclass(frozen=True)
class GuideQaPair:
    """A question-answer pair extracted from a guide's practice section."""

    pair_id: str
    source_path: str
    guide_kind: str
    language_version: str
    heading_path: tuple[str, ...]
    question: str
    answer: str
    lang: str


@dataclass(frozen=True)
class GuideSection:
    """A Markdown section extracted from docs/guides/."""

    section_id: str
    source_path: str
    guide_kind: str
    language_version: str
    heading: str
    heading_path: tuple[str, ...]
    level: int
    body_markdown: str
    shard_code_blocks: tuple[str, ...]
    qa_pairs: tuple[GuideQaPair, ...]
    is_idiom_section: bool
    lang: str
    char_count: int
    approx_tokens: int


@dataclass(frozen=True)
class CptChunk:
    """A Continued Pre-Training (domain adaptation) text chunk."""

    chunk_id: str
    source_kind: str
    source_path: str
    language_version: str
    title: str
    text: str
    char_count: int
    approx_tokens: int


@dataclass(frozen=True)
class AnnotationTag:
    """A single tagged comment block parsed from `// # ...` lines."""

    raw_tag: str
    kind: str  # description | shard_analysis | file_shard_analysis | unknown
    text: str
    start_line: int
    end_line: int


@dataclass(frozen=True)
class DeclarationSpan:
    """Structural span of a Shard declaration in source code."""

    decl_kind: str  # fun | data | interface | library | library_interface | error | impl | test
    name: str
    signature: str
    start_line: int
    end_line: int
    parent_symbol: str | None
    code: str


@dataclass(frozen=True)
class AnnotatedSymbol:
    """A Shard declaration paired with its parsed ML annotations and project context."""

    symbol_id: str
    project_id: str
    language_version: str
    group: str
    subgroup: str
    test_name: str
    file_path: str
    expect: str
    expected_errors: tuple[str, ...]
    expected_warnings: tuple[str, ...]
    panic_message: str | None
    decl_kind: str
    name: str
    parent_symbol: str | None
    signature: str
    start_line: int
    end_line: int
    code_clean: str
    description: str | None
    shard_analysis: str | None
    raw_tags: tuple[str, ...]
    has_any_annotation: bool
    lang: str
    source_kind: str = "sys_test"


@dataclass(frozen=True)
class FileAnnotation:
    """A file-level `# File shard analysis` annotation attached to a `.shard` file."""

    annotation_id: str
    project_id: str
    language_version: str
    group: str
    subgroup: str
    test_name: str
    file_path: str
    expect: str
    expected_errors: tuple[str, ...]
    expected_warnings: tuple[str, ...]
    panic_message: str | None
    analysis_text: str
    file_code_clean: str
    raw_tag: str
    lang: str
    source_kind: str = "sys_test"


@dataclass(frozen=True)
class SysTestFile:
    """A single `.shard` source file inside a `sys_tests/` mini-project."""

    rel_path: str
    is_test_file: bool
    content: str
    line_count: int


@dataclass(frozen=True)
class SysTestProject:
    """A black-box mini-project under `sys_tests/<version>/<group>/<subgroup>/<test>/`."""

    project_id: str
    language_version: str
    group: str
    subgroup: str
    test_name: str
    dir_path: str
    expect: str
    exit_code: int | None
    description: str | None
    has_manifest: bool
    stdin_text: str | None
    stdout_text: str | None
    stderr_text: str | None
    expected_errors: tuple[str, ...]
    expected_warnings: tuple[str, ...]
    panic_message: str | None
    files: tuple[SysTestFile, ...]
    source_kind: str = "sys_test"


@dataclass(frozen=True)
class CorpusFileRecord:
    """Metadata index entry for a `.shard` file loaded from `examples/` or `Shard.Cli/stl/`."""

    file_path: str
    source_kind: str  # example | stl
    project_id: str
    namespace: str
    language_version: str
    is_test_file: bool
    is_intrinsic_stub: bool
    line_count: int
    char_count: int
    total_declarations: int
    annotated_declarations: int


@dataclass(frozen=True)
class SftExample:
    """A single chat-formatted SFT training example with full provenance metadata."""

    example_id: str
    task_type: str
    source_kind: str  # guide | sys_test
    source_group: str  # grouping key for leakage-free splitting
    source_path: str
    language_version: str
    lang: str
    expect: str | None
    messages: tuple[dict[str, str], ...]
    metadata: dict[str, Any] = field(default_factory=dict)
    approx_tokens: int = 0
    split: str | None = None
    dedup_key: str = ""


@dataclass(frozen=True)
class DuplicatePair:
    """Exact or near-duplicate relationship detected across examples."""

    kept_id: str
    other_id: str
    similarity: float
    kind: str  # exact | near_drop | near_report
    kept_source: str
    other_source: str


@dataclass(frozen=True)
class QualityIssue:
    """Audit finding for dataset quality or annotation hygiene."""

    severity: str  # error | warning | info
    code: str
    source_path: str
    line: int | None
    message: str
    details: dict[str, Any] = field(default_factory=dict)
