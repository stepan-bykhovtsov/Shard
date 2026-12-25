# Глава 3.4. `library`, `library interface`, `select` и выбор архитектуры

> [← Глава 3.3](3_Delegation_And_Anonymous_Implementations.md) · [Оглавление книги](../README.md) · [Следующая глава: Ментальная модель capabilities →](../04_Capabilities_And_CompileTime_DI/1_Capabilities_Mental_Model.md)

---

## Часть А. Быстрый старт и базовые механики

### Чистые пространства операций (`library`)
`library` объединяет **статические неизменяемые функции и константы** без создания экземпляров:

```shard
library MoneyFmt {
    fun formatCents(int cents, string currency) -> string {
        val whole = cents / 100
        val rem = cents % 100
        val pad = if (rem < 10) "0" else ""
        return "{whole}.{pad}{rem} {currency}"
    }

    fun format(Money m) -> string = formatCents(m.cents, m.currency)
}

// Вызов через '::'
val text = MoneyFmt::formatCents(1205, "USD")
```

Внутри `library` и `library interface` **запрещены любые изменяемые члены**: `var`, `mut`, `mut val`, `mut var`, `mut fun`, `inner`, а также `val` с выведенным `mut`-типом. Статические поля вычисляются как неизменяемые значения.

### Статический полиморфизм: `library interface` и `select`
Когда существует несколько **чистых алгоритмов без состояния** с одинаковым контрактом, объявляется `library interface` и его статические реализации `Lib:LibraryInterface`:

```shard
library interface DiscountRule {
    fun ruleName() -> string
    fun apply(int subtotalCents) -> int
}

library Standard:DiscountRule {
    fun ruleName() -> string = "standard"
    fun apply(int subtotalCents) -> int = subtotalCents
}

library Vip:DiscountRule {
    by Standard:DiscountRule               // делегирование нереализованных методов
    fun apply(int subtotalCents) -> int = subtotalCents - (subtotalCents / 10)
}
```

Вызывать методы такой библиотеки можно двумя способами:
1. **Напрямую по полному имени:** `Vip:DiscountRule::apply(1000)`.
2. **Через лексический выбор `select`:**
   ```shard
   fun computeFinalTotal(bool isVip, int subtotalCents) -> int {
       if (isVip) {
           select Vip:DiscountRule
           return DiscountRule::apply(subtotalCents)
       }
       select Standard:DiscountRule
       return DiscountRule::apply(subtotalCents)
   }
   ```

### Top-level `use Library`
Если статические функции библиотеки используются в файле на каждом шагу (классический пример — `Expect` в тестах), директиву `use <Library>` (или `use <Lib>:<LibraryInterface>`) можно написать **на верхнем уровне файла** после `import`:

```shard
import std/testing/expectations

use Expect

test "example" {
    expect(2 + 2).toBe(4)                  // вместо Expect::expect(2 + 2).toBe(4)
}
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: почему запрещён `library<T>`
> [!IMPORTANT]
> В `shard-v0.2` у `library` **нет параметров типа** (`library Box<T>` запрещён, хотя методы внутри `library` могут быть дженериками: `fun empty<T>() -> mut List<T>`).
>
> Причина прямая: `library` не имеет экземпляров и не хранит состояния — она не может «содержать внутри себя значение типа `T`». Обобщать нужно не статическое пространство функций, а конкретные алгоритмы внутри него (`List::empty<T>()`) либо контракты с данными и экземплярами (`interface List<T>`, `data Box<T>`).

### Под капотом и тонкие углы: главное правило `select`!
1. **`select` действует строго лексически в блоке и НЕ передаётся вниз по стеку вызовов!**
   Это важнейшее отличие `select` от `use`:
   ```shard
   fun helper(int cents) -> int = DiscountRule::apply(cents) // ОШИБКА: в этом файле/блоке DiscountRule не выбран!

   fun outer() -> int {
       select Vip:DiscountRule
       return helper(1000)                 // select НЕ уйдёт внутрь helper!
   }
   ```
   `select Vip:DiscountRule` работает как локальный статический алиас для `DiscountRule::...` только внутри блока `{ ... }`, где он написан (и вложенных блоков/локальных функций этого же блока). Если стратегию нужно передавать **динамически вниз по стеку вызовов** (например, задать в `main` или `test`, чтобы глубоко внутри `submitOrder` использовалась выбранная реализация), вместо `library interface` нужен обычный `interface` + `use`!
2. **Одноимённые `interface` и `library` в одном `namespace`.**
   Обратите внимание на STD: в `std/collections/list.shard` одновременно живут `interface List<T>` и `library List`. Конфликта нет:
   - оператор `::` (`List::empty<int>()`) всегда обращается к `library List`;
   - тип `List<int>` и вызов на значении (`xs.size()`) обращаются к `interface List<T>`.
3. **Упрощение имён `Lib:LibraryInterface`.** Как и в `Impl:Interface`, две библиотеки `Fast:MathOps` и `Fast:StringOps` имеют разные составные имена и не конфликтуют между собой.

### Четырёхступенчатая матрица выбора архитектуры (`library` vs `interface`)

| Потребность | Что выбрать | Пример |
|---|---|---|
| **1. Чистые утилиты / фабрики без вариативности** | `library Name` | `MoneyFmt`, `String`, `List` |
| **2. Несколько чистых stateless-алгоритмов, выбор прямо на месте вызова** | `library interface` + `select` | `DiscountRule` (`Standard:DiscountRule`, `Vip:DiscountRule`) |
| **3. Сервис с состоянием, `uses`-зависимостями или сквозной подменой сверху по стеку (`main` / `test`)** | `interface` + `Impl:Iface` + `use` | `Inventory`, `PaymentGateway`, `AuditLog` |
| **4. Изменился сам контракт (аргументы, возврат, типы ошибок)** | Новый `interface` | Отдельный контракт вместо флагов и костылей |

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `library MoneyFmt` для чистых функций форматирования и фабрик | Делать `interface MoneyFormatter` + `Default:MoneyFormatter` ради одной чистой функции без состояния и подмены |
| `library interface DiscountRule` + `select` в месте выбора тарифа | Просить `library interface` там, где реализацию нужно подменить сверху из теста по всему дереву вызовов |
| Обычный `interface` + `use` для сквозных сервисов и эффектов | Пытаться эмулировать глобальное состояние через `library` (компилятор запретит `var` и `mut`) |
| Выносить `use Expect` на верхний уровень `*.tests.shard` | Захламлять каждый тест десятками `Expect::expect(...)` |

### В проекте `OrderEngine`
Все три уровня — `library`, `library interface` и `interface` — показаны в деле в одной связке:
- [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L4-L28):
  - `library MoneyFmt` инкапсулирует форматирование центов в строку без состояния и контрактов;
  - `library interface DiscountRule` задаёт стратегии расчёта скидки `Standard:DiscountRule` и `Vip:DiscountRule` (которая делегирует `ruleName()` через `by Standard:DiscountRule` и переопределяет только `apply`);
- [`engine/processor.shard`](../../../../examples/order-engine/engine/processor.shard#L6-L13):
  `computeFinalTotal(bool isVip, int subtotalCents)` выбирает политику локально прямо по флагу заказа через `select Vip:DiscountRule` / `select Standard:DiscountRule`;
- [`domain/domain.tests.shard`](../../../../examples/order-engine/domain/domain.tests.shard#L4-L25):
  `use Expect` на верхнем уровне файла упрощает все утверждения `expect(...)`, а блоки `test "DiscountRule"` проверяют и `Standard`, и делегирование `ruleName()` у `Vip:DiscountRule`.

---

## Практика и самопроверка

1. **Почему не скомпилируется?** Найдите все ошибки в следующем коде:
   ```shard
   library StateCounter<T> {
       var int calls = 0
       fun inc(T x) -> int {
           calls++
           return calls
       }
   }
   ```
2. **Объясните поведение `select`.** Скомпилируется ли этот фрагмент и что он вернёт?
   ```shard
   library interface Tax { fun rate() -> int }
   library Base:Tax { fun rate() -> int = 10 }
   library Zero:Tax { fun rate() -> int = 0 }

   fun calcTax(int amount) -> int = amount * Tax::rate() / 100

   fun run() -> int {
       select Zero:Tax
       return calcTax(500)
   }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Сразу две фундаментальные ошибки:
   - `library StateCounter<T>` — параметры типа у самой `library` запрещены (`library` не имеет экземпляров и не хранит `T`);
   - `var int calls = 0` — любые изменяемые поля и мутации в `library` запрещены. Для счётчика с состоянием нужен `interface` + `Impl:Interface` (или локальный `var int`).
2. Этот код **не скомпилируется**: внутри `calcTax` обращение к `Tax::rate()` не видит активного выбора `select`, потому что `select Zero:Tax` в `run()` действует строго лексически в блоке `run()` и **не передаётся вниз по стеку вызовов** в `calcTax`. Если нужно передавать политику `Tax` вниз в `calcTax` из вызывающей функции, замените `library interface Tax` на обычный `interface Tax` и используйте `with Tax` + `use Zero:Tax`.

</details>

> [← Глава 3.3](3_Delegation_And_Anonymous_Implementations.md) · [Оглавление книги](../README.md) · [Следующая глава: Ментальная модель capabilities →](../04_Capabilities_And_CompileTime_DI/1_Capabilities_Mental_Model.md)
