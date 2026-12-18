# CODE_DOCS — Архитектура и документация кода Shard

Этот документ служит точкой входа в документацию кодовой базы репозитория **Shard**. Детальное описание подсистем вынесено в структурированный каталог [`code_cods/`](code_cods/).

## Карта проекта

```text
Shard/
├── Shard.Compiler/        # Библиотека компилятора (.NET 10): Lexing -> Parsing -> Semantics -> CodeGen
├── Shard.Cli/             # CLI-раннер (AstPrinter + компиляция/запуск C#) и STL (stl/**/*.shard)
├── Shard.Tests/           # Unit- и интеграционные тесты (xUnit + Roslyn in-memory compilation)
├── Shard.IntelliJ/        # Плагин для IntelliJ IDEA (Kotlin, Gradle, IntelliJ Platform SDK)
├── docs/                  # Пользовательская спецификация языка и стандартных capabilities
├── code_cods/             # Структурированная документация по модулям кода
├── AGENTS.md              # Процессы разработки, команды сборки/тестирования и чеклисты для агентов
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
        ▼  ShardCSharpEmitter.Emit(symbols, options)   [Run или Test режим; если нет Error и !skipCodeGen]
  C# исходник (namespace ShardApp; в Test-режиме — раннер __ShardTests)
        │
        ├── ShardTestHarness (тесты): Roslyn CSharpCompilation -> Assembly -> Program.main(...)
        └── ShardCliRunner (CLI): %TEMP%/shard-cli-build/<guid> -> dotnet run
```

## Разделы в `code_cods/`

| Документ | Содержание |
|---|---|
| [Пайплайн, лексер, AST и парсер](code_cods/compiler-pipeline-and-ast.md) | Фасад `ShardCompiler`, лексер с интерполяцией строк и сжатием переносов строк, узлы AST (`AstBase`, `Declarations`, `Statements`, `Expressions`), Pratt- и рекурсивные парсеры |
| [Семантический анализ и система типов](code_cods/semantics-and-type-system.md) | `SymbolTable`, `ShardType`, правила совместимости и дженериков, `CapabilityContainer`, `select`, `mut`/`inner`, `OrElseAnalyzer`, `FlowNarrowing`, `ReturnValidator`, `ForInPlan` |
| [Генерация C# кода и рантайм](code_cods/codegen-csharp.md) | `ShardCSharpEmitter`, маппинг имён (`__Impl_*`, `__Lib_*`, `__AnonImpl_*`), понижение выражений (`CSharpExpressionLowerer`), захваты (`CaptureAnalyzer`), `ShardOption<T>`, `ShardResult<T, E>`, `__ShardRuntime`, ambient capabilities |
| [CLI-раннер и стандартная библиотека (STL)](code_cods/cli-and-stl.md) | `ShardCliRunner`, `AstPrinter`, загрузка STL (исключение `*.test.shard`), модули `collections`, `string`, `system`, `util` |
| [Плагин для IntelliJ IDEA](code_cods/intellij-plugin.md) | Архитектура `Shard.IntelliJ`: лексер состояний, PSI-парсер и узлы PSI, `ShardAnnotator`, подсветка, форматер и поддержка редактора |
| [Тестирование и верификация](code_cods/tests-and-verification.md) | Организация `Shard.Tests` (Unit + Integration), `ShardTestHarness` с проверкой предупреждений как ошибок, а также набор тестов `Shard.IntelliJ` |

## Связанная документация языка

- [Спецификация языка Shard](docs/language.md)
- [Стандартные capability-интерфейсы (`Eq`, `Hash`, `Ord`, `Display`)](docs/standard-capabilities.md)
- [Инструкции и процессы репозитория](AGENTS.md)
