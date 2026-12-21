"""Deterministic prompt template generator producing chat-formatted SFT examples."""

from __future__ import annotations

import hashlib

from shard_ml.config import PromptsConfig
from shard_ml.models import AnnotatedSymbol, FileAnnotation, GuideSection, SftExample
from shard_ml.parsers.guide_parser import estimate_tokens

_GUIDE_EXPLAIN_RU = (
    "Объясни тему «{topic}» в языке Shard ({version}).",
    "Расскажи, как работает «{topic}» в Shard ({version}), с примерами если уместно.",
    "Дай понятное техническое объяснение раздела «{topic}» (Shard {version}).",
)
_GUIDE_EXPLAIN_EN = (
    "Explain the topic '{topic}' in Shard ({version}).",
    "Describe how '{topic}' works in Shard ({version}).",
)
_GUIDE_IDIOM_RU = (
    "Какие идиомы и антипаттерны в Shard ({version}) относятся к теме «{topic}»?",
    "Как писать идиоматично на Shard ({version}) в контексте темы «{topic}»?",
)
_GUIDE_QA_RU = (
    "Ответь на вопрос по языку Shard ({version}):\n\n{question}",
    "Разбери следующую задачу/вопрос по Shard ({version}):\n\n{question}",
)
_GUIDE_QA_EN = (
    "Answer the following question about Shard ({version}):\n\n{question}",
)
_CODE_DESC_EN = (
    "Describe the following Shard ({version}) {decl_label}{context_note}:\n\n```shard\n{code}\n```",
    "Summarize the contract, behavior, and signature of this Shard ({version}) {decl_label}{context_note}:\n\n```shard\n{code}\n```",
    "What does this Shard ({version}) {decl_label}{context_note} do?\n\n```shard\n{code}\n```",
)
_DESC_TO_CODE_EN = (
    "Write a Shard ({version}) {decl_label}{context_note} that matches the following description:\n\n{description}",
    "Implement the following in Shard ({version}){context_note}:\n\n{description}",
    "Create idiomatic Shard ({version}) code for this specification{context_note}:\n\n{description}",
)
_SHARD_EXPLAIN_EN = (
    "Explain the Shard-specific features and idioms used in the following {decl_label}{context_note}:\n\n```shard\n{code}\n```",
    "What makes this Shard ({version}) {decl_label}{context_note} idiomatic (or non-idiomatic) in Shard?\n\n```shard\n{code}\n```",
    "Provide a Shard analysis for this {decl_label}{context_note}:\n\n```shard\n{code}\n```",
)
_FILE_SHARD_EN = (
    "Provide a file-level Shard analysis for `{file_name}` (Shard {version}):\n\n```shard\n{code}\n```",
    "Explain the Shard-specific behavior across this file (`{file_name}`, Shard {version}):\n\n```shard\n{code}\n```",
)
_DIAGNOSTIC_EN = (
    "Why does the following Shard ({version}) code fail with {diag_kind}?\n\nReported {diag_kind}:\n{diag_text}\n\n```shard\n{code}\n```",
    "Analyze the following Shard ({version}) code and explain the {diag_kind}:\n\n{diag_text}\n\n```shard\n{code}\n```",
)

_DECL_LABELS = {
    "fun": "function",
    "data": "data type",
    "interface": "interface",
    "library": "library",
    "library_interface": "library interface",
    "error": "error type",
    "impl": "implementation",
    "test": "test block",
}


def _short_hash(*parts: str) -> str:
    return hashlib.sha256("\x1f".join(parts).encode("utf-8")).hexdigest()[:12]


def _pick_template(templates: tuple[str, ...], key: str) -> str:
    idx = int(hashlib.sha256(key.encode("utf-8")).hexdigest()[:8], 16) % len(templates)
    return templates[idx]


