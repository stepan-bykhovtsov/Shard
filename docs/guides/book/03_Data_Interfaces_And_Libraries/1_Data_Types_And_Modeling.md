# Глава 3.1. Типы данных (`data`) и моделирование без методов

> [← Глава 2.4](../02_Nullability_Mutability_And_Errors/4_Mastering_Or_And_Layered_Errors.md) · [Оглавление книги](../README.md) · [Следующая глава: Контракты `interface` и реализации →](2_Interfaces_And_Implementations.md)

---

## Часть А. Быстрый старт и базовые механики

### Объявление `data` и конструктор `Type::{ ... }`
В **Shard** носители данных описываются конструкцией `data`. Имя `data`-типа принято писать в `PascalCase`, а поля по умолчанию считаются `val` (неизменяемыми):

```shard
data Money {
    int cents
    string currency = "USD"
}

data LineItem {
    string sku
    int quantity
    Money unitPrice
}
```

Экземпляр создаётся через литерал `Имя::{ ... }`:
```shard
val price = Money::{ cents = 1500 }                // currency получит значение по умолчанию "USD"
val item = LineItem::{
    sku = "SKU-BOOK",
    quantity = 2,
    unitPrice = price
}
```

Правила полей при создании:
- поля без значения по умолчанию (включая поля с типом `T?`, если для них не задано `= null`) обязаны быть указаны в `::{ ... }`;
- поля со значением по умолчанию можно опустить при конструировании;
- порядок полей внутри `::{ ... }` может быть любым, но имена должны совпадать с объявлением `data`.

### Обобщённые `data`-типы (`<T>`) и мутабельность полей
`data` поддерживает параметры типа и (при явной необходимости) изменяемые `var`- или `mut`-поля:

```shard
data Box<T> {
    T value
    string? tag = null
}

data MutableCounter {
    var int value
}

val boxed = Box<int>::{ value = 42 }
mut val counter = MutableCounter::{ value = 0 }
counter.value += 1                                 // разрешено только через mut-ссылку
```

> [!NOTE]
> Внутри блока `data { ... }` **запрещены методы (`fun`)**. Поведение и алгоритмы над данными размещаются либо в чистых функциях, либо в `library`, либо за контрактами `interface`.

### Автосинтез `==`, `Display` и проверка `is`
Для любого `data`-типа в `shard-v0.2`:
- автоматически синтезируются структурное равенство `==`/`!=` (ambient `Eq<T>`), хеширование (`Hash<T>`) и строковое представление (`Display<T>`);
- работает проверка `x is Money` / `x is not Money` (полезно при обобщённых границах или проверках типа);
- работает сравнение ссылочной идентичности `a === b` и `a !== b`.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `data` без методов вместо классов ООП
> [!IMPORTANT]
> В классическом ООП-классе данные, инварианты, побочные эффекты и полиморфное поведение смешаны в одном месте: со временем простая сущность `Order` обрастает зависимостями на базу данных, логгер и платёжный шлюз.
>
> `shard-v0.2` жёстко разрывает эту связку:
> - `data` — прозрачный, дешёвый носитель данных без скрытых зависимостей и наследования;
> - чистая логика над `data` — обычные функции или `library` (`MoneyFmt::format(m)`, `parseOrder(raw)`);
> - полиморфизм и состояние с инвариантами — `interface` + `Impl:Interface(...)`.
>
> Такой код тривиально тестировать: чтобы создать `OrderDraft` или `Money`, не нужно поднимать ни одного сервиса или мока.

### Под капотом и тонкие углы
1. **Имена в `PascalCase` и предупреждение Roslyn `CS8981`.** Компилятор транслирует `data` в C#-типы, а в проекте `Shard.Tests` любое предупреждение компилятора (включая `CS8981` для имён типов целиком из строчных букв вроде `data user`) считается ошибкой сборки. Называйте все `data`-типы в `PascalCase` (`User`, `Money`, `OrderReceipt`).
2. **Конструктор `Type::{ ... }` всегда возвращает `mut Type`.**
   - Если сохранить результат в `val m = Money::{ cents = 100 }`, тип `m` автоматически расширится до read-only `Money`.
   - Но внутри списочного литерала `[ OrderReceipt::{ ... } ]` без явной аннотации типа списка компилятор выведет `mut List<mut OrderReceipt>`! Если дальше ожидается `List<OrderReceipt>`, укажите тип явно: `mut val List<OrderReceipt> receipts = [ OrderReceipt::{ ... } ]`.
