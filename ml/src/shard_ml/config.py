"""Configuration loader for `ml/configs/dataset.toml` using Python stdlib `tomllib`."""

from __future__ import annotations

import tomllib
from dataclasses import dataclass
from pathlib import Path


@dataclass(frozen=True)
class ProjectConfig:
    name: str
    schema_version: str
    default_language_version: str
    target_model: str
    seed: int


@dataclass(frozen=True)
class PathsConfig:
    output_dir: str


@dataclass(frozen=True)
class GuidesConfig:
    roots: tuple[str, ...]
    exclude_globs: tuple[str, ...]
    language_version: str
    min_section_chars: int
    max_cpt_chunk_chars: int
    approx_chars_per_token: float


@dataclass(frozen=True)
class SysTestsConfig:
    root: str
    include_test_files: bool
    versions: tuple[str, ...]


@dataclass(frozen=True)
class CorpusSourceConfig:
    enabled: bool
    root: str
    language_version: str
    include_test_files: bool
    include_in_cpt: bool
    exclude_globs: tuple[str, ...]


@dataclass(frozen=True)
class AnnotationsConfig:
    require_at_least_one_tag: bool
    strip_annotation_comments_from_code: bool


@dataclass(frozen=True)
class DedupConfig:
    enabled: bool
    shingle_size: int
    near_dup_report_threshold: float
    near_dup_drop_threshold: float


@dataclass(frozen=True)
class SplitConfig:
    train_ratio: float
    val_ratio: float
    test_ratio: float
    min_groups_for_three_way: int


@dataclass(frozen=True)
class PromptsConfig:
    system_ru: str
    system_en: str
    generate_description_to_code: bool


@dataclass(frozen=True)
class TokenizerConfig:
    mode: str  # auto | hf | heuristic
    model_id: str
    local_dir: str
    cache_dir: str
    use_chat_template: bool
    enable_thinking: bool
    max_seq_length: int


@dataclass(frozen=True)
class DatasetConfig:
    project: ProjectConfig
    paths: PathsConfig
    guides: GuidesConfig
    sys_tests: SysTestsConfig
    examples: CorpusSourceConfig
    std: CorpusSourceConfig
    synthetic_examples: CorpusSourceConfig
    annotations: AnnotationsConfig
    dedup: DedupConfig
    split: SplitConfig
    prompts: PromptsConfig
    tokenizer: TokenizerConfig
    targets: dict[str, int]
    config_path: Path


def _validate_split(split: SplitConfig) -> None:
    total = split.train_ratio + split.val_ratio + split.test_ratio
    if abs(total - 1.0) > 1e-6:
        raise ValueError(f"Split ratios must sum to 1.0, got {total:.6f}")
    if any(r < 0 for r in (split.train_ratio, split.val_ratio, split.test_ratio)):
        raise ValueError("Split ratios must be non-negative")


def _validate_dedup(dedup: DedupConfig) -> None:
    if dedup.shingle_size < 1:
        raise ValueError(f"dedup.shingle_size must be >= 1, got {dedup.shingle_size}")
    if not (0.0 <= dedup.near_dup_report_threshold <= 1.0):
        raise ValueError("dedup.near_dup_report_threshold must be within [0, 1]")
    if not (0.0 <= dedup.near_dup_drop_threshold <= 1.0):
        raise ValueError("dedup.near_dup_drop_threshold must be within [0, 1]")
    if dedup.near_dup_report_threshold > dedup.near_dup_drop_threshold:
        raise ValueError("dedup.near_dup_report_threshold must be <= near_dup_drop_threshold")


