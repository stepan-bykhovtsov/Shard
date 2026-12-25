# Глава 6.2. Выразительные проверки `Expect` и spy-моки без фреймворков

> [← Глава 6.1. Конструкция `test`, `*.tests.shard` и `immut`-граница изоляции](1_Builtin_Testing_And_Immut_Isolation.md) · [Оглавление книги](../README.md) · [Следующая глава: Сквозной разбор проекта `OrderEngine` и кодекс идиом `shard-v0.2` →](3_Capstone_OrderEngine_Walkthrough.md)

---

## Часть А. Быстрый старт и базовые механики

### Подключение `Expect` и основные матчеры
Стандартная библиотека утверждений живёт в [`Shard.Cli/std/testing/expectations.shard`](../../../../Shard.Cli/std/testing/expectations.shard). В шапке тестового файла обычно пишут:

```shard
import std/testing/expectations

use Expect
```

Top-level директива `use Expect` открывает перегруженные функции `expect(...)`, возвращающие специализированный интерфейс ожидания в зависимости от типа аргумента:

| Тип выражения в `expect(x)` | Контракт и доступные матчеры |
|---|---|
| Любой `T` (`GeneralExpectation<T>`) | `toBe(expected)`, `toNotBe(unexpected)` (через `Eq<T>`), `toRef(expected)`, `toNotRef(unexpected)` (через `===` / `!==`) |
| `bool` (`BoolExpectation`) | `toBe(b)`, `toNotBe(b)`, `toBeTrue()`, `toBeFalse()` |
| `string` (`StringExpectation`) | `toBe`, `toNotBe`, `toRef`, `toNotRef`, `toHaveLength(n)`, `toBeEmpty()`, `toNotBeEmpty()` |
| `T?` (`NullableExpectation<T>`) | `toBeNull()`, `toNotBeNull()`, `toBeSome(val)`, `toBe(opt)`, `toNotBe(opt)` |
| `T : Sized` (`SizedExpectation<T>`) | `toBe`, `toNotBe`, `toRef`, `toNotRef`, `toBeEmpty()`, `toNotBeEmpty()`, `toHaveSize(n)` |
| `T : Iterable<V>` | + `toContain(v)`, `toNotContain(v)`, `toContainAll(iter)`, `toContainExactlyUnordered(iter)` |
| `T : Collection<V>` | объединяет `SizedExpectation` и `IterableExpectation` |
| `List<V>` (`ListExpectation<V>`) | + `toEqual(otherList)`, `toNotEqual(otherList)` (поэлементное сравнение через `Eq<V>` без необходимости `use List::orderedEq`) |
| `Map<K, V>` (`MapExpectation<K, V>`) | `toBe`..`toHaveSize`, `toContainKey(k)`, `toNotContainKey(k)`, `toContainValue(v)`, `toContainEntry(k, v)`, `toNotContainEntry(k, v)`, `toHaveValueAt(k, expected)` |
| `() -> void` (`ActionExpectation`) | `toPanic()`, `toPanicWith(expectedSubstring)`, `toNotPanic()` |

### Моки и заглушки без фреймворков через `use`
В Shard не нужны библиотеки динамических прокси, кодогенерация моков или reflection-контейнеры: любой бизнес-сервис или системный эффект уже является `interface` в системе capabilities. Для подмены зависимости в тесте достаточно написать анонимную реализацию прямо в `use`:

```shard
use Clock {
    fun now() -> int = 1700000100
}
```

А если моку нужно **считать вызовы или сохранять аргументы** (spy-мок), даже из `fun`-методов без `mut`, используется модификатор `inner` (например, `inner var int calls = 0`):

```shard
use PaymentGateway {
    inner var int calls = 0
    fun providerName() -> string = "spy"
    mut fun charge(string orderId, int cents) -> string or PaymentError {
        calls++
        return "mock-{orderId}-{calls}"
    }
}
```

