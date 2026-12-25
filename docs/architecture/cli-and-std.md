# CLI-раннер и стандартная библиотека (`Shard.Cli/`)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · [CodeGen (C11)](codegen-c-design.md) · [CodeGen (C#)](codegen-csharp.md) · CLI и STD · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

## 1. Консольный раннер (`Shard.Cli/`)

- [`Program.cs`](../../Shard.Cli/Program.cs) — настраивает UTF-8 кодировку консоли (`Console.OutputEncoding` / `Console.InputEncoding`) и делегирует запуск в `ShardCliRunner.Run(args, Console.In, Console.Out, Console.Error)`.
- [`ShardCliRunner.cs`](../../Shard.Cli/ShardCliRunner.cs):
  - Направляет подкоманды `build`, `run`, `--help`/`-h` в [`StandardCliDispatcher`](../../Shard.Cli/StandardCliDispatcher.cs), а для совместимости сохраняет legacy-режимы `Run`, `Ast`, `Test` (по умолчанию [`main.shard`](../../Shard.Cli/main.shard)).
- [`StandardCliDispatcher.cs`](../../Shard.Cli/StandardCliDispatcher.cs) и [`DiagnosticFormatter.cs`](../../Shard.Cli/DiagnosticFormatter.cs):
  - Реализуют [стандартный контракт CLI](../testing/compiler-cli-contract.md): `shard build <project-dir> [-o|--out <output-dir>] [--backend c|csharp] [--release]`, `shard run <project-dir> [--backend c|csharp] [--release]` и `shard run --artifact <output-dir>`. По умолчанию используется `c` (`CompileBackend.C`); флаг `--release` устанавливает `CompileOptions.Release = true`.
  - Форматируют диагностики, `ParseException` и ошибки CLI в единый вид `error[CODE]: location: message` / `warning[CODE]: location: message`.
- [`ShardSourceCollector.cs`](../../Shard.Cli/ShardSourceCollector.cs):
  - Определяет базовую директорию (`Shard.Cli`, текущая рабочая директория или поиск `Shard.Cli/std` вверх от бинарника).
  - **Загрузка STD и разрешение импортов:** автоматически собирает все `*.shard` из `std/` рекурсивно (исключая `*.tests.shard` в обычном режиме и подключая их в режиме `--test`), вычисляет относительные пути модулей (`std/collections/list.shard` и т. д.) и при запуске одного `.shard`-файла транзитивно подгружает файлы/папки, указанные в `import`.
  - Метод `CollectProject(...)` используется в `build`/`run` для сборки всех `*.shard` файлов внутри директории проекта (исключая `*.tests.shard`, `bin`, `obj`, `.git` и выходной каталог `-o`).
- [`TempProjectRunner.cs`](../../Shard.Cli/TempProjectRunner.cs):
  - `BuildArtifactC(...)` / `ExecuteC(...)` (по умолчанию): компилируют сгенерированный ISO C11 (со встроенным `libshard_rt`) через `SHARD_CC` либо автообнаруженный `gcc`/`clang`/`cc`/`C:\msys64\ucrt64\bin\gcc.exe` с флагами `-std=c11 -O1 -Wall -Wextra -Werror -lm` (в режиме `--release` добавляются `#define SHARD_BUILD_RELEASE 1` в сгенерированный C и флаги `-O3 -DNDEBUG`), пишут `shard-artifact.json` (с `backend = "c11"` и `Profile = "release"` при `--release`; для библиотечных проектов без `main()` выполняется проверка компиляции `-c`).
  - `BuildArtifact(...)` / `Execute(...)` (`--backend csharp`): сохраняют сборку временного `.csproj` (`net10.0`) в `%TEMP%\shard-cli-build\<guid>` через `dotnet build -o <outputDir>` (`-c Release` при `--release`), пишут `shard-artifact.json` (`dotnet-csharp`) и хост `__ShardCliHost` (UTF-8, перехват `ShardPanicException` -> `panic: <message>`, код `101`).
  - `RunArtifact(...)` запускает собранный артефакт (нативный бинарник C11 или `dotnet <entryAssembly>`) с чистым пробросом `stdin`/`stdout`/`stderr`.