def load_config(config_path: Path) -> DatasetConfig:
    """Load and validate dataset configuration from a TOML file."""
    resolved = config_path.resolve()
    with resolved.open("rb") as fh:
        raw = tomllib.load(fh)

    project_raw = raw["project"]
    paths_raw = raw["paths"]
    guides_raw = raw["guides"]
    sys_tests_raw = raw["sys_tests"]
    examples_raw = raw.get("examples", {})
    std_raw = raw.get("std", {})
    synthetic_raw = raw.get("synthetic_examples", {})
    ann_raw = raw["annotations"]
    dedup_raw = raw["dedup"]
    split_raw = raw["split"]
    prompts_raw = raw["prompts"]
    tokenizer_raw = raw.get("tokenizer", {})
    targets_raw = {k: int(v) for k, v in raw.get("targets", {}).items()}

    tok_mode = str(tokenizer_raw.get("mode", "auto")).lower()
    if tok_mode not in ("auto", "hf", "heuristic"):
        raise ValueError(f"tokenizer.mode must be 'auto', 'hf', or 'heuristic', got '{tok_mode}'")
    max_seq = int(tokenizer_raw.get("max_seq_length", 4096))
    if max_seq < 1:
        raise ValueError(f"tokenizer.max_seq_length must be >= 1, got {max_seq}")

    split_cfg = SplitConfig(
        train_ratio=float(split_raw["train_ratio"]),
        val_ratio=float(split_raw["val_ratio"]),
        test_ratio=float(split_raw["test_ratio"]),
        min_groups_for_three_way=int(split_raw.get("min_groups_for_three_way", 3)),
    )
    _validate_split(split_cfg)

    dedup_cfg = DedupConfig(
        enabled=bool(dedup_raw.get("enabled", True)),
        shingle_size=int(dedup_raw.get("shingle_size", 5)),
        near_dup_report_threshold=float(dedup_raw.get("near_dup_report_threshold", 0.70)),
        near_dup_drop_threshold=float(dedup_raw.get("near_dup_drop_threshold", 0.95)),
    )
    _validate_dedup(dedup_cfg)

    approx_cpt = float(guides_raw.get("approx_chars_per_token", 3.5))
    if approx_cpt <= 0:
        raise ValueError(f"guides.approx_chars_per_token must be > 0, got {approx_cpt}")

    def load_corpus_cfg(section: dict, default_root: str) -> CorpusSourceConfig:
        return CorpusSourceConfig(
            enabled=bool(section.get("enabled", False)),
            root=str(section.get("root", default_root)),
            language_version=str(section.get("language_version", project_raw["default_language_version"])),
            include_test_files=bool(section.get("include_test_files", True)),
            include_in_cpt=bool(section.get("include_in_cpt", True)),
            exclude_globs=tuple(str(g) for g in section.get("exclude_globs", [])),
        )

    return DatasetConfig(
        project=ProjectConfig(
            name=str(project_raw["name"]),
            schema_version=str(project_raw["schema_version"]),
            default_language_version=str(project_raw["default_language_version"]),
            target_model=str(project_raw["target_model"]),
            seed=int(project_raw.get("seed", 42)),
        ),
        paths=PathsConfig(output_dir=str(paths_raw["output_dir"])),
        guides=GuidesConfig(
            roots=tuple(str(p) for p in guides_raw["roots"]),
            exclude_globs=tuple(str(g) for g in guides_raw.get("exclude_globs", [])),
            language_version=str(guides_raw.get("language_version", project_raw["default_language_version"])),
            min_section_chars=int(guides_raw.get("min_section_chars", 80)),
            max_cpt_chunk_chars=int(guides_raw.get("max_cpt_chunk_chars", 3500)),
            approx_chars_per_token=approx_cpt,
        ),
        sys_tests=SysTestsConfig(
            root=str(sys_tests_raw["root"]),
            include_test_files=bool(sys_tests_raw.get("include_test_files", False)),
            versions=tuple(str(v) for v in sys_tests_raw.get("versions", [])),
        ),
        examples=load_corpus_cfg(examples_raw, "examples"),
        std=load_corpus_cfg(std_raw, "Shard.Cli/std"),
        synthetic_examples=load_corpus_cfg(synthetic_raw, "synthetic_examples"),
        annotations=AnnotationsConfig(
            require_at_least_one_tag=bool(ann_raw.get("require_at_least_one_tag", True)),
            strip_annotation_comments_from_code=bool(
                ann_raw.get("strip_annotation_comments_from_code", True)
            ),
        ),
        dedup=dedup_cfg,
        split=split_cfg,
        prompts=PromptsConfig(
            system_ru=str(prompts_raw["system_ru"]),
            system_en=str(prompts_raw["system_en"]),
            generate_description_to_code=bool(prompts_raw.get("generate_description_to_code", True)),
        ),
        tokenizer=TokenizerConfig(
            mode=tok_mode,
            model_id=str(tokenizer_raw.get("model_id", "Qwen/Qwen3.5-9B")),
            local_dir=str(tokenizer_raw.get("local_dir", "")),
            cache_dir=str(tokenizer_raw.get("cache_dir", "ml/data/cache/tokenizer")),
            use_chat_template=bool(tokenizer_raw.get("use_chat_template", True)),
            enable_thinking=bool(tokenizer_raw.get("enable_thinking", False)),
            max_seq_length=max_seq,
        ),
        targets=targets_raw,
        config_path=resolved,
    )
