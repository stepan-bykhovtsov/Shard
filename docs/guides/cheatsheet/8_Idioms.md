# 8. Идиомы и антипаттерны `shard-v0.2`

> [← Глава 7](7_Testing_And_Cli.md) · [Оглавление](README.md) · [Полный учебник →](../book/README.md)

Концентрированный свод инженерных правил: как писать на **Shard (`shard-v0.2`)** чисто, безопасно и в согласии с дизайном языка.

---

## 1. Моделирование: `data` vs `interface` + `Impl` vs `library`

### 1.1 Роли конструкций и короткие имена `Impl:Interface`
```shard
// ✓ Идиоматично: data — открытые данные с val по умолчанию; короткое имя Impl:Interface
data Money {
    int cents
    string currency = "USD"
}
interface Inventory { ... }
InMemory:Inventory { ... }
Stripe:PaymentGateway { ... }

// ✗ Антипаттерн: тащить суффикс интерфейса в имя реализации и делать data свалкой var-полей
data BadOrder {
    var string id
    var int total
    var string status
}
StripePaymentGateway:PaymentGateway { ... }     // избыточный суффикс!
```

### 1.2 Четырёхступенчатый выбор для `library` и `interface`
```shard
// 1. Закрытые утилиты и фабрики -> обычная library (без interface, без состояния и без library<T>)
library MoneyFmt {
    fun formatCents(int cents, string currency) -> string = ...
}

// 2. Несколько чистых stateless-алгоритмов/версий, выбор на месте вызова -> library interface + select
library interface DiscountRule {
    fun apply(int subtotalCents) -> int
}
library Standard:DiscountRule { fun apply(int subtotalCents) -> int = subtotalCents }
library Vip:DiscountRule { fun apply(int subtotalCents) -> int = subtotalCents - (subtotalCents / 10) }

// 3. Сервисы/процессы с состоянием, uses-зависимостями или сквозной подменой сверху (main/test) -> interface + Impl + use
interface PaymentGateway { mut fun charge(string id, int cents) -> string or PaymentError }

// 4. Изменился сам контракт (аргументы/ошибки) -> новый interface вместо костылей поверх старого
```
> Помните: `select Vip:DiscountRule` действует **строго лексически внутри `{ ... }`** и не спускается вниз в вызываемые функции. Если политику нужно спустить сквозь граф вызовов — это обычный `interface` + `use`.

### 1.3 Делегирование `by` для декораторов вместо ручного прокси
```shard
// ✓ Идиоматично
Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog {
    by next                                     // providerName() делегируется автоматически
    mut fun charge(string orderId, int cents) -> string or PaymentError {
        val tx = next.charge(orderId, cents) or return error
        AuditLog.record("ok:{orderId}:{tx}")
        return tx
    }
}
```

---

## 2. Двумерная мутабельность и этикет `inner`

### 2.1 `val` по умолчанию + «возвращай `mut`, принимай read-only»
```shard
// ✓ Фабрика отдаёт mut, вызывающий сам решает: mut val или заморозка в val
fun empty<T>() -> mut List<T> = Array<T>:List<T>()

fun sum(List<int> items) -> int { ... }         // функция чтения НЕ требует mut List<int>

mut val items = List::empty<int>()              // ✓ mut val вместо mut var, если переменная не переприсваивается
items.add(10)

// ✗ Антипаттерн:
mut var items2 = List::empty<int>()             // лишний var
fun countSize(mut List<int> items) -> int { ... } // ненужное требование mut у функции чтения
```

### 2.2 Ортогональность `List<mut T>` vs `mut List<T>`
```shard
fun deactivateAll(List<mut User> users) {       // запрещено добавлять/удалять из списка, разрешено менять User
    for (u in users) u.active = false
}
```

