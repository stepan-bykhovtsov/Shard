# Глава 4. `data`, `interface`, `Impl:Interface` и `library` вместо `class`

> [← Глава 3](3_Functions_Lambdas_And_Overloads.md) · [Оглавление](README.md) · [Глава 5: Capabilities и compile-time DI →](5_Capabilities_And_CompileTime_DI.md)

В Shard ключевого слова `class` нет вообще. Всё, что в C#/Java/Kotlin сваливали в классы, здесь разделено на четыре чёткие роли.

## 1. `data` — чистые открытые данные (без методов и наследования)

```shard
data Money {
    int cents
    string currency = "USD"
}

val price = Money::{ cents = 1500 } // currency = "USD", тип price — Money (конструктор даёт mut Money)
```

Идиомы `data`:
- `data` описывает **структуру данных**, а не поведение (внутри `data` запрещены методы).
- Поля по умолчанию неизменяемые (`val`). Не превращайте `data` в «свалку `var`-полей» — добавляйте `var` только там, где изменение записи по месту действительно является частью модели.
- Называйте `data`-типы в `PascalCase` (`Money`, `User`), иначе при генерации C# возникнут предупреждения компилятора.

---

## 2. `interface` и `Impl:Interface` — контракты и инкапсулированное поведение

Интерфейсы могут содержать как методы, так и поля (но без инициализатора и с явным типом):

```shard
interface Inventory {
    fun available(string sku) -> int
    mut fun reserve(string sku, int quantity) -> void or InventoryError
}

InMemory:Inventory {
    mut val Map<string, int> _stock = Map::empty<string, int>()

    fun available(string sku) -> int = _stock.getOrNull(sku) ?: 0

    mut fun reserve(string sku, int quantity) -> void or InventoryError {
        // ... мутация _stock разрешена, потому что метод помечен mut fun
    }
}
```

Ключевые правила и идиоматика:
- **Короткое имя реализации без суффикса интерфейса:** пишите `Array:List`, `Seeded:Random`, `InMemory:Inventory`, `Stripe:PaymentGateway`. Имена вроде `ArrayList:List` или `StripePaymentGateway:PaymentGateway` — тавтология и антипаттерн. Полное имя типа всегда включает `:Interface` (`InMemory:Inventory` — это отдельное имя, а `InMemory` само по себе типом не является).
- **Поля с обобщёнными фабриками внутри `Impl`:** в `shard-v0.2` у полей реализации с обобщёнными инициализаторами указывайте тип явно (`mut val Map<string, int> _stock = Map::empty<string, int>()`).
- **Контракт `this`:** в обычной `fun` ссылка `this` является read-only (менять `var`-поля и вызывать `mut fun` на `this` нельзя); в `mut fun` ссылка `this` имеет тип `mut`.
- **Апкаст и проверки типов:** `as` разрешает только восходящее приведение (`Console as ConsoleOutput`), даункаст через `as` и проверка `is` на интерфейсах запрещены. `is` работает только для `null`, `data`-типов и `error`-вариантов.

---

## 3. Композиция и делегирование `by` вместо `extends`

Вместо наследования классов Shard предлагает встроенное делегирование `by` — для всей реализации, отдельного подинтерфейса или одного метода:

```shard
Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog {
    by next                                    // все нереализованные методы (providerName) уйдут в next

    mut fun charge(string orderId, int cents) -> string or PaymentError {
        val tx = next.charge(orderId, cents) or {
            AuditLog.record("failed:{orderId}")
            return error
        }
        AuditLog.record("ok:{orderId}:{tx}")
        return tx
    }
}
```

Анонимная реализация `Interface { ... }` — полноценное выражение, возвращающее свежий `mut`-экземпляр (удобно для итераторов, компараторов и моков):

```shard
val ord = Ord<int> {
    fun compare(int? a, int? b) -> int = ...
}
```

---

## 4. `library`, `library interface` и `select`: чистые пространства операций

`library` — статический модуль без экземпляров, без `mut`/`var` и без типового параметра на уровне самой библиотеки.

> [!NOTE]
> **Почему в Shard запрещён `library<T>`?**
> Типовой параметр `<T>` на типе описывает устройство его **состояния** или **контракта экземпляра**. У `library` нет ни состояния, ни экземпляров — это просто именованная группа чистых функций. Поэтому обобщёнными делаются сами функции внутри библиотеки (`List::empty<T>()`), а не библиотека целиком.

Для сменных stateless-стратегий есть `library interface` + `select`:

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
    by Standard:DiscountRule
    fun apply(int subtotalCents) -> int = subtotalCents - (subtotalCents / 10)
}
```

**Когда что выбирать (4-ступенчатый критерий):**
1. **Обычная `library`** — стабильные закрытые утилиты и фабрики к интерфейсам (`library List` для `interface List<T>`, `library String`, `library MoneyFmt`).
2. **`library interface` + `select`** — чистые stateless-алгоритмы/расчёты с несколькими профилями (`Fast:Sort`, `Vip:DiscountRule`), когда стратегию выбирает **вызывающий блок локально**. Важно: `select` действует **строго лексически в блоке `{ ... }`** и **не пробрасывается** в вызываемые ниже функции!
3. **Обычный `interface` + `Impl:Interface` + `use`/`with`/`uses`** — сервисы и бизнес-процессы (`V1:UserStatisticsProcessor`, `PaymentGateway`), когда выбор делается наверху (`main` или `test`) и должен прозрачно спускаться вниз по графу вызовов через DI.
4. **Новый `interface`** — когда меняется сам контракт (аргументы, гарантии, набор ошибок `or E`), а не реализация за тем же контрактом.

Для DSL вроде тестов в начале файла можно написать `use Expect` — это откроет все функции `library Expect` в текущем файле без префикса `Expect::`.

---

> [← Глава 3](3_Functions_Lambdas_And_Overloads.md) · [Оглавление](README.md) · [Глава 5: Capabilities и compile-time DI →](5_Capabilities_And_CompileTime_DI.md)
