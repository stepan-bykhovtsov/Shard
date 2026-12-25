#!/usr/bin/env bash
# Первичная настройка NVIDIA VM на Google Cloud Compute (Ubuntu/Debian) для обучения Qwen3.5.
# Использование:
#   bash ml/training/gcp_setup.sh
# Опции окружения:
#   INSTALL_FLA=1         — попробовать установить flash-linear-attention (ускорение Gated DeltaNet)
#   INSTALL_LLAMA_CPP=1   — собрать llama.cpp в ~/llama.cpp для fallback-экспорта GGUF
#   CUDA_INDEX_URL=...    — переопределить PyTorch wheel index (по умолчанию cu124)

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VENV_DIR="${REPO_ROOT}/.venv-train"
CUDA_INDEX_URL="${CUDA_INDEX_URL:-https://download.pytorch.org/whl/cu124}"

echo "=== 1. Проверка NVIDIA GPU ==="
nvidia-smi --query-gpu=name,memory.total,driver_version --format=csv

echo "=== 2. Установка системных пакетов и uv ==="
if command -v apt-get >/dev/null 2>&1; then
  sudo apt-get update -y
  sudo apt-get install -y --no-install-recommends git curl build-essential cmake
fi
if ! command -v uv >/dev/null 2>&1; then
  curl -LsSf https://astral.sh/uv/install.sh | sh
  export PATH="${HOME}/.local/bin:${PATH}"
fi

echo "=== 3. Создание Python 3.12 venv в ${VENV_DIR} ==="
uv venv "${VENV_DIR}" --python 3.12
# shellcheck source=/dev/null
source "${VENV_DIR}/bin/activate"

echo "=== 4. Установка PyTorch CUDA и GPU-зависимостей ==="
uv pip install torch --index-url "${CUDA_INDEX_URL}"
uv pip install -r "${REPO_ROOT}/ml/training/requirements-gpu.txt"

if [[ "${INSTALL_FLA:-0}" == "1" ]]; then
  echo "=== 5. Опционально: flash-linear-attention ==="
  uv pip install flash-linear-attention causal-conv1d --no-build-isolation || \
    echo "[warn] Не удалось собрать flash-linear-attention/causal-conv1d — обучение всё равно пойдёт через Unsloth/PyTorch."
fi

if [[ "${INSTALL_LLAMA_CPP:-0}" == "1" ]]; then
  echo "=== 6. Опционально: сборка llama.cpp для fallback GGUF ==="
  if [[ ! -d "${HOME}/llama.cpp" ]]; then
    git clone --depth 1 https://github.com/ggml-org/llama.cpp.git "${HOME}/llama.cpp"
  fi
  cmake -S "${HOME}/llama.cpp" -B "${HOME}/llama.cpp/build" -DGGML_CUDA=OFF
  cmake --build "${HOME}/llama.cpp/build" --target llama-quantize -j"$(nproc)"
  uv pip install -r "${HOME}/llama.cpp/requirements/requirements-convert_hf_to_gguf.txt" || true
fi

echo "=== 7. Проверка датасета через --dry-run ==="
python "${REPO_ROOT}/ml/training/train.py" --config "${REPO_ROOT}/ml/configs/train_qwen35_9b.toml" --dry-run

echo ""
echo "Готово! Активируйте окружение: source ${VENV_DIR}/bin/activate"
echo "Запуск A/B-прогона (SFT-only и CPT->SFT):"
echo "  python ml/training/train.py --config ml/configs/train_qwen35_9b.toml --stage sft --output-dir ml/outputs/qwen35-9b-sft"
echo "  python ml/training/train.py --config ml/configs/train_qwen35_9b.toml --stage all --output-dir ml/outputs/qwen35-9b-cpt-sft"
echo "  python ml/training/train.py --compare-ab ml/outputs/qwen35-9b-sft/metrics_summary.json ml/outputs/qwen35-9b-cpt-sft/metrics_summary.json"
