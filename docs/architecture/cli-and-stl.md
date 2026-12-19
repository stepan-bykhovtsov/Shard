# CLI-раннер и стандартная библиотека (`Shard.Cli/`)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · [CodeGen](codegen-csharp.md) · CLI и STL · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

## 1. Консольный раннер (`Shard.Cli/`)

- [`Program.cs`](../../Shard.Cli/Program.cs) — настраивает UTF-8 кодировку консоли (`Console.OutputEncoding` / `Console.InputEncoding`) и делегирует запуск в `ShardCliRunner.Run(args, Console.In, Console.Out, Console.Error)`.
- [`ShardCliRunner.cs`](../../Shard.Cli/ShardCliRunner.cs):
  - Направляет подкоманды `build`, `run`, `--help`/`-h` в [`StandardCliDispatcher`](../../Shard.Cli/StandardCliDispatcher.cs), а для совместимости сохраняет legacy-режимы `Run`, `Ast`, `Test` (по умолчанию [`main.shard`](../../Shard.Cli/main.shard)).
- [`StandardCliDispatcher.cs`](../../Shard.Cli/StandardCliDispatcher.cs) и [`DiagnosticFormatter.cs`](../../Shard.Cli/DiagnosticFormatter.cs):
  - Реализуют [стандартный контракт CLI](../testing/compiler-cli-contract.md): `shard build <project-dir> [-o|--out <output-dir>]`, `shard run <project-dir>` и `shard run --artifact <output-dir>`.
  - Форматируют диагностики, `ParseException` и ошибки CLI в единый вид `error[CODE]: location: message` / `warning[CODE]: location: message`.
- [`ShardSourceCollector.cs`](../../Shard.Cli/ShardSourceCollector.cs):
  - Определяет базовую директорию (`Shard.Cli`, текущая рабочая директория или поиск `Shard.Cli/stl` вверх от бинарника).
  - **Загрузка STL и разрешение импортов:** автоматически собирает все `*.shard` из `stl/` рекурсивно (исключая `*.tests.shard` в обычном режиме и подключая их в режиме `--test`), вычисляет относительные пути модулей (`stl/collections/list.shard` и т. д.) и при запуске одного `.shard`-файла транзитивно подгружает файлы/папки, указанные в `import`.
  - Метод `CollectProject(...)` используется в `build`/`run` для сборки всех `*.shard` файлов внутри директории проекта (исключая `*.tests.shard`, `bin`, `obj`, `.git` и выходной каталог `-o`).
- [`TempProjectRunner.cs`](../../Shard.Cli/TempProjectRunner.cs):
  - `BuildArtifact(...)` собирает временный `.csproj` (`net10.0`) в `%TEMP%\shard-cli-build\<guid>` через `dotnet build -o <outputDir>`, пишет `shard-artifact.json` и хост `__ShardCliHost` (настраивает UTF-8, перехватывает `ShardPanicException` и выводит `panic: <message>` с кодом выхода `101`; для библиотечных проектов без `main()` собирает `Library`).
  - `RunArtifact(...)` запускает собранный артефакт через `dotnet <entryAssembly>` с чистым пробросом `stdin`/`stdout`/`stderr`.
  - `Execute(...)` сохраняет legacy-запуск через `dotnet run` с `__ShardCliConsoleEncodingInitializer`.
- Модульный дампер AST (`AstPrinter`):
  - [`AstPrinter.cs`](../../Shard.Cli/AstPrinting/AstPrinter.cs) — фасад печати `CompilationUnit` и токенов.
  - [`AstFormatHelpers.cs`](../../Shard.Cli/AstPrinting/AstFormatHelpers.cs) — форматирование модификаторов, отступов и списков параметров/типов (`TypeRef`, `CapabilityRequirement`).
  - [`AstDeclarationPrinter.cs`](../../Shard.Cli/AstPrinting/AstDeclarationPrinter.cs) — печать `InterfaceDecl`, `LibraryDecl`, `ImplementationDecl`, `DataDecl`, `ErrorDecl`, `FunctionDecl`, `TopLevelUseDecl`, `TestDecl`.
  - [`AstStatementPrinter.cs`](../../Shard.Cli/AstPrinting/AstStatementPrinter.cs) — печать всех `Stmt` (включая `LocalFunctionStmt`, `TestStmt`, `UseStmt`, `RevokeStmt`, `SelectStmt`, циклы и ветвления).
  - [`AstExpressionPrinter.cs`](../../Shard.Cli/AstPrinting/AstExpressionPrinter.cs) — печать всех `Expr`.

---

## 2. Стандартная библиотека (`Shard.Cli/stl/`)

