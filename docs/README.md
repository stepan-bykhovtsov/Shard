# Документация Shard

> [Главная](../README.md) · [Архитектура (CODE_DOCS)](../CODE_DOCS.md) · [AGENTS.md](../AGENTS.md)

Каталог `docs/` объединяет пользовательскую спецификацию языка Shard и техническую документацию внутренней архитектуры проекта.

## Язык и стандартная библиотека (`docs/language/`)

- [Справочник языка Shard](language/reference.md) — синтаксис, система типов (`T?`, `mut`, `T or E`), функции и лямбды, интерфейсы и `Impl:Interface`, система capabilities, `library` и `select`, пространства имён и `import`, стандартная библиотека, локальные функции и встроенная конструкция `test`.
- [Стандартные capabilities](language/standard-capabilities.md) — системные эффекты (`System`, `Console`, `Clock`, `Random`, `TestRunner`) и встроенные политики значений / рефлексии (`Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>`, `Compiler`), правила `==`/`!=` и `===`/`!==`, а также их применение в STD.

## Учебные пособия (`docs/guides/`, чекпоинт `shard-v0.2`)

- [Центр учебных пособий](guides/README.md) — обзор серии, маршруты чтения и ссылки на [Паспорт версии `shard-v0.2`](guides/checkpoint-v0.2.md).
- [Введение в Shard для разработчиков C#, Java и Kotlin](guides/intro/README.md) — 7 концентрированных глав с параллелями к JVM/.NET и сменой ментальной модели.
- [Настольная шпаргалка по Shard](guides/cheatsheet/README.md) — плотные сниппеты по синтаксису и STD плюс отдельная глава [Идиомы и антипаттерны `shard-v0.2`](guides/cheatsheet/8_Idioms.md).
- [Полный учебник по Shard](guides/book/README.md) — 6 частей (23 главы) с разбором нюансов, философии дизайна, заданиями и сквозным проектом [`OrderEngine`](../examples/order-engine/main.shard).

## Архитектура кодовой базы (`docs/architecture/`)

- [Пайплайн, лексер, AST и парсер](architecture/compiler-pipeline-and-ast.md)
- [Семантический анализ и система типов](architecture/semantics-and-type-system.md)
- [Генерация C# кода и рантайм](architecture/codegen-csharp.md)
- [Архитектурная спецификация целевого C11-бэкенда (проект)](architecture/codegen-c-design.md)
- [Модульная компиляция (`.o`/`.a` + `.smeta`)](architecture/modular-compilation.md)
- [Система сборки (`Shard.Build`, `shard.toml`, `SHARD_HOME` и Docker)](architecture/build-system.md)
- [CLI-раннер и стандартная библиотека (STD)](architecture/cli-and-std.md)
- [Плагин для IntelliJ IDEA](architecture/intellij-plugin.md)
- [Тестирование и верификация](architecture/tests-and-verification.md)

## Системные тесты и стандартный CLI (`docs/testing/`, `sys_tests/`)

- [Стандартный контракт CLI компилятора (`shard build` / `shard run`)](testing/compiler-cli-contract.md) — независимый от бэкенда интерфейс сборки/запуска, стандартизированные диагностики и паники.
- [Системные тесты `sys_tests/`](../sys_tests/README.md) — структура `sys_tests/<version>/<group>/<subgroup>/<test>/`, форматы ожиданий и запуск [`Shard.SysTests`](../Shard.SysTests/Shard.SysTests.csproj).

## ML и дообучение LLM (`docs/ml/`, `ml/`)

- [Правила разметки, отчёты и планы (`docs/ml/`)](ml/README.md) — контракт тегов `// # Description` / `// # Shard`.
- [Отчёт об эксперименте `Qwen3.5-2B` (2026-12-24)](ml/experiment-2026-12-24-qwen35-2b.md) — метрики `SFT-only` vs `CPT → SFT` (A/B на L4), разбор ответов в LM Studio и техзаметки.
- [План расширения датасета и запуска `Qwen3.5-9B` (v2)](ml/dataset-roadmap-v2.md) — что добавить в датасет перед `9B` и чеклист «продолжить завтра».
- [Пайплайн обучения (`ml/training/README.md`)](../ml/training/README.md) — конфиги, Colab-ноутбук, экспорт `merged_bf16`/`GGUF` и скрипты для облака.
