# `ml/` — пайплайн сборки обучающих датасетов для Shard

Модульный, воспроизводимый проект без сторонних runtime-зависимостей (только стандартная библиотека Python 3.11+) для подготовки данных под дообучение **`Qwen-3.5-Flash-9B`** (и других совместимых LLM с chat-шаблоном `messages`) на языке **Shard**.

## Быстрый старт («одна кнопочка»)

Из корня репозитория (Windows PowerShell 5.1):

```powershell
# Полная сборка датасета + отчёт + manifest (в ml/data/)
# Если создан ml/.venv, скрипт автоматически использует его (с точным токенизатором Qwen/Qwen3.5-9B).
.\ml\build_dataset.ps1

# Прогнать unit/интеграционные тесты и сразу пересобрать датасет
.\ml\build_dataset.ps1 -RunTests

# Принудительно использовать реальный токенизатор HF или быструю эвристику
.\ml\build_dataset.ps1 -Tokenizer hf
.\ml\build_dataset.ps1 -Tokenizer heuristic

# Только аудит качества разметки (без перезаписи сплитов)
.\ml\build_dataset.ps1 -Mode audit

# Быстрая сводка и gap-анализ без записи файлов
.\ml\build_dataset.ps1 -Mode stats

# Срез строго по одной версии sys_tests (например, v0.2)
.\ml\build_dataset.ps1 -Versions v0.2
```

### Установка реального токенизатора (`Qwen/Qwen3.5-9B`)

Ядро `shard-ml` работает без сторонних пакетов (эвристический подсчёт токенов). Для **точного** подсчёта токенов через `tokenizer.json` и `chat_template.jinja` модели `Qwen/Qwen3.5-9B` (без установки PyTorch и скачивания весов модели):

```powershell
uv venv ml/.venv --python 3.14
uv pip install --python ml/.venv/Scripts/python.exe tokenizers huggingface-hub jinja2
```

После первого запуска файлы токенизатора кэшируются локально в `ml/data/cache/tokenizer/` (в `.gitignore`), и повторные сборки работают полностью офлайн. Для строгого офлайна можно указать путь в `tokenizer.local_dir` в [configs/dataset.toml](configs/dataset.toml).

Эквивалент напрямую через Python (кроссплатформенно):

```powershell
python ml/build_dataset.py build
python ml/build_dataset.py audit
python ml/build_dataset.py stats --versions v0.2
```

После запуска откройте:
- [`data/reports/dataset_report.md`](data/reports/dataset_report.md) — сводка, gap-анализ («натуральные vs целевой бюджет»), распределения, дубликаты, замечания по качеству и приоритетный бэклог неразмеченных `.shard`-файлов.
- [`data/reports/dataset_manifest.json`](data/reports/dataset_manifest.json) — SHA-256 контрольные суммы всех артефактов, хеш конфига и текущий `git` commit/branch.

## Структура проекта

Структура следует правилу репозитория (`≤ 10` файлов в каждой папке) и принятому в ML-инженерии разделению «сырьё → парсинг → обработка → экспорт → отчёты»:

