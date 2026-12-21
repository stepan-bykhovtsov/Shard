"""Processing stages: prompt formatting, deduplication, splitting, and quality audit."""

from shard_ml.processing.dedup import deduplicate_examples
from shard_ml.processing.prompt_templates import (
    build_file_annotation_examples,
    build_guide_examples,
    build_symbol_examples,
)
from shard_ml.processing.quality import AuditSummary, audit_dataset
from shard_ml.processing.splitting import assign_grouped_splits

__all__ = [
    "AuditSummary",
    "assign_grouped_splits",
    "audit_dataset",
    "build_file_annotation_examples",
    "build_guide_examples",
    "build_symbol_examples",
    "deduplicate_examples",
]
