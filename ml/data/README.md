# Артефакты сборки датасета (`ml/data/`)

Поддиректории ниже создаются автоматически командой `.\ml\build_dataset.ps1` (или `python ml/build_dataset.py`) и **намеренно исключены из Git** (`.gitignore`), чтобы не раздувать историю репозитория генерируемыми данными:

| Каталог | Содержимое |
|---|---|
| `raw/` | Сырые извлечённые записи из пособий (`guide_sections.jsonl`), проектов (`sys_test_projects.jsonl`) и размеченного кода (`annotated_symbols.jsonl`) |
| `cpt/` | Чанки для дообучения на предметной области / Continued Pre-Training (`cpt_chunks.jsonl`) |
| `sft/` | Полный SFT-набор с метаданными (`sft_all.jsonl` — до split, `sft_dropped_dups.jsonl` — отброшенные дубликаты) |
| `splits/` | Чистые тренировочные сплиты в chat-формате `{"messages": [...]}` (`train.jsonl`, `val.jsonl`, `test.jsonl`) и `split_index.json` |
| `reports/` | `dataset_report.md` (сводка, gap-анализ, дубликаты, качество, бэклог разметки), `metrics.json`, `quality_issues.jsonl`, `dataset_manifest.json` |
