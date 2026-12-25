# Глава 6.1. Конструкция `test`, `*.tests.shard` и `immut`-граница изоляции

> [← Глава 5.4. Пространства имён, `import` и `#`-квалификация](../05_Generics_Collections_And_Modules/4_Namespaces_Modules_And_Imports.md) · [Оглавление книги](../README.md) · [Следующая глава: Выразительные проверки `Expect` и spy-моки без фреймворков →](2_Expectations_And_Zero_Framework_Mocking.md)

---

## Часть А. Быстрый старт и базовые механики

### Встроенное ключевое слово `test`
В **Shard** (`shard-v0.2`) тестирование встроено прямо в синтаксис и систему типов языка. Существуют две формы записи `test`:

1. **Именованный блок** (поддерживает строковую интерполяцию и неограниченную вложенность в дерево):
   ```shard
   import std/collections
   import std/testing/expectations

   use Expect

   test "List" {
       test "List.add: appends element and increments size" {
           mut val items = List::empty<int>()
           items.add(42)
           expect(items).toHaveSize(1)
           expect(items[0]).toBe(42)
       }
   }
   ```
2. **Краткая инструкция (`test stmt`)** — эквивалентна блоку `test "<текст выражения>" { <инструкция> }`:
   ```shard
   fun checkPositive(int n) with mut TestRunner {
       expect(n > 0).toBeTrue()
   }

   test "Positive inputs" {
       test checkPositive(1)
       test checkPositive(42)
   }
   ```

Узлы `test` разрешены **только** на верхнем уровне файла или внутри другого `test`. Объявлять `test` внутри `fun`, методов `Impl`/`library` или лямбд запрещено.

### Файлы `*.tests.shard` и запуск через `--test`
Принятое размещение тестов в проекте — файл `<module>.tests.shard` **в той же папке**, что и тестируемый код (например, `domain/domain.tests.shard`, `services/services.tests.shard`, `engine/engine.tests.shard`):

- поскольку файл тестов лежит в той же папке (`namespace`), он видит тестируемые типы и функции **без `import`**;
- в обычном режиме запуска (`dotnet run --project Shard.Cli -- ..\examples\order-engine\main.shard`) файлы `*.tests.shard` вообще не подгружаются, а `test`-блоки внутри обычных `.shard`-файлов проходят проверку типов, но не попадают в исполняемый код;
- в тестовом режиме (`dotnet run --project Shard.Cli -- --test ..\examples\order-engine`) подключаются все `*.tests.shard`, и встроенный раннер запускает дерево всех `test` верхнего уровня, возвращая код выхода `0` (все прошли) или `1` (есть провал или необработанная паника).

### Стандарт именования тестов с префиксом
Чтобы отчёт `--test` читался как структурированная спецификация даже при линейном просмотре упавших веток, в `OrderEngine` и STD используется стандарт **иерархии с префиксом**:
- корневой узел называет модуль, тип или политику: `"OrderProcessor"`, `"OrderParser"`, `"Audited:PaymentGateway"`;
- листовой узел повторяет имя целевого символа и описывает проверяемый сценарий: `"OrderProcessor.submitOrder: processes VIP order with 10 percent discount"`, `"InMemory:Inventory.reserve: returns InsufficientStock when short"`.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `immut`-граница вложенных `test`
> [!IMPORTANT]
> Главный источник нестабильных (flaky) тестов в других языках — **скрытое разделяемое мутабельное состояние**: один тест изменил общую фикстуру или генератор случайных чисел, и соседний тест начал зависеть от порядка запуска.
> В Shard эта проблема закрыта на уровне компилятора: **тело каждого `test` создаёт лексическую `immut`-границу**:
> - все внешние `var`-переменные и `mut`-объекты/capabilities из родительского `test` видны внутри вложенного `test` **строго как read-only**;
> - переприсваивать внешние `var`, вызывать `mut fun` на внешних объектах и требовать `with mut Cap` из внешнего `test` **запрещено семантикой**;
> - при этом **внутри** самого листового `test` можно свободно создавать свежие `mut`-объекты и `mut`-capabilities и мутировать их!

