# CLI-раннер и стандартная библиотека (`Shard.Cli/`)

## 1. Консольный раннер (`Shard.Cli/`)

- [`Program.cs`](../Shard.Cli/Program.cs) — точка входа, делегирует в `ShardCliRunner.Run(args, Console.Out, Console.Error)`.
- [`ShardCliRunner.cs`](../Shard.Cli/ShardCliRunner.cs):
  - Разбирает флаг `--ast` и путь к цели (по умолчанию `main.shard`).
  - Определяет базовую директорию (`Shard.Cli`, текущая рабочая директория или поиск `Shard.Cli/stl` вверх от бинарника).
  - **Загрузка STL и разрешение импортов:** автоматически собирает все `*.shard` из `stl/` рекурсивно, **исключая `*.test.shard`**, вычисляет относительные пути модулей (`stl/collections/list.shard` и т. д.) и при запуске одного `.shard`-файла транзитивно подгружает файлы/папки, указанные в `import`.
  - Добавляет целевой `.shard`-файл или все `*.shard` из целевой папки, компилирует через `ShardCompiler`.
  - В режиме `--ast` печатает токены и дерево AST с помощью [`AstPrinter.cs`](../Shard.Cli/AstPrinter.cs).
  - В обычном режиме выводит сгенерированный C# и при отсутствии ошибок создаёт временный `.csproj` (`net10.0`) в `%TEMP%\shard-cli-build\<guid>`, запускает `dotnet run`, а затем удаляет временную папку.
- [`AstPrinter.cs`](../Shard.Cli/AstPrinter.cs) — человекочитаемая печать всех узлов `CompilationUnit` (декларации, инструкции, выражения, `TypeRef`, `CapabilityRequirement`).

---

## 2. Стандартная библиотека (`Shard.Cli/stl/`)

### Коллекции (`stl/collections/`)
- [`collections.shard`](../Shard.Cli/stl/collections/collections.shard):
  - `Iterator<T>` (`hasNext() -> bool`, `mut fun next() -> T`), `Iterable<T>` (`iterator() -> mut Iterator<T>`), `Sized` (`size()`, `isEmpty()`).
  - Базовые capability-интерфейсы: `Eq<T>`, `Hash<T>`, `Ord<T>` (`compare(T? a, T? b)`), `Display<T>`.
  - `Collection<T> : Iterable<T>, Sized` (`contains(T item) with Eq<T> -> bool`), `Indexed<T, K>` (`get(K) -> T`, `getOrNull(K) -> T?`).
- [`array.shard`](../Shard.Cli/stl/collections/array.shard):
  - `interface RawArray<T>` (`length()`, `get(int)`, `mut fun set(int, T)`) и `library RawArray` (`alloc<T>`, `filled<T>`, `copy<T>` — понижаются интринсиками компилятора).
- [`list.shard`](../Shard.Cli/stl/collections/list.shard):
  - `interface List<T> : Collection<T>, Indexed<T, int>`, реализация `Array<T>:List<T>` на `RawArray<T?>` с динамическим расширением, анонимным `Iterator<T> { ... }` и фабрикой `library List` (`empty<T>() -> mut List<T>`, `of<T>(RawArray<T> items) -> mut List<T>`).
- [`set.shard`](../Shard.Cli/stl/collections/set.shard):
  - `interface Set<T> : Collection<T>`, open-addressing хэш-таблица `HashSet<T>:Set<T> uses Hash<T>, Eq<T>` (с tombstones, `rehash`, анонимным `Iterator<T> { ... }`) и `library Set` (`empty<T>() with Hash<T>, Eq<T> -> mut Set<T>`).
- [`map.shard`](../Shard.Cli/stl/collections/map.shard):
  - `data MapEntry<K, V>`, `interface Map<K, V> : Iterable<MapEntry<K, V>>, Sized, Indexed<V, K>`, open-addressing реализация `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>` (включая `keys()`, `values()` как анонимные `Iterable`) и `library Map` (`empty<K, V>()`).
- [`list.test.shard`](../Shard.Cli/stl/collections/list.test.shard):
  - Черновик будущего синтаксиса тестов (исключён из автозагрузки STL по маске `*.test.shard`).

### Строки, система и утилиты
- [`string/string.shard`](../Shard.Cli/stl/string/string.shard):
  - Подключает `import stl/collections/array`; интринсик-декларация `library String` (`"DONE BY COMPILER"` для фабрик, парсинга `parseInt`/`parseDouble`/`parseBool -> T?`, `join`, `concat`, `compare`, `equalsIgnoreCase`) и справочный комментарий методов экземпляра `string`.
- [`system/clock.shard`](../Shard.Cli/stl/system/clock.shard), [`system/console.shard`](../Shard.Cli/stl/system/console.shard), [`system/system.shard`](../Shard.Cli/stl/system/system.shard):
  - Контракты `Clock`, `ConsoleInput`, `ConsoleOutput`, `Console : ConsoleInput, ConsoleOutput` и `System` (в сгенерированном коде подставляются системные реализации `__Runtime*`).
- [`util/random.shard`](../Shard.Cli/stl/util/random.shard):
  - Подключает `import stl/system/clock`; `interface Random`, PRNG `Seeded:Random(int seed)` и композитная реализация `Clocked:Random uses Clock` (`by Seeded:Random(Clock.now())`).
