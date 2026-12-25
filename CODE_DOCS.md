# CODE_DOCS — Архитектура и документация кода Shard

> [Главная](README.md) · [Центр документации](docs/README.md) · [Справочник языка](docs/language/reference.md) · [Стандартные capabilities](docs/language/standard-capabilities.md) · [AGENTS.md](AGENTS.md)

Этот документ служит точкой входа в архитектурную документацию кодовой базы репозитория **Shard**. Детальное описание подсистем вынесено в каталог [`docs/architecture/`](docs/architecture/).

## Карта проекта

```text
Shard/
├── Shard.Compiler/        # Библиотека фронтенда (.NET 10): Lexing -> Parsing -> Semantics -> Pipeline (IBackendEmitter)
├── Shard.Backend.C/       # Основной ISO C11 backend: IR (Ir/), C11-эмиттер и встроенный рантайм (Runtime/)
├── Shard.Backend.CSharp/  # Deprecated и замороженный C# backend (--backend csharp, не расширяется под новые фичи)
├── Shard.Build/           # Система сборки (.NET 10): shard.toml, воркспейсы, SHARD_HOME кэш, prebuilt-пакеты, C-тулчейн
├── Shard.Cli/             # CLI-раннер (тонкий фасад над Shard.Build, AstPrinter, ShardSourceCollector) и STD (std/**/*.shard)
├── Shard.Tests/           # Unit- и интеграционные тесты (xUnit + сборка/запуск C11 через GCC/Clang)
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
  .shard файлы (STD + пользовательский код)
        │
        ▼  ShardCompiler.Parse(...)
  ShardLexer -> List<Token> -> ShardParser -> CompilationUnit (AST)
        │
        ▼  SymbolTable.Register(...) + SymbolTablePreparation.Prepare(...)
  Глобальный реестр: Interfaces, Libraries, Implementations, DataTypes, Errors, Functions, Tests
        │
        ▼  ShardSemanticAnalyzer.Analyze(...)
  Анализ типов, mut/inner, capabilities (use/revoke/with/uses), uselib, T?, T or E, smart-casts, for-in, local fun, test, enum/union/match
        │
        ▼  IBackendEmitter: ShardCEmitter [по умолчанию]  /  ShardCSharpEmitter [deprecated, --backend csharp]
  Чистый ISO C11 (через Shard.Backend.C/Ir/ + встроенный рантайм libshard_rt)
  либо C# исходник (Shard.Backend.CSharp/, namespace ShardApp; опциональный backend для проверки паритета)
        │
        ├── ShardTestHarness (тесты): компиляция C11 (-std=c11 -O1 -Wall -Wextra -Werror -lm) и запуск
        └── ShardCliRunner / TempProjectRunner (CLI): сборка артефакта/запуск через C11-тулчейн (или dotnet при --backend csharp)
```

## Разделы в `docs/architecture/`

