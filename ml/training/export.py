"""Export trained Qwen3.5 LoRA adapter to merged BF16 safetensors and GGUF (Q4_K_M) for Ollama/LM Studio."""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
SRC_DIR = REPO_ROOT / "ml" / "src"
if str(SRC_DIR) not in sys.path:
    sys.path.insert(0, str(SRC_DIR))

from shard_train.config import load_train_config  # noqa: E402
from shard_train.metrics_eval import write_json  # noqa: E402


def _write_ollama_modelfile(export_dir: Path, gguf_filename: str) -> Path:
    template_path = REPO_ROOT / "ml" / "training" / "Modelfile.template"
    modelfile_path = export_dir / "Modelfile"
    text = template_path.read_text(encoding="utf-8").replace("__GGUF_FILE__", gguf_filename)
    modelfile_path.write_text(text, encoding="utf-8")
    return modelfile_path


def _find_gguf_file(directory: Path) -> Path | None:
    if not directory.is_dir():
        return None
    matches = sorted(directory.glob("*.gguf"), key=lambda p: p.stat().st_size, reverse=True)
    return matches[0] if matches else None


def _convert_merged_via_llama_cpp(
    merged_dir: Path,
    gguf_dir: Path,
    quant: str,
    llama_cpp_dir: Path | None,
) -> Path | None:
    """Fallback GGUF converter when Unsloth direct GGUF export hits VLM/Qwen3.5 caveats."""
    converter = (llama_cpp_dir / "convert_hf_to_gguf.py") if llama_cpp_dir else None
    if converter is None or not converter.is_file():
        print(
            "[warn] llama.cpp convert_hf_to_gguf.py not found; skipping automatic fallback GGUF conversion.\n"
            f"       To convert manually:\n"
            f"         python <llama.cpp>/convert_hf_to_gguf.py {merged_dir} --outfile {gguf_dir / 'model-f16.gguf'} --outtype f16\n"
            f"         <llama.cpp>/build/bin/llama-quantize {gguf_dir / 'model-f16.gguf'} {gguf_dir / f'model-{quant}.gguf'} {quant.upper()}"
        )
        return None

    gguf_dir.mkdir(parents=True, exist_ok=True)
    f16_path = gguf_dir / "shard-model-f16.gguf"
    quant_path = gguf_dir / f"shard-model-{quant.lower()}.gguf"

    subprocess.run(
        [sys.executable, str(converter), str(merged_dir), "--outfile", str(f16_path), "--outtype", "f16"],
        check=True,
    )
    quantizer = shutil.which("llama-quantize")
    if quantizer is None and llama_cpp_dir is not None:
        for candidate in (
            llama_cpp_dir / "build" / "bin" / "llama-quantize",
            llama_cpp_dir / "llama-quantize",
        ):
            if candidate.is_file():
                quantizer = str(candidate)
                break
    if quantizer is None:
        print(f"[warn] llama-quantize not found; kept unquantized GGUF at {f16_path}")
        return f16_path

    subprocess.run([quantizer, str(f16_path), str(quant_path), quant.upper()], check=True)
    return quant_path


