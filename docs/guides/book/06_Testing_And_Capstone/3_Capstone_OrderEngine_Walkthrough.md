# Глава 6.3. Сквозной разбор проекта `OrderEngine` и кодекс идиом `shard-v0.2`

> [← Глава 6.2. Выразительные проверки `Expect` и spy-моки без фреймворков](2_Expectations_And_Zero_Framework_Mocking.md) · [Оглавление книги](../README.md) · [Настольная шпаргалка →](../../cheatsheet/README.md)

---

## Часть А. Быстрый старт: сквозной разбор проекта `OrderEngine`

Чтобы собрать воедино все механики из частей 1–6, пройдём весь путь запроса в проекте [`examples/order-engine/`](../../../../examples/order-engine/main.shard) от входной строки до отчёта и аудита.

### Архитектура и карта модулей
Проект разделён на три чистых слоя по папкам (`namespace`) плюс точку сборки `main.shard`:

```
examples/order-engine/
├── domain/                   # Чистые модели, ошибки, библиотеки форматирования/скидок и политики
│   ├── models.shard          # Money, LineItem, OrderDraft, OrderReceipt (data)
│   ├── errors.shard          # ParseError, InventoryError, PaymentError, OrderError
│   ├── policies.shard        # library MoneyFmt, library interface DiscountRule, Ord/Eq, sortList<T>
│   └── domain.tests.shard    # Unit-тесты домена
├── services/                 # Контракты и реализации бизнес-сервисов + декоратор
│   ├── interfaces.shard      # Inventory, PaymentGateway, AuditLog
│   ├── implementations.shard # InMemory:Inventory, Sandbox:PaymentGateway, Memory:AuditLog
│   ├── decorators.shard      # Audited:PaymentGateway (by next + uses mut AuditLog)
│   └── services.tests.shard  # Тесты сервисов, spy-моки с inner
├── engine/                   # Прикладные сценарии обработки заказов
│   ├── parser.shard          # parseOrder(string) -> OrderDraft or ParseError
│   ├── processor.shard       # computeFinalTotal, submitOrder(...) with capabilities
│   ├── formatting.shard      # receiptDisplay(), formatOrderError(OrderError)
│   └── engine.tests.shard    # Интеграционные и изолированные тесты с Clock/Random/spy
└── main.shard                # Composition root: use-подключение и запуск сценария
```

### Поток данных, ошибок и capabilities шаг за шагом

1. **Слой `domain/` ([`models.shard`](../../../../examples/order-engine/domain/models.shard), [`errors.shard`](../../../../examples/order-engine/domain/errors.shard), [`policies.shard`](../../../../examples/order-engine/domain/policies.shard)):**
   - Модели `Money`, `LineItem`, `OrderDraft`, `OrderReceipt` — чистые `data`-структуры без методов и без глобальных эффектов.
   - Ошибки разделены на узкие доменные семейства: `ParseError`, `InventoryError`, `PaymentError`, а верхнеуровневый `OrderError` агрегирует их через варианты-обёртки (`InvalidInput(ParseError cause)`, `OutOfStock(InventoryError cause)`, `PaymentFailed(PaymentError cause)`).
   - Чистое форматирование выделено в статическую библиотеку `library MoneyFmt`.
   - Скидочные стратегии (`Standard:DiscountRule`, `Vip:DiscountRule` с `by Standard:DiscountRule`) оформлены как `library interface DiscountRule` — без состояния и с выбором в точке расчёта.
   - Компаратор `receiptOrdByTotal() -> Ord<OrderReceipt>`, настраиваемое сравнение `moneyToleranceEq(int) -> Eq<Money>` и сортировка `sortList<T>(mut List<T> items) with Ord<T>` не зашиты внутрь типов.