def _make_example(
    *,
    example_id: str,
    task_type: str,
    source_kind: str,
    source_group: str,
    source_path: str,
    language_version: str,
    lang: str,
    expect: str | None,
    system_prompt: str,
    user_content: str,
    assistant_content: str,
    metadata: dict,
    chars_per_token: float,
) -> SftExample:
    messages = (
        {"role": "system", "content": system_prompt},
        {"role": "user", "content": user_content.strip()},
        {"role": "assistant", "content": assistant_content.strip()},
    )
    total_text = "\n".join(m["content"] for m in messages)
    return SftExample(
        example_id=example_id,
        task_type=task_type,
        source_kind=source_kind,
        source_group=source_group,
        source_path=source_path,
        language_version=language_version,
        lang=lang,
        expect=expect,
        messages=messages,
        metadata=metadata,
        approx_tokens=estimate_tokens(total_text, chars_per_token),
        dedup_key="",
    )


def _system_for(lang: str, prompts: PromptsConfig) -> str:
    return prompts.system_ru if lang == "ru" else prompts.system_en


def build_guide_examples(
    section: GuideSection,
    prompts: PromptsConfig,
    chars_per_token: float = 3.5,
) -> list[SftExample]:
    """Convert a parsed guide section (and its Q&A pairs) into chat SFT examples."""
    examples: list[SftExample] = []
    topic = " / ".join(section.heading_path[-2:]) if len(section.heading_path) >= 2 else section.heading
    sys_prompt = _system_for(section.lang, prompts)

    if section.body_markdown.strip():
        if section.is_idiom_section and section.lang == "ru":
            task_type = "guide_idiom"
            template = _pick_template(_GUIDE_IDIOM_RU, f"{section.section_id}:{task_type}")
        elif section.lang == "ru":
            task_type = "guide_explain"
            template = _pick_template(_GUIDE_EXPLAIN_RU, f"{section.section_id}:{task_type}")
        else:
            task_type = "guide_explain"
            template = _pick_template(_GUIDE_EXPLAIN_EN, f"{section.section_id}:{task_type}")

        ex_id = f"sft:{_short_hash(section.section_id, task_type)}"
        examples.append(
            _make_example(
                example_id=ex_id,
                task_type=task_type,
                source_kind="guide",
                source_group=section.source_path,
                source_path=section.source_path,
                language_version=section.language_version,
                lang=section.lang,
                expect=None,
                system_prompt=sys_prompt,
                user_content=template.format(topic=topic, version=section.language_version),
                assistant_content=section.body_markdown,
                metadata={
                    "guide_kind": section.guide_kind,
                    "heading_path": list(section.heading_path),
                    "has_shard_code": bool(section.shard_code_blocks),
                },
                chars_per_token=chars_per_token,
            )
        )

    for qa in section.qa_pairs:
        qa_templates = _GUIDE_QA_RU if qa.lang == "ru" else _GUIDE_QA_EN
        template = _pick_template(qa_templates, qa.pair_id)
        ex_id = f"sft:{_short_hash(qa.pair_id, 'guide_qa')}"
        examples.append(
            _make_example(
                example_id=ex_id,
                task_type="guide_qa",
                source_kind="guide",
                source_group=qa.source_path,
                source_path=qa.source_path,
                language_version=qa.language_version,
                lang=qa.lang,
                expect=None,
                system_prompt=_system_for(qa.lang, prompts),
                user_content=template.format(version=qa.language_version, question=qa.question),
                assistant_content=qa.answer,
                metadata={
                    "guide_kind": qa.guide_kind,
                    "heading_path": list(qa.heading_path),
                },
                chars_per_token=chars_per_token,
            )
        )

    return examples


def _format_context_note(symbol: AnnotatedSymbol) -> str:
    if symbol.parent_symbol:
        return f" (member of `{symbol.parent_symbol}`)"
    return ""


def _build_diagnostic_answer(description: str | None, shard_analysis: str | None) -> str:
    parts: list[str] = []
    if description:
        parts.append(description.strip())
    if shard_analysis:
        parts.append(f"Shard analysis:\n{shard_analysis.strip()}")
    return "\n\n".join(parts).strip()


