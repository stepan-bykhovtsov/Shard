# Specification: Add Google Cloud TPU v6e-4 (PyTorch/XLA) Support for Qwen3.5 Training

## 1. Context & Goal
We need to adapt the existing `shard_train` BF16 LoRA training pipeline (`CPT` and `SFT` stages for `Qwen/Qwen3.5-9B`) to run on a **4-chip Google Cloud TPU VM (`v6e-4`, 4 × 32 GB HBM)** via `PyTorch/XLA` (`PJRT_DEVICE=TPU`) in 4-process Data Parallel (DDP) mode (`xmp.spawn`).

### Strict Non-Regression Constraints
1. **Zero regressions on CUDA (`unsloth` and `transformers` backends) and CPU (`--dry-run`, `--cpu-smoke`).**
2. **Do not import `torch_xla` unconditionally** — always guard with `importlib.util.find_spec("torch_xla")` so CUDA/CPU environments without `torch_xla` work unchanged.
3. **Preserve existing function signatures** by adding only optional keyword arguments with backwards-compatible defaults (`tpu_available: bool = False`, `fixed_length: int | None = None`, `is_tpu: bool = False`) so existing unit tests continue to pass.
4. **Do not modify `ml/configs/train_qwen35_9b.toml`** — create a separate TPU config `ml/configs/train_qwen35_9b_tpu_v6e4.toml`.

---

## 2. Required Code Changes

### Task 2.1: `ml/src/shard_train/model_loader.py`

1. **Add safe TPU hardware detection helper:**
   ```python
   def _is_tpu_available(*, is_cpu_smoke: bool = False) -> bool:
       if is_cpu_smoke or importlib.util.find_spec("torch_xla") is None:
           return False
       try:
           import torch_xla.core.xla_model as xm
           return xm.xla_device_hw(xm.xla_device()) == "TPU"
       except Exception:
           return False
   ```

2. **Update `resolve_precision` to allow `bf16` on TPU when `cuda_available=False`:**
    - Keep `tpu_available: bool = False` as an optional keyword argument so existing unit tests remain valid.
   ```python
   def resolve_precision(
       requested: str,
       *,
       cuda_available: bool,
       bf16_supported: bool,
       tpu_available: bool = False,
   ) -> str:
       req = requested.lower()
       accel_available = cuda_available or tpu_available
       if req == "auto":
           if not accel_available:
               return "fp32"
           return "bf16" if bf16_supported else "fp16"
       if not accel_available and req in ("bf16", "fp16"):
           return "fp32"
       if tpu_available and req == "fp16":
           return "bf16"  # TPU v6e natively executes bfloat16
       if req == "bf16" and accel_available and not bf16_supported:
           return "fp16"
       return req
   ```

3. **Update `load_model_and_tokenizer`:**
    - Compute `tpu_available = (not cuda_available) and _is_tpu_available(is_cpu_smoke=is_cpu_smoke)`.
    - Set `bf16_supported = bool(tpu_available or (cuda_available and torch.cuda.is_bf16_supported() and torch.cuda.get_device_capability(0)[0] >= 8))`.
    - Pass `tpu_available=tpu_available` into `resolve_precision(...)`.
    - **CRITICAL FIX for pure `transformers` + PEFT + `gradient_checkpointing`:** In the `else:` (`transformers`) branch, right after `model.gradient_checkpointing_enable()`, call `model.enable_input_require_grads()`:
      ```python
      elif cfg.model.gradient_checkpointing and hasattr(model, "gradient_checkpointing_enable"):
          model.gradient_checkpointing_enable()
          if hasattr(model, "enable_input_require_grads"):
              model.enable_input_require_grads()
      ```
      *(Without `enable_input_require_grads()`, frozen input embeddings cause `torch.utils.checkpoint` to drop gradients through LoRA layers when not using Unsloth or k-bit training).*
    - In `runtime_info`, include `"tpu_available": tpu_available` and report `"gpu_name"` as `"TPU"` (or device string) when `tpu_available` is `True`.

---

### Task 2.2: `ml/src/shard_train/trainer_runner.py`

