# Тестирование, верификация и CI

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · [CodeGen (C11)](codegen-c-design.md) · [CodeGen (C#)](codegen-csharp.md) · [CLI и STD](cli-and-std.md) · [IntelliJ](intellij-plugin.md) · Тесты

## 1. Набор тестов .NET (`Shard.Tests/`, xUnit)

Проект использует **xUnit 2.9.3** и **Microsoft.CodeAnalysis.CSharp 5.12.0** (Roslyn) для сквозной проверки компиляции и выполнения.

### Тестовая обвязка
- [`ShardTestHarness.cs`](../../Shard.Tests/Integration/ShardTestHarness.cs):
  - `LoadStdSources()`: автоматически загружает STD из `Shard.Cli/std/**/*.shard`, исключая `*.tests.shard` (либо с возможностью включения в тест-режиме).
  - `Compile` / `CompileSingle` / `CompileAndRunMain`: запускает полный пайплайн `ShardCompiler` (по умолчанию C11-бэкенд `CompileBackend.C`), затем компилирует сгенерированный C11 через GCC/Clang с флагами `-std=c11 -O1 -Wall -Wextra -Werror -lm` и запускает бинарник (необработанная паника с кодом `101` и строкой `panic: <msg>` отображается на `ShardPanicException`).
  - **Строгий контроль предупреждений:** любое предупреждение C11 (`-Werror`) в сгенерированном коде вызывает исключение теста (для опционального C#-бэкенда сохранена проверка через Roslyn с Warnings=Errors).
  - Исполняет бинарник под перехватом `stdin`/`stdout`/`stderr`.

### Unit-тесты (`Shard.Tests/Unit/`)
| Папка | Файлы | Что проверяется |
|---|---|---|
| `Lexing/` | `ShardLexerTests.cs` | Ключевые слова, числа, `char`, интерполяция строк, операторы (`===`, `!==`, `!`, `?:`, `..`, `::`), комментарии |
| `Parsing/` | `TokenStreamTests.cs`, `TypeRefParserTests.cs`, `ExpressionParserTests.cs`, `StatementAndDeclarationParserTests.cs` | Lookahead потока токенов, все типы (`T?`, `mut T`, `T or E`, `(A)->B`), приоритеты Pratt-парсера, `IfExpr`, `AnonImplExpr`, `SelectStmt`, `ForInStmt`, `!`, составная индексация |
| `Semantics/` | `SymbolTableTests.cs`, `CapabilityContainerTests.cs`, `MutabilityModelTests.cs`, `NullSafetyAndSmartCastTests.cs`, `ErrorHandlingSemanticsTests.cs`, `SemanticAnalyzerUnitTests.cs` | Ключи `Impl:Interface` и `Lib:Interface`, `use`/`revoke`/композиты, `mut`/`inner`/`readonly`, `is [not] null` и smart-cast, `or`/`Error`, контекстные префиксы диагностик |
| `CodeGen/` | `CSharpTypeMapperTests.cs`, `CaptureAnalyzerTests.cs`, `ErrorHandlingAndNullSafetyCodeGenTests.cs`, `CSharpCodeGenAndPipelineTests.cs` | Маппинг C#-имён, захват переменных/полей/capabilities, генерация `ShardOption`/`ShardResult`, сквозная интеграция с STD |
| `Cli/` | `AstPrinterTests.cs`, `CliRunnerTests.cs`, `StandardCliTests.cs` | Вывод AST, обработка аргументов CLI, стандартные команды `build`/`run`/`run --artifact`, диагностики и паники |

### Интеграционные тесты (`Shard.Tests/Integration/`)
- [`AstParsingIntegrationTests.cs`](../../Shard.Tests/Integration/AstParsingIntegrationTests.cs) — сложные конструкции парсинга (`Impl:Interface`, `library`, `for`, `return` в `?:`).
- [`LanguageExamplesIntegrationTests.cs`](../../Shard.Tests/Integration/LanguageExamplesIntegrationTests.cs) — end-to-end выполнение программ (циклы, `use`/`revoke`, `Base:MathOps` / `Fast:MathOps` + `select`, `Random`, `String`, `RawArrays`, `data`, лямбды, `List`).
- [`CapabilityPolicyAndOptionTests.cs`](../../Shard.Tests/Integration/CapabilityPolicyAndOptionTests.cs) — `Eq`/`Hash`/`Ord`/`Display`, `===`/`!==`, `ShardOption<T>.Some(null)`, анонимные `Iterator<T>`, `!` (null-unwrap), `target[key]` операторы, `Hash<T>:Set<T>`, `HashMap<K, V>:Map<K, V>`, `IfExpr`, `for-each`, `select`, запрет изменяемых членов в библиотеках.
- [`LocalFunctionsAndTestsIntegrationTests.cs`](../../Shard.Tests/Integration/LocalFunctionsAndTestsIntegrationTests.cs) — локальные функции, лексический захват и встроенная конструкция `test` (включая `immut`-границу, `TestRunner`, `Expect`, `CompileMode.Test`, `Cli_TestMode_RunsStdListTests_WithExpectationsAndTestRunner` и изоляцию падений).
- [`NamespaceAndImportTests.cs`](../../Shard.Tests/Integration/NamespaceAndImportTests.cs) — пространства имён (папки), автоматическая видимость в одном namespace, все 7 форм `import`, алиасы (`as`), `#`-квалификация типов/функций/библиотек/реализаций и диагностика неоднозначности/дубликатов.
- [`SemanticDiagnosticsIntegrationTests.cs`](../../Shard.Tests/Integration/SemanticDiagnosticsIntegrationTests.cs) — негативные сценарии: ошибки capabilities, невалидные `or`/`is`/`as`/индексации/дженерики/обращения к `library interface`.

---

## 2. Системные тесты на проектах (`Shard.SysTests/` + `sys_tests/`)

Независимый чёрно-ящиковый раннер [`Shard.SysTests`](../../Shard.SysTests/Shard.SysTests.csproj) не ссылается на `Shard.Compiler` или `Shard.Cli` и запускает произвольный компилятор по [контракту `shard build` / `shard run`](../testing/compiler-cli-contract.md).
- Структура: `sys_tests/<version>/<group>/<subgroup>/<test>/{project files}` (подробнее в [`sys_tests/README.md`](../../sys_tests/README.md)).
- Поддерживает `stdin`, `stdout`/`stderr` (`exact`, `contains`, `regex`, `ignore`), коды выхода, стандартизированные ошибки/предупреждения (`errors.txt` и структурированные матчеры в `test.json`), стандартизированные паники (`panic.txt` / `panic` + код `101`) и параллельный запуск (`-j` / `--jobs`, по умолчанию `min(число ядер CPU, 8)`).
- Базовый набор `sys_tests/v0.2/basic/` включает примеры для всех возможностей тестера.

---

## 3. Набор тестов IntelliJ-плагина (`Shard.IntelliJ/src/test/kotlin/`)

Запускается через `.\gradlew.bat test --console=plain` (JUnit 5 + JUnit Vintage поверх IntelliJ Platform TestFramework); после `test` автоматически выполняется `jacocoTestReport` (JaCoCo `0.8.14`, XML + HTML в `Shard.IntelliJ/build/reports/jacoco/test/jacocoTestReport.xml`, с `isIncludeNoLocationClasses = true` и классами из `instrumentCode`):
- [`ShardLexerBehaviorTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/lexer/ShardLexerBehaviorTest.kt) — все токены/ключевые слова (включая `select`), операторы, интерполяция, `char`, сохранение и восстановление состояний `LexerState` при инкрементальной перелексификации.
- [`ShardHighlightingTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/highlight/ShardHighlightingTest.kt) — маппинг цветов `ShardSyntaxHighlighter`, escape-последовательности, контекстная подсветка примитивов, демо-код `ShardColorSettingsPage`.
- [`ShardParserAndAnnotatorTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/psi/ShardParserAndAnnotatorTest.kt) — PSI-дерево для всех деклараций/инструкций/выражений (`library`, `select`, `IfExpr`, `Iterator<T> { ... }`, `!`, `or panic(...)`, `===`), восстановление после ошибок, порядок объявления локальных переменных в `ShardAnnotator`.
- [`ShardEditorSupportTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/editor/ShardEditorSupportTest.kt) — метаданные языка/файла, `ShardBraceMatcher`, `ShardCommenter`.
- [`ShardFormattingAndCodeStyleTest.kt`](../../Shard.IntelliJ/src/test/kotlin/dev/shard/intellij/formatter/ShardFormattingAndCodeStyleTest.kt) — отступы (4 пробела), автоотступы по Enter и переформатирование.

---

## 4. Контроль качества (CRAP, DRY) и мутационное тестирование

### DRY (поиск дублирования через `jscpd`)
- Конфигурация: [`.jscpd.json`](../../.jscpd.json) и [`package.json`](../../package.json) (`jscpd`).
- Область анализа: `Shard.Compiler`, `Shard.Backend.C`, `Shard.Backend.CSharp`, `Shard.Cli`, `Shard.IntelliJ/src/main` (форматы `csharp` и `kotlin`; исключены `bin`, `obj`, `build`, `.gradle`, `TestResults`, `node_modules`).
- Пороги: `minTokens: 50`, `minLines: 5`, `similarity: 0.8`, `threshold: 3`%.
- Локальный запуск (после `npm.cmd ci`):
  ```powershell
  npx.cmd jscpd --threshold 3
  ```

### CRAP (`crap_report.py` и `check-quality.ps1`)
- Скрипт [`tools/quality/crap_report.py`](../../tools/quality/crap_report.py) (unit-тесты: [`tools/quality/test_crap_report.py`](../../tools/quality/test_crap_report.py)) вычисляет метрику `CRAP(m) = comp(m)^2 * (1 - cov(m))^3 + comp(m)` по XML-отчётам:
  - **Coverlet OpenCover (.NET):** собирается с настройками [`Shard.Tests/coverlet.runsettings`](../../Shard.Tests/coverlet.runsettings) (`Shard.Compiler`, `Shard.Backend.C`, `Shard.Backend.CSharp`, `Shard.Cli`) в `TestResults/coverlet/**/coverage.opencover.xml`.
  - **JaCoCo (IntelliJ-плагин):** `Shard.IntelliJ/build/reports/jacoco/test/jacocoTestReport.xml`.
- Оркестратор [`tools/quality/check-quality.ps1`](../../tools/quality/check-quality.ps1) запускает DRY (`jscpd`), `dotnet test` со сбором OpenCover и `crap_report.py` (поддерживает `-SkipTests`, `-SkipDry`, `-SkipCrap`, `-CrapThreshold`, `-FailOnCrap`, `-DryThreshold`, `-Top`, `-JacocoPath`).
  ```powershell
  python -m unittest discover -s tools/quality -v
  powershell -ExecutionPolicy Bypass -File tools/quality/check-quality.ps1
  ```

### Мутационное тестирование
- **Stryker.NET (`Shard.Compiler`):**
  - Локальный .NET-инструмент описан в [`.config/dotnet-tools.json`](../../.config/dotnet-tools.json) (`dotnet-stryker`), параметры — в [`stryker-config.json`](../../stryker-config.json) (решение `Shard.sln`, проект `Shard.Compiler.csproj`, `perTest` coverage analysis, отчёты `Progress`/`Html`/`Json`/`ClearText` в `StrykerOutput/`).
  - Запуск из корня репозитория:
    ```powershell
    dotnet tool restore
    dotnet stryker
    ```
- **Pitest (`Shard.IntelliJ`):**
  - Плагин `info.solidsoft.pitest` (`1.19.0`, `pitestVersion = "1.22.1"`, `junit5PluginVersion = "1.2.3"`) настроен в [`Shard.IntelliJ/build.gradle.kts`](../../Shard.IntelliJ/build.gradle.kts) для `dev.shard.intellij.*` с `threads = 1` (во избежание конфликтов VFS/индексов `BasePlatformTestCase`), `timeoutConstInMillis = 15000` и форматами вывода `XML`/`HTML` в `Shard.IntelliJ/build/reports/pitest/` (возможные дампы `*.hprof` при OOM-мутантах исключены в `.gitignore`).
  - Запуск:
    ```powershell
    Push-Location Shard.IntelliJ; .\gradlew.bat pitest --console=plain; Pop-Location
    ```

---

## 5. Непрерывная интеграция (`.github/workflows/`)

### Быстрый PR CI ([`.github/workflows/ci.yml`](../../.github/workflows/ci.yml))
Запускается на `ubuntu-latest` при `pull_request` в ветку `main` и вручную через `workflow_dispatch`:
- **Job `dotnet` (.NET `10.0.x`):**
  1. `dotnet build Shard.sln`
  2. `dotnet test Shard.sln --no-build --verbosity minimal --collect:"XPlat Code Coverage" --settings Shard.Tests/coverlet.runsettings --results-directory TestResults/coverlet`
  3. `dotnet run --project Shard.Cli -- main.shard` (CLI smoke run)
  4. `dotnet run --project Shard.SysTests --no-build -- --compiler dotnet --compiler-arg Shard.Cli/bin/Debug/net10.0/shard.dll --tests sys_tests` (системные тесты через стандартный CLI-контракт)
  5. Подготовка и загрузка артефакта `dotnet-coverage` (`coverage.opencover.xml`).
- **Job `intellij-plugin` (Temurin Java `25`, `gradle/actions/setup-gradle@v4`):**
  1. `chmod +x ./gradlew` и `./gradlew test --console=plain` в каталоге `Shard.IntelliJ/` (автоматически формирует `jacocoTestReport.xml`).
  2. Загрузка артефакта `intellij-coverage` (`Shard.IntelliJ/build/reports/jacoco/test/jacocoTestReport.xml`).
- **Job `quality` (`needs: [dotnet, intellij-plugin]`):**
  1. Node.js 22 (`npm ci`) + Python 3.x (`actions/setup-python@v5`).
  2. Скачивание артефактов `dotnet-coverage` и `intellij-coverage`.
  3. `python3 -m unittest discover -s tools/quality -v` — unit-тесты анализатора CRAP.
  4. `npx jscpd --threshold 3` — проверка дублирования (DRY).
  5. `python3 tools/quality/crap_report.py --opencover ... --jacoco ... --top 20 --threshold 10` — публикация сводки и топ-20 методов по CRAP без падения на унаследованном коде.

### Ручное мутационное тестирование ([`.github/workflows/mutation.yml`](../../.github/workflows/mutation.yml))
Запускается только вручную через `workflow_dispatch` (чтобы PR CI оставался быстрым):
- **Job `stryker-dotnet` (.NET `10.0.x`):** `dotnet tool restore` + `dotnet stryker --skip-version-check`, загрузка отчётов `StrykerOutput/**/reports/*.html` и `*.json` как артефакта `stryker-dotnet-report`.
- **Job `pitest-intellij` (Temurin Java `25`):** `./gradlew pitest --console=plain` в `Shard.IntelliJ/`, загрузка `Shard.IntelliJ/build/reports/pitest/` как артефакта `pitest-intellij-report`.