- Модульный дампер AST (`AstPrinter`):
  - [`AstPrinter.cs`](../../Shard.Cli/AstPrinting/AstPrinter.cs) — фасад печати `CompilationUnit` и токенов.
  - [`AstFormatHelpers.cs`](../../Shard.Cli/AstPrinting/AstFormatHelpers.cs) — форматирование модификаторов, отступов и списков параметров/типов (`TypeRef`, `CapabilityRequirement`).
  - [`AstDeclarationPrinter.cs`](../../Shard.Cli/AstPrinting/AstDeclarationPrinter.cs) — печать `InterfaceDecl`, `LibraryDecl`, `ImplementationDecl`, `DataDecl`, `ErrorDecl`, `FunctionDecl`, `TopLevelUseDecl`, `TestDecl`.
  - [`AstStatementPrinter.cs`](../../Shard.Cli/AstPrinting/AstStatementPrinter.cs) — печать всех `Stmt` (включая `LocalFunctionStmt`, `TestStmt`, `UseStmt`, `RevokeStmt`, `SelectStmt`, циклы и ветвления).
  - [`AstExpressionPrinter.cs`](../../Shard.Cli/AstPrinting/AstExpressionPrinter.cs) — печать всех `Expr`.

---

## 2. Стандартная библиотека (`Shard.Cli/std/`)

### Коллекции (`std/collections/`)
- [`collections.shard`](../../Shard.Cli/std/collections/collections.shard):
  - `Iterator<T>` (`hasNext() -> bool`, `mut fun next() -> T`), `Iterable<T>` (`iterator() -> mut Iterator<T>`), `Sized` (`size()`, `isEmpty()`).
  - Базовые capability-интерфейсы: `Eq<T>`, `Hash<T>`, `Ord<T>` (`compare(T? a, T? b)`), `Display<T>`.
  - `Collection<T> : Iterable<T>, Sized` (`contains(T item) with Eq<T> -> bool`), `Indexed<T, K>` (`get(K) -> T`, `getOrNull(K) -> T?`).
- [`array.shard`](../../Shard.Cli/std/collections/array.shard):
  - `interface RawArray<T>` (`length()`, `get(int)`, `mut fun set(int, T)`) и `library RawArray` (`alloc<T>`, `filled<T>`, `copy<T>` — понижаются интринсиками компилятора).
- [`list.shard`](../../Shard.Cli/std/collections/list.shard):
  - `interface List<T> : Collection<T>, Indexed<T, int>`, реализация `Array<T>:List<T>` на `RawArray<T?>` с динамическим расширением, анонимным `Iterator<T> { ... }` и фабрикой `library List` (`empty<T>() -> mut List<T>`, `orderedEq<T>()`).
- [`set.shard`](../../Shard.Cli/std/collections/set.shard):
  - `interface Set<T> : Collection<T>`, open-addressing хэш-таблица `Hash<T>:Set<T> uses Hash<T>, Eq<T>` (с tombstones, `rehash`, анонимным `Iterator<T> { ... }`) и `library Set` (`empty<T>() with Hash<T>, Eq<T> -> mut Set<T>`).
- [`map.shard`](../../Shard.Cli/std/collections/map.shard):
  - `data MapEntry<K, V>`, `interface Map<K, V> : Iterable<MapEntry<K, V>>, Sized, Indexed<V, K>`, open-addressing реализация `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>` (включая `keys()`, `values()` как анонимные `Iterable`) и `library Map` (`empty<K, V>()`).
- [`list.tests.shard`](../../Shard.Cli/std/collections/list.tests.shard):
  - Набор тестов для `List<T>` (исключён из автозагрузки в обычном режиме по маске `*.tests.shard`, выполняется в `--test`).