1. **Support static-shape padding in `_PaddedCausalCollator` for XLA:**
    - XLA recompiles the entire HLO graph whenever sequence lengths vary across steps. Add an optional `fixed_length: int | None = None` parameter to `_PaddedCausalCollator.__init__`.
    - When `self._fixed_length is not None`, set `max_len = self._fixed_length` and defensively slice `ids = f["input_ids"][:max_len]` and `lbl = f["labels"][:max_len]` before padding to `max_len`.
    - When `self._fixed_length is None` (default on CUDA/CPU), retain the exact existing dynamic per-batch `max_len = max(len(f["input_ids"]) for f in features)` behavior.

2. **Add XLA-safe flags in `_build_training_args`:**
    - Accept `is_tpu: bool = False` and `is_cpu_smoke: bool = False` in `_build_training_args`.
    - When `is_tpu=True`:
        - `"optim": "adamw_torch"` (`adamw_torch_fused` crashes on XLA because `fused=True` is CUDA-only).
        - `"dataloader_pin_memory": False` (CUDA pin_memory is unsupported on XLA).
        - `"dataloader_drop_last": True` (prevents a 5-minute XLA recompilation on a smaller tail batch at the end of an epoch or evaluation).
        - `"group_by_length": False` (useless with fixed-length padding and skews supervised token count per batch across an epoch).
    - When `is_cpu_smoke=True` and `"use_cpu"` is in `supported` `TrainingArguments` parameters, pass `"use_cpu": True` so `--cpu-smoke` runs on CPU even if executed on a TPU/GPU host.
    - When `is_tpu=False` (CUDA/CPU), preserve all existing `kwargs` values identically.

3. **Make `run_stage` multi-process & XLA safe:**
    - Add optional keyword arguments `is_tpu: bool = False` and `is_cpu_smoke: bool = False` to `run_stage(...)`.
    - Compute `seq_len = cfg.smoke.max_seq_length if smoke_test else cfg.model.max_seq_length`.
    - Instantiate `collator = _PaddedCausalCollator(int(pad_token_id), fixed_length=seq_len if is_tpu else None)`.
    - **Guard evaluation dataset size on multi-chip TPU with `dataloader_drop_last=True`:**
      If `is_tpu=True`, determine `world_size` via `torch_xla.core.xla_model.xrt_world_size()` (fallback `1`). Ensure `has_eval` is `True` only if `eval_split is not None and len(eval_split.samples) >= (world_size * eval_bs)` so `Trainer.evaluate()` never receives an empty DataLoader when `dataloader_drop_last=True`. Do the same check before evaluating `test_split`.
    - **Multi-process safe adapter & JSON saving:**
        - When `is_tpu=True`:
          ```python
          adapter_dir = stage_out_dir / "adapter"
          if trainer.is_world_process_zero():
              adapter_dir.mkdir(parents=True, exist_ok=True)
          trainer.save_model(str(adapter_dir))  # Performs XLA rendezvous & saves on rank 0 safely
          if trainer.is_world_process_zero():
              tokenizer.save_pretrained(str(adapter_dir))
              write_json(stage_out_dir / f"{stage_name}_metrics.json", summary)
          ```
        - When `is_tpu=False`: execute the exact original `model.save_pretrained(...)`, `tokenizer.save_pretrained(...)`, and `write_json(...)` path so Unsloth/CUDA behavior is untouched.

---

### Task 2.3: Main CLI Entrypoint & Standalone CPU Export

Locate the main CLI script (containing `_run_training` and `build_parser`):

1. **Pass `is_tpu` and `is_cpu_smoke` to `run_stage`:**
    - Extract `is_tpu = bool(runtime_info.get("tpu_available", False))` and pass `is_tpu=is_tpu, is_cpu_smoke=args.cpu_smoke` to both `cpt` and `sft` `run_stage(...)` calls.
2. **Guard rank-0 logging/writes & export on TPU:**
    - Add a helper `_is_master_process(is_tpu: bool) -> bool` that checks `xm.is_master_ordinal(local=False)` when `is_tpu=True` (and returns `True` otherwise).
    - If `is_tpu=True` and `not args.no_export`: print a clear warning on master and skip `export_model_artifacts` during 4-process TPU execution (or force `--no-export` hint), because running single-rank CPU merge + `llama.cpp` GGUF quantization inside an active 4-chip PJRT gang risks PJRT heartbeat timeouts on the 3 idle chips.
    - Before exiting `_run_training` when `is_tpu=True`, call `xm.rendezvous("shard_train_done")` and write `metrics_summary.json` only on `is_master`.