### Коллекции (`stl/collections/`)
- [`collections.shard`](../../Shard.Cli/stl/collections/collections.shard):
  - `Iterator<T>` (`hasNext() -> bool`, `mut fun next() -> T`), `Iterable<T>` (`iterator() -> mut Iterator<T>`), `Sized` (`size()`, `isEmpty()`).
  - Базовые capability-интерфейсы: `Eq<T>`, `Hash<T>`, `Ord<T>` (`compare(T? a, T? b)`), `Display<T>`.
  - `Collection<T> : Iterable<T>, Sized` (`contains(T item) with Eq<T> -> bool`), `Indexed<T, K>` (`get(K) -> T`, `getOrNull(K) -> T?`).
- [`array.shard`](../../Shard.Cli/stl/collections/array.shard):
  - `interface RawArray<T>` (`length()`, `get(int)`, `mut fun set(int, T)`) и `library RawArray` (`alloc<T>`, `filled<T>`, `copy<T>` — понижаются интринсиками компилятора).
- [`list.shard`](../../Shard.Cli/stl/collections/list.shard):
  - `interface List<T> : Collection<T>, Indexed<T, int>`, реализация `Array<T>:List<T>` на `RawArray<T?>` с динамическим расширением, анонимным `Iterator<T> { ... }` и фабрикой `library List` (`empty<T>() -> mut List<T>`, `orderedEq<T>()`).
- [`set.shard`](../../Shard.Cli/stl/collections/set.shard):
  - `interface Set<T> : Collection<T>`, open-addressing хэш-таблица `Hash<T>:Set<T> uses Hash<T>, Eq<T>` (с tombstones, `rehash`, анонимным `Iterator<T> { ... }`) и `library Set` (`empty<T>() with Hash<T>, Eq<T> -> mut Set<T>`).
- [`map.shard`](../../Shard.Cli/stl/collections/map.shard):
  - `data MapEntry<K, V>`, `interface Map<K, V> : Iterable<MapEntry<K, V>>, Sized, Indexed<V, K>`, open-addressing реализация `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>` (включая `keys()`, `values()` как анонимные `Iterable`) и `library Map` (`empty<K, V>()`).
- [`list.tests.shard`](../../Shard.Cli/stl/collections/list.tests.shard):
  - Набор тестов для `List<T>` (исключён из автозагрузки в обычном режиме по маске `*.tests.shard`, выполняется в `--test`).

### Строки, система, рефлексия, тестирование и утилиты
- [`string/string.shard`](../../Shard.Cli/stl/string/string.shard):
  - Подключает `import stl/collections/array`; интринсик-декларация `library String` (`"DONE BY COMPILER"` для фабрик, парсинга `parseInt`/`parseDouble`/`parseBool -> T?`, `join`, `concat`, `compare`, `equalsIgnoreCase`) и справочный комментарий методов экземпляра `string`.
- [`system/clock.shard`](../../Shard.Cli/stl/system/clock.shard), [`system/console.shard`](../../Shard.Cli/stl/system/console.shard), [`system/system.shard`](../../Shard.Cli/stl/system/system.shard):
  - Контракты `Clock`, `ConsoleInput`, `ConsoleOutput`, `Console : ConsoleInput, ConsoleOutput` и `System` (в сгенерированном коде подставляются системные реализации `__Runtime*`).
- [`reflection/compiler.shard`](../../Shard.Cli/stl/reflection/compiler.shard) & [`reflection/codec.shard`](../../Shard.Cli/stl/reflection/codec.shard):
  - Ambient capability `interface Compiler` (`getMyArgumentName(int argumentNo) -> string`, `getMyArgumentExpression(int argumentNo) -> string`, `getTypeName<T>() -> string` — без `System.Reflection`).
  - Структурные ambient capabilities `Encode<T>` / `Decode<T>`, потоковые контракты `Encoder`/`StructEncoder`/`SeqEncoder`/`MapEncoder`, `Decoder`/`StructDecoder`/`SeqDecoder`/`MapDecoder` и `error DecodeError`.
- [`testing/test_runner.shard`](../../Shard.Cli/stl/testing/test_runner.shard) & [`testing/expectations.shard`](../../Shard.Cli/stl/testing/expectations.shard):
  - `interface TestRunner` (`mut fun assert(string statement, string message, bool pass)`).
  - `interface GeneralExpectation<T>`, `interface CollectionExpectation<V, T: Collection<V>> : GeneralExpectation<T>`, реализации `Default<...>` и `library Expect` (`expect<T>`, `expectCollection<V, T: Collection<V>>`).
- [`util/random.shard`](../../Shard.Cli/stl/util/random.shard):
  - Подключает `import stl/system/clock`; `interface Random`, PRNG `Seeded:Random(int seed)` и композитная реализация `Clocked:Random uses Clock` (`by Seeded:Random(Clock.now())`).