Разберём реальный пример из [`engine/engine.tests.shard`](../../../../examples/order-engine/engine/engine.tests.shard#L29-L52):

```shard
test "OrderProcessor" {
    use Clock {
        fun now() -> int = 1700000100
    }

    test "OrderProcessor.submitOrder: processes VIP order with 10 percent discount" {
        use Seeded:Random(7)
        mut val audit = Memory:AuditLog()
        mut val inv = InMemory:Inventory()
        // ...
    }
}
```

Обратите внимание на распределение зависимостей:
- `Clock` не имеет `mut fun` (`fun now() -> int`), поэтому `use Clock { ... }` безопасно живёт **в родительском** `test "OrderProcessor"` и переиспользуется всеми листовыми тестами группы.
- А `Seeded:Random(7)` реализует `Random` с методом `mut fun nextIntBetween(...)` (и `Sandbox:PaymentGateway` требует `uses Clock, mut Random`), поэтому `use Seeded:Random(7)` **обязан жить в листовом `test`**! Если перенести `use Seeded:Random(7)` в родительский `test "OrderProcessor"`, то `immut`-граница вложенного теста спроецирует `Random` как read-only — и `Sandbox:PaymentGateway(...)` не скомпилируется, защитив тесты от общего изменяемого зерна ГПСЧ.

Аналогично в [`services/services.tests.shard`](../../../../examples/order-engine/services/services.tests.shard#L9-L25):
- в `test "Inventory"` фикстура `inv` наполняется в родителе и во вложенном тесте читается только через read-only `inv.available(...)`;
- а для мутирующих тестов (`reserve`) создаётся отдельный `test "InMemory:Inventory mutations"`, где каждый листовой тест сам заводит локальный `mut val inv = InMemory:Inventory()`.

### Под капотом и тонкие углы
1. **Изоляция сбоев и `mut TestRunner`.** В корневой области каждого `test` компилятор автоматически предоставляет `mut TestRunner` (интерфейс из [`test_runner.shard`](../../../../Shard.Cli/std/testing/test_runner.shard)) и все ambient defaults (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`). Если в одном узле `test` падает проверка или происходит `panic(...)`, раннер фиксирует ошибку в этом узле и продолжает выполнять соседние тесты.
2. **Область действия `use` / `revoke` / `select` в `test`.** Как и в обычном блоке `{ ... }`, любые `use`, `revoke` и `select` внутри `test` отменяются при выходе из него.
3. **`return`, `break`, `continue` в `test`.** Тело `test` — это `void`-контекст: `return` без значения досрочно завершает **только текущий** узел `test` (это удобно внутри ветки `or { ...; return }` при проверке ожидаемой ошибки!), а `return value`, `break` и `continue` через границу `test` запрещены.
4. **Нет `System` внутри `test`.** У `test` верхнего уровня нет параметра `System sys` — любые системные эффекты (`Clock`, `Console`, `Random`) в тестах подменяются детерминированными реализациями через `use`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Класть `*.tests.shard` в ту же папку, что и тестируемый код, и называть тесты с префиксом `"Type.method: scenario"` | Сваливать все тесты проекта в один корневой файл с именами `"test1"`, `"works"` |
| Поднимать в родительский `test` только read-only фикстуры и stateless-заглушки (`Clock`, готовые read-only `val`) | Пытаться делить один `mut InMemory:Inventory()` или `Seeded:Random` между всеми листовыми тестами |
| Проверять отсутствие побочных эффектов в обычном запуске `main.shard`, где `*.tests.shard` не загружаются | Оставлять отладочные `test` в продакшн-файлах, полагаясь на них как на runtime-проверки |

### В проекте `OrderEngine`
Вся тестовая инфраструктура проекта разделена строго по трём слоям:
- [`domain/domain.tests.shard`](../../../../examples/order-engine/domain/domain.tests.shard) — тесты `DiscountRule` (`Standard` и `Vip`), `MoneyFmt` и политик `sortList` / `moneyToleranceEq`.
- [`services/services.tests.shard`](../../../../examples/order-engine/services/services.tests.shard) — тесты `Inventory` (read-only общая фикстура), `InMemory:Inventory` (мутации в листьях) и `Audited:PaymentGateway`.
- [`engine/engine.tests.shard`](../../../../examples/order-engine/engine/engine.tests.shard) — тесты `OrderParser` и `OrderProcessor` (с общим `Clock` в группе и изолированным `Seeded:Random(7)` в каждом листе).

Запустить все тесты проекта целиком можно одной командой из корня репозитория:
```powershell
dotnet run --project Shard.Cli -- --test ..\examples\order-engine
```

---

## Практика и самопроверка

1. **Поймайте ошибку `immut`-границы.** Почему следующий тест не пройдёт семантическую проверку? Как его исправить двумя способами?
   ```shard
   test "AuditLog" {
       mut val log = Memory:AuditLog()

       test "AuditLog.record: stores entry" {
           log.record("event-1")
           expect(log.entries()).toHaveSize(1)
       }
   }
   ```
2. **Где разместить `use`?** У вас есть группа тестов `test "ShippingCalculator"`, где все 4 вложенных теста используют фиксированный `Clock` (`now() -> 1000`), а 2 из них — ещё и `Seeded:Random(123)`. Куда положить `use Clock { ... }`, а куда `use Seeded:Random(123)`?
3. **Почему `return` в `or` работает внутри `test`?** Посмотрите на тест из `engine.tests.shard`:
   ```shard
   parseOrder("ORD-11|STD|SKU-BOOK:abc:1500") or {
       expect(error is ParseError.InvalidQuantity).toBeTrue()
       return
   }
   panic("expected ParseError.InvalidQuantity")
   ```
   Что завершит этот `return`?

<details>
<summary>Показать решение и разбор</summary>

1. `log` объявлен как `mut val` в родительском `test "AuditLog"`. Из-за `immut`-границы вложенного `test "AuditLog.record: stores entry"` переменная `log` внутри листа видна только как read-only `AuditLog`, поэтому вызов `mut fun record(...)` запрещён.
   **Способ 1 (идиоматичный):** перенести `mut val log = Memory:AuditLog()` внутрь листового `test`.
   **Способ 2:** если нужно наполнить фикстуру один раз, вызвать `log.record("seed")` в родительском `test` до вложенного, а в листовом тесте проверять только read-only метод `log.entries()`.
2. `use Clock { ... }` (read-only capability без `mut`-методов) можно положить один раз в родительский `test "ShippingCalculator"`. А `use Seeded:Random(123)` (`mut Random`) необходимо объявлять внутри каждого из двух листовых тестов, которые вызывают `Random.nextIntBetween(...)`.
3. `return` без значения внутри `test` завершает выполнение текущего листового теста `test "OrderParser.parseOrder: returns InvalidQuantity on non-numeric qty"` с успехом (если ассерт внутри `or` прошёл) и не даёт управлению дойти до `panic(...)`.

</details>

> [← Глава 5.4. Пространства имён, `import` и `#`-квалификация](../05_Generics_Collections_And_Modules/4_Namespaces_Modules_And_Imports.md) · [Оглавление книги](../README.md) · [Следующая глава: Выразительные проверки `Expect` и spy-моки без фреймворков →](2_Expectations_And_Zero_Framework_Mocking.md)
