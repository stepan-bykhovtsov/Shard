The project in future may be used to fine-tune some small model. So, we're already starting to collect training data

The comment above function or type with `# Description` or `#Description` tag will be treated as a function description in prompts like: 
`Describe following code: ` or `Please, write a ...`. It should contain general description of functions: either (or all of): 
description, contract, parameters, return type, type parameters, return type, error's descriptions.

The comment above function or type with `# Shard analysis` (or anything containing "shard") tag will be treated as function shard-specific description.
It should cover some idiomatic stuff, distinctive features and unique constructions (like `use`, `uses` or `with`)
Typical prompts: `Explain why ...`, `How to do ... idiomatically?`

The comment in file with tag `# File shard analysis` (or anything containing "shard" and "file") tag will be treated as a
general file comment.

## Документация экспериментов и планы

- [Отчёт об эксперименте `Qwen3.5-2B` (2026-12-24)](experiment-2026-12-24-qwen35-2b.md) — метрики `SFT-only` vs `CPT → SFT`, результаты живых тестов в LM Studio, инфраструктурные заметки и исправленные грабли.
- [План доработки датасета и перехода на `Qwen3.5-9B` (v2)](dataset-roadmap-v2.md) — приоритизированный бэклог новых данных (P0/P1/P2) и чеклист на следующий запуск.
- [Руководство по пайплайну обучения (`ml/training/README.md`)](../../ml/training/README.md) — запуск в Colab/GCP, экспорт `merged_bf16` и `GGUF`, настройка Ollama.