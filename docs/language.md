# Язык Shard — справочник возможностей и синтаксиса

Документ описывает актуальные конструкции языка Shard, поддерживаемые компилятором: **формат синтаксиса** и **1–2 практических примера** для каждой возможности.

> Примечание о статусе компиляции:
> - **Полный цикл** — конструкция проходит лексинг, парсинг, семантический анализ и генерацию исполняемого C#-кода.
> - **AST / Семантика** — конструкция разбирается парсером (и при наличии правил проверяется семантическим анализатором), но генерация C# для неё ещё не реализована.

---

## 1. Базовые типы, комментарии, переменные и строки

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
Примитивные типы: `int`, `double`, `string`, `bool`, `void`. Модификаторы: `T?` (nullable), `mut T` (право изменения состояния объекта).

- `val` / `var` управляют только переприсваиванием самой переменной или поля (`x = ...`). Без указания `val`/`var` используется `val`.
- `mut` разрешает вызов `mut fun` и изменение `var`-полей объекта (для примитивов `mut` запрещён; для изменяемой переменной примитивного типа используется `var int x`).
- **Совместимость типов:** `mut T` неявно расширяется до read-only `T` (`mut T -> T`, `mut T? -> T?`). Обратное сужение `T -> mut T` запрещено (включая `as`). При выводе типа без `mut` (`val x = expr`, `var x = expr`) тип расширяется до read-only `T`; `mut val x = expr` / `mut var x = expr` сохраняют `mut`.
- **Ортогональность в дженериках:** `List<mut User>` — read-only список изменяемых элементов; `mut List<User>` — изменяемый список read-only элементов.

### Примеры
```shard
/* Вычисление и интерполяция строк */
fun calcDemo() -> int {
    val base = 10
    var int acc = 0
    acc += base * 2
    val double ratio = 0.5
    val string msg = "Result: {acc}, half: {acc * ratio}"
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

## 1a. Null-безопасность и smart-casts (`T?`, `?:`, `is [not] null`)

### Синтаксис
```shard
<Тип>? <имя> = null              // Nullable-тип (допускает null)
<выражениеNullable> ?: <fallback> // Оператор Элвиса (тип: T или T?)
<выражениеNullable> ?: return [expr]
<выражениеNullable> ?: panic(<сообщение>)
if (<имя> is [not] null) { ... }  // Smart-cast: внутри ветки <имя> имеет тип T
```
- Неявное преобразование `T -> T?` разрешено; присваивание `null` или `T?` в не-nullable `T` запрещено семантикой.
- Прямой доступ к членам, вызов методов или арифметика над `T?` запрещены до сужения типа (`is [not] null`) или распаковки (`?:`).
- Поддерживается flow-narrowing через `&&` / `||` и ранний выход (`if (x is null) return ...` сужает `x` до `T` в оставшейся части блока). При переприсваивании nullable-значения smart-cast сбрасывается.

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

## 2. Функции

### Синтаксис
```shard
fun <имя>(<Тип1> [<имя1>], ...) [with <Капабилити> [<псевдоним>], ...] [-> <ТипВозврата>] {
    <инструкции>
}

fun <имя>(<параметры>) [with ...] [-> <ТипВозврата>] = <выражение>
fun <имя>(<параметры>) [with ...] [-> <ТипВозврата>] by <объект>
```
Точка входа программы: `fun main(System sys)` (или `fun main(System sys) -> void`).

### Примеры
```shard
fun add(int a, int b) -> int = a + b

fun greet(string name) with ConsoleOutput out -> void {
    out.writeLine("Hello, {name}!")
}
```

```shard
fun main(System sys) -> void {
    use sys.console
    greet("Shard")
}
```

---

## 3. Интерфейсы и композиция интерфейсов

### Синтаксис
```shard
interface <Имя> [: <Базовый1>, <Базовый2>, ...] [{
    [mut] [val|var] <Тип> <поле>
    [mut] fun <метод>(<параметры>) [with ...] [-> <ТипВозврата>]
}]
```
Если у интерфейса нет тела, фигурные скобки можно опустить. Вызывать `mut fun` и изменять `var`-поля можно только на выражении типа `mut`.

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

## 4. Именованные реализации и делегирование (`Impl:Interface`, `uses`, `by`)

### Синтаксис
```shard
<ИмяРеализации>:<Интерфейс>[(<параметрыКонструктора>)] [[inner] uses [mut] <Капабилити> [<псевдоним>], ...] {
    [inner] [mut] [val|var] [<Тип>] <поле> [= <выражение>]
    <полеИнтерфейса> = <выражение>
    [mut] fun <метод>(...) ...
    by <выражение>
    <Подинтерфейс> by <выражение>
}
```
Создание экземпляра: `<ИмяРеализации>:<Интерфейс>(<аргументыКонструктора>)`. Требуемые зависимости из `uses` подставляются компилятором из активного контекста автоматически.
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

## 5. Система capabilities (контейнер зависимостей): `use`, `revoke`, `with`

### Синтаксис
```shard
use <выражениеРеализации>
use <Интерфейс> { <членыАнонимнойРеализации> }
revoke <Интерфейс>
```
- `use` регистрирует реализацию по ключу её интерфейса (или заменяет существующую с тем же ключом). Если передан `mut`-экземпляр (включая свежий конструктор или `use Interface { ... }`), capability регистрируется как `mut` и удовлетворяет как `with mut Cap`, так и `with Cap`; read-only экземпляр удовлетворяет только `with Cap`.
- `use Interface { ... }` создаёт анонимную реализацию с захватом внешних локальных переменных и активных capabilities.
- `revoke` удаляет capability из контейнера в текущем блоке (нельзя отозвать часть композитного интерфейса отдельно — нужно отзывать сам композит).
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

```shard
interface Flag {
    fun isEnabled() -> bool
}