### 2.3 Строгий этикет `inner` и малый радиус поражения
```shard
// ✓ Отлично: inner в тестовом spy-моке (минимальный радиус зависимости)
use PaymentGateway {
    inner var int calls = 0
    fun providerName() -> string = "spy"
    mut fun charge(string id, int cents) -> string or PaymentError { calls++; return "tx-{calls}" }
}

// ✗ Антипаттерн: прятать бизнес-мутацию за inner в центральном сервисе, от которого зависит весь проект.
// В ядре бизнес-логики лучше явно объявить mut fun и честно передать mut Service.
```

---

## 3. Capabilities как DI-контейнер и критерий `with Eq<...>`

### 3.1 Бизнес-сервисы через DI + `uses` против `with`
```shard
// ✓ Данные — параметрами; системные эффекты и бизнес-сервисы — через capabilities
fun submitOrder(string rawOrder)
    with mut Inventory, mut PaymentGateway, mut AuditLog, Clock -> OrderReceipt or OrderError { ... }

// Инвариант состояния (хеш-таблица, сервис с зависимостью на всё время жизни) -> uses
HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K> { ... }

// Разовая операция чтения/поиска -> with на методе
interface Collection<T> : Iterable<T>, Sized {
    fun contains(T item) with Eq<T> -> bool
}
```

### 3.2 Когда писать `with Eq<...>`, а когда брать ambient
```shard
// 1. Для <T> — всегда явно with Eq<T> / uses Eq<T>
fun containsItem<T>(List<T> xs, T target) with Eq<T> -> bool { ... }

// 2. Для конкретного типа во внутренней механике/инвариантах -> НЕ выносить with Eq<int>!
//    Иначе внешний use Eq<int> сломает инвариант (например, _size == 0).
fun isEmpty() -> bool = _size == 0

// 3. Для конкретного типа как ВНЕШНЕЙ ПОЛИТИКИ пользователя (инварианты не страдают) -> выносить with Eq<...>!
fun estimateSinByTaylorSeries(double arg) with Eq<double> -> double {
    // Вызывающий через use Eq<double> { ... } сам задаёт допуск (0.001 == 0.0 или нет)
    ...
    while (delta != 0.0) { ... }
    return sum
}
```

---

## 4. Коллекции, строки, ошибки и модули

### 4.1 `List<T>` вместо `RawArray<T>`
```shard
// ✓ Идиоматично: в прикладном коде и строковом API используется List<T>
val parts = line.splitChar('|')
val text = String::join(", ", parts)

// ✗ Антипаттерн: тащить RawArray<T> в бизнес-логику (RawArray — системный хендл для авторов коллекций).
```

### 4.2 Узкие слои ошибок, `?: panic("...")` и осторожный `!`
```shard
// ✓ Пояснённая паника при нарушении инварианта вместо немого '!'
val first = _data.get(0) ?: panic("Unreachable state: non-empty list has null slot")

// ✓ Узкие ошибки по слоям и явное оборачивание на границе
val draft = parseOrder(raw) or OrderError.InvalidInput(error)

// ✓ Smart-cast по error внутри блока 'or { ... }' через локальную переменную
submitOrder(raw) or {
    val err = error
    if (err is OrderError.PaymentFailed) { ... err.cause ... }
    return
}
```

### 4.3 Точечные `import` и `#` при коллизиях
```shard
// ✓ В рабочих модулях — точечные импорты (import .../* оставляем для STD и main.shard)
import std/collections
import domain
import services {interfaces}
import legacy/pricing as oldPricing
```

---

## 5. Тестирование (`*.tests.shard`)

```shard
// ✓ Файл *.tests.shard в том же namespace; префикс символа в листовых именах; mut-фикстуры в листе
test "OrderProcessor" {
    use Clock { fun now() -> int = 1700000100 }  // общая read-only фикстура защищена immut-границей

    test "OrderProcessor.submitOrder: wraps PaymentError into OrderError.PaymentFailed" {
        use Seeded:Random(7)                     // mut-реализация создаётся внутри листового test
        // ...
        expect(formatOrderError(err)).toBe("PAYMENT_FAILED: exceeds limit 1000")
    }
}
```

---

> [Оглавление](README.md) · [Полный учебник по Shard →](../book/README.md)
