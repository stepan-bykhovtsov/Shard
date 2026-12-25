# Язык Shard — справочник возможностей и синтаксиса

> [Главная](../../README.md) · [Центр документации](../README.md) · [Стандартные capabilities](standard-capabilities.md) · [Архитектура](../../CODE_DOCS.md)

Документ описывает актуальные конструкции языка Shard, поддерживаемые компилятором: **формат синтаксиса** и практические примеры для каждой возможности.

> Примечание о статусе компиляции:
> - **Полный цикл** — конструкция проходит лексинг, парсинг, семантический анализ и генерацию исполняемого C#-кода.
> - **AST / Семантика** — конструкция разбирается парсером (и при наличии правил проверяется семантическим анализатором), но генерация C# для неё ещё не реализована ([раздел 16](#16-конструкции-на-этапе-парсинга--семантики-ast--семантика)).

## Содержание

1. [Базовые типы, комментарии, переменные, символы и строки](#1-базовые-типы-комментарии-переменные-символы-и-строки)
2. [Null-безопасность и smart-casts (`T?`, `?:`, `is [not] null`)](#2-null-безопасность-и-smart-casts-t--is-not-null)
3. [Функции, перегрузки и вывод типовых параметров](#3-функции-перегрузки-и-вывод-типовых-параметров)
4. [Функциональные типы и лямбда-выражения](#4-функциональные-типы-и-лямбда-выражения)
5. [Интерфейсы и композиция интерфейсов](#5-интерфейсы-и-композиция-интерфейсов)
6. [Именованные реализации и делегирование (`Impl:Interface`, `uses`, `by`)](#6-именованные-реализации-и-делегирование-implinterface-uses-by)
7. [Система capabilities (`use`, `revoke`, `with`)](#7-система-capabilities-контейнер-зависимостей-use-revoke-with)
8. [Типы данных (`data`), библиотеки (`library`) и дженерики (`<T>`)](#8-типы-данных-data-библиотеки-library-и-дженерики-t)
9. [Приведение и проверка типов (`as`, `is`, `is not`)](#9-приведение-и-проверка-типов-as-is-is-not)
10. [Система ошибок (`T?`, `error`, `T or E`, `or`, `panic`)](#10-система-ошибок-t-error-t-or-e-or-panic)
11. [Управляющие конструкции (`if`, `while`, `for`, `return`, `break`, `continue`)](#11-управляющие-конструкции-if-while-for-return-break-continue)
12. [Пространства имён, модули и `import`](#12-пространства-имён-папка-как-namespace-модули-и-import)
13. [Стандартная библиотека (`Shard.Cli/std/**/*.shard`)](#13-стандартная-библиотека-shardclistdshard)
14. [Локальные функции](#14-локальные-функции)
15. [Встроенная конструкция `test`](#15-встроенная-конструкция-test)
16. [Конструкции на этапе парсинга / семантики (AST / Семантика)](#16-конструкции-на-этапе-парсинга--семантики-ast--семантика)

---

## 1. Базовые типы, комментарии, переменные, символы и строки

### Комментарии
```shard
// Однострочный комментарий до конца строки

/* Многострочный блочный комментарий (невложенный):
   /* внутренний маркер игнорируется и комментарий закрывается на первом */
```

### Синтаксис объявления переменных
```shard
[mut] val [<Тип>] <имя> = <выражение> // Неизменяемая ссылка (mut — право мутации объекта)
[mut] var [<Тип>] <имя> = <выражение> // Изменяемая ссылка (mut — право мутации объекта)
[mut] <Тип> <имя> [= <выражение>]     // Неизменяемая ссылка (val по умолчанию)
```
Примитивные типы: `int` (алиас `int64`), `int8`, `int16`, `int32`, `int64`, `uint8` (алиас `byte`), `uint16`, `uint32`, `uint64`, `double`, `string`, `bool`, `char`, `void`. Модификаторы: `T?` (nullable), `mut T` (право изменения состояния объекта).

- `val` / `var` управляют только переприсваиванием самой переменной или поля (`x = ...`). Без указания `val`/`var` используется `val`.
- `mut` разрешает вызов `mut fun` и изменение `var`-полей объекта (для примитивов `mut` запрещён; для изменяемой переменной примитивного типа используется `var int x`).
- **Строгие числовые преобразования:** неявные сужающие и `signed ↔ unsigned` преобразования (а также смешивание переменных разных целочисленных типов в арифметике/сравнениях) запрещены; оператор `as` остаётся **только** для апкаста интерфейсов/реализаций. Целочисленные литералы в пределах диапазона принимают контекстный целочисленный тип (`val byte b = 255`, `b + 1`). Целочисленная арифметика выполняется с **wrapping**-семантикой (в C11 — через беззнаковые касты без UB) и проверками `/ 0`, `% 0`, `MIN / -1` → `panic`; унарный `-` запрещён для беззнаковых типов.
- **Явные числовые конвертации (методы числовых типов):**
  - расширяющие без потерь возвращают `T`: `toDouble()`, `toInt()` / `toInt64()` (кроме `uint64` и `double`), `toInt16()`, `toInt32()`, `toUInt16()`, `toUInt32()`, `toUInt64()`;
  - сужающие, `signed ↔ unsigned` и `double -> int*` (с усечением к нулю и проверкой конечности/границ) возвращают `T?` (`null` при `NaN`, `Infinity` или выходе за диапазон);
  - явные wrapping-варианты возвращают `T`: `toIntWrapping()`, `toInt8Wrapping()`, `toInt16Wrapping()`, `toInt32Wrapping()`, `toInt64Wrapping()`, `toUInt8Wrapping()`, `toByteWrapping()`, `toUInt16Wrapping()`, `toUInt32Wrapping()`, `toUInt64Wrapping()`.
- **Ambient-политики для целых чисел:** `Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>`, `Encode<T>`, `Decode<T>` поддерживаются для всех типов `int8..int64` / `uint8..uint64` (`byte` канонизируется в `uint8`, `int64` — в `int`; при `Decode<T>` выход за диапазон возвращает `DecodeError.InvalidValue`).
- **Совместимость типов:** `mut T` неявно расширяется до read-only `T` (`mut T -> T`, `mut T? -> T?`). Обратное сужение `T -> mut T` запрещено (включая `as`). При выводе типа без `mut` (`val x = expr`, `var x = expr`) тип расширяется до read-only `T`; `mut val x = expr` / `mut var x = expr` сохраняют `mut`.
- **Ортогональность в дженериках:** `List<mut User>` — read-only список изменяемых элементов; `mut List<User>` — изменяемый список read-only элементов.
- **Символьные литералы (`char`):** `'a'`, `'\n'`, `'\t'`, `'\r'`, `'\b'`, `'\f'`, `'\''`, `'\"'`, `'\\'`, `'\0'`.
- **Строковая интерполяция:** `"Result: {acc}, next: {acc + 1}"` (поддерживает escape-последовательности `\n`, `\t`, `\r`, `\b`, `\f`, `\"`, `\\`, `\{`; неизвестные escape-последовательности дают лексическую ошибку). `bool` форматируется как `true`/`false`, `int` и `double` — с `InvariantCulture`.

### Примеры
```shard
/* Вычисление, символы и интерполяция строк */
fun calcDemo() -> int {
    val base = 10
    var int acc = 0
    acc += base * 2
    val double ratio = 0.5
    val char mark = 'S'
    val string msg = "[{mark}] Result: {acc}, half: {acc * ratio}"
    return acc
}
```

```shard
fun nullableDemo(string? maybeText) -> string {
    val text = maybeText ?: "default"
    return text
}
```

---

## 2. Null-безопасность и smart-casts (`T?`, `?:`, `is [not] null`)

### Синтаксис
```shard
<Тип>? <имя> = null              // Nullable-тип (допускает null)
<выражениеNullable> ?: <fallback> // Оператор Элвиса (тип: T или T?)
<выражениеNullable> ?: return [expr]
<выражениеNullable> ?: panic(<сообщение>)
<выражениеNullable>!                       // Раскрытие T? -> T (если null — panic("unexpected null"))
if (<имя> is [not] null) { ... }  // Smart-cast: внутри ветки <имя> имеет тип T
```
- Неявное преобразование `T -> T?` разрешено; присваивание `null` или `T?` в не-nullable `T` запрещено семантикой (`void?` запрещён).
- Прямой доступ к членам, вызов методов или арифметика над `T?` запрещены до сужения типа (`is [not] null`) или распаковки (`?:`, `!`).
- Поддерживается flow-narrowing для локальных идентификаторов через `&&` / `||` и ранний выход (`if (x is null) return ...` сужает `x` до `T` в оставшейся части блока). При переприсваивании nullable-значения smart-cast сбрасывается.

### Примеры
```shard
fun formatLengthOrFallback(int? count, string? prefix) -> string {
    if (count is null) return "empty"
    val p = prefix ?: return "no-prefix"
    val next = count + 1               // count автоматически сужен до int
    return "{p}:{next}"
}

fun requirePort(int? port) -> int = port ?: panic("port is required")
```

---

## 3. Функции, перегрузки и вывод типовых параметров

### Синтаксис
```shard
fun <имя>[<T[: Ограничение], ...>](<Тип1> [<имя1>], ...) [with [mut] <Капабилити> [<псевдоним>], ...] [-> <ТипВозврата>] {
    <инструкции>
}

fun <имя>[<...>](<параметры>) [with ...] [-> <ТипВозврата>] = <выражение>
fun <имя>[<...>](<параметры>) [with ...] [-> <ТипВозврата>] by <объект>
```
Точка входа программы: `fun main(System sys)` (или `fun main(System sys) -> void` / `-> int`; также допустимы `main()` или `main` с параметрами/capabilities `Console`, `ConsoleInput`, `ConsoleOutput`, `Clock`).

### Примеры
```shard
fun add(int a, int b) -> int = a + b

fun greet(string name) with ConsoleOutput out -> void {
    out.writeLine("Hello, {name}!")
}

fun identity<T>(T value) -> T = value
```

```shard
fun main(System sys) -> void {
    use sys.console
    greet("Shard")
    val n = identity<int>(42)
}
```

### Перегрузки и вывод типовых параметров из ограничений
- Функции верхнего уровня (в одном файле), локальные функции, методы `library`, `library interface`, `interface` и `Impl` поддерживают **перегрузку** по сигнатуре (`<T: ...>` и типы параметров с учётом `mut`, `?`, `or`).
- При вызове перегрузка выбирается **сверху вниз (first-match)**: срабатывает первый кандидат сверху по порядку объявления в исходном коде (а для `library : Interface` и `Impl : Interface` — по порядку объявлений в интерфейсе), прошедший проверку аргументов, мутабельности и ограничений типовых параметров. Одинаковые сигнатуры дают ошибку, полностью затенённая более ранним объявлением перегрузка — предупреждение.
- Если типовый параметр `V` не указан напрямую в параметрах функции, но присутствует в ограничении другого параметра (`fun expect<V, T: Collection<V>>(T actual)`), компилятор выводит `V` автоматически по иерархии интерфейсов `T`.

---

## 4. Функциональные типы и лямбда-выражения

### Синтаксис
```shard
// Функциональный тип
(<Тип1>, <Тип2>, ...) -> <ТипВозврата>
() -> <ТипВозврата>
((<Параметры>) -> <ТипВозврата>)? // Nullable функциональный тип

// Лямбда-выражения
{ <парам1>, <парам2> -> <тело> }               // Типы параметров выводятся из целевого типа
{ <Тип1> <парам1>, <Тип2> <парам2> -> <тело> } // Явные типы параметров
{ -> <тело> }                                  // Явный пустой список параметров
{ <тело> }                                     // 0-параметрическая лямбда

// Trailing-лямбда в вызове функции
apply(10) { x -> x + 5 }
```
- Последнее выражение в теле не-`void` лямбды возвращается автоматически (также поддерживается явный `return`).
- Лямбды захватывают локальные переменные и активные capabilities из внешней области видимости.

### Примеры
```shard
fun apply(int x, (int) -> int fn) -> int = fn(x)
fun transform<T, R>(T value, (T) -> R fn) -> R = fn(value)

fun lambdaDemo(System sys) -> void {
    use sys.console
    val (int) -> int inc = { x -> x + 1 }
    val mul2 = { int x -> x * 2 }
    val () -> void logHi = { ConsoleOutput.writeLine("Hi from lambda!") }

    logHi()
    val a = apply(10) { x -> x + 5 }
    val b = transform(5) { x -> x * 3 }
}
```

---

## 5. Интерфейсы и композиция интерфейсов

### Синтаксис
```shard
interface <Имя>[<T[: Ограничение], ...>] [: <Базовый1>, <Базовый2>, ...] [{
    [mut] [val|var] <Тип> <поле>
    [mut] fun <метод>[<...>](<параметры>) [with ...] [-> <ТипВозврата>]
}]
```
Если у интерфейса нет тела, фигурные скобки можно опустить. Вызывать `mut fun` и изменять `var`-поля можно только на выражении типа `mut`. Поля интерфейсов обязаны иметь явный тип и не могут иметь инициализатор.

### Примеры
```shard
interface ConsoleInput {
    fun readLine() -> string
}

interface ConsoleOutput {
    fun writeLine(string str) -> void
}

interface Console : ConsoleInput, ConsoleOutput
```

```shard
interface CounterConfig {
    var int limit
    fun label() -> string
    mut fun reset() -> void
}
```

---

## 6. Именованные реализации и делегирование (`Impl:Interface`, `uses`, `by`)

### Синтаксис
```shard
<ИмяРеализации>[<T[: Ограничение], ...>]:<Интерфейс>[<АргументыТипа>] [(<параметрыКонструктора>)] [[inner] uses [inner] [mut] <Капабилити> [<псевдоним>], ...] {
    [inner] [mut] [val|var] [<Тип>] <поле> [= <выражение>]
    <полеИнтерфейса> = <выражение>
    [mut] fun <метод>(...) ...
    by <выражение>
    <Подинтерфейс> by <выражение>
}
```
Создание экземпляра: `<ИмяРеализации>[<АргументыТипа>]:<Интерфейс>[<АргументыТипа>](<аргументыКонструктора>)`. Требуемые зависимости из `uses` подставляются компилятором из активного контекста автоматически.
- Внутри обычной `fun` ссылка `this` является read-only: запрещено менять `var`-поля `this`, вызывать `mut fun` на `this` и обычных полях (а также мутировать зависимости из `uses mut Cap`).
- В `mut fun` ссылка `this` имеет тип `mut`. При реализации `fun` интерфейса реализуется только как `fun`, а `mut fun` — как `mut fun` или более строгая `fun`.
- Модификатор `inner` разрешён **только** у полей и `uses`-зависимостей внутри `Impl:Interface` и анонимных `use { ... }`: такие поля (`inner var`, `inner mut`) и зависимости (`inner uses mut Cap`) можно мутировать и из обычных не-`mut` методов своей реализации.

### Примеры
```shard
interface Greeter {
    fun greet(string name) -> string
}

Formal:Greeter(string prefix) {
    fun greet(string name) -> string = "{prefix}, {name}."
}

Clocked:Random uses Clock {
    by Seeded:Random(Clock.now())
}
```

```shard
Mixed:Console(ConsoleInput input, ConsoleOutput output) {
    ConsoleInput by input
    ConsoleOutput by output
}
```

---

## 7. Система capabilities (контейнер зависимостей): `use`, `revoke`, `with`

### Синтаксис
```shard
<Интерфейс>[<АргументыТипа>] { <членыАнонимнойРеализации> }
use <выражениеРеализации>
use <Интерфейс>[<АргументыТипа>] { <членыАнонимнойРеализации> }
revoke <Интерфейс>[<АргументыТипа>]
```
- Анонимная реализация `<Интерфейс> { ... }` (в т. ч. generic `<Интерфейс><T> { ... }`) является полноценным выражением, возвращающим свежий `mut`-экземпляр интерфейса с захватом внешних локальных переменных, полей, типовых параметров и активных capabilities (например `fun iterator() -> mut Iterator<T> = Iterator<T> { ... }`).
- `use` регистрирует переданный экземпляр реализации по ключу её интерфейса, включая параметры типа (`Eq<string>`, `Eq<int>`), либо заменяет существующую с тем же ключом. Если передан `mut`-экземпляр (включая свежий конструктор или `Interface { ... }` / `use Interface { ... }`), capability регистрируется как `mut` и удовлетворяет как `with mut Cap`, так и `with Cap`; read-only экземпляр удовлетворяет только `with Cap`.
- `revoke` удаляет capability из контейнера в текущем блоке (поддерживаются типизированные ключи вроде `revoke Eq<int>`; нельзя отозвать часть композитного интерфейса отдельно — нужно отзывать сам композит).
- **Равенство и идентичность (`==`/`!=` и `===`/`!==`):** `a == b` (когда ни один из операндов не `null`) транслируется в `Eq<T>.eq(a, b)` из активного контекста (`Eq<T>` предзагружен как ambient default для примитивов, `data` и `error`, а для `interface`/`Impl` требует явного `use`/`with Eq<...>`). Для сравнения ссылок на идентичность без `Eq<T>` используются `===` и `!==` (запрещены для примитивов значения). Подробнее — в [standard-capabilities.md](standard-capabilities.md).
- Любые изменения `use` / `revoke` ограничены лексическим блоком `{ ... }`.

### Примеры
```shard
fun printGreeting() with ConsoleOutput {
    ConsoleOutput.writeLine("Hello from capability!")
}

fun main(System sys) -> void {
    use sys.console
    printGreeting()
    {
        revoke Console
        use ConsoleOutput {
            inner var lastLine = ""
            fun writeLine(string str) -> void {
                lastLine = str
            }
        }
        printGreeting()
    }
    printGreeting()
}
```

---

## 8. Типы данных (`data`), библиотеки (`library`) и дженерики (`<T>`)

### Data-классы и инициализация `Type::{ ... }`
```shard
data <Имя>[<T[: Ограничение], ...>] {
    [mut] [val|var] <Тип> <поле> [= <значениеПоУмолчанию>]
}

// Создание экземпляра (возвращает mut Type)
val p = <Имя>[<АргументыТипа>]::{ <поле1> = <знач1>, ... }
```
- Поля без инициализатора по умолчанию (кроме nullable `T?`) обязательны к заполнению в `::{ ... }`.
- Правила доступа к полям подчиняются `mut`: изменять `var`-поля экземпляра `data` можно только через `mut`-ссылку.

```shard
data Pair<A, B> {
    A first
    B second
}

data Config {
    string name
    int retries = 3
}

val pair = Pair<int, string>::{ first = 7, second = "shard" }
val cfg = Config::{ name = "prod" } // retries = 3
```

### Библиотеки (`library interface`, `library`) и статический доступ `::`
```shard
library interface <ИмяИф>[<...>] {
    fun <метод>[<...>](...) [with ...] [-> <ТипВозврата>]
}

library <Имя>[: <ИмяИф>] {
    [val] [<Тип>] <поле> [= <значение>]
    [by <ДругаяБиблиотека>]
    fun <метод>[<...>](...) [with ...] [-> <ТипВозврата>] ...
}

// Вызов статического метода библиотеки:
<Имя>::<метод>[<АргументыТипа>](...)
<Имя>:<ИмяИф>::<метод>[<АргументыТипа>](...)
uselib <Имя>:<ИмяИф>              // выбор реализации в лексическом блоке
<ИмяИф>::<метод>[<АргументыТипа>](...)
```
- Полное имя библиотеки с интерфейсом — `<Имя>:<ИмяИф>` (аналогично `Impl:Interface`, поэтому не нужно дублировать суффикс вроде `FastMath:MathOps`). Две библиотеки `Fast:MathOps` и `Fast:StringOps` не конфликтуют между собой.
- Обычные методы таких библиотек вызываются по полному имени (`Fast:MathOps::mul(3, 4)`), а после `uselib Fast:MathOps` в текущем лексическом блоке можно писать коротко `MathOps::mul(3, 4)`. Вложенный `uselib` перекрывает выбор только внутри своего блока `{ ... }`. (Ключевое слово `select` зарезервировано для будущего модуля конкурентности.)
- Делегирование `by Base:MathOps` проксирует нереализованные методы интерфейса.
- Самостоятельные библиотеки без интерфейса (`library List`, `library RawArray`) вызываются напрямую по имени (`List::empty<int>()`, `RawArray::alloc<int>(4)`).
- Директива верхнего уровня `use <Library>` или `use <Impl>:<LibraryInterface>` (например `use List`, `use Fast:MathOps`) импортирует функции библиотеки в область видимости текущего файла, позволяя вызывать их без префикса библиотеки (`empty<int>()`, `mul(3, 4)` вместо `List::empty<int>()` и `Fast:MathOps::mul(3, 4)`).
- В одном namespace допускаются одноимённые `interface` и `library` (например, `interface List<T>` и `library List`): оператор `::` (`List::empty<int>()`) выбирает библиотеку, а доступ через `.` (`List.size()`) или тип (`List<int>`) обращается к интерфейсу (через DI-контейнер для выражений).
- Библиотека и `library interface` не могут иметь изменяемых членов (`var`, `mut var`, `mut val`, `mut <Тип>`, `mut fun`, а также `val` с выведенным `mut`-типом).

```shard
library interface MathOps {
    fun add(int a, int b) -> int
    fun mul(int a, int b) -> int
}

library Base:MathOps {
    fun add(int a, int b) -> int = a + b
    fun mul(int a, int b) -> int = a * b
}

library Fast:MathOps {
    by Base:MathOps
    fun mul(int a, int b) -> int = a * b + 1
}

fun calc() -> int {
    val direct = Fast:MathOps::mul(3, 4)
    uselib Fast:MathOps
    return direct + MathOps::add(1, 2) + MathOps::mul(3, 4)
}
```

### Дженерики и ограничения (`<T: Interface>`)
- Параметры типа поддерживаются в `interface`, `data`, `Impl:Interface`, функциях и методах (`fun render<T:Printable>(T value)`).
- При вызове обычных и статических функций аргументы типа могут выводиться по аргументам вызова или указываться явно (`identity<int>(42)`, `RawArray::alloc<int>(3)`).

---

## 9. Приведение и проверка типов (`as`, `is`, `is not`)

### Синтаксис
```shard
<выражение> as <Тип>
<выражение> is [not] null
<выражение> is [not] <DataТип>
<выражение> is [not] <ErrorТип>[.<Вариант>]
<выражение> is [not] <UnionТип>.<Вариант>[(<паттерны>)]
<выражение> is [not] <EnumТип>.<Вариант>
<выражение> is [not] .<Вариант>[(<паттерны>)] [| .<Вариант2> ...]
```
- `as` для интерфейсов и реализаций разрешает только апкаст (реализация -> её интерфейс/базовый интерфейс, интерфейс -> базовый интерфейс); даункаст и сужение read-only `T` к `mut T` запрещены семантикой.
- `is` разрешён для `null`, `data`-типов, `enum`, `union`, `error`-типов/вариантов, литералов/диапазонов и паттернов; применение `is` к интерфейсам запрещено.
- Для `is [not] Error.Variant` и `is [not] Union.Variant` выполняется smart-cast переменной с прямым доступом к полям варианта (`if (err is IoError.Missing) err.path`, `if (node is JsonValue.Object) node.entries`).

### Примеры
```shard
fun upcastExample(System sys) -> void {
    use sys.console
    val out = Console as ConsoleOutput
    out.writeLine("Upcasted!")
}
```

---

## 10. Система ошибок (`T?`, `error`, `T or E`, `or`, `panic`)

Shard разделяет сбои строго на три категории:

1. **Мгновенные, ожидаемые, однозначные → `null` (`T?`)**
   - Когда сам факт отсутствия результата/неудачи полностью исчерпывает причину: например, `String::parseInt(s) -> int?`, `s.indexOf(sub) -> int?`, `s.charAtOrNull(i) -> char?`.
   - Работает через `?:` и `is [not] null`.
2. **Мгновенные, ожидаемые, неоднозначные → `error` (`T or E`)**
   - Когда вызывающий код должен различать *причины* отказа (I/O, протокол, доменная валидация и т.п.).
   - Ошибка возвращается как значение (`ShardResult<T, E>`), а не выбрасывается.
3. **Необрабатываемые, непредвиденные, неоднозначные → `panic` (thrown exception)**
   - Критические и системные сбои (`StackOverflowException`, `OutOfMemoryException`, выход за границы массива, нарушение инвариантов через `panic(...)`).
   - Не заворачиваются в `T?` или `T or E`.

### Синтаксис `error`, `T or E` и `or`
```shard
// Одиночная ошибка без полей
error NotFound

// Закрытое семейство вариантов ошибки (поля с именами)
error <ИмяОшибки> {
    <Вариант1>(<Тип> <поле>, ...)
    <Вариант2>
}

// Сигнатура функции с ошибкой
fun <имя>(...) -> <T> or <E>
fun <имя>(...) -> void or <E>
fun <имя>(...) -> <T>? or <E>

// Обработка в точке вызова (в правой части доступна неявная переменная error : E)
<вызов> or <ВариантТекущейОшибки>(...)   // Оборачивание и ранний return ошибки
<вызов> or error                         // Прямой проброс при совпадении типа ошибки E
<вызов> or <выражениеТипаT>              // Fallback-значение
<вызов> or { <инструкции>; <результат> } // Блочный fallback (или выход через return/panic)
<вызов> or null                          // Преобразование T or E в T?
<вызов> or return [<значение>]           // Явный ранний выход
<вызов> or panic(<сообщение>)            // Эскалация в ShardPanicException
```
- Значение типа `T or E` нельзя использовать напрямую как `T` без обработки через `or` (например, `or panic("...")`). Постфиксный оператор `!` зарезервирован исключительно для распаковки nullable-значений (`T? -> T`) и к `T or E` не применяется.
- Внутри функции `-> T or E` оператор `return` автоматически заворачивает значения `T` в `Ok` и ошибки/голые варианты `E` в `Err`; для `void or E` пустой `return` и выход в конце функции возвращают успех `ShardUnit`.
- Имена `ErrorType` и вариантов находятся в разных пространствах имён, поэтому вариант может называться так же, как оборачиваемый тип (`IoError(IoError inner)`).

### Примеры
```shard
error IoError {
    Missing(string path)
    UnexpectedEnd
}

error ParseError {
    InvalidNumber(string raw)
}

error ReadPortError {
    IoError(IoError inner)
    ParseError(ParseError inner)
}

fun readRaw(string path) -> string or IoError {
    if (path == "") return Missing("empty")
    if (path == "eof") return IoError.UnexpectedEnd
    return "8080"
}

fun parseIntOrErr(string raw) -> int or ParseError {
    return String::parseInt(raw) ?: return InvalidNumber(raw)
}

fun readPort(string path) -> int or ReadPortError {
    val text = readRaw(path) or IoError(error)
    val port = parseIntOrErr(text) or ParseError(error)
    return port
}
```

---

## 11. Управляющие конструкции (`if`, `while`, `for`, `return`, `break`, `continue`)

### Синтаксис
```shard
if (<условие>) <инструкция> [else <инструкция>]
if (<условие>) <выражение_или_блок> else <выражение_или_блок>   // Тернарный if как выражение
while (<условие>) <инструкция>
for (<переменная> = <начало>..<конец>) <инструкция>
for ([val] <переменная> in <коллекция>) <инструкция>   // работает для RawArray<T>, string (char), Iterable<T> и mut Iterator<T>
for (<инициализация>; <условие>; <шаг>) <инструкция>
```
*(Оператор диапазона `..` является включительным `[a, b]` и допустим внутри `for (i = a..b)` и в паттернах `match` (`200..299`, `'a'..'z'`) с идентичной семантикой границ. В выражении `if (...) ... else ...` ветка `else` обязательна, обе ветки поддерживают блоки `{ ...; result }`, цепочки `else if`, `return`/`panic` и smart-cast по условию.)*

### Примеры
```shard
fun sumRange(int n) -> int {
    var total = 0
    for (i = 1..n) {
        if (i % 2 == 0) continue
        total += i
    }
    return total
}

fun countChars(string s) -> int {
    var count = 0
    for (ch in s) {
        if (ch != ' ') count++
    }
    return count
}
```

---

## 12. Пространства имён (папка как namespace), модули и `import`

Физический относительный путь файла от корня проекта задаёт его `namespace`: файлы в корне проекта находятся в корневом namespace (`""`), а файл `std/collections/list.shard` принадлежит namespace `std/collections` (и модулю файла `std/collections/list`).

- **Видимость в пределах одного namespace:** все файлы, лежащие в одной папке (одном namespace), автоматически видят объявления друг друга без `import`. Дублирование имён в одном namespace запрещено; разные namespace могут объявлять одноимённые символы независимо.
- **Расположение `import`:** директивы `import` допускаются только в начале файла, до любых объявлений (`data`, `interface`, `error`, `library`, `fun`, `Impl:Iface`).
- **Конфликты имён:** если два неквалифицированных импорта вносят одноимённый символ, неквалифицированное обращение к нему вызывает ошибку неоднозначности; для разрешения конфликта используется квалификация через `#` (`namespace#Symbol` или `alias#Symbol`).

### Формы `import` и `#`-квалификация

```shard
import std                              // Только namespace std (нерекурсивно)
import std/*                            // Рекурсивно std и все вложенные namespaces
import std/collections                  // Весь namespace std/collections
import std/collections/*                // std/collections и все под-namespaces рекурсивно
import std/collections {list, set}      // Конкретные файлы list.shard, set.shard
import std/collections/list             // Один файл-модуль
import std/collections/list as stdlist  // Алиас: обращение через stdlist#...

// Прямое указание namespace/модуля или алиаса через `#` (в выражениях и типах):
val list = std/collections/list#List::empty<int>()
val list2 = stdlist#List::empty<int>()
fun make(stdlist#List<int> items, models/user#User owner) -> void { }
```

Квалификатор `ns#` / `alias#` поддерживается во всех контекстах имён и типов: вызовы (`ns#fn()`), статический доступ (`ns#Lib::method()`), конструкторы `data` (`ns#User::{ ... }`), именованные и анонимные реализации (`ns#Impl:Iface()`, `ns#Iface { ... }`), `is` / `as`, `use` / `revoke` / `uselib` и типы (`ns#Type<T>`).

---

## 13. Стандартная библиотека (`Shard.Cli/std/**/*.shard`)

Стандартная библиотека организована в пространстве имён `std/*`; пользовательские файлы подключают нужные модули явно через `import` (например `import std/*`, `import std/system/*` или `import std/collections/list as stdlist`).

### Система и утилиты (`std/system/`, `std/util/`)
- `Clock` (`fun now() -> int`)
- `ConsoleInput` (`fun readLine() -> string`), `ConsoleOutput` (`fun writeLine(string str) -> void`), `Console : ConsoleInput, ConsoleOutput`
- `System` (`Console console`, `Clock clock`, `Async async`, `Threads threads`, `Cancellation cancellation`, `Env env`, `Net net`)
- `Random` (`mut fun nextIntBetween(int from, int to) -> int`), `Seeded:Random(int seed)`, `Clocked:Random uses Clock`

В C11-рантайме предоставляются системные реализации `sh_rt_console`, `sh_rt_clock`, `sh_rt_async`, `sh_rt_threads`, `sh_rt_cancel_root`, `sh_rt_env`, `sh_rt_net`, `sh_rt_system` (а в deprecated C#-бэкенде — `__RuntimeConsole`, `__RuntimeClock`, `__RuntimeSystem`).

### Байты, окружение и сеть (`std/bytes/`, `std/env/`, `std/net/`)
- **`std/bytes/bytes.shard`:**
  - `error Utf8Error { InvalidSequence(int byteOffset) }`
  - `interface Bytes : Indexed<byte, int>, Sized`: `length()`, `slice(from, to)`, `sliceFrom(from)`, `indexOf`, `indexOfBytes`, `startsWith`, `endsWith`, `toUtf8() -> string or Utf8Error`, `toUtf8Lossy()`, `toHex()`, `toRawArray()`, `readUInt{16,32,64}{BE,LE}`. Атомарный RC (`is_atomic = 1, is_cyclic = 0`), $O(1)$ zero-copy слайсинг и zero-copy передача между OS-потоками, автоматические `Eq<Bytes>`, `Hash<Bytes>`, `Ord<Bytes>`, `Display<Bytes>`.
  - `library Bytes`: `empty()`, `fromUtf8(string)`, `fromArray(RawArray<byte>)`, `fromHex(string) -> Bytes?`, `concat(List<Bytes>)`.
  - `interface ByteBuffer : Indexed<byte, int>, Sized`: `length()`, `capacity()`, `mut fun set(int, byte)`, `reserve`, `clear`, `appendByte`/`appendBytes`/`appendUtf8`/`appendUInt{16,32,64}{BE,LE}`, `indexOfBytes`, `drainPrefix`, `toBytes`, `freeze`; `library ByteBuffer`: `empty()`, `withCapacity(int)`.
- **`std/env/env.shard`:**
  - `enum OsKind { Linux, MacOs, Windows, Unknown }`, `enum ArchKind { X86_64, Arm64, Unknown }`, `error EnvError { Missing(string key), InvalidInt(string key, string actual), InvalidBool(string key, string actual) }`.
  - `interface Env`: `args() -> List<string>`, `programPath() -> string`, `get(string) -> string?`, `all() -> Map<string, string>`, `currentDir() -> string`, `os() -> OsKind`, `arch() -> ArchKind` (полностью мокируемо через `use Env { ... }`).
  - `library Env`: `require(string)`, `getInt(string)`, `requireInt(string)`, `getBool(string)`.
- **`std/net/net.shard`:**
  - `data SocketAddr { string host; int port }`, `error NetError { AddressInUse(string), ConnectionRefused(string), ConnectionReset, BrokenPipe, TimedOut, Cancelled, HostNotFound(string), InvalidAddress(string), Closed, IoError(int, string) }`.
  - `interface TcpStream`: `read(int) with Cancellation -> Bytes or NetError`, `readExact(int) with Cancellation`, `write(Bytes) with Cancellation`, `writeAll(Bytes) with Cancellation`, `peerAddr()`, `localAddr()`, `setNoDelay(bool)`, `shutdownWrite()`, `close()`, `isClosed()`.
  - `interface TcpListener`: `accept() with Cancellation -> TcpStream or NetError`, `localAddr()`, `close()`, `isClosed()`.
  - `interface Net`: `listen(string, int)`, `listenReusePort(string, int)`, `connect(string, int) with Cancellation`, `resolve(string) with Cancellation -> List<string> or NetError`.

### Операторы индексации (`target[key]`)
- **Чтение `target[key]`:** поддерживается для `RawArray<T>`, `string` (возвращает `char` через `get(int)`) и любых типов с методом `get(K) -> V` (включая `Indexed<T, K>`, `List<T>` и ограничения дженериков `<C: Indexed<...>>`).
- **Запись и составное присваивание (`target[key] = val`, `+=`, `-=`, `++`, `--`):** поддерживаются для `mut RawArray<T>` и любых `mut`-объектов с 2-аргументным методом `mut fun set(K, V)` (для `+=`, `-=`, `++`, `--` требуется также `get`). Цель и индекс вычисляются ровно один раз; для `+=`/`-=`/`++`/`--` над nullable результатом `get` (например `T?`) выполняется unwrap с `panic("unexpected null")` при `null`.

### Коллекции и стандартные полиморфные capabilities (`std/collections/`)
- **Массивы (`std/collections/array.shard`):**
  - `interface RawArray<T>`: `length() -> int`, `get(int index) -> T`, `mut fun set(int index, T value) -> void`
  - `library RawArray`: `alloc<T>(int size) -> mut RawArray<T?>`, `filled<T>(int size, T value) -> mut RawArray<T>`, `copy<T>(RawArray<T> src, int srcIndex, mut RawArray<T> dst, int dstIndex, int count) -> void`
  - Литералы списков и массивов: `[1, 2, 3]` по умолчанию имеет тип `mut List<T>`, а при ожидаемом типе `RawArray<T>` контекстно преобразуется в `mut RawArray<T>`. Пустой литерал `[]` выводится из ожидаемого типа (`mut List<T>` по умолчанию, либо `mut RawArray<T>` при ожидаемом `RawArray<T>`).
- **Базовые интерфейсы (`std/collections/collections.shard`):**
  - `Iterator<T>` (`hasNext() -> bool`, `mut fun next() -> T`), `Iterable<T>` (`iterator() -> mut Iterator<T>`), `Sized` (`size()`, `isEmpty() -> bool`)
  - `Collection<T> : Iterable<T>, Sized` (`contains(T item) with Eq<T> -> bool`)
  - `Indexed<T, K>` (`get(K index) -> T`, `getOrNull(K index) -> T?`)
  - Атомарные ambient capabilities: `Eq<T>`, `Hash<T>`, `Ord<T>` (`compare(T? a, T? b) -> int`), `Display<T>`, а также `Compiler` (`std/reflection/compiler.shard`, см. [standard-capabilities.md](standard-capabilities.md)).
- **Списки (`std/collections/list.shard`), множества (`set.shard`), словари (`map.shard`):**
  - `List<T> : Collection<T>, Indexed<T, int>` (`first() -> T?`, `last() -> T?`, `slice(int from, int to) -> List<T>`, `mut fun add(T)`, `mut fun set(int, T)`, `mut fun removeAt(int)`, `mut fun clear()`, `mut fun insertBefore(int, T)`), реализация `Array<T>:List<T>` и `library List` (`empty<T>() -> mut List<T>`, `orderedEq<T>()`)
  - `Set<T>` / `Hash<T>:Set<T>` / `library Set` (`empty<T>()`) и `Map<K, V>` / `HashMap<K, V>:Map<K, V>` / `library Map` (`empty<K, V>()`)

### Строки (`std/string/string.shard`, `std/string/string_cursor.shard`)
- **Литералы строк:** обычные `"..."` (с интерполяцией `{expr}` и escape-последовательностями), raw-строки `r"..."` (без escape и интерполяции), многострочные интерполируемые `"""..."""` и raw многострочные `r"""..."""` (допускают переносы строк и встроенные `"`, `\r\n` нормализуется в `\n`).
- **UTF-8 курсор (`StringCursor`):** `s.byteLength() -> int`, `s.sliceBytes(int start, int end) -> string`, `s.cursor() -> mut StringCursor` с методами $O(1)$: `hasNext() -> bool`, `peek() -> char?`, `next() -> char?`, `prev() -> char?`, `bytePos() -> int`, `charPos() -> int`.
- **`library String`** (статические методы):
  - Создание: `empty() -> string`, `charRepeated(char c, int times) -> string`, `fromChar(char c) -> string`, `fromChars(List<char> chars) -> string`
  - Форматирование: `fromInt(int value) -> string`, `fromDouble(double value) -> string`, `fromBool(bool value) -> string`
  - Парсинг (однозначная неудача → `T?`): `parseInt(string s) -> int?`, `parseDouble(string s) -> double?`, `parseBool(string s) -> bool?`
  - Объединение: `join(string separator, List<string> parts) -> string`, `concat(List<string> parts) -> string`
  - Проверки и сравнение: `isNullOrEmpty(string? s) -> bool`, `isNullOrBlank(string? s) -> bool`, `compare(string a, string b) -> int`, `equalsIgnoreCase(string a, string b) -> bool`
- **Методы экземпляра `string`**:
  - Размер и пустота: `length() -> int`, `isEmpty() -> bool`, `isBlank() -> bool`
  - Символы: `get(int index) -> char`, `charAt(int index) -> char`, `charAtOrNull(int index) -> char?`, `toChars() -> mut List<char>`
  - Поиск: `contains(string value) -> bool`, `startsWith(string prefix) -> bool`, `endsWith(string suffix) -> bool`, `indexOf(string value) -> int?`, `indexOfFrom(string value, int startIndex) -> int?`, `lastIndexOf(string value) -> int?`
  - Подстроки: `substringFrom(int startIndex) -> string`, `substring(int startIndex, int length) -> string`
  - Преобразования: `toLower() -> string`, `toUpper() -> string`, `trim() -> string`, `trimStart() -> string`, `trimEnd() -> string`, `padLeft(int totalWidth, char paddingChar) -> string`, `padRight(int totalWidth, char paddingChar) -> string`, `replace(string oldValue, string newValue) -> string`, `remove(int startIndex, int count) -> string`, `insert(int startIndex, string value) -> string`
  - Разбиение: `split(string separator) -> mut List<string>`, `splitChar(char separator) -> mut List<string>`, `splitLines() -> mut List<string>`

### Математика (`std/math/math.shard`)
- **`library Math`** (компиляторные интринсики):
  - Округление: `floor(double) -> double`, `ceil(double) -> double`, `round(double) -> double` (половинные значения от нуля), `trunc(double) -> double`
  - Проверяемая конвертация в `int` (`int64`, `null` при `NaN`/`Infinity`/переполнении): `floorToInt(double) -> int?`, `ceilToInt(double) -> int?`, `roundToInt(double) -> int?`, `truncToInt(double) -> int?`
  - Сравнение и ограничение (перегрузки `int` и `double`): `min`, `max`, `clamp` (`panic` при `minValue > maxValue`), `abs` (для `int` `INT64_MIN` оборачивается без UB)
  - Степень и корень: `pow(double baseValue, double exponent) -> double`, `sqrt(double x) -> double`

### JSON (`std/json/json.shard`, `std/json/json_codec.shard`)
- `SerializationOptions`, `CompactOptions:SerializationOptions`, `PrettyOptions:SerializationOptions`.
- `union JsonValue` (`Null`, `Bool(bool value)`, `Number(double value)`, `String(string value)`, `Array(List<JsonValue> items)`, `Object(Map<string, JsonValue> entries)`) и `error JsonParseError` (`UnexpectedEof`, `UnexpectedChar`, `UnterminatedString`, `InvalidEscape`, `InvalidNumber`, `TrailingData`, `Expected`).
- `library Json`: `parse(string s) -> JsonValue or JsonParseError` ($O(n)$ UTF-8 курсор `StringCursor` + `match`), `serialize(JsonValue value) with SerializationOptions -> string`, `formatError(JsonParseError err) -> string`, `escapeString(string str) -> string`.
- `library JsonSerializer`: структурный `Encode<T>`/`Decode<T>` бэкенд поверх `JsonValue` (`toJsonValue`, `serialize`, `deserialize`, `deserializeJson`).

### Рефлексия и тестирование (`std/reflection/`, `std/testing/`)
- `Compiler` (`std/reflection/compiler.shard`) — ambient capability для инспекции имён/текстов аргументов вызова (`getMyArgumentName`, `getMyArgumentExpression`) и имени типа (`getTypeName<T>() -> string`, без `System.Reflection`).
- `Encode<T>` / `Decode<T>` (`std/reflection/codec.shard`) — compile-time синтезируемые структурные capabilities без `System.Reflection` (`Encoder`, `StructEncoder`, `SeqEncoder`, `MapEncoder`, `Decoder`, `StructDecoder`, `SeqDecoder`, `MapDecoder`, `error DecodeError`: `MissingField`, `UnexpectedType`, `InvalidValue`). Поддерживают примитивы, `T?`, `data` (в т. ч. вложенные, рекурсивные и generic), `List<T>`, `Set<T>`, `Map<K, V>` (и `Iterable<T>` для `Encode`), уважают `mut` vs read-only, работают через `or`, `use` и `revoke`.
- `TestRunner` (`std/testing/test_runner.shard`) — встроенный раннер утверждений в блоках `test`.
- `GeneralExpectation<T>`, `CollectionExpectation<V, T: Collection<V>>`, `library Expect` (`std/testing/expectations.shard`) — fluent-утверждения `expect(...)` / `expectCollection(...)` (`toBe`, `toContain`).

---

## 14. Локальные функции

Внутри любого блока кода (функции, метода, лямбды, `test`) можно объявлять локальные функции тем же синтаксисом, что и функции верхнего уровня (блочное тело `{ ... }` или тело-выражение `= expr`, дженерики `<T>`, `with`-capabilities):

```shard
fun main(System sys) {
    use sys.console
    var int acc = 0

    fun add(int x) {
        acc += x
    }
    fun fact(int n) -> int = if (n <= 1) 1 else n * fact(n - 1)

    add(fact(5))
    Console.writeLine("{acc}")
}
```

Правила:
- Локальная функция видна с точки объявления до конца текущего блока (поддерживается саморекурсия).
- Запрещены `mut fun`, делегирование `by` и объявление без тела.
- Локальные переменные и `use`/`revoke`/`uselib` захватываются лексически (на момент объявления).
- `return` внутри локальной функции возвращает из неё; `break`/`continue` не пересекают её границу.

---

## 15. Встроенная конструкция `test`

Ключевое слово `test` создаёт узел дерева тестов. `test` разрешён **только** на верхнем уровне файла или внутри другого `test` (объявление `test` внутри `fun`, методов `Impl`/`library` и лямбд запрещено).

### Формы записи

```shard
// 1. Именованный блок (поддерживается строковая интерполяция и вложенные test)
test "List::empty" {
    val list = List::empty<int>()
    if (list.size() != 0) panic("expected empty list")
}

// 2. Инструкция: test statement (эквивалентно test "{statementCode}" { statement })
test on([1, 2, 3])
```

### Семантика и режимы запуска

- Тело `test` — отдельная лексическая `immut`-область (`void`-контекст):
  - Нельзя изменять внешние `var`-переменные/поля и вызывать `mut`-методы или изменять `var`-поля на внешних `mut`-объектах/capabilities (внешние `mut`-значения и capabilities проецируются как read-only).
  - Внутри `test` можно объявлять собственные `var`/`mut`-объекты и изменять их (в т. ч. в локальных функциях внутри этого `test`). Вложенный `test` образует новую `immut`-границу.
  - `use`/`revoke`/`uselib` внутри не выходят наружу, `return` без значения завершает текущий узел, `return value` и `break`/`continue` через границу `test` запрещены.
  - Эта же лексическая `immut`-проекция переиспользуется для будущих задач файберов `Async::scope` / `s.spawn { ... }` в одном OS-потоке: внешние `var`/`mut`-переменные и `mut`-capabilities видны внутри задачи как read-only (0 копий, без гонок на мутациях), а локальные `var`/`mut` внутри задачи создаются свободно.
- У `test` верхнего уровня нет `System` (доступны ambient-дефолты `Eq`, `Hash`, `Ord`, `Display`, `Compiler` и встроенная изменяемая capability `mut TestRunner` для проверок вроде `expect(...).toBe(...)` и `TestRunner.assert(...)`).
- В обычном режиме запуска (`dotnet run --project Shard.Cli -- main.shard`) `test`-узлы проходят полную проверку типов, но код для них не генерируется и `*.tests.shard` не загружаются.
- В тестовом режиме (`dotnet run --project Shard.Cli -- --test [path]`) загружаются в том числе `*.tests.shard`, `Main` запускает все `test` верхнего уровня с активным `TestRunner`, строит динамическое дерево результатов в консоли (падение ассерта или `panic` одного узла изолировано и не прерывает соседние), печатает отчёт и возвращает код выхода `0` или `1`.

---

## 16. `enum`, `union`, `match`, расширенный `is` и `typealias`

- **`enum`:** обычные (`enum LogLevel { Debug, Info, Warn, Error }`) с `ordinal()`, `fromOrdinal(int) -> T?`, `values() -> List<T>`, ambient `Eq`/`Hash`/`Ord`/`Display`/`Encode`/`Decode`, и типизированные (`enum HttpCode(int) { Ok = 200, NotFound = 404 }`, поддерживаются `int`/`int8..64`/`uint8..64`/`byte`/`char`/`string`, явное значение на каждом варианте, уникальность значений на этапе компиляции, `.value`, `::fromValue(V) -> T?`, без неявных приведений). Доступ к вариантам строго через `.` (`HttpCode.Ok`), статические методы — строго через `::` (`HttpCode::fromValue(200)`).
- **`union`:** закрытые алгебраические типы данных (чистые данные, как `data`: без методов, интерфейсов, наследования и `inner`). Единый синтаксис вариантов для `union` и `error` — только `Variant` и `Variant(Type field, ...)` (форма `Variant { ... }` удалена): например `JsonValue.Null`, `JsonValue.Number(42.0)`, `HttpEvent.Closed(1000, null)` и дженерики (`union Tree<T>`). Поддерживаются единое представление с `error` в IR/C11 (плоский стек или RC heap по результатам SCC), глубокое распространение `mut`/`val` и ambient `Eq`/`Hash`/`Display`/`Encode`/`Decode`.
- **`typealias`:** прозрачные псевдонимы типов, функциональных типов и дженериков (`typealias Pred = (int) -> bool`, `typealias StringMap<V> = Map<string, V>`) с проверкой циклов и сохранением `mut`/`?`.
- **`match`:** выражение с каноническим контекстным синтаксисом `.Variant` (для `error` обратная совместимость `return Missing("empty")` и `or IoError(error)` сохраняется), строгой проверкой исчерпываемости (`enum`, `union`, `error`, `bool`, конечные мульти-match кортежи до 64 комбинаций), ошибкой недостижимого `else`, guard-условиями `if`, `|` or-паттернами (с совпадающими именами привязок), литералами и включительными диапазонами (`'a'..'z'`, `200..299`, идентичными `for`), позиционной деструктуризацией (`.Closed(code, _)`, `.Closed(1000, null)`) и псевдонимом варианта (`.Closed as c -> c.code`).
- **Расширенный `is`:** smart-cast с прямым доступом к полям варианта (`if (node is JsonValue.Object) node.entries`, как у `if (err is IoError.Missing) err.path`), а также короткая форма и деструктуризация (`if (m is .Get | .Head)`, `if (doc is .Array(items))`, `if (cur.peek() is '}')`). Для интерфейсов `is` по-прежнему запрещён.

---

## 17. Многопоточность, файберы и `select` (`std/concurrency`)

Реализована модель Thread-per-Core + Thread-Pinned Fibers без раскраски функций (`async`/`await`): подробная спецификация приведена в [concurrency-and-multithreading.md](../architecture/concurrency-and-multithreading.md).

- **`Async.scope { s -> ... }` и `s.spawn { ... }`:** structured concurrency на файберах внутри одного OS-потока с переиспользованием `immut`-проекции из `test` (внешние `val` — zero-copy, внешние `var`/`mut` — read-only). Ранний `return` или `panic` отменяет соседние задачи скоупа и ожидает их завершения.
- **`Threads.spawn { ... }` и `ThreadHandle<T>`:** изолированные OS-потоки со своим RC/CC/event loop; захват внешних `var`/`mut` и `Impl` с `inner` запрещён; данные передаются deep copy (`string`, `Shared<T>`, `Channel<T>` — zero-copy через атомарный RC). `join()` приостанавливает только текущий файбер.
- **`Channel<T>` (`bounded`, `unbounded`), `Shared<T>` (`Shared::of`), `Cancellation` (`create`, `withTimeout`, корневой `SIGINT`/`SIGTERM` в `System.cancellation`).**
- **Оператор `select`:** мультиожидание каналов, `after(Duration)`, `cancelled` и опционального `else` с псевдослучайным выбором (fairness):

```shard
select {
    val msg = inbox.recv()      -> handle(msg)
    outbox.send(nextItem)       -> onSent()
    after(Duration::seconds(5)) -> sendHeartbeat()
    cancelled                   -> break
}
```

---

## 18. Конструкции на этапе парсинга / семантики (AST / Семантика)

Следующие конструкции уже разбираются парсером (и частично проверяются семантическим анализатором), но генератор C#-кода для них ещё не реализован:

- **Целочисленные generic-аргументы (`ArrayOf<5, int>`)**
- **Инструкция-заглушка `...` (`PlaceholderStmt`)**
