"""Model and tokenizer loader supporting Unsloth (CUDA) and pure Transformers+PEFT (GPU/CPU)."""

from __future__ import annotations

import importlib.util
from collections import Counter
from dataclasses import dataclass
from typing import Any, Sequence

from shard_train.config import TrainConfig
from shard_train.data_prep import unwrap_text_tokenizer

VISION_OR_NON_LORA_PARTS = (
    "visual",
    "vision_tower",
    "vision_model",
    "multi_modal_projector",
    "mm_projector",
    "merger",
    "lm_head",
    "embed_tokens",
)


@dataclass(frozen=True)
class TargetDiscoveryResult:
    """Result of matching LoRA linear layer suffixes while excluding vision/embedding layers."""

    use_short_names: bool
    target_modules: list[str]
    counts_by_suffix: dict[str, int]
    excluded_collisions: list[str]


def is_excluded_module(module_name: str) -> bool:
    tokens = set(module_name.lower().split("."))
    return any(part in tokens for part in VISION_OR_NON_LORA_PARTS)


def discover_lora_targets(
    linear_module_names: Sequence[str],
    target_suffixes: Sequence[str],
) -> TargetDiscoveryResult:
    """Match target suffixes on language linear layers and never touch vision encoder layers.

    Returns short suffix names when no vision/excluded module shares a target suffix (preserving
    Unsloth's fastest LoRA patching path). Otherwise returns exact dotted module names.
    """
    suffix_set = set(target_suffixes)
    matched_full: list[str] = []
    counts: Counter[str] = Counter()
    collisions: list[str] = []

    for full_name in linear_module_names:
        suffix = full_name.rsplit(".", 1)[-1]
        if suffix not in suffix_set:
            continue
        if is_excluded_module(full_name):
            collisions.append(full_name)
            continue
        matched_full.append(full_name)
        counts[suffix] += 1

    if not matched_full:
        raise RuntimeError(
            f"No language linear modules matched target_suffixes={list(target_suffixes)}. "
            "Inspect model.named_modules() and update lora.target_suffixes."
        )

    if collisions:
        return TargetDiscoveryResult(
            use_short_names=False,
            target_modules=matched_full,
            counts_by_suffix=dict(sorted(counts.items())),
            excluded_collisions=collisions,
        )

    short_present = sorted(counts.keys())
    return TargetDiscoveryResult(
        use_short_names=True,
        target_modules=short_present,
        counts_by_suffix=dict(sorted(counts.items())),
        excluded_collisions=[],
    )


def resolve_precision(requested: str, *, cuda_available: bool, bf16_supported: bool) -> str:
    req = requested.lower()
    if req == "auto":
        if not cuda_available:
            return "fp32"
        return "bf16" if bf16_supported else "fp16"
    if not cuda_available and req in ("bf16", "fp16"):
        return "fp32"
    if req == "bf16" and cuda_available and not bf16_supported:
        return "fp16"
    return req


def resolve_backend(requested: str, *, cuda_available: bool, unsloth_available: bool) -> str:
    req = requested.lower()
    if req == "auto":
        return "unsloth" if (cuda_available and unsloth_available) else "transformers"
    if req == "unsloth" and not (cuda_available and unsloth_available):
        raise RuntimeError("backend='unsloth' requires an NVIDIA CUDA GPU and the 'unsloth' package.")
    return req


def _linear_module_names(model: Any) -> list[str]:
    import torch.nn as nn

    return [name for name, mod in model.named_modules() if isinstance(mod, nn.Linear)]


def _freeze_vision_parameters(model: Any) -> int:
    frozen = 0
    for name, param in model.named_parameters():
        if is_excluded_module(name) and param.requires_grad:
            param.requires_grad = False
            frozen += param.numel()
    return frozen


def _torch_dtype_for(precision: str) -> Any:
    import torch

    if precision == "bf16":
        return torch.bfloat16
    if precision == "fp16":
        return torch.float16
    return torch.float32


def _load_tokenizer_hf(model_id: str) -> Any:
    from transformers import AutoTokenizer

    tokenizer = AutoTokenizer.from_pretrained(model_id, trust_remote_code=False)
    if tokenizer.pad_token_id is None:
        endoftext_id = tokenizer.convert_tokens_to_ids("<|endoftext|>")
        if isinstance(endoftext_id, int) and endoftext_id >= 0:
            tokenizer.pad_token = "<|endoftext|>"
        elif tokenizer.eos_token is not None:
            tokenizer.pad_token = tokenizer.eos_token
    tokenizer.padding_side = "right"
    return tokenizer


def _load_hf_model(model_id: str, *, precision: str, load_in_4bit: bool, attn_impl: str, cuda_available: bool) -> Any:
    from transformers import AutoConfig, AutoModelForCausalLM

    torch_dtype = _torch_dtype_for(precision)
    kwargs: dict[str, Any] = {"dtype": torch_dtype}
    if cuda_available:
        kwargs["device_map"] = "auto"
    if attn_impl != "auto":
        kwargs["attn_implementation"] = attn_impl
    if load_in_4bit:
        from transformers import BitsAndBytesConfig

        kwargs["quantization_config"] = BitsAndBytesConfig(
            load_in_4bit=True,
            bnb_4bit_quant_type="nf4",
            bnb_4bit_use_double_quant=True,
            bnb_4bit_compute_dtype=torch_dtype,
        )

    hf_cfg = AutoConfig.from_pretrained(model_id)
    is_vlm = hasattr(hf_cfg, "vision_config") and hf_cfg.vision_config is not None
    if is_vlm:
        try:
            from transformers import AutoModelForImageTextToText

            return AutoModelForImageTextToText.from_pretrained(model_id, **kwargs)
        except Exception:
            pass
    return AutoModelForCausalLM.from_pretrained(model_id, **kwargs)


