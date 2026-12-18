# Глава 3.3. Делегирование `by`, декораторы и анонимные реализации

> [← Глава 3.2](2_Interfaces_And_Implementations.md) · [Оглавление книги](../README.md) · [Следующая глава: Библиотеки и статические стратегии →](4_Libraries_And_Static_Strategies.md)

---

## Часть А. Быстрый старт и базовые механики

### Три формы делегирования `by`
Поскольку в **Shard** нет наследования классов, повторное использование и оборачивание реализаций строятся через композицию и ключевое слово `by`. Поддерживаются три уровня детализации:

1. **Полное делегирование реализации (`by expr`):**
   Все методы и поля интерфейса, которые не объявлены явно в текущей реализации, автоматически перенаправляются объекту `expr`:
   ```shard
   Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog {
       by next                            // providerName() перенаправляется к next автоматически

       mut fun charge(string orderId, int cents) -> string or PaymentError {
           val tx = next.charge(orderId, cents) or {
               AuditLog.record("payment-declined:{orderId}:{cents}")
               return error
           }
           AuditLog.record("payment-ok:{orderId}:{tx}")
           return tx
       }
   }
   ```
2. **Делегирование по подинтерфейсу (`SubInterface by expr`):**
   Удобно для сборки составных интерфейсов из независимых компонентов:
   ```shard
   Mixed:Console(ConsoleInput inp, ConsoleOutput out) {
       ConsoleInput by inp
       ConsoleOutput by out
   }
   ```
3. **Делегирование отдельного метода (`fun m(...) -> R by expr`):**
   Полезно, когда нужно проксировать только один-два метода конкретного контракта:
   ```shard
   Tagged:Clock(string label, Clock source) {
       fun now() -> int by source
   }
   ```

### Анонимные реализации (`Interface { ... }`)
Любой интерфейс можно реализовать прямо на месте без объявления отдельного имени `Impl:Interface`. Выражение `Interface { ... }` (в том числе обобщённое `Interface<T> { ... }`) создаёт **свежий `mut`-экземпляр** и захватывает внешние переменные, поля, параметры типа и активные capabilities:

```shard
val cmp = Ord<OrderReceipt> {
    fun compare(OrderReceipt? a, OrderReceipt? b) -> int {
        if (a is null && b is null) return 0
        if (a is null) return -1
        if (b is null) return 1
        if (a.totalCents < b.totalCents) return -1
        if (a.totalCents > b.totalCents) return 1
        return String::compare(a.orderId, b.orderId)
    }
}
```

