"""Exact (SHA-256) and near-duplicate (word k-shingle Jaccard) deduplication."""

from __future__ import annotations

import hashlib
import re
from dataclasses import replace

from shard_ml.models import DuplicatePair, SftExample

_TOKEN_RE = re.compile(r"[A-Za-zА-Яа-яЁё0-9_]+")


def _normalize_for_hash(text: str) -> str:
    return re.sub(r"\s+", " ", text.strip().lower())


def _exact_signature(example: SftExample) -> str:
    user = example.messages[1]["content"] if len(example.messages) > 1 else ""
    assistant = example.messages[2]["content"] if len(example.messages) > 2 else ""
    payload = f"{example.task_type}\x1f{_normalize_for_hash(user)}\x1f{_normalize_for_hash(assistant)}"
    return hashlib.sha256(payload.encode("utf-8")).hexdigest()


def _shingles(text: str, k: int) -> set[tuple[str, ...]]:
    tokens = _TOKEN_RE.findall(text.lower())
    if len(tokens) < k:
        return {tuple(tokens)} if tokens else set()
    return {tuple(tokens[i : i + k]) for i in range(len(tokens) - k + 1)}


def _jaccard(a: set[tuple[str, ...]], b: set[tuple[str, ...]]) -> float:
    if not a or not b:
        return 0.0
    inter = len(a & b)
    if inter == 0:
        return 0.0
    return inter / len(a | b)


def deduplicate_examples(
    examples: list[SftExample],
    *,
    enabled: bool = True,
    shingle_size: int = 5,
    near_dup_report_threshold: float = 0.70,
    near_dup_drop_threshold: float = 0.95,
) -> tuple[list[SftExample], list[SftExample], list[DuplicatePair]]:
    """Remove exact/near-exact duplicates and report cross-example overlap.

    Returns:
        (kept_examples, dropped_examples, duplicate_pairs)
    """
    stamped = [replace(ex, dedup_key=_exact_signature(ex)) for ex in examples]
    if not enabled:
        return stamped, [], []

    kept: list[SftExample] = []
    dropped: list[SftExample] = []
    pairs: list[DuplicatePair] = []
    seen_exact: dict[str, SftExample] = {}
    # Compare near-duplicates within the same task_type using assistant text shingles.
    kept_shingles_by_task: dict[str, list[tuple[SftExample, set[tuple[str, ...]], int]]] = {}

    for ex in stamped:
        if ex.dedup_key in seen_exact:
            canonical = seen_exact[ex.dedup_key]
            dropped.append(ex)
            pairs.append(
                DuplicatePair(
                    kept_id=canonical.example_id,
                    other_id=ex.example_id,
                    similarity=1.0,
                    kind="exact",
                    kept_source=canonical.source_path,
                    other_source=ex.source_path,
                )
            )
            continue

        assistant_text = ex.messages[2]["content"] if len(ex.messages) > 2 else ""
        token_count = len(_TOKEN_RE.findall(assistant_text))
        ex_shingles = _shingles(assistant_text, shingle_size)

        drop_match: tuple[SftExample, float] | None = None
        if token_count >= max(8, shingle_size + 2):
            for prev_ex, prev_shingles, prev_len in kept_shingles_by_task.get(ex.task_type, []):
                if prev_len < max(8, shingle_size + 2):
                    continue
                # Same example content from same exact source path is distinct unless very close.
                sim = _jaccard(ex_shingles, prev_shingles)
                if sim >= near_dup_drop_threshold:
                    drop_match = (prev_ex, sim)
                    break
                if sim >= near_dup_report_threshold:
                    pairs.append(
                        DuplicatePair(
                            kept_id=prev_ex.example_id,
                            other_id=ex.example_id,
                            similarity=round(sim, 4),
                            kind="near_report",
                            kept_source=prev_ex.source_path,
                            other_source=ex.source_path,
                        )
                    )

        if drop_match is not None:
            canonical, sim = drop_match
            dropped.append(ex)
            pairs.append(
                DuplicatePair(
                    kept_id=canonical.example_id,
                    other_id=ex.example_id,
                    similarity=round(sim, 4),
                    kind="near_drop",
                    kept_source=canonical.source_path,
                    other_source=ex.source_path,
                )
            )
            continue

        seen_exact[ex.dedup_key] = ex
        kept.append(ex)
        kept_shingles_by_task.setdefault(ex.task_type, []).append((ex, ex_shingles, token_count))

    return kept, dropped, pairs
