# Глава 3.2. Контракты `interface` и именованные реализации `Impl:Interface`

> [← Глава 3.1](1_Data_Types_And_Modeling.md) · [Оглавление книги](../README.md) · [Следующая глава: Делегирование `by` и анонимные реализации →](3_Delegation_And_Anonymous_Implementations.md)

---

## Часть А. Быстрый старт и базовые механики

### Контракт `interface` и композиция интерфейсов
`interface` задаёт набор операций (и при необходимости полей), с которыми работает клиентский код. Интерфейс может композиционно объединять несколько базовых интерфейсов:

```shard
interface ConsoleInput {
    fun readLine() -> string
}

interface ConsoleOutput {
    fun writeLine(string str) -> void
}

interface Console : ConsoleInput, ConsoleOutput
```

Правила членов интерфейса:
- поля интерфейса обязаны иметь явный тип и **не могут** иметь значения по умолчанию (`var int limit`);
- методы делятся на read-only (`fun`) и мутирующие состояние реализации (`mut fun`);
- у пустого композитного интерфейса (как `Console`) фигурные скобки `{}` можно опустить.

### Именованные реализации `Impl:Interface(...)`
Реализация связывается с интерфейсом через двоеточие:

```shard
interface PaymentGateway {
    fun providerName() -> string
    mut fun charge(string orderId, int cents) -> string or PaymentError
}

Stripe:PaymentGateway(string apiKey) {
    fun providerName() -> string = "stripe"

    mut fun charge(string orderId, int cents) -> string or PaymentError {
        if (cents <= 0) return PaymentError.ZeroOrNegativeAmount(cents)
        return "stripe-{orderId}"
    }
}
```

Создание экземпляра и права доступа:
```shard
mut val gw = Stripe:PaymentGateway("sk_test_123")  // конструктор возвращает mut PaymentGateway
val tx = gw.charge("ORD-1", 1000) or return error  // mut fun можно вызывать только на mut-ссылке
```

Реализация также поддерживает:
- параметры конструктора `Impl:Interface(T param, ...)`;
- собственные внутренние поля (`mut val`, `var`, `val`) и вспомогательные методы;
- захват зависимостей из контекста через `uses` (разберём в Части 4);
- обобщённые параметры типа `<T>` как в интерфейсе (`interface List<T>`), так и в реализации (`Array<T>:List<T>`).

### Приведение `as` и проверка типа `is`
- **`as` поддерживает только апкаст**: от реализации к её интерфейсу (`Stripe:PaymentGateway("...") as PaymentGateway`) или от дочернего интерфейса к базовому (`console as ConsoleOutput`). Даункаст (`PaymentGateway as Stripe:PaymentGateway`) и сужение `T as mut T` **запрещены**.
- **`is` / `is not` запрещены на интерфейсах**: проверить во время выполнения «является ли `gw` именно `Stripe:PaymentGateway`» нельзя — опирайтесь на сам контракт интерфейса.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: составное имя `Impl:Interface` без суффиксов
> [!IMPORTANT]
> В Java или C# классы часто получают громоздкие имена с повтором интерфейса: `InMemoryInventory`, `StripePaymentGateway`, `ArrayList`. В **Shard** сама реализация именуется парой **`Имя:Интерфейс`**, причём `Имя` без `:Интерфейс` не является самостоятельным типом:
> - `Array<T>:List<T>` (а не `ArrayList<T>:List<T>`);
> - `InMemory:Inventory` (а не `InMemoryInventory:Inventory`);
> - `Stripe:PaymentGateway` (а не `StripePaymentGateway:PaymentGateway`).
>
> Это избавляет код от тавтологии, позволяет спокойно иметь `InMemory:Inventory` и `InMemory:AuditLog` без конфликтов имён и делает точку создания объекта самодокументируемой.

### Под капотом и тонкие углы
1. **Какой тип у `this` внутри `fun` и `mut fun`?**
   - Внутри обычной `fun` ссылка `this` является **read-only**: вы не можете менять `var`-поля экземпляра и вызывать его `mut fun`, а также мутировать обычные `mut`-поля и `uses mut`-зависимости (для скрытой внутренней мутации без `mut fun` существует `inner`, который мы разберём в Части 4).
   - Внутри `mut fun` ссылка `this` имеет тип **`mut`**, открывая полный доступ к изменению состояния объекта.
2. **Строгость сигнатур при реализации методов интерфейса:**
   - обычный `fun` интерфейса можно реализовать **только** как `fun` (послабление до `mut fun` сломало бы обещание read-only-контракта);
   - `mut fun` интерфейса можно реализовать как `mut fun` **или** как более строгую `fun` (если конкретная реализация, например read-only заглушка, ничего не мутирует).
