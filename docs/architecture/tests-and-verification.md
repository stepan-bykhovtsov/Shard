# Тестирование, верификация и CI

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · [CodeGen](codegen-csharp.md) · [CLI и STL](cli-and-stl.md) · [IntelliJ](intellij-plugin.md) · Тесты

## 1. Набор тестов .NET (`Shard.Tests/`, xUnit)

Проект использует **xUnit 2.9.3** и **Microsoft.CodeAnalysis.CSharp 5.12.0** (Roslyn) для сквозной проверки компиляции и выполнения.

### Тестовая обвязка
- [`ShardTestHarness.cs`](../../Shard.Tests/Integration/ShardTestHarness.cs):
  - `LoadStlSources()`: автоматически загружает STL из `Shard.Cli/stl/**/*.shard`, исключая `*.test.shard` (либо с возможностью включения в тест-режиме).
  - `Compile` / `CompileSingle` / `CompileAndRunMain`: запускает полный пайплайн `ShardCompiler`, затем компилирует полученный C# через Roslyn (`CSharpCompilation`) в сборку в памяти.
  - **Строгий контроль предупреждений:** любое предупреждение C# (`DiagnosticSeverity.Warning`) в сгенерированном коде вызывает исключение теста.
  - Исполняет `ShardApp.Program.Main` под синхронизированным перехватом `Console.In`/`Console.Out`.

### Unit-тесты (`Shard.Tests/Unit/`)
| Папка | Файлы | Что проверяется |
|---|---|---|
| `Lexing/` | `ShardLexerTests.cs` | Ключевые слова, числа, `char`, интерполяция строк, операторы (`===`, `!==`, `!`, `!!`, `?:`, `..`, `::`), комментарии |
| `Parsing/` | `TokenStreamTests.cs`, `TypeRefParserTests.cs`, `ExpressionParserTests.cs`, `StatementAndDeclarationParserTests.cs` | Lookahead потока токенов, все типы (`T?`, `mut T`, `T or E`, `(A)->B`), приоритеты Pratt-парсера, `IfExpr`, `AnonImplExpr`, `SelectStmt`, `ForInStmt`, `!`/`!!`, составная индексация |
| `Semantics/` | `SymbolTableTests.cs`, `CapabilityContainerTests.cs`, `MutabilityModelTests.cs`, `NullSafetyAndSmartCastTests.cs`, `ErrorHandlingSemanticsTests.cs`, `SemanticAnalyzerUnitTests.cs` | Ключи `Impl:Interface` и `Lib:Interface`, `use`/`revoke`/композиты, `mut`/`inner`/`readonly`, `is [not] null` и smart-cast, `or`/`Error`, контекстные префиксы диагностик |
| `CodeGen/` | `CSharpTypeMapperTests.cs`, `CaptureAnalyzerTests.cs`, `ErrorHandlingAndNullSafetyCodeGenTests.cs`, `CSharpCodeGenAndPipelineTests.cs` | Маппинг C#-имён, захват переменных/полей/capabilities, генерация `ShardOption`/`ShardResult`, сквозная интеграция с STL |
| `Cli/` | `AstPrinterTests.cs`, `CliRunnerTests.cs` | Вывод AST, обработка аргументов CLI и ошибок |

### Интеграционные тесты (`Shard.Tests/Integration/`)
- [`AstParsingIntegrationTests.cs`](../../Shard.Tests/Integration/AstParsingIntegrationTests.cs) — сложные конструкции парсинга (`Impl:Interface`, `library`, `for`, `return` в `?:`).
- [`LanguageExamplesIntegrationTests.cs`](../../Shard.Tests/Integration/LanguageExamplesIntegrationTests.cs) — end-to-end выполнение программ (циклы, `use`/`revoke`, `Base:MathOps` / `Fast:MathOps` + `select`, `Random`, `String`, `RawArrays`, `data`, лямбды, `List`).
- [`CapabilityPolicyAndOptionTests.cs`](../../Shard.Tests/Integration/CapabilityPolicyAndOptionTests.cs) — `Eq`/`Hash`/`Ord`/`Display`, `===`/`!==`, `ShardOption<T>.Some(null)`, анонимные `Iterator<T>`, `!`/`!!`, `target[key]` операторы, `Hash<T>:Set<T>`, `HashMap<K, V>:Map<K, V>`, `IfExpr`, `for-each`, `select`, запрет изменяемых членов в библиотеках.
- [`LocalFunctionsAndTestsIntegrationTests.cs`](../../Shard.Tests/Integration/LocalFunctionsAndTestsIntegrationTests.cs) — локальные функции, лексический захват и встроенная конструкция `test` (включая `immut`-границу, `TestRunner`, `Expect`, `CompileMode.Test`, `Cli_TestMode_RunsStlListTests_WithExpectationsAndTestRunner` и изоляцию падений).
- [`NamespaceAndImportTests.cs`](../../Shard.Tests/Integration/NamespaceAndImportTests.cs) — пространства имён (папки), автоматическая видимость в одном namespace, все 7 форм `import`, алиасы (`as`), `#`-квалификация типов/функций/библиотек/реализаций и диагностика неоднозначности/дубликатов.
- [`SemanticDiagnosticsIntegrationTests.cs`](../../Shard.Tests/Integration/SemanticDiagnosticsIntegrationTests.cs) — негативные сценарии: ошибки capabilities, невалидные `or`/`is`/`as`/индексации/дженерики/обращения к `library interface`.

---

## 2. Набор тестов IntelliJ-плагина (`Shard.IntelliJ/src/test/kotlin/`)

Запускается через `.\gradlew.bat test --console=plain` (JUnit 5 + JUnit Vintage поверх IntelliJ Platform TestFramework):
- [`ShardLexerBehaviorTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/lexer/ShardLexerBehaviorTest.kt) — все токены/ключевые слова (включая `select`), операторы, интерполяция, `char`, сохранение и восстановление состояний `LexerState` при инкрементальной перелексификации.
- [`ShardHighlightingTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/highlight/ShardHighlightingTest.kt) — маппинг цветов `ShardSyntaxHighlighter`, escape-последовательности, контекстная подсветка примитивов, демо-код `ShardColorSettingsPage`.
- [`ShardParserAndAnnotatorTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/psi/ShardParserAndAnnotatorTest.kt) — PSI-дерево для всех деклараций/инструкций/выражений (`library`, `select`, `IfExpr`, `Iterator<T> { ... }`, `!`/`!!`, `===`), восстановление после ошибок, порядок объявления локальных переменных в `ShardAnnotator`.
- [`ShardEditorSupportTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/editor/ShardEditorSupportTest.kt) — метаданные языка/файла, `ShardBraceMatcher`, `ShardCommenter`.
- [`ShardFormattingAndCodeStyleTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/formatter/ShardFormattingAndCodeStyleTest.kt) — отступы (4 пробела), автоотступы по Enter и переформатирование.

---

## 3. Непрерывная интеграция (`.github/workflows/ci.yml`)

Конфигурация [`ci.yml`](../../.github/workflows/ci.yml) запускается на `ubuntu-latest` при `pull_request` в ветку `main` и вручную через `workflow_dispatch`:
- **Job `dotnet` (.NET `10.0.x`):**
  1. `dotnet build Shard.sln`
  2. `dotnet test Shard.sln --no-build --verbosity minimal`
  3. `dotnet run --project Shard.Cli -- main.shard` (CLI smoke run)
- **Job `intellij-plugin` (Temurin Java `25`, `gradle/actions/setup-gradle@v4`):**
  1. `chmod +x ./gradlew` и `./gradlew test --console=plain` в каталоге `Shard.IntelliJ/`.
