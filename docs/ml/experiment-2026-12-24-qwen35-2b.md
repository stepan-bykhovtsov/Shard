# Отчёт об эксперименте: `Qwen3.5-2B` на датасете Shard (2026-12-24)

> [Индекс ML](README.md) · [План расширения датасета (v2)](dataset-roadmap-v2.md) · [Руководство по запуску](../../ml/training/README.md)

Документ фиксирует все ключевые метрики, технические находки, результаты живой оценки в LM Studio и выводы после первого полного прогона дообучения **`Qwen/Qwen3.5-2B`** на датасете `shard-llm-dataset` (`v0.2`), включая A/B-проверку **`SFT-only` vs `CPT → SFT`**.

---

## 1. Инфраструктура и ограничения окружения

| Компонент | Фактическое состояние | Вывод |
|---|---|---|
| Локальный ноутбук | Intel Arc 130T (8 GB), 16 GB RAM, Python 3.14.7, нет NVIDIA GPU / `gcloud` | Локально только `--dry-run` / лёгкий CPU smoke-test; GPU-прогоны — в облаке |
| Google AI Pro / Colab | **200 CCU/мес** включено; к концу дня оставалось **`194.91 CCU`**, `L4` = **`2.73 CCU/ч`**, RAM `9/54 GB` | Лучшая площадка для обучения `2B` (`L4`) и `9B` (`A100`) без квот GCP |
| Google Cloud Compute | Проект `project-1bd31a29-536e-4826-bcb`, `full account` (неделя), **`$0 / $300`** использовано (кредит до **19 марта 2027**) | Автоформа квот Compute Engine возвращает `Not enough usage history to request quota increase` из-за `$0` истории использования; `$300` логично приберечь под **Cloud Run GPU** (личный API готовой `9B`) |
| Метод дообучения | **BF16 LoRA** (`load_in_4bit = false`, vision заморожен) | Для гибридной архитектуры `Qwen3.5` (`Gated DeltaNet`) Unsloth не рекомендует 4-bit QLoRA |

### Куда прицепилась LoRA (`Qwen/Qwen3.5-2B`, 24 слоя)
- **Full attention (`6` слоёв):** `q_proj`, `k_proj`, `v_proj`, `o_proj`
- **Gated DeltaNet (`18` слоёв, 3:1):** `in_proj_a`, `in_proj_b`, `in_proj_qkv`, `in_proj_z`, `out_proj`
- **MLP (`24` слоя):** `gate_proj`, `up_proj`, `down_proj`
- **Коллизий с vision-энкодером:** `0` (`lora_use_short_names = true`)
- **Обучаемые параметры:** `16,819,200` из `2,230,060,864` (**`0.7542%`**)

---

## 2. Срез датасета, на котором обучались (`--dry-run`)

Токенизатор: `Qwen/Qwen3.5-9B` (vocab `248,070`, `chat_template.jinja`, `enable_thinking = false`, `mask_empty_think = false`, `eos = <|im_end|>`, `pad = <|endoftext|>`).

| Сплит | Оставлено | Отброшено (`> 4096`) | Токенов всего | Supervised токенов | p50 / p95 / max | Шагов/эпоху (eff. batch 16) |
|---|---:|---:|---:|---:|---:|---:|
| `cpt_train` | 423 | 0 | 316,532 | 316,532 (100.0%) | 834 / 1015 / 1270 | 27 |
| `cpt_eval` | 47 | 0 | 37,586 | 37,586 (100.0%) | 863 / 1044 / 1075 | 24 |
| `sft_train` | 4,561 | 6 | 1,269,540 | 381,601 (30.1%) | 163 / 943 / 3479 | 286 |
| `sft_val` | 191 | 0 | 30,318 | 10,859 (35.8%) | 123 / 334 / 807 | 96 |
| `sft_test` | 71 | 0 | 15,232 | 8,001 (52.5%) | 165 / 515 / 591 | 36 |

- 6 отброшенных примеров (`> 4096`, все в `train`, тип `file_shard_explain`): `list.tests.shard` (4573), `map.tests.shard` (5924), `set.tests.shard` (4764), `expectations.shard` (8231), `booking-calendar/services.tests.shard` (4100), `ledger-accounting/services.tests.shard` (4543).
- Дисбаланс в исходном датасете: `en = 4,538` (94%) / `ru = 291` (6%); `diagnostic_explain = 6`, `warning_explain = 1`; `val` на ~81% состоит из `stl` (`155/191`, `0` диагностик), `test` — на ~45% из `guide` (`32/71`) и ~17% из `sys_test` (`12/71`).

---

## 3. Сводка всех запусков и метрик

