# CODE_DOCS — Архитектура и документация кода Shard

> [Главная](README.md) · [Центр документации](docs/README.md) · [Справочник языка](docs/language/reference.md) · [Стандартные capabilities](docs/language/standard-capabilities.md) · [AGENTS.md](AGENTS.md)

Этот документ служит точкой входа в архитектурную документацию кодовой базы репозитория **Shard**. Детальное описание подсистем вынесено в каталог [`docs/architecture/`](docs/architecture/).

## Карта проекта

```text
Shard/
├── Shard.Compiler/        # Библиотека компилятора (.NET 10): Lexing -> Parsing -> Semantics -> CodeGen
├── Shard.Cli/             # CLI-раннер (стандартный build/run, AstPrinter, ShardSourceCollector, TempProjectRunner) и STL (stl/**/*.shard)
├── Shard.Tests/           # Unit- и интеграционные тесты (xUnit + Roslyn in-memory compilation)
├── Shard.SysTests/        # Независимый чёрно-ящиковый раннер системных тестов (только shard build / shard run)
├── sys_tests/             # Проекты системных тестов: sys_tests/<version>/<group>/<subgroup>/<test>/
├── Shard.IntelliJ/        # Плагин для IntelliJ IDEA (Kotlin, Gradle, IntelliJ Platform SDK)
├── .github/workflows/     # GitHub Actions CI (.NET 10 build/test/smoke + IntelliJ plugin tests)
├── docs/
│   ├── README.md          # Общий индекс документации
│   ├── language/          # Пользовательская спецификация языка и стандартных capabilities
│   └── architecture/      # Документация по модулям и подсистемам кода
├── AGENTS.md              # Процессы разработки, правила git-ветвления/коммитов, команды и чеклисты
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
        ▼  SymbolTable.Register(...) + SymbolTablePreparation.Prepare(...)
  Глобальный реестр: Interfaces, Libraries, Implementations, DataTypes, Errors, Functions, Tests
        │
        ▼  ShardSemanticAnalyzer.Analyze(...)
  Анализ типов, mut/inner, capabilities (use/revoke/with/uses), select, T?, T or E, smart-casts, for-in, local fun, test
        │
        ▼  ShardCSharpEmitter.Emit(symbols, options)   [CompileMode.Run или CompileMode.Test; если нет Error и !skipCodeGen]
  C# исходник (namespace ShardApp; в Test-режиме — раннер __ShardTests)
        │
        ├── ShardTestHarness (тесты): Roslyn CSharpCompilation -> Assembly -> Program.Main(...)
        └── ShardCliRunner / TempProjectRunner (CLI): %TEMP%/shard-cli-build/<guid> -> dotnet run
```

## Разделы в `docs/architecture/`

| Документ | Содержание |
|---|---|
| [Пайплайн, лексер, AST и парсер](docs/architecture/compiler-pipeline-and-ast.md) | Фасад `ShardCompiler` (`CompileOptions`, `CompileMode`), лексер с интерполяцией строк и сжатием переносов, узлы AST, Pratt- и рекурсивные парсеры (`ExpressionParser.Primary`, `LambdaAndAnonImplParser`) |
| [Семантический анализ и система типов](docs/architecture/semantics-and-type-system.md) | `SymbolTable` + `SymbolTablePreparation`/`SymbolHierarchyResolver`/`FunctionMangleBuilder`, декомпозированные анализаторы выражений/вызовов/операторов/capabilities, `ForInPlanResolver`, `FlowNarrowing`, `OrElseAnalyzer`, `OverloadResolver` |
| [Генерация C# кода и рантайм](docs/architecture/codegen-csharp.md) | `ShardCSharpEmitter`, маппинг имён и `TypeMapperExtensions`, `CSharpCallEmitter`, `CSharpControlFlowEmitter`, `CSharpExpressionLowerer`/`CSharpOrElseLowerer`, `CSharpOptionHelper`/`CSharpOptionBridgeEmitter`, `CaptureAnalyzer`, `StructuralDataModel`, `CSharpCodecEmitter`, `__ShardRuntime`, ambient defaults |
| [Спецификация целевого C11-бэкенда (проект)](docs/architecture/codegen-c-design.md) | Утверждённый дизайн C11-бэкенда (не реализовано): RC + thread-local Bacon–Rajan CC (`GREEN`, опциональный `weak`), `scoped` vs `capturing`, изолированные потоки, мономорфизация + whole-program vtable-слоты (без `type erasure`), unwind-флаг паник, `int64` + явные `int8..64`/`uint8..64`, UTF-8 (`char` code point, `utf8proc`), IR-слой |
| [CLI-раннер и стандартная библиотека (STL)](docs/architecture/cli-and-stl.md) | `ShardCliRunner`, `StandardCliDispatcher` (`build`/`run`), `DiagnosticFormatter`, `ShardSourceCollector`, `TempProjectRunner` (`__ShardCliHost` + UTF-8), модульный `AstPrinter`, модули STL |
| [Плагин для IntelliJ IDEA](docs/architecture/intellij-plugin.md) | Архитектура `Shard.IntelliJ`: лексер состояний, модульный PSI-парсер (`ShardParserContext`, `ShardParserLookahead`, `ShardTypeParser`, `ShardDeclarationParser`, `ShardStatementParser`, `ShardExpressionParser`), PSI-узлы (`ShardDeclPsiElements`, `ShardStmtExprPsiElements`), `ShardAnnotator`, форматер (`ShardFormattingBlocks`) |
| [Тестирование и верификация](docs/architecture/tests-and-verification.md) | Организация `Shard.Tests` (Unit + Integration), `Shard.SysTests` + `sys_tests/`, `ShardTestHarness`, тесты `Shard.IntelliJ` и CI-пайплайн `.github/workflows/ci.yml` |
| [Контракт CLI компилятора (`shard build` / `shard run`)](docs/testing/compiler-cli-contract.md) | Независимый от бэкенда интерфейс компилятора, стандартизированные диагностики (`error[CODE]` / `warning[CODE]`) и паники (`panic: ...`, код `101`) |

## Связанная документация

- [Центр документации (`docs/README.md`)](docs/README.md)
- [Справочник языка Shard](docs/language/reference.md)
- [Стандартные capability-интерфейсы (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`)](docs/language/standard-capabilities.md)
- [Инструкции, git-процесс и чеклисты (`AGENTS.md`)](AGENTS.md)
