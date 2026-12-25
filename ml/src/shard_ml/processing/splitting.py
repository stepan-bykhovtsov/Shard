"""Deterministic, leakage-free stratified grouped split into train/val/test."""

from __future__ import annotations

import random
from dataclasses import replace

from shard_ml.config import SplitConfig
from shard_ml.models import SftExample


def assign_grouped_splits(
    examples: list[SftExample],
    split_cfg: SplitConfig,
    seed: int = 42,
) -> tuple[list[SftExample], dict[str, str]]:
    """Assign each `source_group` atomically to `train`, `val`, or `test`.

    Grouping prevents train/test leakage where different prompts derived from the
    same `sys_tests` mini-project or guide chapter appear across splits.
    Stratification by `source_kind` ensures both guides and annotated code appear
    in validation/test once a stratum has enough groups.
    """
    # Map each unique group to its primary source_kind (deterministic via sorted order).
    group_to_kind: dict[str, str] = {}
    for ex in sorted(examples, key=lambda e: (e.source_group, e.example_id)):
        group_to_kind.setdefault(ex.source_group, ex.source_kind)

    strata: dict[str, list[str]] = {}
    for group_key, kind in sorted(group_to_kind.items()):
        strata.setdefault(kind, []).append(group_key)

    rng = random.Random(seed)
    group_split: dict[str, str] = {}

    for kind in sorted(strata.keys()):
        groups = list(strata[kind])
        rng.shuffle(groups)
        n = len(groups)

        # Synthetic examples stay strictly in train so val/test evaluate only natural data.
        if kind == "synthetic" or n < split_cfg.min_groups_for_three_way:
            for g in groups:
                group_split[g] = "train"
            continue

        val_count = max(1, round(n * split_cfg.val_ratio)) if split_cfg.val_ratio > 0 else 0
        test_count = max(1, round(n * split_cfg.test_ratio)) if split_cfg.test_ratio > 0 else 0
        # Always reserve at least one group for train.
        while val_count + test_count >= n:
            if test_count >= val_count and test_count > 1:
                test_count -= 1
            elif val_count > 1:
                val_count -= 1
            else:
                break

        for idx, g in enumerate(groups):
            if idx < test_count:
                group_split[g] = "test"
            elif idx < test_count + val_count:
                group_split[g] = "val"
            else:
                group_split[g] = "train"

    assigned = [replace(ex, split=group_split[ex.source_group]) for ex in examples]
    return assigned, group_split