3. **Обязательный явный тип для полей с обобщёнными фабриками в `Impl`!**
   Посмотрите на поля в `InMemory:Inventory` и `Memory:AuditLog`:
   ```shard
   mut val Map<string, int> _stock = Map::empty<string, int>()
   mut val List<string> _items = List::empty<string>()
   ```
   В отличие от локальных переменных внутри функций, поля реализации `Impl:Interface` с вызовами обобщённых фабрик (`Map::empty<string, int>()`, `List::empty<string>()`) **должны объявляться с явным типом поля** (`Map<string, int>`, `List<string>`). Это гарантирует точное разрешение сигнатур методов и полей при анализе таблицы символов до вывода выражений.
4. **Порядок перегрузок в реализации.** Если в интерфейсе есть перегруженные методы, при вызове через интерфейс `first-match` проверяет их **в порядке объявления внутри `interface`**, а не в теле `Impl`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `InMemory:Inventory`, `Sandbox:PaymentGateway`, `Array<T>:List<T>` — короткое имя реализации | `InMemoryInventory:Inventory`, `StripePaymentGateway:PaymentGateway` — дублирование имени интерфейса |
| `mut val Map<string, int> _stock = Map::empty<string, int>()` — явный тип поля в `Impl` | Опускать тип поля у обобщённой фабрики в `Impl` или объявлять `_stock` как `mut var` без переприсваивания |
| Разделять читающий `fun available(...)` и мутирующий `mut fun reserve(...)` | Помечать все методы интерфейса как `mut fun` «на всякий случай» |
| Просить узкий базовый интерфейс (`ConsoleOutput`) вместо широкого (`Console`) | Передавать везде `Console` или пытаться делать `is` / даункаст по интерфейсам |

### В проекте `OrderEngine`
Изучите пару файлов [`services/interfaces.shard`](../../../../examples/order-engine/services/interfaces.shard#L1-L18) и [`services/implementations.shard`](../../../../examples/order-engine/services/implementations.shard#L1-L53):
- Три чётких интерфейса в [`services/interfaces.shard`](../../../../examples/order-engine/services/interfaces.shard):
  - `Inventory`: read-only `fun available(string sku) -> int` и два мутирующих метода `mut fun restock(...)`, `mut fun reserve(...) -> void or InventoryError`;
  - `PaymentGateway`: `fun providerName() -> string` и `mut fun charge(...) -> string or PaymentError`;
  - `AuditLog`: `mut fun record(string entry) -> void` и `fun entries() -> List<string>`.
- Три коротко названные реализации в [`services/implementations.shard`](../../../../examples/order-engine/services/implementations.shard):
  - `InMemory:Inventory` с полем `mut val Map<string, int> _stock = Map::empty<string, int>()`;
  - `Sandbox:PaymentGateway(int maxLimitCents) uses Clock, mut Random`;
  - `Memory:AuditLog` с полем `mut val List<string> _items = List::empty<string>()`.

---

## Практика и самопроверка

1. **Найдите две ошибки в объявлении реализации:**
   ```shard
   interface Counter {
       fun value() -> int
       mut fun inc() -> void
   }

   Simple:Counter {
       var int _v = 0
       mut fun value() -> int = _v
       fun inc() {
           _v++
       }
   }
   ```
2. **Апкаст и проверка типа.** Какие из этих трёх операций разрешены в `shard-v0.2`, а какие запрещены?
   ```shard
   // Предположим: interface Console : ConsoleInput, ConsoleOutput
   // mut val Console con = ...
   val a = con as ConsoleOutput
   val b = a as Console
   val c = a is ConsoleOutput
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Нарушения в `Simple:Counter`:
   - `mut fun value()` пытается ослабить read-only метод интерфейса `fun value()` до `mut fun` — это запрещено;
   - `fun inc()` пытается изменить `var`-поле `_v` из обычной не-`mut` функции (где `this` read-only). Нужно поменять модификаторы наоборот: `fun value() -> int = _v` и `mut fun inc() { _v++ }`.
2. Разбор трёх строк:
   - `a = con as ConsoleOutput` — **разрешено** (апкаст к базовому интерфейсу);
   - `b = a as Console` — **запрещено** (даункаст в Shard не допускается);
   - `c = a is ConsoleOutput` — **запрещено** (`is` работает только с `null`, `data` и `error`, но не с интерфейсами).

</details>

> [← Глава 3.1](1_Data_Types_And_Modeling.md) · [Оглавление книги](../README.md) · [Следующая глава: Делегирование `by` и анонимные реализации →](3_Delegation_And_Anonymous_Implementations.md)