fun check() with Flag f -> bool = f.isEnabled()

fun run(System sys, bool expected) -> bool {
    use sys.console
    use Flag {
        fun isEnabled() -> bool {
            ConsoleOutput.writeLine("checking: {expected}")
            return expected
        }
    }
    return check()
}
```

---

## 6. Приведение и проверка типов (`as`, `is`, `is not`)

### Синтаксис
```shard
<выражение> as <Тип>
<выражение> is [not] null
<выражение> is [not] <DataТип>
<выражение> is [not] <ErrorТип>[.<Вариант>]
```
- `as` для интерфейсов и реализаций разрешает только апкаст (реализация -> её интерфейс/базовый интерфейс, интерфейс -> базовый интерфейс); даункаст и сужение read-only `T` к `mut T` запрещены семантикой.
- `is` разрешён для `null`, `data`-типов и `error`-типов/вариантов; применение `is` к интерфейсам запрещено.
- Для `is [not] Error.Variant` выполняется smart-cast переменной ошибки с прямым доступом к полям варианта.

### Примеры
```shard
fun upcastExample(System sys) -> void {
    use sys.console
    val out = Console as ConsoleOutput
    out.writeLine("Upcasted!")
}
```

```shard
fun nullCheckExample(string? text) -> bool {
    if (text is not null) {
        return true
    }
    return false
}
```

---

## 6a. Обработка ошибок (`error`, `T or E`, `or`, `panic`, `is Error.Variant`)

Shard разделяет три уровня сбоев: отсутствие значения (`T?`), ожидаемые типизированные ошибки как значения (`T or E`) и фатальные сбои (`panic(...)`).

### Синтаксис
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
- Значение типа `T or E` нельзя использовать напрямую как `T` без обработки через `or`.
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

fun parseInt(string raw) -> int or ParseError {
    if (raw == "8080") return 8080
    return InvalidNumber(raw)
}

fun readPort(string path) -> int or ReadPortError {
    val text = readRaw(path) or IoError(error)
    val port = parseInt(text) or ParseError(error)
    return port
}
```

```shard
fun describePort(string path) -> string {
    val port = readPort(path) or {
        val err = error
        if (err is ReadPortError.IoError) {
            val inner = err.inner
            if (inner is IoError.Missing) return "missing:{inner.path}"
            if (inner is IoError.UnexpectedEnd) return "eof"
        }
        return "other"
    }
    return "port:{port}"
}

fun readPortOrDefault(string path) -> int {
    val maybePort = readPort(path) or null
    return maybePort ?: 8080
}
```

---

## 7. Управляющие конструкции (`if`, `while`, `for`, `return`, `break`, `continue`)

### Синтаксис
```shard
if (<условие>) <инструкция> [else <инструкция>]
while (<условие>) <инструкция>
for (<переменная> = <начало>..<конец>) <инструкция>
for (<переменная> in <коллекция>) <инструкция>
for (<инициализация>; <условие>; <шаг>) <инструкция>
```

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
```

```shard
fun countDown(int start) -> int {
    var x = start
    var steps = 0
    while (x > 0) {
        x--
        steps++
        if (steps == 10) break
    }
    return steps
}
```

---

## 8. Стандартная библиотека (`stl/*.shard`)

В `Shard.Cli/stl/` поставляются базовые определения:
- `Clock` (`fun now() -> int`)
- `ConsoleInput` (`fun readLine() -> string`), `ConsoleOutput` (`fun writeLine(string str) -> void`), `Console : ConsoleInput, ConsoleOutput`
- `System` (`Console console`, `Clock clock`)
- `Random` (`mut fun nextIntBetween(int from, int to) -> int`), `Seeded:Random(int seed)`, `Clocked:Random uses Clock`

В рантайме `ShardApp` предоставляются системные реализации `__RuntimeConsole`, `__RuntimeClock`, `__RuntimeSystem`.

---

## 9. Конструкции на этапе парсинга / семантики (AST / Семантика)

Следующие конструкции уже разбираются парсером (и частично проверяются семантическим анализатором), но генератор C#-кода для них пока не реализован:

### `data`-классы и инициализация `Type::{ ... }`
```shard
data Person {
    string name
    int age = 0
}
// val p = Person::{ name = "Alice", age = 25 }
```

### Библиотеки (`library interface`, `library`) и статический доступ `::`
```shard
library interface Math {
    fun sqrt(double x) -> double
}

library Fast:Math {
    fun sqrt(double x) -> double = x
}
// val r = Math::sqrt(4.0)
```

### Встроенные `test`-блоки, массивы, generic-типы, лямбды
```shard
test "scoring check" {
    val arr = [1, 2, 3]
    val items = ArrayOf<5, int>()
    val filtered = items.filter { v -> v > 1 }
}
```