def load_model_and_tokenizer(
    cfg: TrainConfig,
    *,
    max_seq_length: int,
    is_cpu_smoke: bool = False,
) -> tuple[Any, Any, dict[str, Any]]:
    """Load Qwen3.5 model + tokenizer, attach language-only LoRA (incl. Gated DeltaNet), freeze vision."""
    import torch

    cuda_available = torch.cuda.is_available() and not is_cpu_smoke
    # PyTorch can report is_bf16_supported()=True via emulation on Turing (T4, sm_75);
    # require Ampere+ (major >= 8) for true hardware bfloat16.
    bf16_supported = bool(
        cuda_available
        and torch.cuda.is_bf16_supported()
        and torch.cuda.get_device_capability(0)[0] >= 8
    )
    unsloth_available = importlib.util.find_spec("unsloth") is not None

    backend = resolve_backend(cfg.model.backend, cuda_available=cuda_available, unsloth_available=unsloth_available)
    precision = resolve_precision(
        cfg.model.precision,
        cuda_available=cuda_available,
        bf16_supported=bf16_supported,
    )
    torch_dtype = _torch_dtype_for(precision)

    if backend == "unsloth":
        from unsloth import FastLanguageModel

        model, tokenizer = FastLanguageModel.from_pretrained(
            model_name=cfg.model.model_id,
            max_seq_length=max_seq_length,
            dtype=torch_dtype,
            load_in_4bit=cfg.model.load_in_4bit,
        )
        # Unsloth returns Qwen3VLProcessor for Qwen3.5; unwrap to its underlying text tokenizer.
        tokenizer = unwrap_text_tokenizer(tokenizer)
        if getattr(tokenizer, "pad_token_id", None) is None:
            endoftext_id = tokenizer.convert_tokens_to_ids("<|endoftext|>")
            if isinstance(endoftext_id, int) and endoftext_id >= 0:
                tokenizer.pad_token = "<|endoftext|>"
            elif tokenizer.eos_token is not None:
                tokenizer.pad_token = tokenizer.eos_token
        tokenizer.padding_side = "right"

        discovery = discover_lora_targets(_linear_module_names(model), cfg.lora.target_suffixes)
        model = FastLanguageModel.get_peft_model(
            model,
            r=cfg.lora.r,
            lora_alpha=cfg.lora.lora_alpha,
            lora_dropout=cfg.lora.lora_dropout,
            bias=cfg.lora.bias,
            target_modules=discovery.target_modules,
            use_gradient_checkpointing="unsloth" if cfg.model.gradient_checkpointing else False,
            random_state=cfg.run.seed,
        )
    else:
        from peft import LoraConfig, get_peft_model, prepare_model_for_kbit_training

        tokenizer = _load_tokenizer_hf(cfg.model.model_id)
        model = _load_hf_model(
            cfg.model.model_id,
            precision=precision,
            load_in_4bit=cfg.model.load_in_4bit if cuda_available else False,
            attn_impl=cfg.model.attn_implementation,
            cuda_available=cuda_available,
        )
        model.config.use_cache = False
        if cfg.model.load_in_4bit and cuda_available:
            model = prepare_model_for_kbit_training(
                model, use_gradient_checkpointing=cfg.model.gradient_checkpointing
            )
        elif cfg.model.gradient_checkpointing and hasattr(model, "gradient_checkpointing_enable"):
            model.gradient_checkpointing_enable()

        discovery = discover_lora_targets(_linear_module_names(model), cfg.lora.target_suffixes)
        peft_cfg = LoraConfig(
            r=cfg.lora.r,
            lora_alpha=cfg.lora.lora_alpha,
            lora_dropout=cfg.lora.lora_dropout,
            bias=cfg.lora.bias,
            target_modules=discovery.target_modules,
            task_type="CAUSAL_LM",
        )
        model = get_peft_model(model, peft_cfg)

    frozen_vision_params = _freeze_vision_parameters(model)
    # Sync runtime precision with the dominant floating-point parameter dtype so Unsloth's
    # automatic fp16 -> fp32 promotion on T4 (sm_75) is reflected in TrainingArguments,
    # while ignoring small fp32 LoRA/norm layers on bf16 A100/L4 runs.
    if not (cfg.model.load_in_4bit and cuda_available):
        dtype_numel: Counter[Any] = Counter()
        for name, param in model.named_parameters():
            if param.is_floating_point() and "lora_" not in name:
                dtype_numel[param.dtype] += param.numel()
        actual_dtype = dtype_numel.most_common(1)[0][0] if dtype_numel else None
        if actual_dtype == torch.float32:
            precision = "fp32"
        elif actual_dtype == torch.bfloat16:
            precision = "bf16"
        elif actual_dtype == torch.float16:
            precision = "fp16"

    trainable = sum(p.numel() for p in model.parameters() if p.requires_grad)
    total = sum(p.numel() for p in model.parameters())

    runtime_info = {
        "backend": backend,
        "precision": precision,
        "cuda_available": cuda_available,
        "load_in_4bit": bool(cfg.model.load_in_4bit and cuda_available),
        "gpu_name": torch.cuda.get_device_name(0) if cuda_available else "CPU",
        "lora_use_short_names": discovery.use_short_names,
        "lora_counts_by_suffix": discovery.counts_by_suffix,
        "lora_excluded_collisions": len(discovery.excluded_collisions),
        "frozen_vision_params": frozen_vision_params,
        "trainable_params": trainable,
        "total_params": total,
        "trainable_pct": round(100.0 * trainable / total, 4) if total else 0.0,
    }
    return model, tokenizer, runtime_info