| Прогон | GPU / точность | Шаги / эпохи | Время | `train_loss` | `val_loss` (`ppl`) | `test_loss` (`ppl`) |
|---|---|---:|---:|---:|---:|---:|
| Smoke-test (`16/8` прим., `max_seq=512`) | Tesla T4 / `fp16` | 3 | `55.14 с` | `2.6747` | `2.4276` (`11.3311`) | — |
| T4 CPT (прерван при переезде на L4) | Tesla T4 | 20/54 | ~`4:36` | — | `cpt_eval`: `1.455` (`~4.28`) | — |
| Smoke-test (`16/8` прим., `max_seq=512`) | NVIDIA L4 / `bf16` | 3 | `105.8 с` | `2.685` | `2.492 → 2.444 → 2.431` | — |
| **`qwen35-2b-sft`** (`SFT-only`) | NVIDIA L4 / `bf16` | 858 / 3.0 ep | **`2788.37 с` (`46.5 мин`)** | `0.6546` | **`1.0424`** (`2.836`) | **`1.4261`** (`4.1626`) |
| **`qwen35-2b-cpt-sft`** (`CPT → SFT`) | NVIDIA L4 / `bf16` | 54 + 858 | ~`36 мин` (`SFT` с `UNSLOTH_BLOCK_CUDAGRAPHS=0`) | `0.5402` на `ep 1.96` | **`1.0159`** (`2.762`) | **`1.4138`** |

### Итог A/B-сравнения (`--compare-ab`)
- **`Δ val_loss (CPT+SFT − SFT)`:** **`-0.02646`** (`1.0424 → 1.0159`, `ppl`: `2.836 → 2.762`)
- **`Δ test_loss (CPT+SFT − SFT)`:** **`-0.01236`** (`1.4261 → 1.4138`)
- **Вердикт:** **`CPT` стабильно помог на обеих выборках** (даже на 354K токенах) при небольших затратах времени (~5–6 мин). Для `Qwen3.5-9B` используем **`stage = "all"` (`CPT → SFT`)**.

### Экспорт и артефакты
- `qwen35-2b-sft`: `export.errors = []`, успешно сохранены LoRA-адаптер, `merged_bf16`, `Qwen3.5-2B.Q4_K_M.gguf` и `Modelfile` (фактический путь GGUF от Unsloth: `export/gguf_gguf/Qwen3.5-2B.Q4_K_M.gguf`).
- `qwen35-2b-cpt-sft`: обучался с `--no-export`, затем экспортирован в `GGUF (Q4_K_M)` через прямой `FastLanguageModel.from_pretrained(adapter_dir)` + `save_pretrained_gguf` и сохранён на Google Drive (`shard-qwen35-2b-cpt-sft`).
- В LM Studio обе модели работают со скоростью **`23–42 tok/s`** (со speculative decoding `40–63% draft tokens accepted`) и чисто останавливаются по **`Stop reason: EOS Token Found`** без зацикливания `<think>`.

---

## 4. Результаты живой проверки (Colab + LM Studio)

| # | Модель | Тип теста / промпт | Оценка | Наблюдения |
|---|---|---|---|---|
| 1 | `sft` (Colab) | `fun main` с `Console` capability (RU) | ✅ Хорошо | Чистый код (`fun main(System sys)`, `use sys.console`, `Console.writeLine`), стоп по `<|im_end|>`; пропустила `import stl/system`. |
| 2 | `sft` (LM Studio) | «Что такое Shard?» (RU, без спец. формата) | ❌ Галлюцинация | Смешала реальные факты (`C#`, `.NET 10`, `*.tests.shard`) с JavaScript (`main.js`, `.reports.shard`, `*.compiler.shard`). Причина: 1 косвенный пример в `train` и нет прямых обзорных Q&A. |
| 3 | `sft` (LM Studio) | `Why do we use data type for User?` | **9/10** | Верно про неизменяемые `val`-поля и авто-синтез `Eq`, `Hash`, `Display` (лишний `Encode`). |
| 4 | `sft` (LM Studio) | `What does use sys.clock line do?` | **8.5/10** | Верно про активацию capability и `Clocked:Random()`; прихватила соседнюю строку про `Console`. |
| 5 | `sft` (LM Studio) | `How do I pass Logger to quick_sort_bench?` | ❌ Стиль / цикл | Знания есть (выдала `use log`, `Memory:Logger()`, `with mut TestRunner, Clock`), но вместо короткого ответа свалилась в дамп `fun main(...)` и зациклилась (`items2..items13`). |
| 6 | `sft` (LM Studio) | Может ли `... with Logger` использовать `Logger`? (RU) | **10/10** | Верно ответила «Да» и сослалась на `with Logger`. |
| 7 | `sft` (LM Studio) | Может ли функция без `with` использовать `Logger`? (RU) | **⚠️ Частично** | Верно ответила «Нет», но объяснила неверно (сослалась на `mut List<int>` вместо отсутствия `with Logger` в сигнатуре). |
| 8 | `sft` (`test.jsonl`) | `clock.shard` (`file_shard_explain`) | **8/10** | Поняла идею stateless capability для детерминированных тестов без `mut Clock` (чуть додумала про `monotonic`). |
| 9 | `sft` (`test.jsonl`) | `main` (`shard_explain`) | **8/10** | Верно выделила `main(System sys)` и `use sys.console`, но пропустила `Pair::{...}` и неточно описала видимость `Console` в `add`/`mul`. |
| 10 | `sft` (`test.jsonl`) | `main` (`code_to_description`) | **10/10** | Идеальное краткое описание (`Pair`, `add`, `mul`, `Console`). |
| 11 | `sft` (`test.jsonl`) | Затенение `render<T>` vs `render(string)` (`guide_qa`, RU) | **9/10** | **Верно ответила `"generic"`** на невиденом вопросе! Формулировка неточная и без упоминания warning компилятора. |
| 12 | `sft` (fresh) | `divide(int a, int b) -> int or string` | **10/10** | Безупречный Shard v0.2 за `0.19 с` (`42.6 tok/s`). |
| 13 | `sft` (fresh) | `logStep(string msg)` с `with Logger` | **8.5/10** | Правильные `with Logger` и `Logger.log`, но лишний `mut` перед `fun` и интерполяция `"{msg}"` вместо `msg`. |
| 14 | `sft` (zero-shot) | `quickSort<T>(mut List<T> items) with Ord<T>` | **⚠️ Впечатляюще, но с багами** | Проверено: `quickSort`/`quick_sort` **отсутствовал** во всём датасете и репозитории! Идиоматичная сигнатура (`mut List<T>`, `with Ord<T>`, `mut val List<T> left = List::empty<T>()`), но 3 бага: `for (i = 0; ...)` без `var int`, `pivot` попадает в `right` (бесконечная рекурсия), после рекурсии не переписала `left`/`right` обратно в `items`. |
| 15 | `cpt+sft` (fresh) | `announce_time()` (RU, `interface Logger { mut fun Log(...) }`) | **⚠️ Почти** | За `0.19 с` сама вспомнила `Logger.Log(...)` (с сохранением регистра), `Clock.now()` и интерполяцию `"[{Clock.now()}] ..."`, но **забыла `with mut Logger, Clock` в сигнатуре**. |

