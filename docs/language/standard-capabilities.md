# Стандартные Capabilities языка Shard

> [Главная](../../README.md) · [Центр документации](../README.md) · [Справочник языка](reference.md) · [Архитектура](../../CODE_DOCS.md)

Документ разделяет стандартные capabilities на две категории: **эффекты окружения** (контролируются через `System` и явный поток `use`/`with`/`uses`) и **чистые политики значений / рефлексию** (предзагружены по умолчанию как локальные defaults, могут переопределяться или отзываться в блоке).

## Содержание

1. [Эффекты и системные capabilities](#1-эффекты-и-системные-capabilities-полный-цикл-в-компиляторе)
2. [Политики значений и рефлексия (Ambient capabilities)](#2-политики-значений-и-рефлексия-ambient-capabilities)
   - [Принцип работы](#принцип-работы)
   - [Набор интерфейсов](#набор-интерфейсов)
   - [Рефлексия вызовов (`Compiler`)](#рефлексия-вызовов-compiler)
   - [Операторы `==` / `!=` и `===` / `!==`](#операторы---и---)
   - [Правило применения в коллекциях (STL)](#правило-применения-в-коллекциях-stl)

---

## 1. Эффекты и системные capabilities (полный цикл в компиляторе)

Эти capabilities управляют внешними ресурсами и не существуют в контейнере автоматически — они приходят в `main(System sys)` (или явно создаются пользователем) и контролируются через `use`, `revoke`, `with`, `uses`.

| Capability | Файл STL | Назначение и члены |
|---|---|---|
| `System` | [`system.shard`](../../Shard.Cli/stl/system/system.shard) | Точка доступа к системным ресурсам (`Console console`, `Clock clock`) |
| `ConsoleInput` | [`console.shard`](../../Shard.Cli/stl/system/console.shard) | Чтение ввода (`fun readLine() -> string`) |
| `ConsoleOutput` | [`console.shard`](../../Shard.Cli/stl/system/console.shard) | Вывод (`fun writeLine(string str) -> void`) |
| `Console` | [`console.shard`](../../Shard.Cli/stl/system/console.shard) | Композит `ConsoleInput, ConsoleOutput` |
| `Clock` | [`clock.shard`](../../Shard.Cli/stl/system/clock.shard) | Источник времени (`fun now() -> int`) |
| `Random` | [`random.shard`](../../Shard.Cli/stl/util/random.shard) | ГПСЧ (`mut fun nextIntBetween(int from, int to) -> int`); реализации `Seeded:Random(int)`, `Clocked:Random uses Clock` |
| `TestRunner` | [`test_runner.shard`](../../Shard.Cli/stl/testing/test_runner.shard) | Исполнитель проверок в тестах (`mut fun assert(string statement, string message, bool pass)`); автоматически предоставляется как `mut TestRunner` внутри блоков `test` |

---

## 2. Политики значений и рефлексия (Ambient capabilities)

> **Статус:** реализовано в `Shard.Compiler` (ключи `TypeRef` с type-аргументами в `CapabilityContainer`, ambient-инициализация, `revoke Eq<T>`, понижение `==`/`!=` и `===`/`!==`, `ShardOption<T>` для generic `T?`, адаптеры `Eq<T?>` поверх `Eq<T>`, ambient `Display` для `List`/`Map`/`Iterable`, а также `Compiler`).

### Принцип работы

1. **Локальные значения по умолчанию (Ambient defaults):** в корневой области каждой функции и реализации компилятор автоматически предоставляет стандартные реализации `Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>` для базовых типов (`int`, `double`, `string`, `bool`, `char`), структурный `Eq<T>` / `Hash<T>` / `Display<T>` для `data` и `error`, структурные `Encode<T>` / `Decode<T>` ([`codec.shard`](../../Shard.Cli/stl/reflection/codec.shard)) для примитивов, `data` (включая вложенные, рекурсивные и generic-типы), `T?` и коллекций (`List<T>`, `Set<T>`, `Map<K, V>`, а для `Encode` также `Iterable<T>`), а также `Compiler` ([`compiler.shard`](../../Shard.Cli/stl/reflection/compiler.shard)).
   - **Ambient `Display<T>` для коллекций** синтезируется компилятором рекурсивно (с учётом приоритета, `null` отображается как `"null"`, а значения типа `string` внутри коллекций заключаются в двойные кавычки `"..."`):
     1. `List<T>` → `[a, b, c]` (например `["a", "b"]`)
     2. `Map<K, V>` → `{(k: v), (k: v)}` (например `{(1: "a"), (2: "b")}`)
     3. `Iterable<T>` (включая `Set<T>`) → `{a, b, c}` (например `{"a", "b"}`)
2. **Явная зависимость от вызывающего кода:**
   - Если функция **не пишет** `with Eq<string>`, она не зависит от внешнего контекста и использует локальный default (при этом внутри своих блоков `{ use ... }` или `{ revoke ... }` всё равно может локально подменять/запрещать её).
   - Если функция **пишет** `with Eq<string>`, она явно объявляет зависимость и получает активную в месте вызова реализацию (в т. ч. подменённую через `use`).
3. **Откат по выходу из блока:** `use` и `revoke` действуют строго в лексическом блоке `{ ... }`, `for ... { ... }`, теле функции.

### Набор интерфейсов

```shard
interface Eq<T> {
    fun eq(T a, T b) -> bool
}

interface Hash<T> {
    fun hash(T value) -> int
}

interface Ord<T> {
    fun compare(T? a, T? b) -> int
}

interface Display<T> {
    fun display(T value) -> string
}

interface Compiler {
    fun getMyArgumentName(int argumentNo) -> string
    fun getMyArgumentExpression(int argumentNo) -> string
    fun getTypeName<T>() -> string
}
```

### Рефлексия вызовов (`Compiler`)

- `Compiler.getMyArgumentExpression(int argumentNo)` возвращает нормализованный исходный текст аргумента №`argumentNo` из места вызова текущей функции/метода (или `""`, если индекс вне диапазона).
- `Compiler.getMyArgumentName(int argumentNo)` возвращает имя переданного аргумента-идентификатора/члена (например `x` или `age` для `user.age`, либо `""` для составного выражения/литерала).
- Как и остальные ambient capabilities, `Compiler` можно локально подменить через `use Compiler { ... }` или запретить через `revoke Compiler`.

### Операторы `==` / `!=` и `===` / `!==`

- **`a == b`** (когда ни один из операндов не является литералом `null`):
  - Ищет в текущем контексте capability `Eq<T>` и транслируется в `Eq<T>.eq(a, b)`.
  - **`a != b`** транслируется в `!Eq<T>.eq(a, b)`.
  - Для `T? == T?` и `Eq<T?>` (например, в `List<int?>.contains(...)`): при отсутствии явного `use Eq<T?>` автоматически используется активный `Eq<T>`, проверяя `null` по правилам nullable и вызывая `Eq<T>.eq(a, b)` для не-`null` значений.
  - Для `interface` / `Impl`: встроенного `Eq` нет — `Console == otherConsole` без явного `use Eq<Console>` (или `with Eq<Console>`) запрещён.
  - Для `data` и `error`: дефолтный `Eq<T>` синтезируется компилятором структурно по полям.
- **`a === b` и `a !== b`** (ссылочная идентичность):
  - Сравнивает ссылки объектов (`interface`, `Impl`, `data`, коллекции) без участия `Eq<T>`.
  - `Console === otherConsole` разрешён без `Eq`.

### Правило применения в коллекциях (STL)

- **Операции чтения/поиска/сортировки (`with` на методе):**
  - `Collection<T>.contains(T item) with Eq<T> -> bool`
  - `List<T>.sort() with Ord<T> -> void`
  - Позволяет создавать `List<T>` для *любых* типов (включая `interface` и функции без `Eq`) и подменять `Eq<T>`/`Ord<T>` в локальном блоке вызова.
- **Хеш-структуры (`uses` на реализации):**
  - `Hash<T>:Set<T> uses Hash<T>, Eq<T>` и `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>`
  - Фиксируют `Eq<K>` и `Hash<K>` при создании экземпляра, чтобы инвариант хеширования не нарушился между `put` и `get`. (`Eq<T>`, `Hash<T>`, `Ord<T>` и `Display<T>` объявлены как независимые атомарные интерфейсы, поэтому `Hash<T>` и `Ord<T>` можно использовать одновременно без конфликта в `CapabilityContainer`.)
