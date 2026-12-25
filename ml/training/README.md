# Обучение `Qwen3.5-2B` и `Qwen3.5-9B` на датасете Shard

Пошаговое руководство по запуску **BF16 LoRA** (рекомендуемый вариант вместо 4-bit QLoRA для гибридной архитектуры `Qwen3.5` с `Gated DeltaNet`).

> **Почему BF16 LoRA, а не 4-bit QLoRA?**
> У `Qwen3.5` гибридные слои (классический attention + линейный attention `Gated DeltaNet` + замороженный vision-энкодер). Unsloth официально рекомендует не сжимать `Qwen3.5` в 4 бита из-за более сильных потерь качества при квантизации. Наш датасет компактный (~1.35M токенов SFT + ~354K CPT), поэтому полный BF16 LoRA на `A100 40GB` работает быстро и надёжно.

---

## Что внутри

| Файл | Назначение |
|---|---|
| `ml/configs/train_qwen35_2b.toml` | Конфиг для `Qwen/Qwen3.5-2B` (Colab T4/L4, GCP L4/A100, локальный `--dry-run`) |
| `ml/configs/train_qwen35_9b.toml` | Конфиг для `Qwen/Qwen3.5-9B` (GCP `a2-highgpu-1g`, A100 40GB/80GB) |
| `ml/src/shard_train/` | Ядро пайплайна (конфиг, токенизация, маскирование ответов, выбор LoRA-слоёв без vision, Trainer, A/B-сравнение) |
| `ml/training/train.py` | Единая точка входа для `--dry-run`, `--smoke-test`, `sft`, `cpt`, `all` и `--compare-ab` |
| `ml/training/export.py` | Сохранение LoRA-адаптера, слияние в `merged_bf16` и экспорт в `GGUF (Q4_K_M)` (с fallback на `llama.cpp`) |
| `ml/training/colab_smoke_2b.ipynb` | Готовый ноутбук для тест-рана `2B` в Google Colab |
| `ml/training/gcp_setup.sh` | Скрипт подготовки Linux CUDA VM в Google Cloud |
| `ml/training/gcp_launch.ps1` | Помощник для PowerShell 5.1 (сборка архива, `gcloud`-команды, удаление VM) |
| `ml/training/Modelfile.template` | Шаблон для запуска готового `.gguf` в Ollama |

### Что автоматически делает пайплайн
- Берёт уже собранные файлы из `ml/data/splits/{train,val,test}.jsonl` и `ml/data/cpt/cpt_chunks.jsonl`.
- **Отфильтровывает примеры длиннее `4096` токенов** (6 длинных `file_shard_explain` в `train`) без обрезки кода и пишет их в `dry_run_report.json`.
- **Считает loss только на ответе ассистента** (`labels = -100` для `system` и `user`). По умолчанию (`mask_empty_think = false`) оставляет в ответе пустой блок `<think>\n\n</think>\n\n`, чтобы модель корректно работала и при `enable_thinking=False`, и при стандартных настройках Ollama / LM Studio.
- **Подключает LoRA и к `Gated DeltaNet`-слоям** (`in_proj_qkv`, `in_proj_z`, `in_proj_a`, `in_proj_b`, `out_proj`), а не только к `q_proj/k_proj/v_proj/o_proj`.
- **Гарантированно замораживает vision-энкодер** (используем только текстовую часть).
- **Не склеивает разные примеры** в одну последовательность (вместо рискованного packing используется `group_by_length = true`), чтобы рекуррентное состояние `Gated DeltaNet` не протекало между примерами.
- Автоматически выбирает `bf16` (A100/L4), `fp16` (Colab T4) или `fp32` (CPU).

---

## Шаг 1. Локальная проверка (без NVIDIA GPU)

На компьютере без видеокарты NVIDIA (`Intel Arc` / CPU) можно мгновенно проверить датасет, токенизацию, маскирование и фильтрацию `> 4096`:

