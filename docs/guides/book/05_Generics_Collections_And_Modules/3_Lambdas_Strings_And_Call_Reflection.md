# Глава 5.3. Лямбды, строки (`List`-подход) и рефлексия вызовов `Compiler`

> [← Глава 5.2. Коллекции STL, протокол индексации `[]` и собственные итераторы](2_Collections_Indexing_And_Iterators.md) · [Оглавление книги](../README.md) · [Следующая глава: Пространства имён, `import` и `#`-квалификация →](4_Namespaces_Modules_And_Imports.md)

---

## Часть А. Быстрый старт и базовые механики

### Функциональные типы и формы записи лямбд
Функциональный тип записывается как `(Тип1, Тип2) -> ТипВозврата` (или `() -> ТипВозврата`, либо nullable `((int) -> int)?`). Для лямбда-выражений доступны четыре формы:

```shard
val (int, int) -> int add = { a, b -> a + b }        // типы параметров выведены из типа переменной
val mul2 = { int x -> x * 2 }                         // явные типы параметров
val () -> string ping = { -> "pong" }                 // явный пустой список параметров
val () -> void noop = { val x = 1 }                   // 0-параметрическая лямбда (удобна в expect({ ... }))
```

Когда последний параметр функции имеет функциональный тип, лямбду можно выносить за круглые скобки (trailing-лямбда). Последнее выражение в теле не-`void` лямбды возвращается автоматически:

```shard
fun applyTwice(int start, (int) -> int step) -> int = step(step(start))

val result = applyTwice(3) { n ->
    val doubled = n * 2
    doubled + 1                                       // возвращается неявно
} // 15
```

### Захват переменных и capabilities
Лямбды и локальные функции захватывают локальные переменные, параметры и активные capabilities (настроенные через `use` / `revoke`) из окружающей лексической области видимости:

```shard
fun makeCounterTag(string prefix) with Clock -> () -> string {
    var int seq = 0
    return { ->
        seq++
        return "{prefix}-{Clock.now()}-{seq}"         // захватила prefix, seq и Clock
    }
}
```

### Строковый API (`stl/string`) — всё на `List<T>`
В стандартной библиотеке [`Shard.Cli/stl/string/string.shard`](../../../../Shard.Cli/stl/string/string.shard) строки неизменяемы, а все разбиения и объединения работают **на `List<T>`** (`List<string>` и `List<char>`):

- **Статическая библиотека `library String`:**
  - создание: `String::empty()`, `String::charRepeated(c, times)`, `String::fromChar(c)`, `String::fromChars(List<char> chars)`;
  - форматирование и парсинг: `String::fromInt`, `fromDouble`, `fromBool`, а также безопасные парсеры `String::parseInt(s) -> int?`, `parseDouble(s) -> double?`, `parseBool(s) -> bool?`;
  - сборка строк: `String::join(string separator, List<string> parts) -> string`, `String::concat(List<string> parts) -> string`;
  - проверки и сравнение: `String::isNullOrEmpty(s?)`, `String::isNullOrBlank(s?)`, `String::compare(a, b)`, `String::equalsIgnoreCase(a, b)`.
- **Методы экземпляра `string`:**
  - размер/символы: `length()`, `isEmpty()`, `isBlank()`, `charAt(i)`, `charAtOrNull(i) -> char?`, `toChars() -> mut List<char>`;
  - поиск: `contains`, `startsWith`, `endsWith`, `indexOf(s) -> int?`, `indexOfFrom(s, start) -> int?`, `lastIndexOf(s) -> int?`;
  - нарезка и правка: `substringFrom(start)`, `substring(start, len)`, `toLower()`, `toUpper()`, `trim()`, `trimStart()`, `trimEnd()`, `padLeft(width, ch)`, `padRight(width, ch)`, `replace(old, new)`, `remove(start, count)`, `insert(start, val)`;
  - разбиение: `split(string sep) -> mut List<string>`, `splitChar(char sep) -> mut List<string>`, `splitLines() -> mut List<string>`.

### Рефлексия вызовов `Compiler` (`stl/reflection`)
Встроенный интерфейс [`Compiler`](../../../../Shard.Cli/stl/reflection/compiler.shard) — это ambient capability с двумя методами:

```shard
interface Compiler {
    fun getMyArgumentName(int argumentNo) -> string
    fun getMyArgumentExpression(int argumentNo) -> string
}
```

- `Compiler.getMyArgumentExpression(0)` возвращает исходный текст 0-го аргумента из **места вызова текущей функции**.
- `Compiler.getMyArgumentName(0)` возвращает имя переданного идентификатора/члена (например, `"draft"` для `draft`, `"sku"` для `item.sku`, или `""` для составного выражения/литерала).

```shard
import stl/reflection

fun traceInt(int value) with ConsoleOutput -> void {
    val expr = Compiler.getMyArgumentExpression(0)
    ConsoleOutput.writeLine("DEBUG {expr} = {value}")
}
// Вызов traceInt(price * qty) напечатает: DEBUG price * qty = 3000
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `Compiler` без runtime-рефлексии и `List` в `String`
> [!NOTE]
> В Shard нет тяжёлой runtime-рефлексии типов, атрибутов и стектрейсов для прикладной логики. Но для отладки и тестовых утверждений (`expect(x + 1).toBe(5)`) критически важно знать, *что именно* было передано в функцию на уровне исходного кода. Интерфейс `Compiler` решает эту задачу как обычная compile-time/ambient capability: компилятор оборачивает вызов функции, читающей `Compiler`, передавая имена и тексты аргументов из точки вызова, причём их можно даже локально подменить через `use Compiler { ... }` или отключить через `revoke Compiler`.

А единство `List<T>` во всём строковом API (`splitChar('|') -> mut List<string>`, `toChars() -> mut List<char>`, `String::join`, `String::fromChars`) гарантирует, что вы сразу получаете обычную коллекцию с `.size()`, `[i]`, `for (x in ...)` и `Expect`, не переключаясь между несовместимыми типами массивов.

### Под капотом и тонкие углы: анатомия `Expect` (`expectations.shard`)
Посмотрите, как устроен [`Shard.Cli/stl/testing/expectations.shard`](../../../../Shard.Cli/stl/testing/expectations.shard) — это эталонный синтез `Compiler`, перегрузок, дженериков и анонимных/именованных реализаций:

1. **Захват выражения в точке входа.** Когда вы пишете `expect(receipt.totalCents).toBe(expectedTotal)`, фабрика `Expect::expect` сохраняет текст левой части:
   ```shard
   fun expect<T>(T actual) -> GeneralExpectation<T> {
       val actualExpr = Compiler.getMyArgumentExpression(0)
       return Default<T>:GeneralExpectation<T>(actual, actualExpr)
   }
   ```
2. **Захват второго выражения внутри матчера.** Метод `toBe(T expected)` внутри `Default<T>:GeneralExpectation<T>` ещё раз вызывает `Compiler`:
   ```shard
   fun toBe(T expected) with mut TestRunner, Display<T>, Eq<T> {
       val expectedExpr = Compiler.getMyArgumentExpression(0)
       ExpectSupport::assertEq<T>(actual, actualExpr, expected, expectedExpr)
   }
   ```
   В результате сообщение при провале теста читается естественно: `"receipt.totalCents should be 3240 but was 3600"`.
3. **Разбор строки в `OrderEngine` и типовой `void`-контроль в лямбдах.** В 0-параметрической лямбде `{ list.get(-1) }` для `expect(...).toPanicWith(...)` последняя инструкция имеет не-`void` возвращаемый тип (`int`), поэтому если тело лямбды завершается вызовом метода с возвращаемым значением, а целевой тип — `() -> void`, либо добавьте явный `return`, либо присвойте результат `val _ = list.get(0)` (как в [`list.tests.shard`](../../../../Shard.Cli/stl/collections/list.tests.shard#L87)).
4. **Захват `Compiler` только при обращении.** Компилятор генерирует передачу стека аргументов `__WithCallArgs` только для тех функций, которые реально используют `Compiler` в теле или требуют его в `with Compiler`, поэтому для обычных функций накладные расходы равны нулю.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Использовать `s.splitChar('|')`, `String::join`, `String::parseInt` и проверять `isEmpty()` / `?:` | Парсить разделители вручную посимвольными индексами без необходимости |
| Использовать `Compiler.getMyArgumentExpression(i)` в диагностических и assert-обёртках | Тащить текстовые подписи руками вторым аргументом: `assertEq(x, "x", 10)` |
| Захватывать нужные локальные переменные в компактной лямбде `{ x -> ... }` | Писать многострочные вложенные лямбды с запутанной мутацией вместо именованной локальной `fun` |

### В проекте `OrderEngine`
Вся логика входного парсинга в [`engine/parser.shard`](../../../../examples/order-engine/engine/parser.shard#L5-L60) построена на строковом `List`-API:
1. `raw.trim()` и `trimmed.isEmpty()` отсекают пустую строку (`ParseError.EmptyInput`).
2. `trimmed.splitChar('|')` возвращает `mut List<string>`, что позволяет сразу проверить `parts.size() != 3` и прочитать `parts[0].trim()`, `parts[1].trim()`, `parts[2].trim()`.
3. `itemsPart.splitChar(',')` и `spec.trim().splitChar(':')` разбирают список позиций заказа.
4. `String::parseInt(rawQty) ?: return ParseError.InvalidQuantity(sku, rawQty)` и `String::parseInt(rawPrice) ?: ...` превращают однозначный сбой парсинга числа в доменный `ParseError`.
5. В [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L37) при равной стоимости заказа `receiptOrdByTotal` сравнивает строковые идентификаторы через `String::compare(a.orderId, b.orderId)`.

---

## Практика и самопроверка

1. **Строковый конвейер на `List`.** Напишите функцию `normalizeCsvTags(string raw) -> string`, которая разбивает `raw` по запятой `','`, убирает пробелы по краям каждого тега, переводит в нижний регистр, отбрасывает пустые и склеивает уникальные теги (в порядке первого появления или через `List`) строкой через `"; "`.
2. **Мини-ассерт на `Compiler`.** Напишите функцию `check(bool cond) with mut TestRunner -> void`, которая передаёт в `TestRunner.assert` исходный текст условия `cond` (через `Compiler.getMyArgumentExpression(0)`).
3. **Нюанс лямбд в `expect`.** Почему строка `expect({ map.get("missing") }).toPanic()` работает в `shard-v0.2` или когда в ней может понадобиться `val _ = ...; return`?

<details>
<summary>Показать решение и разбор</summary>

1. ```shard
   import stl/collections
   import stl/string

   fun normalizeCsvTags(string raw) -> string {
       mut val seen = Set::empty<string>()
       mut val clean = List::empty<string>()
       for (part in raw.splitChar(',')) {
           val tag = part.trim().toLower()
           if (tag.isEmpty()) continue
           if (seen.add(tag)) {
               clean.add(tag)
           }
       }
       return String::join("; ", clean)
   }
   ```
   Здесь `splitChar(',')` даёт `List<string>`, `Set` отсекает дубликаты, а `String::join("; ", clean)` собирает результат из `List<string>`.
2. ```shard
   import stl/reflection
   import stl/testing/test_runner

   fun check(bool cond) with mut TestRunner -> void {
       val expr = Compiler.getMyArgumentExpression(0)
       TestRunner.assert(expr, "{expr} expected to be true", cond)
   }
   ```
3. В 0-параметрической лямбде `{ expr }` для функционального типа `() -> void` блок из одной инструкции допустим, если семантика принимает выражение как инструкцию `ExprStmt` (как `map.get("missing")` в [`map.tests.shard`](../../../../Shard.Cli/stl/collections/map.tests.shard#L169)). Но если внутри многострочного блока лямбды последняя строка — возвращающее значение выражение вроде `val _ = list.get(0)`, присваивание в `_` или явный `return` делает намерение «вернуть `void`» однозначным.

</details>

> [← Глава 5.2. Коллекции STL, протокол индексации `[]` и собственные итераторы](2_Collections_Indexing_And_Iterators.md) · [Оглавление книги](../README.md) · [Следующая глава: Пространства имён, `import` и `#`-квалификация →](4_Namespaces_Modules_And_Imports.md)