def build_symbol_examples(
    symbol: AnnotatedSymbol,
    prompts: PromptsConfig,
    chars_per_token: float = 3.5,
) -> list[SftExample]:
    """Generate safe, outcome-aware SFT examples from an annotated Shard declaration."""
    if not symbol.has_any_annotation:
        return []

    examples: list[SftExample] = []
    decl_label = _DECL_LABELS.get(symbol.decl_kind, "declaration")
    context_note = _format_context_note(symbol)
    sys_prompt = _system_for(symbol.lang, prompts)
    base_meta = {
        "project_id": symbol.project_id,
        "decl_kind": symbol.decl_kind,
        "symbol_name": symbol.name,
        "parent_symbol": symbol.parent_symbol,
        "expect": symbol.expect,
        "raw_tags": list(symbol.raw_tags),
        "start_line": symbol.start_line,
        "end_line": symbol.end_line,
    }

    # Failing projects MUST NOT become description -> code generation examples!
    if symbol.expect == "compile_fail":
        diag_text = "\n".join(symbol.expected_errors) or "Compilation error (expected failure)."
        answer = _build_diagnostic_answer(symbol.description, symbol.shard_analysis)
        if answer:
            template = _pick_template(_DIAGNOSTIC_EN, f"{symbol.symbol_id}:diagnostic_explain")
            examples.append(
                _make_example(
                    example_id=f"sft:{_short_hash(symbol.symbol_id, 'diagnostic_explain')}",
                    task_type="diagnostic_explain",
                    source_kind=symbol.source_kind,
                    source_group=symbol.project_id,
                    source_path=symbol.file_path,
                    language_version=symbol.language_version,
                    lang=symbol.lang,
                    expect=symbol.expect,
                    system_prompt=sys_prompt,
                    user_content=template.format(
                        version=symbol.language_version,
                        diag_kind="compiler error",
                        diag_text=diag_text,
                        code=symbol.code_clean,
                    ),
                    assistant_content=answer,
                    metadata={**base_meta, "expected_errors": list(symbol.expected_errors)},
                    chars_per_token=chars_per_token,
                )
            )
        return examples

    if symbol.description:
        desc_template = _pick_template(_CODE_DESC_EN, f"{symbol.symbol_id}:code_to_description")
        user_desc = desc_template.format(
            version=symbol.language_version,
            decl_label=decl_label,
            context_note=context_note,
            code=symbol.code_clean,
        )
        if symbol.expect == "panic" and symbol.panic_message:
            user_desc += f"\n\nNote: This snippet is a runtime panic test (`panic: {symbol.panic_message}`)."
        examples.append(
            _make_example(
                example_id=f"sft:{_short_hash(symbol.symbol_id, 'code_to_description')}",
                task_type="code_to_description",
                source_kind=symbol.source_kind,
                source_group=symbol.project_id,
                source_path=symbol.file_path,
                language_version=symbol.language_version,
                lang=symbol.lang,
                expect=symbol.expect,
                system_prompt=sys_prompt,
                user_content=user_desc,
                assistant_content=symbol.description,
                metadata={**base_meta, "panic_message": symbol.panic_message},
                chars_per_token=chars_per_token,
            )
        )

        # Only generate code-synthesis tasks from valid, warning-free, non-panicking code.
        if (
            prompts.generate_description_to_code
            and symbol.expect in ("run", "compile_pass")
            and not symbol.expected_warnings
        ):
            gen_template = _pick_template(_DESC_TO_CODE_EN, f"{symbol.symbol_id}:description_to_code")
            examples.append(
                _make_example(
                    example_id=f"sft:{_short_hash(symbol.symbol_id, 'description_to_code')}",
                    task_type="description_to_code",
                    source_kind=symbol.source_kind,
                    source_group=symbol.project_id,
                    source_path=symbol.file_path,
                    language_version=symbol.language_version,
                    lang=symbol.lang,
                    expect=symbol.expect,
                    system_prompt=sys_prompt,
                    user_content=gen_template.format(
                        version=symbol.language_version,
                        decl_label=decl_label,
                        context_note=context_note,
                        description=symbol.description,
                    ),
                    assistant_content=f"```shard\n{symbol.code_clean}\n```",
                    metadata=base_meta,
                    chars_per_token=chars_per_token,
                )
            )

    if symbol.shard_analysis:
        if symbol.expect == "panic":
            diag_text = f"panic: {symbol.panic_message or 'runtime panic'}"
            template = _pick_template(_DIAGNOSTIC_EN, f"{symbol.symbol_id}:shard_explain_panic")
            user_shard = template.format(
                version=symbol.language_version,
                diag_kind="runtime panic",
                diag_text=diag_text,
                code=symbol.code_clean,
            )
            task_type = "shard_explain"
        else:
            template = _pick_template(_SHARD_EXPLAIN_EN, f"{symbol.symbol_id}:shard_explain")
            user_shard = template.format(
                version=symbol.language_version,
                decl_label=decl_label,
                context_note=context_note,
                code=symbol.code_clean,
            )
            task_type = "shard_explain"

        examples.append(
            _make_example(
                example_id=f"sft:{_short_hash(symbol.symbol_id, task_type)}",
                task_type=task_type,
                source_kind=symbol.source_kind,
                source_group=symbol.project_id,
                source_path=symbol.file_path,
                language_version=symbol.language_version,
                lang=symbol.lang,
                expect=symbol.expect,
                system_prompt=sys_prompt,
                user_content=user_shard,
                assistant_content=symbol.shard_analysis,
                metadata={**base_meta, "panic_message": symbol.panic_message},
                chars_per_token=chars_per_token,
            )
        )

    return examples