2. **Слой `services/` ([`interfaces.shard`](../../../../examples/order-engine/services/interfaces.shard), [`implementations.shard`](../../../../examples/order-engine/services/implementations.shard), [`decorators.shard`](../../../../examples/order-engine/services/decorators.shard)):**
   - Интерфейсы `Inventory`, `PaymentGateway`, `AuditLog` чётко разделяют `fun` (чтение) и `mut fun` (мутация состояния).
   - `InMemory:Inventory` хранит остатки в `mut val Map<string, int> _stock = Map::empty<string, int>()` (с явным типом поля для обобщённого инициализатора).
   - `Sandbox:PaymentGateway(int maxLimitCents) uses Clock, mut Random` захватывает системные эффекты в конструкторе через `uses`.
   - `Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog` делегирует `providerName()` через `by next` и оборачивает только `charge`, записывая успех или отказ в `AuditLog` (а при ошибке пробрасывает её дальше через `return error`).

3. **Слой `engine/` ([`parser.shard`](../../../../examples/order-engine/engine/parser.shard), [`processor.shard`](../../../../examples/order-engine/engine/processor.shard), [`formatting.shard`](../../../../examples/order-engine/engine/formatting.shard)):**
   - `parseOrder(string raw) -> OrderDraft or ParseError` использует `trim()`, `splitChar('|')`, `splitChar(',')`, `splitChar(':')` и `String::parseInt(...) ?: return ParseError...`.
   - `computeFinalTotal(bool isVip, int subtotalCents)` выбирает политику скидки лексическим `select Vip:DiscountRule` или `select Standard:DiscountRule` прямо перед `DiscountRule::apply(subtotalCents)`.
   - `submitOrder(string rawOrder) with mut Inventory, mut PaymentGateway, mut AuditLog, Clock -> OrderReceipt or OrderError` собирает весь пайплайн, оборачивая ошибки каждого слоя на границе:
     - `parseOrder(rawOrder) or OrderError.InvalidInput(error)`
     - `Inventory.reserve(...) or OrderError.OutOfStock(error)`
     - `PaymentGateway.charge(...) or OrderError.PaymentFailed(error)`
   - `formatOrderError` и `receiptDisplay()` в `formatting.shard` отвечают только за представление.

4. **Точка сборки [`main.shard`](../../../../examples/order-engine/main.shard):**
   - `fun main(System sys)` активирует `sys.console`, `sys.clock`, `Clocked:Random()`, создаёт `Memory:AuditLog()`, `InMemory:Inventory()`, оборачивает `Sandbox:PaymentGateway(100000)` в `Audited:PaymentGateway(...)` и кладёт всё в контекст через `use`.
   - В цикле по входным строкам вызывает `submitOrder(raw) or { Console.writeLine("REJECTED -> {formatOrderError(error)}"); continue }`.
   - Включает `use receiptOrdByTotal()`, `use receiptDisplay()`, сортирует квитанции через `sortList<OrderReceipt>(receipts)` и печатает квитанции и журнал аудита.

### Запуск и проверка проекта
```powershell
dotnet run --project Shard.Cli -- ..\examples\order-engine\main.shard
dotnet run --project Shard.Cli -- --test ..\examples\order-engine
```

---

## Часть Б. Нюансы, идиоматика и итоговый кодекс `shard-v0.2`

### Почему так устроено: сквозная ортогональность языка
> [!IMPORTANT]
> Посмотрите на `OrderEngine` целиком: в нём нет ни одного класса, ни одного наследования реализации, ни одного глобального синглтона, ни одного `try/catch`, ни одного DI-фреймворка и ни одного мок-фреймворка. При этом все слои строго изолированы по эффектам, ошибкам и мутабельности, а unit- и интеграционные тесты запускаются в том же языке без изменения ни одной строки боевого кода.

### Итоговый кодекс идиом `shard-v0.2`

Ниже — свод главных инженерных правил всех шести частей учебника (подробная шпаргалка приведена также в [главе 8 шпаргалки](../../cheatsheet/8_Idioms.md)):

1. **Моделирование и контракты (`data`, `interface`, `library`):**
   - `data` — открытые структуры данных (имена в `PascalCase`, поля по умолчанию `val`, без методов).
   - Имена реализаций короткие: `InMemory:Inventory`, `Sandbox:PaymentGateway`, без дублирования суффикса интерфейса (`SandboxPaymentGateway:PaymentGateway` — антипаттерн).
   - Четыре ступени выбора между `library` и `interface`:
     1) закрытые чистые утилиты/фабрики → `library` (помните: `library<T>` не существует, параметризуются методы);
     2) чистые stateless-стратегии, выбираемые в точке вызова → `library interface` + `select` (помните: `select` не спускается вниз по стеку вызовов!);
     3) сервисы с состоянием, `uses` или сквозной подменой сверху → `interface` + `Impl:Interface` + `use`;
     4) новый контракт (другие аргументы/ошибки) → новый `interface`.
   - Декораторы и обёртки используют `by next`, чтобы не писать ручные прокси-методы.