```text
ml/
├── README.md                          # Документация проекта и контракты данных
├── pyproject.toml                     # Метаданные пакета shard-ml (Python >= 3.11, deps=[])
├── build_dataset.py                   # Кроссплатформенная CLI точка входа
├── build_dataset.ps1                  # Однокликовый запуск для Windows PowerShell 5.1
├── configs/
│   └── dataset.toml                   # Декларативный конфиг источников, дедупа, сплитов и бюджета
├── src/shard_ml/
│   ├── __init__.py                    # Публичный API пакета
│   ├── config.py                      # Загрузка и валидация dataset.toml (tomllib)
│   ├── models.py                      # Типизированные frozen dataclasses
│   ├── tokenization.py                # Точный токенизатор HF (`tokenizers` + Jinja2) и эвристический fallback
│   ├── pipeline.py                    # End-to-end оркестратор пайплайна
│   ├── cli.py                         # Argparse CLI (build / audit / stats)
│   ├── parsers/
│   │   ├── guide_parser.py            # Markdown-пособия -> секции, <details> Q&A, CPT-чанки
│   │   ├── shard_annotations.py       # Парсер `// # ...` тегов и границ объявлений Shard
│   │   ├── sys_tests_loader.py        # Загрузка sys_tests/ и sidecar-файлов (test.json, errors.txt, panic.txt)
│   │   └── corpus_loader.py           # Загрузка examples/ и Shard.Cli/stl/ -> CPT-чанки + индекс файлов
│   ├── processing/
│   │   ├── prompt_templates.py        # Детерминированные RU/EN шаблоны + outcome-aware роутинг
│   │   ├── dedup.py                   # Точная (SHA-256) и нечёткая (word k-shingle Jaccard) дедупликация
│   │   ├── splitting.py               # Стратифицированный grouped split без утечек между train/val/test
│   │   └── quality.py                 # Аудит качества разметки и приоритетный бэклог
│   └── exporters/
│       ├── jsonl_exporter.py          # Детерминированный экспорт raw / CPT / SFT / splits JSONL
│       ├── manifest.py                # Провенанс и SHA-256 манифест датасета
│       └── report_writer.py           # Метрики, gap-анализ и Markdown-отчёт
├── tests/                             # Unit- и интеграционные тесты (unittest)
└── data/                              # Сгенерированные артефакты (игнорируются в .gitignore)
```

## Форматы выходных данных

| Файл | Назначение | Формат строки |
|---|---|---|
| `ml/data/raw/*.jsonl` | Необработанные извлечённые записи (секции пособий, проекты `sys_tests`, индекс `corpus_files.jsonl` для `examples/` и `Shard.Cli/stl/`, символы, файловые аннотации) | Полный dataclass dict |
| `ml/data/cpt/cpt_chunks.jsonl` | Чанки для Continued Pre-Training / дообучения на корпусе языка | `{"text": "# Source: ...\n...", ...}` |
| `ml/data/sft/sft_all.jsonl` | Все уникальные SFT-примеры с метаданными и назначенным `split` | `{"id", "task_type", "messages", "metadata", "split", ...}` |
| `ml/data/sft/sft_dropped_dups.jsonl` | Отброшенные точные и почти точные дубликаты для прозрачной ревизии | Аналогично `sft_all.jsonl` |
| `ml/data/splits/{train,val,test}.jsonl` | Готовые тренировочные файлы (OpenAI / HuggingFace TRL / Unsloth / LLaMA-Factory) | `{"messages": [{"role": "system"}, {"role": "user"}, {"role": "assistant"}]}` |
| `ml/data/splits/split_index.json` | Детерминированная карта `source_group -> split` | JSON dict |
| `ml/data/reports/dataset_report.md` | Читаемый отчёт с gap-анализом и бэклогом разметки | Markdown |
| `ml/data/reports/metrics.json` | Машиночитаемые метрики для сравнения запусков | JSON |
| `ml/data/reports/quality_issues.jsonl` | Все замечания по качеству разметки | JSONL |
| `ml/data/reports/duplicates.jsonl` | Все найденные пары точных и похожих дубликатов | JSONL |
| `ml/data/reports/dataset_manifest.json` | Контрольные суммы, git commit/branch, Python, хеш конфига | JSON |

## Правила разметки (`sys_tests/`)

Пайплайн реализует контракт из [`docs/ml/README.md`](../docs/ml/README.md):
- `# Description` / `#Description` — описание контракта, параметров, возвращаемого типа и ошибок.
- `# Shard` / `# Shard analysis` / `# Shard-explanation` / `# Shard explanation` (любой тег со словом `shard` без `file`) — идиоматичный разбор особенностей Shard (`use`, `uses`, `with`, `data`, `T or E`, `panic`).
- `# File shard analysis` / `# File shard-analysis` (тег содержит и `file`, и `shard`) — разбор всего файла.

Поддерживаются вложенные объявления внутри `library`, `library interface`, `interface` и `Impl:Interface` (например, `fun escapeString` внутри `library StringManip`), expression-body функции (`= ...`), строковая интерполяция `"{x}"` и wildcard-импорты `import stl/*`.

## Безопасность данных и ключевые ML-техники

1. **Защита от утечки меток (label leakage):** комментарии `// # Description` и `// # Shard ...` полностью вырезаются из `code_clean` перед подстановкой в промпты и эталонные ответы.
2. **Outcome-aware роутинг (`expect`):** код из проектов с `compile_fail` никогда не попадает в задачу `description_to_code` (иначе модель учится генерировать некомпилируемый код), а направляется в `diagnostic_explain` с текстом ошибки. Проекты `panic` идут в `code_to_description`/`shard_explain`, предупреждения `W_COMPILE` — в `warning_explain`.
3. **Разделение CPT и SFT:** чистая документация собирается отдельно в `cpt_chunks.jsonl` (без разрыва code fences) для доменного дообучения и отдельно в диалоговые пары SFT (`guide_explain`, `guide_idiom`, `guide_qa` из `<details>`).
4. **Двухуровневая дедупликация:** точная (SHA-256) + нечёткая (word `k`-shingles + Jaccard). Почти дубликаты в `[0.70, 0.95)` попадают в отчёт, а `≥ 0.95` отбрасываются в `sft_dropped_dups.jsonl`.
5. **Групповой стратифицированный split без утечек:** все примеры из одного `sys_tests`-проекта или одной главы пособия атомарно попадают в один и тот же split (`train`, `val` или `test`).
6. **Языковое соответствие (RU/EN):** промпты не переводят эталонные ответы — для русских пособий выбираются русские шаблоны, для английских аннотаций в `sys_tests` — английские.
7. **Детерминизм:** фиксированный `seed`, отсортированные ключи JSON, LF-переводы строк и хеш-выбор шаблонов гарантируют побайтово идентичные JSONL между повторными запусками на одном состоянии репозитория.
8. **Честный gap-анализ и точные токены:** секция `[targets]` в `configs/dataset.toml` — стартовые эвристики для планирования баланса натуральных и синтетических данных. При наличии `ml/.venv` (`tokenizers` + `huggingface-hub` + `jinja2`) подсчёт токенов ведётся **точно** по `tokenizer.json` и `chat_template.jinja` модели `Qwen/Qwen3.5-9B` (включая `<|im_start|>`, `<|im_end|>`, `<think>...</think>`), с перцентилями `p50`/`p95`/`max` и контролем превышения `max_seq_length` в [dataset_report.md](data/reports/dataset_report.md) и `metrics.json`. Без опциональных зависимостей в режиме `auto` выполняется прозрачный fallback на `chars / approx_chars_per_token`.

## Запуск тестов

```powershell
$env:PYTHONPATH = "ml/src"; python -m unittest discover -s ml/tests -v; Remove-Item Env:PYTHONPATH -ErrorAction SilentlyContinue
```

## Как добавлять новые источники данных

- Источники `examples/` и `Shard.Cli/stl/` уже подключены и настраиваются через секции `[examples]` и `[stl]` в [configs/dataset.toml](configs/dataset.toml) (`enabled`, `include_test_files`, `include_in_cpt`, `exclude_globs`). Файлы с `"DONE BY COMPILER"` (например `Shard.Cli/stl/string/string.shard`) автоматически помечаются флагом `is_intrinsic_stub` и тегом `(compiler-intrinsic-stub)` в заголовке CPT-чанка; если в `examples/` или `stl/` появятся `// # Description` / `// # Shard ...` комментарии, они автоматически попадут в SFT с `source_kind = "example"` / `"stl"`.
- Для строгого среза `sys_tests` только по `v0.2` задайте `versions = ["v0.2"]` в `configs/dataset.toml` или передайте `-Versions v0.2` в `build_dataset.ps1`.
- Синтетические данные в будущем лучше класть в отдельный каталог/файл с явным `source_kind = "synthetic"` и `provenance` (модель-генератор, дата, проверка компилятором `Shard.Cli` / `Shard.SysTests`), чтобы всегда контролировать долю синтетики относительно натуральных данных и не загрязнять `val`/`test` синтетикой.