При этом оператор `return` внутри методов именованных и анонимных реализаций работает штатно, возвращая значение из конкретного метода интерфейса.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `Expect` как чистый Shard-код без магии компилятора
> [!NOTE]
> Вся библиотека `Expect` написана на самом Shard без единой специальной конструкции парсера:
> - точность выбора матчеров (`ListExpectation` вместо `GeneralExpectation`) опирается на **`first-match` порядок перегрузок** в `library Expect`;
> - автоматический вывод типов элементов для произвольных коллекций опирается на **вывод из ограничений** (`expect<V, T : Collection<V>>(T actual)`);
> - информативные сообщения при сбое (`"receipt.totalCents should be 3240 but was 3600"`) опираются на ambient capability **`Compiler.getMyArgumentExpression(...)`**;
> - перехват ожидаемых паник в `toPanic` / `toPanicWith` / `toNotPanic` опирается на `TestRunner.runCatchingPanic(() -> void action)`.

### Под капотом и тонкие углы
1. **`toBe` против `toEqual` для `List<T>`.**
   - `expect(list).toBe(other)` требует активный `Eq<List<T>>` (который по умолчанию не предзагружен — нужно `use List::orderedEq<T>()`).
   - `expect(list).toEqual(other)` из `ListExpectation<V>` требует только `Eq<V>` (для `int`, `string`, `data` он есть автоматически!), сравнивает списки поэлементно и при расхождении красиво форматирует оба списка.
