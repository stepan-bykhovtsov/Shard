# Shard

Компилятор и CLI-раннер языка Shard (трансляция в C# / .NET 10).

## Структура решения

```text
Shard/
├── Shard.Compiler/       # Ядро компилятора (библиотека)
│   ├── Ast/              # Узлы AST (декларации, инструкции, выражения, типы)
│   ├── Lexing/           # Лексический анализатор (ILexer, ShardLexer)
│   ├── Parsing/          # Модульный парсер (ITokenStream, IExpressionParser, IStatementParser, IDeclarationParser, IParser)
│   ├── Semantics/        # Таблица символов, контейнер capabilities и семантический анализ
│   ├── CodeGen/          # Генерация C#-кода (ITypeMapper, ICaptureAnalyzer, ICodeEmitter, ShardCSharpEmitter)
│   └── Pipeline/         # Фасад пайплайна компиляции (IShardCompiler, ShardCompiler)
├── Shard.Cli/            # Консольный раннер, AstPrinter и стандартная библиотека (stl/*.shard)
├── Shard.Tests/          # Unit- и интеграционные тесты (xUnit + Roslyn in-memory compilation)
└── docs/
    └── language.md       # Справочник возможностей языка Shard с примерами
```

## Пайплайн компиляции

1. **Lexing (`ILexer`)** — преобразует исходный код в поток `Token` (включая строковую интерполяцию и схлопывание переводов строк).
2. **Parsing (`IParser`)** — строит `CompilationUnit` с помощью Pratt-парсера выражений и разделённых парсеров инструкций и объявлений.
3. **Semantics (`ISymbolTable`, `ICapabilityContainer`, `ISemanticAnalyzer`)** — регистрирует символы, проверяет потоки capabilities (`use`/`revoke`/`with`/`uses`), композиты, апкасты `as`, проверки `is` и полноту реализаций.
4. **CodeGen (`ICodeEmitter`)** — генерирует C# 10+ код с прокси-делегациями, захватом контекста в анонимных реализациях и рантайм-адаптерами (`__RuntimeConsole`, `__RuntimeClock`, `__RuntimeSystem`).

## Команды

```powershell
dotnet build
dotnet test
dotnet run --project Shard.Cli -- --ast sample1.shard
dotnet run --project Shard.Cli -- <path-to-file.shard>
```