3. **Не превращайте `data` в свалку `var`-полей.** Если у сущности все поля `var` и есть сложный жизненный цикл с инвариантами (например, баланс склада не может стать отрицательным), ей место за интерфейсом (`Inventory` + `InMemory:Inventory`), где мутация контролируется через `mut fun reserve(...) -> void or InventoryError`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `data Money { int cents; string currency = "USD" }` — неизменяемые поля по умолчанию | Помечатать все поля `data` как `var` «на будущее» |
| Передавать `OrderDraft` в чистые функции или методы интерфейсов по read-only ссылке | Пытаться эмулировать методы, складывая функциональные поля `() -> ...` в `data` |
| Использовать `PascalCase` (`OrderDraft`, `LineItem`) | Называть типы с маленькой буквы (`data order`) |
| Обязательные к заполнению поля без дефолта, дефолт для опциональных (`= "USD"`, `= null`) | Оставлять фиктивные значения по умолчанию вроде `string orderId = ""` для обязательных полей |

### В проекте `OrderEngine`
Откройте [`domain/models.shard`](../../../../examples/order-engine/domain/models.shard#L1-L25) — здесь сосредоточена вся модель предметной области проекта:
```shard
data Money {
    int cents
    string currency = "USD"
}

data LineItem {
    string sku
    int quantity
    Money unitPrice
}

data OrderDraft {
    string orderId
    bool isVip
    List<LineItem> items
}

data OrderReceipt {
    string orderId
    int createdAt
    int totalCents
    string transactionId
}
```
Обратите внимание на четыре характерные черты:
- ни одного `var`-поля на весь домен;
- `Money` имеет удобное значение по умолчанию `currency = "USD"`, поэтому везде дальше в [`engine/parser.shard`](../../../../examples/order-engine/engine/parser.shard#L51) пишется кратко `Money::{ cents = cents }`;
- `OrderDraft` хранит `List<LineItem>` (read-only список read-only позиций);
- все операции над ними вынесены наружу: `MoneyFmt::format` в [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L12) и `receiptDisplay` в [`engine/formatting.shard`](../../../../examples/order-engine/engine/formatting.shard#L4-L7).

---

## Практика и самопроверка

1. **Проектирование модели.** Какие из этих объявлений `data` не скомпилируются или нарушают идиоматику `shard-v0.2`?
   ```shard
   data item {
       var string id = ""
       var int price
       fun formatted() -> string = "{id}: {price}"
   }
   ```
2. **Конструирование и значения по умолчанию.** Какая строка вызовет ошибку компиляции и почему?
   ```shard
   data ApiConfig {
       string endpoint
       int retries = 3
       string? token
   }

   val a = ApiConfig::{ endpoint = "https://api.example.com", token = null }
   val b = ApiConfig::{ endpoint = "https://api.example.com" }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Сразу три нарушения:
   - метод `fun formatted()` внутри `data` запрещён синтаксисом и семантикой;
   - имя `item` в нижнем регистре нарушает соглашение `PascalCase` (и вызовет предупреждение Roslyn `CS8981` в тестах);
   - оба поля сделаны `var` без необходимости, а для `id` заведен фиктивный дефолт `""`. Правильно вынести `formatted` в отдельную функцию или `library`, а модель объявить как `data Item { string id; int price }`.
2. Ошибка компиляции возникнет на `val b`: поле `string? token` не имеет значения по умолчанию (`= null`), поэтому оно обязательно к явному указанию при создании `ApiConfig::{ ... }`. Если вы хотите, чтобы поле можно было опускать, запишите в `data` явно `string? token = null`.

</details>

> [← Глава 2.4](../02_Nullability_Mutability_And_Errors/4_Mastering_Or_And_Layered_Errors.md) · [Оглавление книги](../README.md) · [Следующая глава: Контракты `interface` и реализации →](2_Interfaces_And_Implementations.md)