def build_file_annotation_examples(
    annotation: FileAnnotation,
    prompts: PromptsConfig,
    chars_per_token: float = 3.5,
) -> list[SftExample]:
    """Generate a file-level SFT example from a `# File shard analysis` block."""
    sys_prompt = _system_for(annotation.lang, prompts)
    file_name = annotation.file_path.rsplit("/", 1)[-1]
    base_meta = {
        "project_id": annotation.project_id,
        "expect": annotation.expect,
        "raw_tag": annotation.raw_tag,
        "expected_errors": list(annotation.expected_errors),
        "expected_warnings": list(annotation.expected_warnings),
        "panic_message": annotation.panic_message,
    }

    if annotation.expect == "compile_fail":
        task_type = "diagnostic_explain"
        diag_text = "\n".join(annotation.expected_errors) or "Compilation error."
        template = _pick_template(_DIAGNOSTIC_EN, f"{annotation.annotation_id}:{task_type}")
        user_content = template.format(
            version=annotation.language_version,
            diag_kind="compiler error",
            diag_text=diag_text,
            code=annotation.file_code_clean,
        )
    elif annotation.expected_warnings:
        task_type = "warning_explain"
        diag_text = "\n".join(annotation.expected_warnings)
        template = _pick_template(_DIAGNOSTIC_EN, f"{annotation.annotation_id}:{task_type}")
        user_content = template.format(
            version=annotation.language_version,
            diag_kind="compiler warning",
            diag_text=diag_text,
            code=annotation.file_code_clean,
        )
    else:
        task_type = "file_shard_explain"
        template = _pick_template(_FILE_SHARD_EN, f"{annotation.annotation_id}:{task_type}")
        user_content = template.format(
            version=annotation.language_version,
            file_name=file_name,
            code=annotation.file_code_clean,
        )

    return [
        _make_example(
            example_id=f"sft:{_short_hash(annotation.annotation_id, task_type)}",
            task_type=task_type,
            source_kind=annotation.source_kind,
            source_group=annotation.project_id,
            source_path=annotation.file_path,
            language_version=annotation.language_version,
            lang=annotation.lang,
            expect=annotation.expect,
            system_prompt=sys_prompt,
            user_content=user_content,
            assistant_content=annotation.analysis_text,
            metadata=base_meta,
            chars_per_token=chars_per_token,
        )
    ]
