# Глава 2.2. Двумерная мутабельность: `val`/`var` × `mut`

> [← Глава 2.1](1_Null_Safety_And_Smart_Casts.md) · [Оглавление книги](../README.md) · [Следующая глава: Триада сбоев →](3_Triad_Of_Failures.md)

---

## Часть А. Быстрый старт и базовые механики

### Два ортогональных измерения
В большинстве языков `final` / `const` / `readonly` защищает лишь саму переменную от переприсваивания, но позволяет спокойно портить содержимое объекта по этой ссылке. В **Shard** контроль изменяемости разделён на два независимых измерения:

1. **Право переприсвоить привязку (`val` против `var`):**
   - `val` (по умолчанию) — нельзя написать `x = ...`;
   - `var` — переменную или поле можно перенаправить на другое значение.
2. **Право менять внутреннее состояние объекта (`T` против `mut T`):**
   - `T` (read-only представление по умолчанию) — можно читать поля и вызывать только обычные `fun`; менять `var`-поля объекта и вызывать `mut fun` запрещено;
   - `mut T` — разрешает менять `var`-поля объекта и вызывать его `mut fun`.

Комбинация даёт полную матрицу из 4 вариантов для ссылочных, `data`- и интерфейсных типов:

| Объявление | Переприсвоить переменную (`x = ...`) | Мутировать объект (`x.add(...)`, `x.field = ...`) |
|---|---|---|
| `val List<int> xs` | Нельзя ✗ | Нельзя ✗ |
| `mut val List<int> xs` | Нельзя ✗ | Можно ✓ |
| `var List<int> xs` | Можно ✓ | Нельзя ✗ |
| `mut var List<int> xs` | Можно ✓ | Можно ✓ |

> [!NOTE]
> Для примитивов (`int`, `double`, `bool`, `char`, `string`) модификатор `mut` **запрещён**, потому что у примитивов нет изменяемых полей или `mut`-методов. Если нужно менять число или строку в цикле, используйте `var int` или `var string`.

### Одностороннее расширение `mut T -> T` и вывод типов
Преобразование прав доступа работает строго в одну сторону:
- **Расширение `mut T -> T` разрешено неявно** (включая `mut T? -> T?`). Если функция ждёт read-only `List<int>`, ей можно спокойно передать `mut List<int>`.
- **Обратное сужение `T -> mut T` полностью запрещено**, в том числе через оператор `as`. Получив read-only `List<int>`, невозможно «привести» его обратно к `mut List<int>`.

При выводе типа (без явного указания типа справа от `val`/`var`) действует важное правило:
- `val xs = List::empty<int>()` — если `mut` не написан, тип выводится как read-only `List<int>` (хотя фабрика вернула `mut List<int>`);
- `mut val xs = List::empty<int>()` — сохраняет `mut List<int>`.

### Ортогональность в дженериках: `List<mut T>` против `mut List<T>`
Аргумент типа внутри коллекции сохраняет собственную мутабельность независимо от самой коллекции:

```shard
val List<mut LineItem> fixedLineItems = ...  // нельзя добавлять/удалять позиции, но можно менять var-поля каждого LineItem
mut val List<LineItem> growableLog = ...     // можно добавлять/удалять элементы, но сами LineItem только для чтения
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: «возвращай `mut`, принимай read-only»
> [!IMPORTANT]
> В стандартной библиотеке и проектах на `shard-v0.2` фабрики и конструкторы возвращают `mut` (`List::empty<T>() -> mut List<T>`, `Type::{ ... } -> mut Type`), а функции чтения и агрегации принимают read-only параметры (`fun format(Money m)`, `fun total(List<LineItem> items)`).
>
> Это делает API максимально гибким:
> - вызывающий код сам решает, оставить ли свежий объект изменяемым (`mut val items = List::empty<LineItem>()`) или тут же заморозить его в `val` (`val items = ...`);
> - вызываемый код гарантирует по сигнатуре, что не тронет переданную структуру, если не просил `mut`.

### Под капотом и тонкие углы
1. **`mut val` вместо `mut var`.** В подавляющем большинстве сценариев коллекция или сервис создаётся один раз и больше никогда не переприсваивается — меняются только её элементы или внутреннее состояние. Пишите `mut val`, а `mut var` оставляйте для редких случаев вроде смены буфера на новый массив (как `_data = newData` при расширении в `Array<T>:List<T>`).
2. **Ловушка вывода типа литерала `[OrderReceipt::{...}]`!** Конструктор `OrderReceipt::{ ... }` без ожидаемого типа имеет тип `mut OrderReceipt`. Поэтому выражение:
   ```shard
   mut val receipts = [
       OrderReceipt::{ orderId = "ORD-1", createdAt = 1, totalCents = 100, transactionId = "t1" }
   ]
   ```
   выведется как `mut List<mut OrderReceipt>`! Если дальше передать `receipts` в функцию `sortList<OrderReceipt>(mut List<OrderReceipt> items)`, возникнет ошибка несовместимости типов, потому что параметры типов в дженериках инвариантны (`mut List<mut OrderReceipt>` ≠ `mut List<OrderReceipt>`).
   **Решение:** укажите ожидаемый тип элемента явно:
   ```shard
   mut val List<OrderReceipt> receipts = [
       OrderReceipt::{ orderId = "ORD-1", createdAt = 1, totalCents = 100, transactionId = "t1" }
   ]
   ```
   Тогда каждый `OrderReceipt::{ ... }` расширится до read-only `OrderReceipt`, а список получит нужный тип `mut List<OrderReceipt>`.
3. **Неявная передача права мутации в `use`.** Когда вы регистрируете в контексте `mut`-экземпляр сервиса (`mut val inv = InMemory:Inventory(); use inv`), он удовлетворяет как `with mut Inventory`, так и read-only `with Inventory`. Read-only `val` удовлетворит только `with Inventory`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `mut val items = List::empty<LineItem>()` — переменная фиксирована, список изменяемый | `mut var items = List::empty<LineItem>()` — лишнее разрешение переприсваивать `items` |
| `fun computeSubtotal(List<LineItem> items) -> int` — чтение без `mut` | `fun computeSubtotal(mut List<LineItem> items) -> int` — необоснованное требование `mut` |
| `fun empty<T>() -> mut List<T>` — фабрика даёт свежему объекту полные права | Возвращать из фабрики read-only `List<T>`, лишая вызывающего возможности заполнить его |
| `mut val List<OrderReceipt> receipts = [ OrderReceipt::{...} ]` | Полагаться на вывод типа списка `data`-литералов и ловить конфликт `mut List<mut T>` |

### В проекте `OrderEngine`
- В [`main.shard`](../../../../examples/order-engine/main.shard#L13-L37) все изменяемые сервисы и результирующий список объявлены именно как `mut val`:
  ```shard
  mut val audit = Memory:AuditLog()
  mut val inventory = InMemory:Inventory()
  ...
  mut val receipts = List::empty<OrderReceipt>()
  ```
- В [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L50) функция сортировки на месте честно просит `mut List<T>`:
  ```shard
  fun sortList<T>(mut List<T> items) with Ord<T>
  ```
  а в [`domain/domain.tests.shard`](../../../../examples/order-engine/domain/domain.tests.shard#L30-L35) для её вызова на литерале указан явный тип:
  ```shard
  mut val List<OrderReceipt> receipts = [
      OrderReceipt::{ orderId = "ORD-2", createdAt = 10, totalCents = 2500, transactionId = "tx-2" },
      OrderReceipt::{ orderId = "ORD-1", createdAt = 11, totalCents = 900, transactionId = "tx-1" }
  ]
  sortList<OrderReceipt>(receipts)
  ```
- В [`services/interfaces.shard`](../../../../examples/order-engine/services/interfaces.shard#L15-L18) у `AuditLog` чтение записей `fun entries() -> List<string>` возвращает read-only `List<string>`, не позволяя внешнему коду в обход `record(...)` портить журнал аудита.

---

## Практика и самопроверка

1. **Прочтите матрицу прав.** Какие действия с переменной `items` разрешены, а какие запрещены для каждого объявления?
   ```shard
   val List<mut Money> a = ...
   mut val List<Money> b = ...
   var List<Money> c = ...
   ```
   Операции: `items.add(m)`, `items[0].cents = 500` (предположим, `cents` объявлен как `var int`), `items = List::empty<Money>()`.
2. **Почините ошибку типов.** Почему следующий код не пройдёт семантическую проверку и как исправить его одной строкой?
   ```shard
   data Tag { string name }
   fun countTags(mut List<Tag> tags) -> int = tags.size()

   fun demo() -> int {
       mut val xs = [ Tag::{ name = "v1" } ]
       return countTags(xs)
   }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Разбор по объявлениям:
   - `val List<mut Money> a`: нельзя `a.add(m)` (список read-only), нельзя `a = ...` (`val`), **можно** `a[0].cents = 500` (элемент списка имеет тип `mut Money`).
   - `mut val List<Money> b`: **можно** `b.add(m)`, нельзя `b[0].cents = 500` (элемент read-only `Money`), нельзя `b = ...` (`val`).
   - `var List<Money> c`: нельзя `c.add(m)`, нельзя `c[0].cents = 500`, **можно** `c = List::empty<Money>()` (`var`).
2. Здесь сразу две показательные ошибки/недочёта:
   - **Почему падает:** `xs` вывелся как `mut List<mut Tag>`, а `countTags` ожидает `mut List<Tag>`.
   - **Как починить по месту вызова:** указать явный тип `mut val List<Tag> xs = [ Tag::{ name = "v1" } ]`.
   - **Ещё лучше по дизайну:** `countTags` только читает размер, поэтому ей вообще не нужен `mut` — замените её сигнатуру на `fun countTags(List<Tag> tags) -> int = tags.size()`.

</details>

> [← Глава 2.1](1_Null_Safety_And_Smart_Casts.md) · [Оглавление книги](../README.md) · [Следующая глава: Триада сбоев →](3_Triad_Of_Failures.md)
