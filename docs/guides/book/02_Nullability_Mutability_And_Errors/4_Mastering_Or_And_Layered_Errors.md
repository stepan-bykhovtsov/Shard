# Глава 2.4. Мастерство оператора `or` и послойная обработка ошибок

> [← Глава 2.3](3_Triad_Of_Failures.md) · [Оглавление книги](../README.md) · [Следующая глава: Типы данных (`data`) →](../03_Data_Interfaces_And_Libraries/1_Data_Types_And_Modeling.md)

---

## Часть А. Быстрый старт и базовые механики

### Все 7 форм оператора `or`
Оператор `or` позволяет обработать ошибку прямо в выражении вызова. Справа от `or` автоматически доступна неявная переменная `error` с типом `E` из возвращаемого `T or E`:

```shard
// 1. Прямой проброс ошибки вверх (если текущая функция возвращает тот же тип E)
val tx = next.charge(orderId, cents) or error

// 2. Оборачивание в ошибку текущего слоя + автоматический ранний return
val draft = parseOrder(raw) or OrderError.InvalidInput(error)
// Или кратко голым вариантом, если имя варианта однозначно:
val draft2 = parseOrder(raw) or InvalidInput(error)

// 3. Запасное значение (fallback) типа T
val port = readPort() or 8080

// 4. Блочный обработчик: либо заканчивается значением типа T, либо выходит (return / break / continue / panic)
val receipt = submitOrder(raw) or {
    Console.writeLine("Rejected: {formatOrderError(error)}")
    continue
}

// 5. Преобразование T or E -> T? (запрещено для void or E)
val int? maybePort = readPort() or null

// 6. Явный ранний return из функции (для void-функций или с явным значением)
val tx2 = next.charge(orderId, cents) or return error

// 7. Эскалация в панику при нарушении ожидания (например, в тестах)
val tx3 = audited.charge("ORD-1", 500) or panic("unexpected payment error")
```

### Проверка варианта ошибки (`is` / `is not`)
Для разбора конкретного варианта ошибки и доступа к его полям используется `is` / `is not`:

```shard
fun formatOrderError(OrderError err) -> string {
    if (err is OrderError.InvalidInput) {
        val cause = err.cause
        if (cause is ParseError.InvalidQuantity) {
            return "bad qty '{cause.rawQty}' for {cause.sku}"
        }
    }
    return "unknown"
}
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `or` как выражение с выходом
> [!NOTE]
> Большинство языков заставляют выбирать между разбухшими проверками `if err != nil { return ..., wrap(err) }` на каждом шаге и скрытым раскручиванием стека через исключения. В **Shard** `or` оставляет контроль потока **видимым** в каждой точке отказа, но сжимает шаблонный код до одной читаемой фразы:
> `val draft = parseOrder(rawOrder) or OrderError.InvalidInput(error)`
> `Inventory.reserve(item.sku, item.quantity) or OrderError.OutOfStock(error)`
>
> Бизнес-логика читается линейно сверху вниз, как счастливый путь, а переходы между слоями ошибок задокументированы прямо в строках вызова.

### Под капотом и тонкие углы: ключевое слово `error` против локального идентификатора!
1. **Ловушка smart-cast с ключевым словом `error`!**
   Внутри блочного обработчика `or { ... }` вы часто захотите проверить вариант ошибки через `is` и сразу прочитать поля варианта (`err.sku`, `err.cause`). Запомните критический нюанс `shard-v0.2`:
   - `error` — это **ключевое слово**, а не обычный локальный идентификатор;
   - условие `if (error is InventoryError.InsufficientStock)` вычисляется как корректный `bool` (поэтому в тестах прекрасно работает `expect(error is ParseError.InvalidQuantity).toBeTrue()`), **но smart-cast на само ключевое слово `error` НЕ срабатывает**!
   - Чтобы компилятор открыл доступ к полям варианта, предварительно сохраните `error` в локальную переменную:
   ```shard
   inv.reserve("SKU-BOOK", 4) or {
       val err = error                             // ← локальный идентификатор!
       if (err is InventoryError.InsufficientStock) {
           seenSku = err.sku                       // ✓ smart-cast работает на err
       }
       return
   }
   ```
2. **То же самое относится к полям вложенных ошибок.** В `OrderError.InvalidInput(ParseError cause)` выражение `err.cause` — это доступ к полю, а не локальный идентификатор. Поэтому в `formatOrderError` предварительно делают `val cause = err.cause` и проверяют уже `if (cause is ParseError.EmptyInput)`!
3. **Разница между `or error` и `or { ... return error }`.**
   Короткая форма `expr or error` (и `expr or Variant(...)`) автоматически **делает ранний `return`** из текущей функции. А вот форма `expr or { log(error); ... }` **не завершает функцию автоматически**: если в конце блока `{ ... }` нет `return`, `continue`, `break` или `panic(...)`, блок обязан вычислить выражение типа `T`, которое пойдёт в левую переменную!
4. **Запрет `or null` на `void or E`.** Выражение `void?` в языке не существует, поэтому вызов `reserve(...) or null` запрещён; для `void or E` используйте `or return`, `or OrderError.OutOfStock(error)`, `or { ... }` или `or panic(...)`.
5. **Комбинация `T?` и `T or E` (`T? or E`).** Когда функция возвращает `OrderDraft? or ParseError`, сначала срабатывает `or` (снимая `or ParseError` и оставляя `OrderDraft?`), и только потом `?:` (снимая `?` и оставляя `OrderDraft`):
   ```shard
   val draft = findOptionalDraft(id) or OrderError.InvalidInput(error) ?: return null
   ```

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `val draft = parseOrder(raw) or OrderError.InvalidInput(error)` — однострочный перевод ошибки слоя | Заводить временную переменную или разворачивать многострочный `or { return OrderError.InvalidInput(error) }` без побочных эффектов |
| `val err = error; if (err is MyError.Variant) { ... err.field ... }` | Писать `if (error is MyError.Variant) { ... error.field ... }` и удивляться, почему поля варианта не видны |
| `val cause = err.cause; if (cause is ParseError.BadFormat)` — локальная привязка перед `is` | Ожидать smart-cast на цепочке `err.cause.raw` |
| В цикле обработки пакетов делать `or { log(error); continue }` | Ронять весь цикл `panic(...)` на первой же плохой входной строке |

### В проекте `OrderEngine`
В `OrderEngine` показаны все основные приёмы работы с `or`:
- **Линейный конвейер с оборачиванием слоёв** в [`engine/processor.shard`](../../../../examples/order-engine/engine/processor.shard#L15-L25):
  ```shard
  val draft = parseOrder(rawOrder) or OrderError.InvalidInput(error)

  var int subtotal = 0
  for (item in draft.items) {
      Inventory.reserve(item.sku, item.quantity) or OrderError.OutOfStock(error)
      subtotal += item.quantity * item.unitPrice.cents
  }

  val total = computeFinalTotal(draft.isVip, subtotal)
  val tx = PaymentGateway.charge(draft.orderId, total) or OrderError.PaymentFailed(error)
  ```
- **Побочный эффект в декораторе + прямой проброс `return error`** в [`services/decorators.shard`](../../../../examples/order-engine/services/decorators.shard#L7-L10):
  ```shard
  val tx = next.charge(orderId, cents) or {
      AuditLog.record("payment-declined:{orderId}:{cents}")
      return error
  }
  ```
- **Блочный перехват с `continue` в главном цикле** в [`main.shard`](../../../../examples/order-engine/main.shard#L33-L36):
  ```shard
  val receipt = submitOrder(raw) or {
      Console.writeLine("REJECTED -> {formatOrderError(error)}")
      continue
  }
  ```
- **Распаковка вложенных ошибок через локальный `val cause = err.cause`** в [`engine/formatting.shard`](../../../../examples/order-engine/engine/formatting.shard#L9-L29) и **smart-cast через `val err = error`** в [`services/services.tests.shard`](../../../../examples/order-engine/services/services.tests.shard#L31-L38).

---

## Практика и самопроверка

1. **Найдите ошибку анализатора.** Почему этот фрагмент не скомпилируется, хотя логически выглядит верно? Исправьте его:
   ```shard
   error NetError { Timeout(int ms) }

   fun fetch() -> string or NetError = NetError.Timeout(500)

   fun show() -> string {
       return fetch() or {
           if (error is NetError.Timeout) {
               "timed out after {error.ms} ms"
           } else {
               "other error"
           }
       }
   }
   ```
2. **Трансляция на границе слоя.** Напишите функцию `loadConfigPort(string path) -> int or AppError`, используя готовые функции:
   - `readFile(string path) -> string or IoError`
   - `String::parseInt(string s) -> int?`
   и объявление ошибки:
   ```shard
   error AppError {
       Io(IoError cause)
       InvalidPort(string raw)
   }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Проблема в том, что `if (error is NetError.Timeout)` не выполняет smart-cast на само ключевое слово `error`, поэтому обращение `error.ms` завершится ошибкой компиляции. Нужно вынести `error` в локальный идентификатор `val err = error`:
   ```shard
   fun show() -> string {
       return fetch() or {
           val err = error
           if (err is NetError.Timeout) {
               "timed out after {err.ms} ms"
           } else {
               "other error"
           }
       }
   }
   ```
2. Комбинация `or` и `?: return`:
   ```shard
   fun loadConfigPort(string path) -> int or AppError {
       val raw = readFile(path) or AppError.Io(error)
       return String::parseInt(raw.trim()) ?: return AppError.InvalidPort(raw)
   }
   ```

</details>

> [← Глава 2.3](3_Triad_Of_Failures.md) · [Оглавление книги](../README.md) · [Следующая глава: Типы данных (`data`) →](../03_Data_Interfaces_And_Libraries/1_Data_Types_And_Modeling.md)
