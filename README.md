# Shard

Компилятор, CLI-раннер, стандартная библиотека и IntelliJ-плагин языка **Shard** (трансляция в C# / `.NET 10`).

## Навигация по документации

| Раздел | Описание |
|---|---|
| [Центр документации](docs/README.md) | Общий индекс документации языка и кодовой базы |
| [Учебные пособия (`shard-v0.2`)](docs/guides/README.md) | Три книги: [Введение для C#/Java/Kotlin](docs/guides/intro/README.md), [Шпаргалка и идиомы](docs/guides/cheatsheet/README.md), [Полный учебник](docs/guides/book/README.md) + [паспорт `shard-v0.2`](docs/guides/checkpoint-v0.2.md) |
| [Сквозной проект `OrderEngine`](examples/order-engine/main.shard) | Многомодульное приложение и набор тестов `*.tests.shard` по канонам `shard-v0.2` |
| [Справочник языка Shard](docs/language/reference.md) | Полная спецификация синтаксиса, типов, capabilities, ошибок, модулей и `test` |
| [Стандартные capabilities](docs/language/standard-capabilities.md) | Системные эффекты (`System`, `Console`, `Clock`, `Random`, `TestRunner`) и ambient-политики (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`) |
| [Архитектура кодовой базы](CODE_DOCS.md) | Карта модулей компилятора, CLI, STL, тестов и IntelliJ-плагина (`docs/architecture/`) |
| [Руководство контрибьютора](AGENTS.md) | Правила сборки, тестирования и сопровождения репозитория |

## Структура решения

```text
Shard/
├── Shard.Compiler/            # Ядро компилятора (.NET 10): Lexing -> Parsing -> Semantics -> CodeGen
│   ├── Ast/                   # Узлы AST (декларации, инструкции, выражения, типы)
│   ├── Lexing/                # Лексический анализатор (ILexer, ShardLexer)
│   ├── Parsing/               # Модульный парсер (ITokenStream, IExpressionParser, IStatementParser, IDeclarationParser, IParser)
│   ├── Semantics/             # Таблица символов, контейнер capabilities, модель mut/inner, null-safety и error-handling
│   ├── CodeGen/               # Генерация C# кода (ITypeMapper, ICaptureAnalyzer, ICodeEmitter, ShardCSharpEmitter)
│   └── Pipeline/              # Фасад пайплайна компиляции (IShardCompiler, ShardCompiler)
├── Shard.Cli/                 # Консольный раннер, AstPrinter и стандартная библиотека (stl/**/*.shard)
├── Shard.Tests/               # Unit- и интеграционные тесты (xUnit + Roslyn in-memory compilation)
├── Shard.IntelliJ/            # Плагин для IntelliJ IDEA (лексер, PSI-парсер, аннотатор, форматер)
├── tools/quality/             # Анализ качества кода: CRAP (crap_report.py, check-quality.ps1) + DRY (jscpd)
├── .github/workflows/         # GitHub Actions: PR CI + DRY/CRAP (ci.yml) и ручное мутационное тестирование (mutation.yml)
├── docs/
│   ├── README.md              # Индекс документации
│   ├── language/              # Спецификация языка и стандартных capabilities
│   └── architecture/          # Архитектурная документация по подсистемам кода
├── CODE_DOCS.md               # Точка входа в архитектурную документацию
└── AGENTS.md                  # Процессы разработки и чеклисты для агентов
```

## Пайплайн компиляции

1. **Lexing (`ILexer`)** — преобразует исходный код в поток `Token` (включая `char`-литералы, строковую интерполяцию, пути `import` и схлопывание переводов строк).
2. **Parsing (`IParser`)** — строит `CompilationUnit` с помощью Pratt-парсера выражений и разделённых парсеров инструкций и объявлений.
3. **Semantics (`ISymbolTable`, `ICapabilityContainer`, `ISemanticAnalyzer`)** — регистрирует символы с учётом namespace и `import`, проверяет потоки capabilities (`use`/`revoke`/`with`/`uses`), модель `mut`/`inner`, `T?` и smart-casts, `T or E` и `or`, `data`-типы, библиотеки и `select`, дженерики с ограничениями, апкасты `as`, проверки `is`, перегрузки, локальные функции и `test`.
4. **CodeGen (`ICodeEmitter`)** — генерирует C#-код (`CompileMode.Run` или `CompileMode.Test`) с прокси-делегациями, захватом контекста в анонимных реализациях, `ShardOption<T>`, `ShardResult<T, E>`, интринсиками `String`/`RawArray`, ambient-дефолтами и рантайм-адаптерами (`__RuntimeConsole`, `__RuntimeClock`, `__RuntimeSystem`, `__ShardTests`).

## Команды (Windows PowerShell)

```powershell
# Сборка решения и прогон .NET-тестов
dotnet build
dotnet test --verbosity minimal

# Запуск программы на Shard или печать AST
dotnet run --project Shard.Cli -- main.shard
dotnet run --project Shard.Cli -- --ast main.shard
dotnet run --project Shard.Cli -- <path-to-file.shard>

# Запуск встроенных test-блоков (включая *.tests.shard)
dotnet run --project Shard.Cli -- --test Shard.Cli\stl\collections

# Тесты IntelliJ-плагина (автоматически формируют JaCoCo-отчёт)
Push-Location Shard.IntelliJ; .\gradlew.bat test --console=plain; $code = $LASTEXITCODE; Pop-Location; exit $code

# Проверка DRY и CRAP (jscpd + Coverlet OpenCover + JaCoCo)
npm.cmd ci
npx.cmd jscpd --threshold 3
python -m unittest discover -s tools/quality -v
powershell -ExecutionPolicy Bypass -File tools/quality/check-quality.ps1

# Мутационное тестирование (.NET Stryker и IntelliJ Pitest)
dotnet tool restore; dotnet stryker
Push-Location Shard.IntelliJ; .\gradlew.bat pitest --console=plain; $code = $LASTEXITCODE; Pop-Location; exit $code
```

Подробнее о тестовых наборах, метриках качества (CRAP, DRY), мутационном тестировании и CI workflows (`ci.yml`, `mutation.yml`) см. в [Тестирование, верификация и CI](docs/architecture/tests-and-verification.md).
