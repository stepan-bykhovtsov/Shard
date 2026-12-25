# Глава 4.3. Ambient-политики (`Eq`, `Hash`, `Ord`, `Display`) и критерий `with Eq<...>`

> [← Глава 4.2: Бизнес-сервисы как compile-time DI-контейнер](2_Business_Services_And_DI_Architecture.md) · [Оглавление книги](../README.md) · [Следующая глава: Внутренняя мутабельность inner и закон малого радиуса зависимости →](4_Inner_Mutability_And_Blast_Radius.md)

---

## Часть А. Быстрый старт и базовые механики

### Политики значений вместо методов на типах
В C# или Java сравнение (`Equals`), хеширование (`GetHashCode`), порядок (`CompareTo`) и строковое представление (`ToString`) жёстко прибиты к классу. В **Shard** у `data`-типов нет методов, а все четыре операции оформлены как **стандартные generic-интерфейсы** в [`collections.shard`](../../../../Shard.Cli/std/collections/collections.shard#L15-L29) и [`compiler.shard`](../../../../Shard.Cli/std/reflection/compiler.shard):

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
}
```

### Что предзагружено автоматически (Ambient defaults)
Чтобы вам не приходилось писать `use` для каждого `1 == 2`, компилятор в корневой области **каждой функции и каждой реализации** автоматически предзагружает стандартные ambient-политики:

| Категория типов | `Eq<T>` | `Hash<T>` | `Ord<T>` | `Display<T>` |
|---|---|---|---|---|
| Примитивы (`int`, `double`, `string`, `bool`, `char`) | да | да | да | да |
| `data` и `error` | структурный по полям | структурный по полям | **нет** | структурный |
| `List<T>`, `Map<K, V>`, `Iterable<T>` | — (через `Collection.contains` или явно) | — | — | рекурсивный (`[a, b]`, `{(k: v)}`, `{a, b}`) |
| `interface` и `Impl:Interface` | **нет** (только явно через `use`/`with`) | **нет** | **нет** | **нет** |

Также в корневом скоупе каждой функции и реализации предзагружен ambient **`Compiler`** для рефлексии имён и текстов аргументов вызова.

### Операторы `==` / `!=` против `===` / `!==`
В Shard два принципиально разных вида равенства:
1. **`a == b` и `a != b` (семантическое равенство через `Eq<T>`):**
   Когда ни один из операндов не является литералом `null`, `a == b` транслируется в вызов `Eq<T>.eq(a, b)` из активного контекста, а `a != b` — в `!Eq<T>.eq(a, b)`.
   Поэтому политику равенства можно переопределить в локальном блоке:
   ```shard
   val a = Money::{ cents = 1000 }
   val b = Money::{ cents = 1002 }

   val exact = a == b                    // false (структурный ambient Eq<Money>)
   {
       use moneyToleranceEq(5)           // свой Eq<Money> с допуском 5 центов
       val approx = a == b               // true!
   }
   val restored = a == b                 // снова false
   ```
   Если отозвать политику через `revoke Eq<int>`, оператор `==` для `int` внутри этого блока перестанет компилироваться.
2. **`a === b` и `a !== b` (ссылочная идентичность без `Eq<T>`):**
   Проверяют, указывают ли две ссылки на один и тот же объект в памяти.
   - Для `interface` и `Impl:Interface` встроенного `Eq` нет, поэтому `consoleA == consoleB` без явного `use`/`with Eq<Console>` **запрещён**, а `consoleA === consoleB` работает сразу.
   - Для примитивов значения (`1 === 1`) оператор `===` **запрещён** компилятором — используйте `==`.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: изоляция локального default от внешнего контекста
> [!IMPORTANT]
> Внешний код не должен тайно менять поведение вашей функции, если вы сами этого не разрешили! Поэтому действует строгое правило:
> - Функция **без** `with Eq<string>` использует собственный корневой ambient default `Eq<string>` (или свой внутренний `{ use ... }`), даже если вызывающий код подменил `Eq<string>` перед её вызовом.
> - Функция **с** `with Eq<string>` явно открывает точку расширения и получает активную политику `Eq<string>` из места вызова.

### Точный критерий `with Eq<...>`
Когда писать `with Eq<...>` в сигнатуре, а когда опираться на ambient? В `shard-v0.2` действует чёткий трёхступенчатый критерий:

1. **Для обобщённого параметра `<T>` — всегда явно в `with` или `uses`.**
   Для неизвестного типа `T` компилятор не знает, есть ли у него `Eq`. Поэтому `fun contains(T item) with Eq<T> -> bool` и `HashMap<K, V> uses Hash<K>, Eq<K>` всегда объявляют политику явно.
2. **Для конкретного типа во внутренних механиках и инвариантах — НИ В КОЕМ СЛУЧАЕ не выносите `with Eq<int>`!**
   Представьте метод `fun isEmpty() -> bool = _size == 0` или цикл `while (i != count)`. Если бы здесь стояло `with Eq<int>`, вызывающий код мог бы сделать `use Eq<int> { fun eq(int a, int b) -> bool = true }` и разрушить логику структуры данных. Внутренние проверки всегда опираются на локальный ambient default (или закрытый локальный `use`).
3. **Для конкретного типа как внешней настраиваемой политики пользователя (не ломающей инварианты) — выносите `with Eq<ConcreteType>`!**
   Классический пример — численный алгоритм, где точность остановки задаёт вызывающий код:
   ```shard
   fun estimateSinByTaylorSeries(double arg) with Eq<double> -> double {
       var double term = arg
       var double sum = term
       var int k = 1
       while (term != 0.0) {
           val denom = (2 * k) * (2 * k + 1)
           term = -term * arg * arg / (denom * 1.0)
           sum += term
           k++
       }
       return sum
   }
   ```
   Здесь цикл проверяет `term != 0.0` через **`Eq<double>` из контекста вызывающего**. По умолчанию используется точное сравнение с `0.0`, а пользователь может обернуть вызов в `{ use Eq<double> { fun eq(double a, double b) -> bool = ... } estimateSinByTaylorSeries(x) }` и задать собственный эпсилон-допуск!
   Тот же приём работает и для доменных типов: если функция сверки цен принимает политику допуска, она объявляет `fun pricesMatch(Money a, Money b) with Eq<Money> -> bool = a == b`, и вызывающий передаёт либо структурный default, либо `moneyToleranceEq(5)`.

### Под капотом и тонкие углы

1. **Отсутствие саморекурсии внутри анонимного `use Eq<int> { ... }`.**
   Посмотрите на такой код:
   ```shard
   {
       use Eq<int> {
           fun eq(int x, int y) -> bool = (x % 10) == (y % 10)
       }
       val sameLastDigit = 15 == 25    // true
   }
   ```
   Почему `(x % 10) == (y % 10)` внутри тела `eq` не уходит в бесконечную рекурсию? Потому что каждая реализация (в том числе анонимная) получает **свой собственный корневой контейнер** с ambient defaults, а не наследует саму себя из внешнего `use` (если только не просит его явно).
2. **Адаптер `Eq<T?>` поверх `Eq<T>`.**
   Если вы сравниваете два nullable-значения `T? == T?` (когда ни один из операндов не литерал `null`) или вызываете `List<int?>.contains(5)`, компилятор ищет `Eq<int?>`, а если его нет — автоматически строит адаптер поверх активного `Eq<int>`: оба `null` дают `true`, один `null` даёт `false`, два значения сравниваются через `Eq<int>.eq`.
3. **Независимость `Eq`, `Hash`, `Ord`, `Display`.**
   В отличие от иерархий вроде `Ord : Eq`, в STD Shard эти четыре интерфейса **не наследуют друг друга**. Поэтому `with Eq<T>, Hash<T>, Ord<T>, Display<T>` можно требовать в любом сочетании одновременно — конфликта композитных интерфейсов в `CapabilityContainer` не возникает.
4. **Рекурсивный `Display` и кастомизация для `data`.**
   Ambient `Display<List<Money>>` автоматически построит строку вида `[Money { cents = 1000, currency = "USD" }]`, а для строк внутри коллекций расставит двойные кавычки (`["a", "b"]`). Если для `data`-модели (например, `OrderReceipt`) нужен красивый бизнес-формат вместо структурного дампа, достаточно в блоке вывода зарегистрировать `use receiptDisplay()`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `fun isEmpty() -> bool = _size == 0` без `with Eq<int>` | Писать `fun isEmpty() with Eq<int>` — отдавать внутренний инвариант под чужую подмену |
| Выносить `with Eq<double>` / `with Eq<Money>` там, где допуск сравнения — настройка вызывающего | Зашивать магический `eps = 0.0001` внутрь алгоритма или плодить десятки флагов-аргументов |
| Сравнивать интерфейсы через `===` / `!==` | Пытаться применить `===` к `int` / `bool` или `==` к `Console` без `Eq<Console>` |

### В проекте `OrderEngine`
Откройте [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L30-L61), [`domain/domain.tests.shard`](../../../../examples/order-engine/domain/domain.tests.shard#L27-L54), [`engine/formatting.shard`](../../../../examples/order-engine/engine/formatting.shard#L4-L7) и [`main.shard`](../../../../examples/order-engine/main.shard#L40-L47):
- Поскольку для `data OrderReceipt` нет встроенного `Ord<OrderReceipt>`, в `policies.shard` определена явная фабрика политики `receiptOrdByTotal() -> Ord<OrderReceipt>`, а сортировка `sortList<OrderReceipt>(receipts)` принимает политику через `with Ord<T>`.
- Там же определена настраиваемая доменная политика `moneyToleranceEq(int maxDiffCents) -> Eq<Money>`, и тест `OrderPolicies.moneyToleranceEq` проверяет лексический откат: до блока `a == b` равно `false`, внутри `{ use moneyToleranceEq(5) ... }` — `true`, после выхода — снова `false`.
- В `main.shard` строки 40–47 регистрируют `use receiptOrdByTotal()` и `use receiptDisplay()`, сортируют чеки и выводят каждый через `Display<OrderReceipt>.display(r)`.

---

## Практика и самопроверка

1. **Утечёт ли подмена в функцию?** Что выведет следующий код?
   ```shard
   fun checkDefault(string a, string b) -> bool = a == b
   fun checkExplicit(string a, string b) with Eq<string> -> bool = a == b

   fun main(System sys) {
       use sys.console
       use Eq<string> {
           fun eq(string a, string b) -> bool = a.length() == b.length()
       }
       Console.writeLine("{checkDefault("abc", "xyz")}")
       Console.writeLine("{checkExplicit("abc", "xyz")}")
   }
   ```
2. **Диагноз по `with Eq`.** В каком из трёх случаев нужно писать `with Eq<...>`, а в каком нельзя?
   - `fun indexOf<T>(List<T> items, T target) -> int`
   - `fun clampPositive(int x) -> int = if (x == 0) 0 else x`
   - `fun convergeFixedPoint(double x0) -> double` (итерирует, пока `next != prev`)
3. **Запрос `Ord` для `data`.** Можно ли написать `sortList<Money>(prices)` без предварительного `use Ord<Money> { ... }`? Почему?

<details>
<summary>Показать решение и разбор</summary>

1. Программа выведет:
   ```text
   False
   True
   ```
   `checkDefault` не объявила `with Eq<string>`, поэтому использует собственный корневой ambient default (`"abc" == "xyz"` → `false`). `checkExplicit` объявила `with Eq<string>` и получила активную в `main` политику сравнения по длине (`3 == 3` → `true`).
2. - `indexOf<T>` — **обязательно `with Eq<T>`**, потому что тип `T` обобщённый.
   - `clampPositive(int x)` — **нельзя выносить `with Eq<int>`**: проверка `x == 0` является внутренней логикой функции и должна опираться на ambient `Eq<int>`.
   - `convergeFixedPoint(double x0)` — **идиоматично вынести `with Eq<double>`**, если критерий сходимости `next != prev` задуман как настраиваемый допуск пользователя и не ломает инвариантов.
3. **Нет, нельзя.** Для `data` (и `error`) компилятор автосинтезирует `Eq`, `Hash` и `Display`, но **не синтезирует `Ord`**, так как у произвольной структуры полей нет единственного естественного порядка. Нужно объявить реализацию `Ord<Money>` и активировать её через `use`.

</details>

> [← Глава 4.2: Бизнес-сервисы как compile-time DI-контейнер](2_Business_Services_And_DI_Architecture.md) · [Оглавление книги](../README.md) · [Следующая глава: Внутренняя мутабельность inner и закон малого радиуса зависимости →](4_Inner_Mutability_And_Blast_Radius.md)