Ещё более частый сценарий — возврат свежего итератора из метода коллекции с захватом внутреннего состояния:
```shard
fun iterator() -> mut Iterator<T> = Iterator<T> {
    var int index = 0
    fun hasNext() -> bool = index < _size
    mut fun next() -> T {
        if (index >= _size) panic("Iterator out of bounds!")
        return _data.get(index++) ?: panic("Unreachable state")
    }
}
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: декораторы без наследования и шаблонного проксирования
> [!NOTE]
> Без `by` любой декоратор или адаптер превращается в десятки строк однообразного перенаправления: `fun a() = next.a()`, `fun b(x) = next.b(x)` — и ломается каждый раз, когда в интерфейс добавляется новый метод. С `by next` декоратор пишет **только то, что он реально перехватывает** (`charge`), а всё остальное (`providerName`) продолжает проксироваться автоматически и безопасно.

### Под капотом и тонкие углы
1. **Мутабельность цели делегирования.** Если интерфейс содержит `mut fun` (например, `PaymentGateway` содержит `mut fun charge`), и вы делегируете этот метод через `by next`, то сам параметр или поле `next` обязан иметь тип **`mut PaymentGateway`** — проксировать мутацию через read-only ссылку нельзя.
2. **Конфликты и порядок приоритета при нескольких `by`.** Явно объявленный метод в теле `Impl:Interface` всегда побеждает делегирование `by`. Если делегируются два разных подинтерфейса (`ConsoleInput by inp` и `ConsoleOutput by out`), их методы не должны пересекаться без явного разрешения.
3. **Анонимная реализация и `use Interface { ... }`.** Конструкция `use Clock { fun now() -> int = 1700000000 }` — это сокращённая форма регистрации анонимной реализации прямо в контейнере capabilities. Она сразу создаёт `mut`-реализацию и кладёт её в текущий лексический блок.
4. **Захват `inner` в spy-объектах.** Когда в анонимной реализации для тестов вам нужно считать вызовы даже внутри обычного (не-`mut`) метода интерфейса, используйте поле `inner var int calls = 0`:
   ```shard
   mut val spy = PaymentGateway {
       inner var int calls = 0
       fun providerName() -> string = "spy"
       mut fun charge(string orderId, int cents) -> string or PaymentError {
           calls++
           return "spy-tx-{orderId}-{calls}"
       }
   }
   ```
   Механике `inner` и границам её допустимости будет посвящена отдельная глава в Части 4.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `Audited:PaymentGateway(mut PaymentGateway next)` с `by next` и переопределением только `charge` | Вручную переписывать прокси-вызовы `fun providerName() -> string = next.providerName()` |
| Фабрики политик и одноразовые стратегии через `Ord<T> { ... }`, `Eq<T> { ... }`, `Iterator<T> { ... }` | Плодить десяток именованных одноразовых `Impl:Ord<T>` ради пары строк сравнения |
| Собирать композитный интерфейс из двух зависимостей через `SubIfaceA by a; SubIfaceB by b` | Требовать единую тяжёлую реализацию там, где достаточно склеить два маленьких сервиса |

### В проекте `OrderEngine`
Делегирование и анонимные реализации пронизывают весь `OrderEngine`:
- **Декоратор с `by`** в [`services/decorators.shard`](../../../../examples/order-engine/services/decorators.shard#L3-L14):
  `Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog` делегирует `providerName()` через `by next` и перехватывает только `charge(...)`, записывая успешные и отклонённые платежи в `AuditLog`.
- **Композиция в [`main.shard`](../../../../examples/order-engine/main.shard#L21):** декоратор оборачивает базовый шлюз прямо в строке регистрации capability:
  ```shard
  use Audited:PaymentGateway(Sandbox:PaymentGateway(100000))
  ```
- **Анонимные реализации политик и форматов:**
  - `receiptOrdByTotal()` и `moneyToleranceEq(int maxDiffCents)` (с захватом параметра `maxDiffCents`!) в [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L30-L48);
  - `receiptDisplay()` в [`engine/formatting.shard`](../../../../examples/order-engine/engine/formatting.shard#L4-L7).
- **Анонимные моки и шпионы в тестах** в [`services/services.tests.shard`](../../../../examples/order-engine/services/services.tests.shard#L47-L78) и [`engine/engine.tests.shard`](../../../../examples/order-engine/engine/engine.tests.shard#L79-L86):
  фиктивные `Clock` и `PaymentGateway { ... }` создаются локально за 3–5 строк, а `Audited:PaymentGateway(spy)` проверяет работу декоратора без единого внешнего mock-фреймворка.

---

## Практика и самопроверка

1. **Почините делегирование.** Почему следующий декоратор не скомпилируется и как его исправить?
   ```shard
   interface Store {
       fun get(string key) -> string?
       mut fun put(string key, string val) -> void
   }

   Logging:Store(Store innerStore) uses mut AuditLog {
       by innerStore
       mut fun put(string key, string val) {
           AuditLog.record("put:{key}")
           innerStore.put(key, val)
       }
   }
   ```
2. **Напишите адаптер.** У вас есть `interface Readable { fun read() -> string }` и `interface Writable { mut fun write(string s) -> void }`, а также композитный `interface Channel : Readable, Writable`. Реализуйте `Pair:Channel(Readable r, mut Writable w)` с минимальным количеством строк кода.

<details>
<summary>Показать решение и разбор</summary>

1. Параметр `Store innerStore` передан как read-only, поэтому вызов `innerStore.put(key, val)` внутри `put` (как и потенциальное делегирование `mut`-методов через `by innerStore`) запрещён семантикой. Нужно изменить тип параметра на `mut Store innerStore`.
2. Используем делегирование по подинтерфейсам:
   ```shard
   Pair:Channel(Readable r, mut Writable w) {
       Readable by r
       Writable by w
   }
   ```

</details>

> [← Глава 3.2](2_Interfaces_And_Implementations.md) · [Оглавление книги](../README.md) · [Следующая глава: Библиотеки и статические стратегии →](4_Libraries_And_Static_Strategies.md)
