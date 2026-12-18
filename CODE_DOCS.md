# CODE_DOCS — Архитектура и документация кода Shard

> [Главная](README.md) · [Центр документации](docs/README.md) · [Справочник языка](docs/language/reference.md) · [Стандартные capabilities](docs/language/standard-capabilities.md) · [AGENTS.md](AGENTS.md)

Этот документ служит точкой входа в архитектурную документацию кодовой базы репозитория **Shard**. Детальное описание подсистем вынесено в каталог [`docs/architecture/`](docs/architecture/).

> [!NOTE]
> В активной работе находятся ветки рефакторинга (`semantics-refactor`, `codegen-refactor`, `intellij-refactor`, `cli-ci-agents`). После их слияния списки файлов и модулей в `docs/architecture/*.md` будут синхронизированы с финальной структурой кода.

## Карта проекта

```text
Shard/
├── Shard.Compiler/        # Библиотека компилятора (.NET 10): Lexing -> Parsing -> Semantics -> CodeGen
├── Shard.Cli/             # CLI-раннер (AstPrinter + компиляция/запуск C#) и STL (stl/**/*.shard)
├── Shard.Tests/           # Unit- и интеграционные тесты (xUnit + Roslyn in-memory compilation)
├── Shard.IntelliJ/        # Плагин для IntelliJ IDEA (Kotlin, Gradle, IntelliJ Platform SDK)
├── docs/
│   ├── README.md          # Общий индекс документации
│   ├── language/          # Пользовательская спецификация языка и стандартных capabilities
│   └── architecture/      # Документация по модулям и подсистемам кода
├── AGENTS.md              # Процессы разработки, команды сборки/тестирования и чеклисты для агентов
├── README.md              # Обзор репозитория и быстрый старт
└── CODE_DOCS.md           # Этот индексный файл
```

## Сквозной поток компиляции

```text
  .shard файлы (STL + пользовательский код)
        │
        ▼  ShardCompiler.Parse(...)
  ShardLexer -> List<Token> -> ShardParser -> CompilationUnit (AST)
        │
        ▼  SymbolTable.Register(...)
  Глобальный реестр: Interfaces, Libraries, Implementations, DataTypes, Errors, Functions, Tests
        │
        ▼  ShardSemanticAnalyzer.Analyze(...)
  Анализ типов, mut/inner, capabilities (use/revoke/with/uses), select, T?, T or E, smart-casts, for-in, local fun, test
        │
        ▼  ShardCSharpEmitter.Emit(symbols, options)   [CompileMode.Run или CompileMode.Test; если нет Error и !skipCodeGen]
  C# исходник (namespace ShardApp; в Test-режиме — раннер __ShardTests)
        │
        ├── ShardTestHarness (тесты): Roslyn CSharpCompilation -> Assembly -> Program.Main(...)
        └── ShardCliRunner (CLI): %TEMP%/shard-cli-build/<guid> -> dotnet run
```

## Разделы в `docs/architecture/`

| Документ | Содержание | Статус синхронизации |
|---|---|---|
| [Пайплайн, лексер, AST и парсер](docs/architecture/compiler-pipeline-and-ast.md) | Фасад `ShardCompiler` (`CompileOptions`, `CompileMode`), лексер с интерполяцией строк и сжатием переносов, узлы AST, Pratt- и рекурсивные парсеры | `Parsing/` обновляется в `codegen-refactor` |
| [Семантический анализ и система типов](docs/architecture/semantics-and-type-system.md) | `SymbolTable`, `ShardType`, правила совместимости и дженериков, `CapabilityContainer`, `select`, `mut`/`inner`, `OrElseAnalyzer`, `FlowNarrowing`, `ReturnValidator`, `OverloadResolver` | `Semantics/` обновляется в `semantics-refactor` |
| [Генерация C# кода и рантайм](docs/architecture/codegen-csharp.md) | `ShardCSharpEmitter`, маппинг имён (`__Impl_*`, `__Lib_*`, `__AnonImpl_*`), понижение выражений (`CSharpExpressionLowerer`), захваты (`CaptureAnalyzer`), `ShardOption<T>`, `ShardResult<T, E>`, `__ShardRuntime`, ambient defaults | `CodeGen/` обновляется в `codegen-refactor` |
| [CLI-раннер и стандартная библиотека (STL)](docs/architecture/cli-and-stl.md) | `ShardCliRunner` (включая `--ast` и `--test`), `AstPrinter`, загрузка STL (исключение `*.test.shard`), модули `collections`, `string`, `system`, `util`, `reflection`, `testing` | `Shard.Cli/` обновляется в `cli-ci-agents` |
| [Плагин для IntelliJ IDEA](docs/architecture/intellij-plugin.md) | Архитектура `Shard.IntelliJ`: лексер состояний, PSI-парсер и узлы PSI, `ShardAnnotator`, подсветка, форматер и поддержка редактора | `Shard.IntelliJ/` обновляется в `intellij-refactor` |
| [Тестирование и верификация](docs/architecture/tests-and-verification.md) | Организация `Shard.Tests` (Unit + Integration), `ShardTestHarness` с проверкой предупреждений как ошибок, а также набор тестов `Shard.IntelliJ` | CI workflow добавляется в `cli-ci-agents` |

## Связанная документация

- [Центр документации (`docs/README.md`)](docs/README.md)
- [Справочник языка Shard](docs/language/reference.md)
- [Стандартные capability-интерфейсы (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`)](docs/language/standard-capabilities.md)
- [Инструкции и процессы репозитория](AGENTS.md)