def export_model_artifacts(
    *,
    model: Any,
    tokenizer: Any,
    backend: str,
    export_root: Path,
    save_lora: bool = True,
    save_merged: bool = True,
    save_gguf: bool = True,
    gguf_quant: str = "q4_k_m",
    llama_cpp_dir: Path | None = None,
) -> dict[str, Any]:
    """Export LoRA adapter, merged BF16 Hugging Face checkpoint, and GGUF (Q4_K_M)."""
    export_root.mkdir(parents=True, exist_ok=True)
    result: dict[str, Any] = {
        "export_root": str(export_root),
        "lora_dir": None,
        "merged_dir": None,
        "gguf_path": None,
        "modelfile_path": None,
        "errors": [],
    }

    if save_lora:
        lora_dir = export_root / "lora"
        lora_dir.mkdir(parents=True, exist_ok=True)
        model.save_pretrained(str(lora_dir))
        tokenizer.save_pretrained(str(lora_dir))
        result["lora_dir"] = str(lora_dir)
        print(f"[export] Saved LoRA adapter -> {lora_dir}")

    merged_dir = export_root / "merged_bf16"
    if save_merged:
        merged_dir.mkdir(parents=True, exist_ok=True)
        try:
            if backend == "unsloth" and hasattr(model, "save_pretrained_merged"):
                model.save_pretrained_merged(
                    str(merged_dir),
                    tokenizer,
                    save_method="merged_16bit",
                )
            else:
                merged_model = model.merge_and_unload() if hasattr(model, "merge_and_unload") else model
                merged_model.save_pretrained(str(merged_dir), safe_serialization=True)
                tokenizer.save_pretrained(str(merged_dir))
            if not (merged_dir / "config.json").is_file():
                raise RuntimeError(f"Merged checkpoint is missing config.json in {merged_dir}")
            result["merged_dir"] = str(merged_dir)
            print(f"[export] Saved merged BF16 model -> {merged_dir}")
        except Exception as exc:
            msg = f"Merged export failed: {type(exc).__name__}: {exc}"
            print(f"[warn] {msg}")
            result["errors"].append(msg)

    if save_gguf:
        gguf_dir = export_root / "gguf"
        gguf_dir.mkdir(parents=True, exist_ok=True)
        gguf_file: Path | None = None

        if backend == "unsloth" and hasattr(model, "save_pretrained_gguf"):
            try:
                model.save_pretrained_gguf(
                    str(gguf_dir),
                    tokenizer,
                    quantization_method=gguf_quant,
                )
                gguf_file = _find_gguf_file(gguf_dir)
                if gguf_file is None:
                    gguf_file = _find_gguf_file(Path(f"{gguf_dir}_gguf"))
                if gguf_file is None:
                    raise RuntimeError("Unsloth save_pretrained_gguf finished without producing a .gguf file")
                print(f"[export] Saved GGUF ({gguf_quant}) via Unsloth -> {gguf_file}")
            except Exception as exc:
                msg = f"Unsloth GGUF export failed ({type(exc).__name__}: {exc}); trying llama.cpp fallback."
                print(f"[warn] {msg}")
                result["errors"].append(msg)

        if gguf_file is None and (merged_dir / "config.json").is_file():
            try:
                gguf_file = _convert_merged_via_llama_cpp(merged_dir, gguf_dir, gguf_quant, llama_cpp_dir)
            except Exception as exc:
                msg = f"llama.cpp GGUF fallback failed: {type(exc).__name__}: {exc}"
                print(f"[warn] {msg}")
                result["errors"].append(msg)

        if gguf_file is not None:
            result["gguf_path"] = str(gguf_file)
            modelfile = _write_ollama_modelfile(gguf_file.parent, gguf_file.name)
            result["modelfile_path"] = str(modelfile)
            print(f"[export] Wrote Ollama Modelfile -> {modelfile}")

    write_json(export_root / "export_manifest.json", result)
    return result


def _load_and_export_standalone(args: argparse.Namespace) -> int:
    import torch
    from peft import PeftModel
    from transformers import AutoConfig, AutoModelForCausalLM, AutoTokenizer

    cfg = load_train_config(args.config)
    adapter_dir = args.adapter_dir.resolve()
    export_root = (args.output_dir or (adapter_dir.parent.parent / cfg.export.export_dir)).resolve()

    dtype = torch.bfloat16 if (torch.cuda.is_available() and torch.cuda.is_bf16_supported()) else torch.float16
    if not torch.cuda.is_available():
        dtype = torch.float32

    hf_cfg = AutoConfig.from_pretrained(cfg.model.model_id)
    is_vlm = hasattr(hf_cfg, "vision_config") and hf_cfg.vision_config is not None
    kwargs: dict[str, Any] = {"dtype": dtype}
    if torch.cuda.is_available():
        kwargs["device_map"] = "auto"

    if is_vlm:
        from transformers import AutoModelForImageTextToText

        base_model = AutoModelForImageTextToText.from_pretrained(cfg.model.model_id, **kwargs)
    else:
        base_model = AutoModelForCausalLM.from_pretrained(cfg.model.model_id, **kwargs)

    model = PeftModel.from_pretrained(base_model, str(adapter_dir))
    tokenizer = AutoTokenizer.from_pretrained(str(adapter_dir))

    export_model_artifacts(
        model=model,
        tokenizer=tokenizer,
        backend="transformers",
        export_root=export_root,
        save_lora=False,
        save_merged=True,
        save_gguf=not args.no_gguf,
        gguf_quant=args.gguf_quant or cfg.export.gguf_quant,
        llama_cpp_dir=args.llama_cpp_dir,
    )
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Слияние LoRA-адаптера Qwen3.5 в BF16 safetensors и экспорт в GGUF (Q4_K_M)."
    )
    parser.add_argument("--config", type=Path, required=True, help="Путь к train_qwen35_*.toml")
    parser.add_argument("--adapter-dir", type=Path, required=True, help="Каталог сохранённого LoRA-адаптера")
    parser.add_argument("--output-dir", type=Path, default=None, help="Куда сохранить merged/gguf артефакты")
    parser.add_argument("--gguf-quant", default=None, help="Квантизация GGUF (по умолчанию q4_k_m)")
    parser.add_argument("--no-gguf", action="store_true", help="Сохранить только merged BF16 без GGUF")
    parser.add_argument(
        "--llama-cpp-dir",
        type=Path,
        default=None,
        help="Путь к клону llama.cpp (для fallback-конвертации GGUF)",
    )
    return parser


if __name__ == "__main__":
    raise SystemExit(_load_and_export_standalone(build_parser().parse_args()))