2. **Spy-мок как объект для декораторов (`inner`).** Посмотрите на второй тест `Audited:PaymentGateway` в [`services/services.tests.shard`](../../../../examples/order-engine/services/services.tests.shard#L61-L78):
   ```shard
   mut val spy = PaymentGateway {
       inner var int calls = 0
       fun providerName() -> string = "spy"
       mut fun charge(string orderId, int cents) -> string or PaymentError {
           calls++
           return "spy-tx-{orderId}-{calls}"
       }
   }

   mut val audited = Audited:PaymentGateway(spy)
   val tx = audited.charge("ORD-2", 300) or panic("unexpected")
   expect(tx).toBe("spy-tx-ORD-2-1")
   ```
   Здесь анонимная реализация `PaymentGateway { ... }` создаётся не сразу в `use`, а как локальный `mut val spy`, который передаётся внутрь декоратора `Audited:PaymentGateway(spy)` — идеальный способ протестировать проксирование, логирование и обработку ошибок без единого мок-фреймворка.
3. **Проверка ветки ошибки `T or E` в тестах.** Идиоматичный паттерн тестирования отказа — перехватить ошибку через `or { ...; return }` и сразу поставить в следующей строке `panic("expected ...")`:
   ```shard
   submitOrder("ORD-102|STD|SKU-BOOK:2:1500") or {
       expect(error is OrderError.PaymentFailed).toBeTrue()
       expect(formatOrderError(error)).toBe("PAYMENT_FAILED: exceeds limit 1000")
       return
   }
   panic("expected OrderError.PaymentFailed")
   ```
   Если `submitOrder` неожиданно вернёт успех вместо ошибки, тест гарантированно упадёт на `panic(...)`.
4. **Проверка подмены ambient-политик в локальном блоке.** В [`domain/domain.tests.shard`](../../../../examples/order-engine/domain/domain.tests.shard#L41-L53) показано, как проверять блок-ограниченность `use`:
   ```shard
   expect(a == b).toBeFalse()
   {
       use moneyToleranceEq(5)
       expect(a == b).toBeTrue()
   }
   expect(a == b).toBeFalse()
   ```
5. **Подводный камень с `expect({ ... }).toNotPanic()` для выражений.** Лямбда для `ActionExpectation` имеет тип `() -> void`. Если внутри лямбды последняя строка возвращает значение, при необходимости добавьте `val _ = ...` или явный `return`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Использовать специализированные матчеры: `toBeTrue()`, `toHaveSize(n)`, `toEqual([...])`, `toContainKey(k)`, `toPanicWith("...")` | Писать везде только `expect(list.size() == 2).toBe(true)` и терять информативную диагностику |
| Подменять зависимости через анонимный `use Interface { ... }` (и `inner var` в spy-моках) | Проектировать `if (isTestMode)` флаги внутри боевых реализаций сервисов |
| Тестировать ожидаемую ошибку через `call() or { expect(error is ...); return }; panic("expected ...")` | Возвращать `null` или замалчивать неожиданный успех, делая тест ложнозелёным |

### В проекте `OrderEngine`
Все три техники — специализированные матчеры `Expect`, подмена политик/эффектов через `use` и анонимные spy-моки с `inner` — работают вместе в:
- [`domain/domain.tests.shard`](../../../../examples/order-engine/domain/domain.tests.shard) (`select`, `toEqual` / индексация, блок-ограниченный `use moneyToleranceEq(5)`);
- [`services/services.tests.shard`](../../../../examples/order-engine/services/services.tests.shard) (`use Clock { ... }`, `use Seeded:Random(42)`, `spy = PaymentGateway { inner var int calls = 0 ... }`);
- [`engine/engine.tests.shard`](../../../../examples/order-engine/engine/engine.tests.shard) (`test "OrderParser"`, `test "OrderProcessor"` с проверкой `OrderError.PaymentFailed` и `use PaymentGateway { inner var int calls = 0 ... }`).

---

## Практика и самопроверка

1. **Выбор матчера.** Для каждого утверждения подберите самый точный матчер из `Expect`:
   - проверить, что `m.getOrNull("x")` содержит `10`;
   - проверить, что `items` (`List<string>`) содержит те же элементы в том же порядке, что и `["a", "b"]`, без `use List::orderedEq<string>()`;
   - проверить, что вызов `parseOrder("")` завершился с ошибкой `ParseError.EmptyInput`;
   - проверить, что вызов `list.get(99)` паникует с подстрокой `"Index out of bounds!"`.
2. **Spy-мок с записью аргументов.** Напишите внутри `test` анонимный `mut val spy = AuditLog { ... }` с `inner`-состоянием (списком или счётчиком), который позволит проконтролировать вызовы `AuditLog.record(...)`, не нарушая интерфейс `AuditLog` (`fun entries() -> List<string>` — не-`mut`).
3. **Лямбда-ловушка `toNotPanic`.** Почему в `set.tests.shard` в тесте `expect({ set.clear(); return }).toNotPanic()` или `expect({ val _ = list.get(0) }).toNotPanic()` добавляют `return` или `val _ =`?

<details>
<summary>Показать решение и разбор</summary>

1. - `expect(m.getOrNull("x")).toBeSome(10)`
   - `expect(items).toEqual(["a", "b"])` (использует `ListExpectation<string>`, которой достаточно `Eq<string>`)
   - `parseOrder("") or { expect(error is ParseError.EmptyInput).toBeTrue(); return }; panic("expected EmptyInput")`
   - `expect({ val _ = list.get(99) }).toPanicWith("Index out of bounds!")` (или `expect({ list.get(99) }).toPanicWith(...)`)
2. ```shard
   mut val spy = AuditLog {
       inner mut val List<string> recorded = List::empty<string>()
       mut fun record(string entry) {
           recorded.add("SPY:{entry}")
       }
       fun entries() -> List<string> = recorded
   }
   ```
   Примечание: так как `record` в `AuditLog` и так `mut fun`, здесь достаточно `mut val List<string> recorded`, а `inner` пригодится, если понадобится мутировать поля (например, считать вызовы `entries()`, где метод `fun entries()` не-`mut`!):
   ```shard
   mut val spy = AuditLog {
       inner var int reads = 0
       inner mut val List<string> recorded = List::empty<string>()
       mut fun record(string entry) { recorded.add(entry) }
       fun entries() -> List<string> {
           reads++
           return recorded
       }
   }
   ```
3. `toNotPanic()` ожидает аргумент типа `() -> void`. Если последняя инструкция в многострочном блоке лямбды — вызов с не-`void` возвращаемым типом (например, `list.get(0) -> int`), явное присваивание `val _ = ...` или `return` гарантирует тип `void` для всего тела лямбды.

</details>

> [← Глава 6.1. Конструкция `test`, `*.tests.shard` и `immut`-граница изоляции](1_Builtin_Testing_And_Immut_Isolation.md) · [Оглавление книги](../README.md) · [Следующая глава: Сквозной разбор проекта `OrderEngine` и кодекс идиом `shard-v0.2` →](3_Capstone_OrderEngine_Walkthrough.md)