```powershell
# Обновить датасет (если менялись исходники)
.\ml\build_dataset.ps1

# Офлайн dry-run для 2B и 9B (использует кэш токенизатора в ml/data/cache/tokenizer/)
.\ml\.venv\Scripts\python.exe ml\training\train.py --config ml\configs\train_qwen35_2b.toml --dry-run
.\ml\.venv\Scripts\python.exe ml\training\train.py --config ml\configs\train_qwen35_9b.toml --dry-run
```

Если хотите сделать **локальный микро smoke-test на CPU** (16 примеров, 3 шага, проверка кода без CUDA), понадобится отдельный Python 3.12 venv с `torch` (CPU), `transformers>=5`, `peft`, `accelerate`:

```powershell
uv venv ml\.venv-cpu-smoke --python 3.12
uv pip install --python ml\.venv-cpu-smoke\Scripts\python.exe torch transformers>=5 peft accelerate safetensors jinja2
ml\.venv-cpu-smoke\Scripts\python.exe ml\training\train.py --config ml\configs\train_qwen35_2b.toml --smoke-test --cpu-smoke --no-export
```

> Внимание: на CPU даже 3 шага `Qwen3.5-2B` требуют ~8–10 GB RAM и занимают несколько минут — это только проверка, что код не падает. Основной тест-ран `2B` лучше запускать в Google Colab.

---

## Шаг 2. Тест-ран `Qwen3.5-2B` в Google Colab

1. Соберите компактный архив с кодом и датасетом (~1.1 MB):
   ```powershell
   powershell -ExecutionPolicy Bypass -File ml\training\gcp_launch.ps1 -Action bundle
   ```
   *(Если политика PowerShell разрешает локальные скрипты, можно просто `.\ml\training\gcp_launch.ps1 ...`.)*