2. **Двумерная мутабельность и `inner`:**
   - `val` по умолчанию, `var` только когда переприсваивается сама ссылка; для примитивов `mut` не используется.
   - Принцип API: **возвращай `mut`, принимай read-only** (`List::empty<T>() -> mut List<T>`, а `sum(List<int>)` без `mut`).
   - Для полей `Impl:Interface` с обобщённым инициализатором (`Map::empty<K, V>()`) всегда указывайте явный тип поля.
   - Закон малого радиуса зависимости для `inner`: используйте `inner` в локальных spy-моках, адаптерах и кэшах, но не прячьте за `inner` основную доменную мутацию центрального сервиса.

3. **Capabilities и критерий `with Eq<...>`:**
   - Данные — аргументами функций; эффекты, сервисы и политики — через `with` / `uses` / `use`.
   - `with Eq<T>` обязателен для обобщённого `<T>`; не выносится для конкретных типов во внутренних инвариантах (`_size == 0`); выносится для конкретного типа только тогда, когда равенство является внешней настраиваемой политикой пользователя.
   - Для хеш-коллекций `Eq<K>` и `Hash<K>` фиксируются через `uses` при создании; для чтения/сортировки `Eq<T>` и `Ord<T>` передаются через `with` на методе/функции.
   - `==` / `!=` используют `Eq<T>`, а `===` / `!==` проверяют ссылочную идентичность без `Eq<T>`.

4. **Ошибки и null-безопасность:**
   - Триада сбоев: `T?` (однозначное отсутствие), `T or E` (различимые предметные причины отказа), `panic(...)` (баг / нарушение инварианта).
   - На границе слоёв узкие ошибки оборачиваются явно через `call() or OuterError.Variant(error)`.
   - Для smart-cast по `error` внутри `or { ... }` сохраняйте `val err = error` и проверяйте `err is ...`.
   - Предпочитайте `?:`, `?: return`, `?: panic("reason")` и `is [not] null` вместо немого `!`.

5. **Дженерики, коллекции, строки и модули:**
   - В дженериках `T?` соответствует `ShardOption<T>` (`Some(null)` ≠ `None`).
   - Перегрузки разрешаются `first-match` сверху вниз — от узкого типа к общему.
   - В прикладном коде и строковом API используется `List<T>` (`splitChar`, `toChars`, `String::join`, `String::fromChars`); `RawArray<T>` — только системный хендл для авторов коллекций; сортировка списков пишется через `with Ord<T>`.
   - Папка = `namespace`; соседи в папке видят друг друга без `import`; в рабочих модулях используйте точечные `import` и `#`-квалификацию при коллизиях.

6. **Тестирование:**
   - Храните тесты в `*.tests.shard` рядом с кодом, называйте их с префиксом (`"OrderProcessor.submitOrder: ..."`).
   - Уважайте `immut`-границу вложенных `test`: read-only фикстуры и stateless-заглушки (`Clock`) можно задавать в родительском `test`, а `mut`-состояния и `mut`-capabilities (`Seeded:Random`, `Memory:AuditLog`, `InMemory:Inventory`) создавайте в листовых `test`.
   - Для spy-моков используйте анонимные реализации с `inner` и проверяйте поведение через `Expect`.