3. **Ensure easy standalone CPU export after `--no-export` TPU training:**
    - Inspect `export.py` (where `export_model_artifacts` lives). If `export.py` does not already provide a CLI entrypoint to load the base model (`--model-id`) + trained PEFT LoRA adapter (`--adapter-dir`, e.g. `ml/outputs/qwen35-9b/sft/adapter`) on CPU in `bf16` and run `export_model_artifacts(...)` (merged HF + GGUF), add a clean CLI `main()` to `export.py` (or an `--export-from-adapter PATH` flag to the main CLI) so post-training merge + GGUF export can be run in a single CPU process on the TPU VM host.

---

### Task 2.4: Multi-Chip TPU Launcher (`ml/scripts/tpu_launch.py`)

Create `ml/scripts/tpu_launch.py` to launch training across all 4 chips of `v6e-4`:
1. **Pre-warm Hugging Face cache in the parent process BEFORE touching `torch_xla` / `xmp.spawn`:**
    - Parse `--config` and `--model-id` (without initializing `torch_xla` in the parent process — initializing PJRT before `xmp.spawn` breaks multiprocessing!).
    - If not `--dry-run`, call `huggingface_hub.snapshot_download(model_id)` once in the parent process so all 4 spawned workers read weights directly from local disk cache without 4-way file-lock contention.
2. **Spawn 4 XLA workers:**
    - Set `os.environ.setdefault("PJRT_DEVICE", "TPU")`.
    - Call `xmp.spawn(_mp_fn, args=(sys.argv[1:],))` invoking the main training CLI `main(argv)`.

---

### Task 2.5: Dedicated TPU v6e-4 Config (`ml/configs/train_qwen35_9b_tpu_v6e4.toml`)

Copy `ml/configs/train_qwen35_9b.toml` to `ml/configs/train_qwen35_9b_tpu_v6e4.toml` with only the TPU-specific adjustments:
- `backend = "transformers"`
- `precision = "bf16"`
- `load_in_4bit = false`
- `group_by_length = false`
- In both `[cpt]` and `[sft]`:
    - `per_device_train_batch_size = 1` *(keeps peak `fp32` 248k-vocab logits memory at ~25 GiB / 32 GiB HBM per chip at `max_seq_length = 4096`)*
    - `per_device_eval_batch_size = 1`
    - `gradient_accumulation_steps = 4` *(preserves exact global batch size = `1 * 4 chips * 4 = 16`, matching the A100 config)*
- In `[export]`:
    - `save_gguf = false` *(export is run separately on CPU after training completes)*

---

## 3. Agent Verification Checklist

After implementing all changes, execute the following checks locally:
1. Run the existing test suite (`pytest`) and confirm **all existing tests pass**.
2. Add unit tests covering:
    - `resolve_precision("bf16", cuda_available=False, bf16_supported=True, tpu_available=True) == "bf16"`
    - `resolve_precision("auto", cuda_available=False, bf16_supported=True, tpu_available=True) == "bf16"`
    - `resolve_precision("bf16", cuda_available=False, bf16_supported=False, tpu_available=False) == "fp32"` (non-regression)
    - `_PaddedCausalCollator(pad_token_id=0, fixed_length=512)` always returns tensors of shape `[B, 512]` and truncates inputs `> 512`, while `fixed_length=None` pads dynamically to batch max length.
3. Run `--dry-run` with the new config:
   ```bash
   python ml/scripts/<train_cli>.py --config ml/configs/train_qwen35_9b_tpu_v6e4.toml --stage all --dry-run
   ```
4. If a small model or CPU smoke test is supported locally, verify `--smoke-test --cpu-smoke --no-export` completes without errors.

---

## 4. Runbook Commands on the GCP `v6e-4` TPU VM

1. **Smoke test across all 4 TPU chips (~5 min incl. initial XLA compile):**
   ```bash
   python ml/scripts/tpu_launch.py \
     --config ml/configs/train_qwen35_9b_tpu_v6e4.toml \
     --stage all \
     --smoke-test \
     --no-export
   ```

2. **Full CPT -> SFT training across all 4 TPU chips:**
   ```bash
   python ml/scripts/tpu_launch.py \
     --config ml/configs/train_qwen35_9b_tpu_v6e4.toml \
     --stage all \
     --no-export
   ```

3. **Single-process CPU merge + GGUF export on the TPU VM host (uses ~180 vCPUs / ~700 GB RAM):**
   Run the standalone CPU export command against `ml/outputs/qwen35-9b/sft/adapter`.