# AGENTS.md

Руководство по процессам разработки, сборки, тестирования и сопровождения репозитория **Shard** для агентов и контрибьюторов.

---

## 1. Обзор репозитория

Репозиторий состоит из четырёх основных компонентов и документации:

| Путь | Назначение | Стек / Target |
|---|---|---|
| `Shard.Compiler/` | Ядро фронтенда Shard (lexer, AST, parser, semantics, pipeline, `IBackendEmitter`) | C# / `.NET 10` (`net10.0`) |
| `Shard.Backend.C/` | Основной ISO C11 backend (`Ir/`, C11-эмиттер и встроенный рантайм `Runtime/`) | C# / `.NET 10` + ISO C11 |
| `Shard.Backend.CSharp/` | Deprecated и **замороженный** C# backend (`[Obsolete]`, `--backend csharp` только для старого паритета — **не допиливать под новые фичи**) | C# / `.NET 10` |
| `Shard.Cli/` | Консольный раннер, `--ast` дампер (`AstPrinter`) и стандартная библиотека (`std/**/*.shard`) | C# / `.NET 10` |
| `Shard.Tests/` | Unit- и end-to-end интеграционные тесты (xUnit + компиляция и запуск сгенерированного C# через Roslyn) | xUnit / `net10.0` |
| `Shard.IntelliJ/` | Плагин для IntelliJ IDEA (лексер, PSI-парсер, семантический аннотатор, подсветка, форматер) | Kotlin / Gradle / IntelliJ Platform (`sinceBuild = 262`) |
| `tools/quality/` | Локальные и CI-инструменты контроля качества (CRAP по OpenCover/JaCoCo, DRY через `jscpd`) | Python 3 / PowerShell / Node.js |
| `docs/` | Документация ([docs/README.md](docs/README.md)), спецификация языка ([docs/language/reference.md](docs/language/reference.md)) и стандартных capabilities ([docs/language/standard-capabilities.md](docs/language/standard-capabilities.md)) | Markdown |
| `CODE_DOCS.md`, `docs/architecture/` | Архитектурная документация кодовой базы | Markdown |

---

## 2. Окружение и команды

Оболочка по умолчанию на Windows в этом репозитории — **Windows PowerShell 5.1**:
- Для последовательного запуска команд используйте `;` и проверку `$LASTEXITCODE`, а не `&&` / `||`.
- Не полагайтесь на Unix-утилиты (`grep`, `head`, `tail`, `rm -rf`) — используйте PowerShell-командлеты (`Select-String`, `Get-ChildItem`, `Get-Content`).

### Сборка и запуск тестов .NET (`Shard.Compiler`, `Shard.Cli`, `Shard.Tests`)

```powershell
# Сборка всего .NET-решения (Shard.sln)
dotnet build

# Полный прогон unit + integration тестов
dotnet test --verbosity minimal

# Фильтрованный запуск конкретного теста/класса
dotnet test --verbosity minimal --filter "FullyQualifiedName~CapabilityPolicyAndOptionTests"
```

### Запуск программ и AST через CLI (`Shard.Cli`)

`ShardCliRunner` автоматически подгружает STD-файлы из `Shard.Cli/std/**/*.shard` (исключая `*.tests.shard`), определяет рабочую директорию (`Shard.Cli/` или текущую) и либо выводит AST, либо генерирует C# и запускает сборку/выполнение через `dotnet run` во временном каталоге `%TEMP%\shard-cli-build\<guid>`.

```powershell
# Собрать и выполнить main.shard (по умолчанию берётся main.shard в Shard.Cli)
dotnet run --project Shard.Cli -- main.shard

# Выполнить произвольный .shard-файл (относительно рабочей директории Shard.Cli)
dotnet run --project Shard.Cli -- path\to\file.shard

# Распечатать токены/AST без кодогенерации и запуска
dotnet run --project Shard.Cli -- --ast main.shard

# Запустить тесты (включая файлы *.tests.shard)
dotnet run --project Shard.Cli -- --test path\to\tests
```

### Сборка и тесты IntelliJ-плагина (`Shard.IntelliJ`)

```powershell
# Прогон всех тестов плагина (лексер, PSI-парсер, аннотатор, форматер, редактор)
Push-Location Shard.IntelliJ; .\gradlew.bat test --console=plain; $code = $LASTEXITCODE; Pop-Location; exit $code

# Сборка дистрибутива плагина
Push-Location Shard.IntelliJ; .\gradlew.bat buildPlugin --console=plain; Pop-Location

# Запуск песочницы IntelliJ IDEA с плагином
Push-Location Shard.IntelliJ; .\gradlew.bat runIde; Pop-Location
```

> **Требования `Shard.IntelliJ`:** `build.gradle.kts` настроен на `jvmToolchain(25)`, `org.jetbrains.kotlin.jvm` `2.4.0`, `org.jetbrains.intellij.platform` `2.20.1`, `intellijIdea("2026.2.4")`. При отсутствии локального кэша Gradle/IntelliJ первый запуск может требовать доступ к сети.

### Качество кода и мутационное тестирование (CRAP, DRY, Stryker.NET, Pitest)

- **DRY (дублирование кода — [`jscpd`](.jscpd.json) / [`package.json`](package.json)):**
  - Анализирует `Shard.Compiler`, `Shard.Cli`, `Shard.IntelliJ/src/main` (`minTokens: 50`, `minLines: 5`, `similarity: 0.8`, порог `threshold: 3`%).
  ```powershell
  # Первичная установка зависимостей (один раз)
  npm.cmd ci

  # Проверка дублирования с порогом 3%
  npx.cmd jscpd --threshold 3
  ```
- **CRAP ([`tools/quality/crap_report.py`](tools/quality/crap_report.py) и [`tools/quality/check-quality.ps1`](tools/quality/check-quality.ps1)):**
  - Считает `CRAP(m) = comp(m)^2 * (1 - cov(m))^3 + comp(m)` по отчётам Coverlet OpenCover ([`Shard.Tests/coverlet.runsettings`](Shard.Tests/coverlet.runsettings)) и JaCoCo (`Shard.IntelliJ/build/reports/jacoco/test/jacocoTestReport.xml`, генерируется автоматически после `test`).
  ```powershell
  # Unit-тесты скрипта crap_report.py
  python -m unittest discover -s tools/quality -v

  # Сводный прогон DRY + dotnet test (OpenCover) + CRAP (OpenCover + JaCoCo при наличии)
  powershell -ExecutionPolicy Bypass -File tools/quality/check-quality.ps1

  # Только расчёт CRAP без повторного запуска тестов и DRY
  powershell -ExecutionPolicy Bypass -File tools/quality/check-quality.ps1 -SkipTests -SkipDry -Top 20 -CrapThreshold 10
  ```
- **Мутационное тестирование:**
  - **.NET (`Stryker.NET`):** локальный манифест [`.config/dotnet-tools.json`](.config/dotnet-tools.json) (`dotnet-stryker`) и конфигурация [`stryker-config.json`](stryker-config.json) (таргет `Shard.Compiler.csproj` через `Shard.sln`, отчёты в `StrykerOutput/` — игнорируются Git).
    ```powershell
    dotnet tool restore
    dotnet stryker
    # Точечный прогон по конкретному файлу:
    dotnet stryker -m Lexing/KeywordTable.cs
    ```
  - **IntelliJ-плагин (`Pitest`):** настроен в `Shard.IntelliJ/build.gradle.kts` (`threads = 1`, `timeoutConstInMillis = 15000`, XML/HTML-отчёты в `Shard.IntelliJ/build/reports/pitest/`, возможные `*.hprof` при OOM-мутантах игнорируются в `.gitignore`).
    ```powershell
    Push-Location Shard.IntelliJ; .\gradlew.bat pitest --console=plain; $code = $LASTEXITCODE; Pop-Location; exit $code
    ```
- **CI Workflows:**
  - [`.github/workflows/ci.yml`](.github/workflows/ci.yml) (`pull_request` в `main` и `workflow_dispatch`): job `dotnet` (сборка, тесты с OpenCover, CLI smoke run), `intellij-plugin` (`./gradlew test --console=plain` + JaCoCo) и `quality` (`unittest` на `tools/quality`, `npx jscpd --threshold 3`, отчёт `crap_report.py` по артефактам обоих покрытий).
  - [`.github/workflows/mutation.yml`](.github/workflows/mutation.yml) (только `workflow_dispatch`, чтобы не замедлять PR CI): job `stryker-dotnet` (`dotnet tool restore` + `dotnet stryker --skip-version-check`) и `pitest-intellij` (`./gradlew pitest --console=plain`) с загрузкой отчётов как артефактов.

---

## 3. Критические особенности и контракты кодовой базы

1. **Warnings = Errors в `Shard.Tests` (`ShardTestHarness`)**
   `ShardTestHarness.CompileCSharpToAssembly` компилирует сгенерированный C# через Roslyn в памяти и **падает на любом предупреждении C#** (`warnings.Count > 0`).
   - В `ShardCSharpEmitter` включён `#nullable enable` и `#pragma warning disable CS0162` (для паттерна `while (true)` с недостижимым завершающим `return`).
   - Имена `data`-типов в тестах называйте с заглавной буквы (`User`, а не `user`), иначе Roslyn выдаст предупреждение `CS8981`.

2. **STD-файлы и `*.tests.shard`**
   - Все боевые `.shard`-файлы в `Shard.Cli/std/**` автоматически подключаются и в CLI (`ShardCliRunner`), и в тестах (`ShardTestHarness`, `CSharpCodeGenAndPipelineTests`).
   - Файлы `*.tests.shard` (например `Shard.Cli/std/collections/list.tests.shard`) намеренно исключены из автозагрузки STD, чтобы черновики будущих тестов не ломали парсер. Сохраняйте этот фильтр при любых изменениях загрузки STD.
   - `Shard.Cli/std/string/string.shard` содержит интринсик-заглушку `library String` и закомментированную документацию методов `string` (`DONE BY COMPILER`). В `CSharpCodeGenAndPipelineTests.EndToEnd_SystemAndUtilStd_RuntimeShims_And_MemberWithCapabilities_ExecuteCorrectly` она фильтруется явно; `ShardTestHarness` подключает её вместе с остальной STD.

3. **Составные имена реализаций и библиотек (`Impl:Interface`, `Lib:Interface`)**
   - Именованные реализации хранятся в `SymbolTable.Implementations` под ключом `Impl:Interface` (`__Impl_<Impl>_<Iface>` в C#). `Impl` без `:Interface` не является именем типа.
   - Библиотеки с интерфейсом (`library Fast:Math`) хранятся под ключом `Lib:Interface` (`__Lib_<Lib>_<Iface>` в C#), а самостоятельные (`library Lists`) — под `<Lib>`.
   - В `library` и `library interface` запрещены любые изменяемые члены (`var`, `mut`, `mut var`, `mut val`, `mut <Type>`, `mut fun`). Статические поля генерируются как `public static readonly`.
   - `uselib Fast:Math` действует в текущем лексическом блоке и связывает интерфейс `Math` с выбранной библиотекой (ключевое слово `select` зарезервировано для конкурентности).

4. **Типы `T?`, дженерики и capabilities**
   - Nullable generic type parameter `T?` внутри дженерик-типов/функций отображается на `ShardOption<T>` (`Some(null)` допустим для `T = string?`/`int?`, в отличие от `None`).
   - Контекстные зависимости (`use` / `revoke` / `with` / `uses` / `uselib`) строго ограничены лексическим блоком; ambient-дефолты (`Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>`) эмитятся через `CSharpAmbientDefaultsEmitter` только если реально использовались.

5. **Структура директорий и namespaces (лимит файлов в папке)**
   - В одной директории должно быть **не более 10 файлов** (не считая вложенных подпапок).
   - **Ориентир — порядка 5–6 файлов** в папке, однако **ключевая цель — связность (cohesion) и логичность разбиения**, а не механическое дробление.
   - Имена C# `namespace` и Kotlin `package` должны соответствовать пути директории (например: `Shard.Compiler.Semantics.Types`, `Shard.Compiler.CodeGen.Expressions`, `Shard.Cli.AstPrinting`, `dev.shard.intellij.psi.parser`).

---

## 4. Чеклист при изменении языка или компилятора

Если вы добавляете или меняете синтаксическую конструкцию, правило семантики или конструкцию STD, пройдите все слои:

1. **Лексика (`Shard.Compiler/Lexing/`)**: `Token.cs`, `KeywordTable.cs`, `ShardLexer.cs`.
2. **AST (`Shard.Compiler/Ast/`) + принтер**: `AstBase.cs`, `Declarations.cs`, `Statements.cs`, `Expressions.cs` и `Shard.Cli/AstPrinting/AstPrinter.cs`.
3. **Парсер (`Shard.Compiler/Parsing/`)**: `ShardParser.cs`, `TokenStream.cs`, `Structure/` (`DeclarationParser.cs`, `StatementParser.cs`, `TypeRefParser.cs`), `Expressions/` (`ExpressionParser.cs`, `OperatorPrecedenceTable.cs`).
4. **Семантика (`Shard.Compiler/Semantics/`)**: `ShardSemanticAnalyzer.cs`, `SemanticScope.cs`, `FlowNarrowing.cs`, `Symbols/` (`SymbolTable.cs`), `Types/` (`TypeCompatibility.cs`, `GenericTypeSubstitution.cs`), `Capabilities/` (`CapabilityContainer.cs`), `Calls/`, `Expressions/` (`ExpressionTypeAnalyzer.cs`, `OrElseAnalyzer.cs`), `Statements/` (`StatementAnalyzer.cs`, `ReturnValidator.cs`).
5. **Кодогенерация (`Shard.Backend.C/` — единственный активный backend)**: реализуйте все новые фичи только в `Shard.Backend.C/` (`Ir/`, `CEmissionState.cs`, `CTypeEmitter.cs`, `CAmbientEmitter.cs`, `CCallEmitter.cs`, `CExpressionEmitter.cs`, `CStatementEmitter.cs`, `CImplAndLambdaEmitter.cs`, `Adt/`, `Concurrency/`, `ShardCEmitter.cs`, `Runtime/`).
   - **`Shard.Backend.CSharp/` помечен `[Obsolete]` и заморожен — НЕ допиливайте его под новые фичи языка, семантики или STD.** Менять его допустимо только минимально (например, `null!`-заглушка или фильтр `IsC11OnlyStdSymbol`), если правка `Shard.Compiler` или `Shard.Cli/std/**` ломает сборку решения или существующие тесты паритета.
6. **STD и спецификация**: `Shard.Cli/std/**/*.shard`, [docs/language/reference.md](docs/language/reference.md), [docs/language/standard-capabilities.md](docs/language/standard-capabilities.md).
7. **IntelliJ-плагин (`Shard.IntelliJ/`)**: синхронизируйте `ShardTokenTypes.kt`, `ShardLexer.kt`/`LexerState.kt`, `psi/` (`ShardElementTypes.kt`, `ShardPsiElements.kt`), `psi/parser/` (`ShardParser.kt` и подпарсеры), `ShardAnnotator.kt`, `ShardFormattingModelBuilder.kt` и тесты в `Shard.IntelliJ/src/test/`.
8. **Документация кода**: при изменении архитектуры или добавлении новых модулей обновляйте [CODE_DOCS.md](CODE_DOCS.md) и соответствующие файлы в `docs/architecture/` (индекс: [docs/README.md](docs/README.md)).

---

## 5. Правила проверки перед завершением задачи

- После любых правок компилятора/STD/тестов обязательно запускайте `dotnet test --verbosity minimal` (все тесты должны проходить с `0` ошибок).
- После любых правок `Shard.IntelliJ/` обязательно запускайте `.\gradlew.bat test --console=plain` в каталоге `Shard.IntelliJ`.
- Если правили `Shard.Cli/` или `main.shard`, проверьте запуск `dotnet run --project Shard.Cli -- main.shard`.
- Если правили `tools/quality/` или качественные конфиги/CI, запустите `python -m unittest discover -s tools/quality -v` и `npx.cmd jscpd --threshold 3` (при установленном `node_modules/`).
- После успешной проверки обязательно зафиксируйте изменения коммитом в ветке `dev` или `feature/<name>` по правилам раздела 6.
- В итоговом отчёте указывайте только реально проверенные файлы, символы, хеш коммита/ветку и наблюдаемые результаты последних прогонов тестов.

---

## 6. Git-процесс для агентов (ветки и коммиты)

### Обязательные правила ветвления

- **Никогда не коммитьте напрямую в `main` или `master` при выполнении задач.**
- После **каждой завершённой задачи** агент **ОБЯЗАН** закоммитить свои изменения в ветку `dev` или `feature/<name>`.
- Перед первым коммитом проверьте текущую ветку. Если вы находитесь на `main`/`master` (или в `detached HEAD`), сначала создайте/переключитесь на рабочую ветку.
- **Именование веток:**
  - `dev` — интеграционная ветка разработки (когда задача явно выполняется в `dev`).
  - `feature/<name>` — предпочтительный формат для задач, фич и рефакторингов в `kebab-case` (например: `feature/ci-cli-agents`, `feature/nullable-checks`).
- Не выполняйте `git push` без явного запроса пользователя.

### Рабочий процесс в Windows PowerShell 5.1

Помните, что в PowerShell 5.1 нельзя использовать `&&` и `||` — разделяйте команды через `;` и проверяйте `$LASTEXITCODE`.

```powershell
# 1. Проверить текущую ветку и рабочее дерево
git branch --show-current; git status

# 2. Создать и переключиться на feature/<name> (или переключиться на dev)
git checkout -b feature/<name>; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# либо для существующей ветки dev:
# git checkout dev; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 3. Проверить изменения и добавить файлы в индекс
git status; git diff
git add <files>; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 4. Защита от случайного коммита в main/master и создание коммита
$branch = git branch --show-current
if ($branch -eq "main" -or $branch -eq "master") { throw "Запрещено коммитить напрямую в $branch" }
git commit -m "<краткий заголовок>" -m "Why: <зачем сделано изменение>" -m "What changed: <что изменено>" -m "How verified: <команды и результаты проверок>"; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
```

### Требования к сообщению коммита

Каждый коммит обязан содержать понятное описание в следующем формате:

1. **Заголовок (subject)**: краткое повелительное резюме (до ~72 символов).
2. **Why**: причина изменения (какая проблема решалась или какое требование выполнялось).
3. **What changed**: конкретный перечень затронутых компонентов, файлов или контрактов.
4. **How verified**: точные команды проверки и их фактические результаты (например, `dotnet test --verbosity minimal` — 238 passed, 0 failed; `dotnet run --project Shard.Cli -- main.shard` — exit 0).