### Под капотом и тонкие углы: чек-лист отладки проекта
1. Забыли `mut` на коллекции/сервисе? Проверьте, не расширили ли вы тип при объявлении (`val x = List::empty<int>()` вместо `mut val x = ...`).
2. Не компилируется `Random` внутри вложенного `test`? Проверьте, не был ли `use Seeded:Random(...)` поднят в родительский `test` над `immut`-границей.
3. Не сработал `select` внутри вызванной функции? `select` действует строго лексически в блоке; если политика должна проникать внутрь вызовов, замените `library interface` на обычный `interface` + `use`.
4. Конфликт имён при добавлении файла? Проверьте дубликаты в том же `namespace` (запрещены) или неоднозначность между двумя `import` (разрешается через `alias#Symbol`).

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Послойный конвейер: `parseOrder` (`ParseError`) → `Inventory.reserve` (`InventoryError`) → `PaymentGateway.charge` (`PaymentError`) → `OrderError` | Одна гигантская строка-ошибка `string` на всё приложение или `panic` при плохом пользовательском вводе |
| Сквозная сборка зависимостей только в `main.shard` и листовых `test` | Создание `Sandbox:PaymentGateway` и `InMemory:Inventory` глубоко внутри `submitOrder` |
| Использование `MoneyFmt::formatCents`, `DiscountRule`, `sortList<T>` как чистых ортогональных компонентов | Превращение `OrderReceipt` в «толстый объект» с форматированием, сортировкой и доступом к БД |

---

## Практика и самопроверка

1. **Расширение `OrderEngine`: промокод без изменения `submitOrder`-архитектуры.** Допустим, в `OrderEngine` добавляется новый сервис `interface CouponRegistry { fun discountPercent(string code) -> int? }` и в `OrderDraft` — опциональное поле `string? couponCode`. Какие слои и файлы `examples/order-engine/` нужно изменить, чтобы интегрировать купоны идиоматично?
2. **Поиск архитектурной ошибки.** Представьте, что кто-то предложил перенести `computeFinalTotal` внутрь `main.shard`, поставив там `select Vip:DiscountRule`, и рассчитывать на то, что `submitOrder(...)` сам подхватит выбранную скидку. Почему это не сработает в `shard-v0.2`?
3. **Запуск и модификация.** Запустите `examples/order-engine/main.shard` и `--test ..\examples\order-engine`, посмотрите вывод и объясните, почему `ORD-103` попадает в `REJECTED`, а `ORD-104` отклоняется ещё на этапе парсинга.

<details>
<summary>Показать решение и разбор</summary>

1. - `domain/models.shard`: добавить `string? couponCode = null` в `OrderDraft`.
   - `services/interfaces.shard`: объявить `interface CouponRegistry { fun discountPercent(string code) -> int? }`.
   - `services/implementations.shard`: реализовать `InMemory:CouponRegistry` на `Map<string, int>`.
   - `engine/parser.shard`: при необходимости разбирать 4-е поле строки заказа.
   - `engine/processor.shard`: добавить `with ..., CouponRegistry` в `submitOrder` и учесть процент купона при расчёте `total`.
   - `main.shard` и `engine/engine.tests.shard`: передать реализацию (и заглушку в тестах) через `use`. Никаких глобальных синглтонов и ломок существующих тестов сервисов!
2. Директива `select Vip:DiscountRule` действует **строго лексически внутри своего блока** и не передаётся вниз по стеку вызовов в другие функции. Если скидочная политика должна настраиваться вызывающим кодом поверх `submitOrder`, её нужно оформить не как `library interface`, а как обычный `interface DiscountRule` и передавать через `use` + `with DiscountRule`.
3. В [`main.shard`](../../../../examples/order-engine/main.shard#L17-L29) на склад заложен только `1` экземпляр `SKU-LAPTOP`:
   - `ORD-102` резервирует последний ноутбук и проходит успешно;
   - `ORD-103` тоже запрашивает `SKU-LAPTOP:1:85000`, поэтому `Inventory.reserve` возвращает `InventoryError.InsufficientStock`, оборачивается в `OrderError.OutOfStock` и выводит `REJECTED -> OUT_OF_STOCK: ...`;
   - `ORD-104` содержит нечисловое количество `five` (`SKU-PEN:five:200`), поэтому `parseOrder` через `String::parseInt("five")` сразу возвращает `ParseError.InvalidQuantity`, оборачивается в `OrderError.InvalidInput` и не доходит ни до склада, ни до платёжного шлюза.

</details>

> [← Глава 6.2. Выразительные проверки `Expect` и spy-моки без фреймворков](2_Expectations_And_Zero_Framework_Mocking.md) · [Оглавление книги](../README.md) · [Настольная шпаргалка →](../../cheatsheet/README.md)