2. Откройте [Google Colab](https://colab.research.google.com/) → **File → Upload notebook** → выберите `ml/training/colab_smoke_2b.ipynb`.
3. Выберите **T4 GPU** (бесплатно) или **L4** (быстрее, `bf16`).
4. Выполняйте ячейки по порядку: загрузка `ml/training/shard_dataset.zip` → установка пакетов → `--dry-run` → `--smoke-test` → полный прогон `sft` (и при желании A/B тест `all`).

---

## Шаг 3. Обучение `Qwen3.5-9B` на Google Cloud Compute (A100)

### 3.1. Квота и подготовка
- Установите `gcloud` CLI и выполните `gcloud auth login`.
- Убедитесь, что в проекте есть квота на **1x NVIDIA A100 40GB** (`a2-highgpu-1g`) в выбранной зоне (например `us-central1-a`).

### 3.2. Создание VM и загрузка данных
Сначала команды только печатаются; добавьте `-Execute`, когда проверите параметры:

```powershell
# 1. Собрать архив (если ещё не собрали)
.\ml\training\gcp_launch.ps1 -Action bundle

# 2. Создать VM с 1x A100 40GB и SSD 150 GB
.\ml\training\gcp_launch.ps1 -Action create -Preset a100 -ProjectId <YOUR_PROJECT> -Zone us-central1-a -Execute

# 3. Загрузить архив, распаковать и выполнить gcp_setup.sh
.\ml\training\gcp_launch.ps1 -Action upload -ProjectId <YOUR_PROJECT> -Zone us-central1-a -Execute
```

### 3.3. A/B-проверка: нужен ли CPT на 354K токенов?
354K токенов — это немного для классического CPT, поэтому вместо догадок делаем честный A/B-эксперимент прямо на одной VM (этап CPT займёт всего несколько минут):

```bash
cd ~/shard
source .venv-train/bin/activate

# Опционально: логирование в Weights & Biases (если нужно видеть графики в браузере)
# export WANDB_API_KEY="ваш_ключ"

# Прогон A: только SFT
python ml/training/train.py \
  --config ml/configs/train_qwen35_9b.toml \
  --stage sft \
  --output-dir ml/outputs/qwen35-9b-sft

# Прогон B: CPT -> SFT (сравнение можно запустить с --no-export, чтобы не терять время на GGUF дважды)
python ml/training/train.py \
  --config ml/configs/train_qwen35_9b.toml \
  --stage all \
  --output-dir ml/outputs/qwen35-9b-cpt-sft \
  --no-export

# Сравнение по val_loss и test_loss
python ml/training/train.py --compare-ab \
  ml/outputs/qwen35-9b-sft/metrics_summary.json \
  ml/outputs/qwen35-9b-cpt-sft/metrics_summary.json
```

Если вариант B (`CPT -> SFT`) выиграет заметно по `val_loss`, экспортируйте его адаптер в merged + GGUF:

```bash
python ml/training/export.py \
  --config ml/configs/train_qwen35_9b.toml \
  --adapter-dir ml/outputs/qwen35-9b-cpt-sft/sft/adapter \
  --llama-cpp-dir ~/llama.cpp
```

> Если Unsloth `save_pretrained_gguf` споткнётся о VLM-структуру `Qwen3.5`, `export.py` автоматически переключится на `llama.cpp` (`INSTALL_LLAMA_CPP=1 bash ml/training/gcp_setup.sh` заранее соберёт `llama-quantize`).

### 3.4. Графики обучения (TensorBoard и W&B)
- **TensorBoard** работает локально без регистрации:
  ```bash
  tensorboard --logdir ~/shard/ml/outputs/qwen35-9b-sft/tb --port 6006
  ```
- **W&B** включается автоматически, если задать `WANDB_API_KEY`. Без ключа пайплайн не зависает на запросе логина, а просто пишет предупреждение и продолжает логировать в TensorBoard. Для офлайн-логов: `--wandb-mode offline`.

### 3.5. Скачивание результатов и **удаление VM**
```powershell
.\ml\training\gcp_launch.ps1 -Action download -ProjectId <YOUR_PROJECT> -Zone us-central1-a -RemoteOutputDir ml/outputs/qwen35-9b-sft -Execute

# ОБЯЗАТЕЛЬНО удалите VM после скачивания, чтобы остановить оплату GPU!
.\ml\training\gcp_launch.ps1 -Action delete -ProjectId <YOUR_PROJECT> -Zone us-central1-a -Execute
```

---

## Шаг 4. Запуск модели локально (Ollama / LM Studio)

После скачивания каталога `export/gguf/`:

```powershell
# Ollama
cd ml\outputs\gcp-download\qwen35-9b-sft\export\gguf
ollama create shard-qwen35 -f Modelfile
ollama run shard-qwen35
```

Для **LM Studio** просто откройте файл `*.gguf` (`Q4_K_M`, ~5.5 GB для `9B`, помещается в 16 GB RAM).

---

## Полезные замечания по качеству датасета и результаты `2B`
- Подробные результаты первого эксперимента `Qwen3.5-2B` (`SFT-only`: `val_loss = 1.0424`, `test_loss = 1.4261`; `CPT → SFT`: `val_loss = 1.0159`, `test_loss = 1.4138`, **CPT помог**) сохранены в [docs/ml/experiment-2026-12-24-qwen35-2b.md](../../docs/ml/experiment-2026-12-24-qwen35-2b.md).
- План того, что добавить в датасет и пайплайн перед **`Qwen3.5-9B`**, лежит в [docs/ml/dataset-roadmap-v2.md](../../docs/ml/dataset-roadmap-v2.md).
- Практические мелочи с живого Colab `L4`:
  - `UNSLOTH_BLOCK_CUDAGRAPHS=0` ускорил `SFT` с `46.5` до `~36` мин (убирает неудачную запись/сброс CUDA-графов под `group_by_length=true`).
  - Unsloth сохраняет `.gguf` и `Modelfile` в папку **`export/gguf_gguf/`** (добавляет суффикс `_gguf`).
  - Для быстрого экспорта из уже сохранённого адаптера в Colab используйте `FastLanguageModel.from_pretrained(adapter_dir)` + `save_pretrained_gguf(...)` (standalone `export.py` использует fallback на `llama.cpp`).
- В текущем `val.jsonl` (191 пример) и `test.jsonl` (71 пример) почти нет `diagnostic_explain` и `warning_explain` (в `train` всего 6 и 1 пример). Следующий логичный шаг — добрать контрастные `diagnostic_explain` / `valid vs invalid`, короткие RU/EN How-To Q&A и авто-eval через `Shard.Cli`.