| Документ | Содержание |
|---|---|
| [Пайплайн, лексер, AST и парсер](docs/architecture/compiler-pipeline-and-ast.md) | Фасад `ShardCompiler` (`CompileOptions`, `CompileMode`), лексер с интерполяцией, raw/multiline-строками и сжатием переносов, узлы AST (`Patterns.cs`, `EnumDecl`, `UnionDecl`, `TypeAliasDecl`, `MatchExpr`), Pratt- и рекурсивные парсеры (`ExpressionParser.Primary`, `ExpressionParser.Patterns`, `LambdaAndAnonImplParser`) |
| [Семантический анализ и система типов](docs/architecture/semantics-and-type-system.md) | `SymbolTable` + `SymbolTablePreparation`/`SymbolHierarchyResolver`/`FunctionMangleBuilder`, декомпозированные анализаторы выражений/вызовов/операторов/capabilities, `EnumBuiltins`, `MatchAndPatternAnalyzer` (`Patterns/`: `VariantMemberAnalyzer`, `PatternMatcher`, `PatternExhaustivenessChecker`), `ConcurrencyValidator` + `FreeIdScanner`, `StringBuiltins` (`StringCursor`), `ForInPlanResolver`, `FlowNarrowing`, `OrElseAnalyzer`, `OverloadResolver` |
| [Генерация C11-кода, IR и рантайм (по умолчанию)](docs/architecture/codegen-c-design.md) | Реализованный C11-бэкенд (`Shard.Backend.C`): `Ir/` (`IrTypes`, `IrTypeConverter`, `IrMonomorphizer` + `Ir/Monomorphization/`, `IrEscapeAnalyzer` + `Ir/EscapeAnalysis/`, `IrCyclicAnalyzer`), декомпозированный C11-эмиттер (`ShardCEmitter`, `CTypeEmitter` + `Types/`, `CAmbientEmitter` + `Ambients/`, `CCallEmitter` + `Calls/`, `CNumericEmitter`, `CExpressionEmitter` + `Expressions/`, `CStatementEmitter` + `Statements/`, `CImplAndLambdaEmitter`, `Adt/`, `Concurrency/`, `StdIntrinsics/`), встроенный рантайм `libshard_rt` (`Runtime/`: RC + Bacon–Rajan CC + `GREEN`, `shard_rt_bytes.c`, `shard_rt_io.c` с `env`, `shard_rt_num.c`, `shard_rt_fiber.c` с OS I/O-поллером, `shard_rt_conc.c`, `shard_rt_net.c`, `Runtime/Unicode/shard_rt_unicode.c`, `ShardStrCursor`, UTF-8, unwind-флаг, locale-independent float) |
| [Многопоточность, файберы и `std/concurrency`](docs/architecture/concurrency-and-multithreading.md) | Модель Thread-per-Core + thread-pinned fibers, structured concurrency (`Async.scope`/`TaskScope.spawn`), каналы (`Channel<T>`), `Shared<T>`, `Cancellation`, `Threads`/`ThreadHandle<T>`, оператор `select` |
| [Генерация C# кода (deprecated, заморожен)](docs/architecture/codegen-csharp.md) | `Shard.Backend.CSharp` (`[Obsolete]`, `--backend csharp`, не дорабатывается под новые фичи): `ShardCSharpEmitter`, маппинг имён и `TypeMapperExtensions`, `CSharpCallEmitter`, `CSharpControlFlowEmitter`, `CSharpExpressionLowerer`/`CSharpOrElseLowerer`, `CSharpOptionHelper`/`CSharpOptionBridgeEmitter`, `CaptureAnalyzer`, `StructuralDataModel`, `CSharpCodecEmitter`, `__ShardRuntime`, ambient defaults |
| [CLI-раннер и стандартная библиотека (STD)](docs/architecture/cli-and-std.md) | `ShardCliRunner`, `StandardCliDispatcher` (`build`/`run`), `DiagnosticFormatter`, `ShardSourceCollector`, `TempProjectRunner` (`__ShardCliHost` + UTF-8), модульный `AstPrinter`, модули STD |
| [Плагин для IntelliJ IDEA](docs/architecture/intellij-plugin.md) | Архитектура `Shard.IntelliJ`: лексер состояний, модульный PSI-парсер (`ShardParserContext`, `ShardParserLookahead`, `ShardTypeParser`, `ShardDeclarationParser`, `ShardStatementParser`, `ShardExpressionParser`), PSI-узлы (`ShardDeclPsiElements`, `ShardStmtExprPsiElements`), `ShardAnnotator`, форматер (`ShardFormattingBlocks`) |
| [Тестирование и верификация](docs/architecture/tests-and-verification.md) | Организация `Shard.Tests` (Unit + Integration), `Shard.SysTests` + `sys_tests/`, `ShardTestHarness`, тесты `Shard.IntelliJ` и CI-пайплайн `.github/workflows/ci.yml` |
| [Контракт CLI компилятора (`shard build` / `shard run`)](docs/testing/compiler-cli-contract.md) | Независимый от бэкенда интерфейс компилятора, стандартизированные диагностики (`error[CODE]` / `warning[CODE]`) и паники (`panic: ...`, код `101`) |

## Связанная документация

- [Центр документации (`docs/README.md`)](docs/README.md)
- [Справочник языка Shard](docs/language/reference.md)
- [Стандартные capability-интерфейсы (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`)](docs/language/standard-capabilities.md)
- [Инструкции, git-процесс и чеклисты (`AGENTS.md`)](AGENTS.md)