### Строки, система, рефлексия, тестирование и утилиты
- [`string/string.shard`](../../Shard.Cli/std/string/string.shard):
  - Подключает `import std/collections/array`; интринсик-декларация `library String` (`"DONE BY COMPILER"` для фабрик, парсинга `parseInt`/`parseDouble`/`parseBool -> T?`, `join`, `concat`, `compare`, `equalsIgnoreCase`) и справочный комментарий методов экземпляра `string`.
- [`system/clock.shard`](../../Shard.Cli/std/system/clock.shard), [`system/console.shard`](../../Shard.Cli/std/system/console.shard), [`system/system.shard`](../../Shard.Cli/std/system/system.shard):
  - Контракты `Clock`, `ConsoleInput`, `ConsoleOutput`, `Console : ConsoleInput, ConsoleOutput` и `System` (содержит `console`, `clock`, `async`, `threads`, `cancellation`, `env`, `net`).
- [`bytes/bytes.shard`](../../Shard.Cli/std/bytes/bytes.shard):
  - Иммутабельный `Bytes` (атомарный RC, zero-copy `slice`/`sliceFrom`, zero-copy передача между OS-потоками, строгий `toUtf8() -> string or Utf8Error`, `toUtf8Lossy()`, hex, big/little-endian чтения, ambient `Eq`/`Hash`/`Ord`/`Display`) и изменяемый `ByteBuffer` (`append*`, `indexOfBytes`, `drainPrefix`, `freeze`).
- [`env/env.shard`](../../Shard.Cli/std/env/env.shard):
  - Capability `Env` (`args`, `programPath`, `get`, `all`, `currentDir`, `os`, `arch`), `enum OsKind`/`ArchKind`, `error EnvError` и чистые 12-factor хелперы `library Env` (`require`, `getInt`, `requireInt`, `getBool`).
- [`net/net.shard`](../../Shard.Cli/std/net/net.shard):
  - Неблокирующий TCP поверх OS I/O-поллера `ShardWorker` (`epoll` / `kqueue` / `WSAPoll`): `data SocketAddr`, `error NetError`, `TcpStream` (full-duplex `read`/`readExact`/`write`/`writeAll`, `setNoDelay`, `shutdownWrite`, `close`), `TcpListener` (`accept`, `localAddr`, `close`), `Net` (`listen`, `listenReusePort`, `connect`, `resolve` с `AI_NUMERICHOST` fast path и фоновым потоком DNS).
- [`reflection/compiler.shard`](../../Shard.Cli/std/reflection/compiler.shard) & [`reflection/codec.shard`](../../Shard.Cli/std/reflection/codec.shard):
  - Ambient capability `interface Compiler` (`getMyArgumentName(int argumentNo) -> string`, `getMyArgumentExpression(int argumentNo) -> string`, `getTypeName<T>() -> string` — без `System.Reflection`).
  - Структурные ambient capabilities `Encode<T>` / `Decode<T>`, потоковые контракты `Encoder`/`StructEncoder`/`SeqEncoder`/`MapEncoder`, `Decoder`/`StructDecoder`/`SeqDecoder`/`MapDecoder` и `error DecodeError`.
- [`testing/test_runner.shard`](../../Shard.Cli/std/testing/test_runner.shard) & [`testing/expectations.shard`](../../Shard.Cli/std/testing/expectations.shard):
  - `interface TestRunner` (`mut fun assert(string statement, string message, bool pass)`).
  - `interface GeneralExpectation<T>`, `interface CollectionExpectation<V, T: Collection<V>> : GeneralExpectation<T>`, реализации `Default<...>` и `library Expect` (`expect<T>`, `expectCollection<V, T: Collection<V>>`).
- [`util/random.shard`](../../Shard.Cli/std/util/random.shard):
  - Подключает `import std/system/clock`; `interface Random`, PRNG `Seeded:Random(int seed)` и композитная реализация `Clocked:Random uses Clock` (`by Seeded:Random(Clock.now())`).