---

## 5. Найденные технические грабли и фиксы (ветка `feature/training-pipeline`)

1. **`2e1c1b8`** — первичный пайплайн BF16 LoRA (`ml/configs/train_qwen35_{2b,9b}.toml`, `ml/src/shard_train/`, `ml/training/`, `ml/tests/test_train_*.py`).
2. **`a406267`** — PowerShell 5.1 `Compress-Archive` писал `\` в ZIP, из-за чего Linux в Colab создавал плоские имена файлов вместо папок (`requirements-gpu.txt not found`). Исправлено переходом на Python `zipfile` (`as_posix()`, без `__pycache__/*.pyc`) и нормализацией путей при распаковке в ноутбуке.
3. **`60a42a7`** — Unsloth для `Qwen3.5` возвращает мультимодальный `Qwen3VLProcessor` (без `.encode`), а PyTorch на T4 (`sm_75`) эмулирует `bf16` и вводит в заблуждение проверку `is_bf16_supported()`. Исправлено: `unwrap_text_tokenizer()`, требование `get_device_capability(0)[0] >= 8` для нативного `bf16`, синхронизация `precision` с доминирующим `dtype` не-LoRA весов (кроме 4-bit).
4. **`1422f34`** — обновлённый `ml/training/colab_smoke_2b.ipynb` (диагностика GPU, опциональный `INSTALL_FAST_KERNELS`, флаги `USE_WANDB` / `FORCE_FP32` / `REDUCE_BATCH_FOR_LOW_VRAM`, защита `--compare-ab`, fallback инференса по адаптеру, чистая упаковка результатов + Drive).
5. **`bb1b910`** — добавлено игнорирование `models_trained` в `.gitignore`.

### Открытые мелкие техзадачи (перенести в следующий шаг перед `9B`)
- **Unsloth `UNSLOTH_BLOCK_CUDAGRAPHS=0`:** на L4 с `group_by_length=true` попытка записи/сброса CUDA graphs только теряет время и память; при запуске `CPT → SFT` эта переменная ускорила SFT с `46.5 мин` до `~36 мин` (**~1.3×**). Добавить по умолчанию в `train.py` / ноутбук `9B`.
- **Путь `export/gguf_gguf/`:** Unsloth дописывает суффикс `_gguf` к имени переданной директории — учитывать в ячейках сохранения на Google Drive в ноутбуках `2B` и `9B`.
- **Standalone `export.py`:** сейчас при вызове отдельным процессом использует `PeftModel` + `llama.cpp` fallback, а не Unsloth `save_pretrained_gguf` (в Colab проще и быстрее экспортировать через `FastLanguageModel.from_pretrained(adapter_dir)`).
- **Предупреждения, которые можно игнорировать:** `gcsfs requires fsspec>=2026.6.0` (Colab), `causal_conv1d is not installed` (на L4/A100 можно опционально поставить для ускорения `Gated DeltaNet`), `HF_TOKEN`, `oneDNN`, `W&B credentials not found`.
- **На T4 (если когда-нибудь снова запускать):** `Qwen3.5` в `fp16` нестабилен на длинных прогонах; Unsloth на T4 переводит веса в `fp32` (~9 GB VRAM, ~10 s/it на CPT, ~1–1.5 ч на SFT). На практике на Google AI Pro всегда лучше брать **`L4`** (`2B`) и **`A100`** (`9B`).
