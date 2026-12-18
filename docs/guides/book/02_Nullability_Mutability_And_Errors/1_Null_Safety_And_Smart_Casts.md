# Глава 2.1. Null-безопасность, flow-narrowing и гигиена `!`

> [← Глава 1.4](../01_Foundations/4_Functions_And_Local_Functions.md) · [Оглавление книги](../README.md) · [Следующая глава: Двумерная мутабельность →](2_Two_Dimensional_Mutability.md)

---

## Часть А. Быстрый старт и базовые механики

### Nullable-типы (`T?`) и запрет `null` по умолчанию
В `shard-v0.2` обычный тип `T` (например, `string`, `int`, `OrderDraft`) **никогда не хранит `null`**. Если значение может отсутствовать, это нужно явно зафиксировать модификатором `?`:

```shard
string title = "ORD-101"       // null запрещён
string? note = null            // null допустим
int? parsed = String::parseInt("42")
```

Правила совместимости:
- `T` неявно расширяется до `T?` (`string -> string?`).
- Обратное присваивание `T? -> T` напрямую запрещено ошибкой компиляции.
- Модификатор `void?` запрещён: отсутствие значения нельзя сочетать с отсутствием возвращаемого типа.
- Вызывать методы, обращаться к полям и выполнять арифметику над `T?` нельзя до тех пор, пока компилятор не убедится, что значение не `null`.

### Четыре способа безопасно раскрыть `T?`

1. **Оператор Элвиса (`?:`) с запасным значением:**
   ```shard
   val qty = maybeQty ?: 1
   val label = note ?: "no-note"
   ```
2. **Ранний выход (`?: return`):**
   ```shard
   fun parsePositive(string raw) -> int? {
       val n = String::parseInt(raw) ?: return null
       return if (n > 0) n else null
   }
   ```
3. **Пояснённая паника при нарушении инварианта (`?: panic(...)`):**
   ```shard
   val port = maybePort ?: panic("Configuration invariant violated: port is null")
   ```
4. **Проверка `is null` / `is not null` с автоматическим сужением (smart-cast):**
   ```shard
   fun describe(string? note) -> string {
       if (note is not null) {
           return "note({note.length()}): {note}"   // здесь note имеет тип string
       }
       return "empty"
   }
   ```

### Постфиксный оператор `!`
Оператор `expr!` принудительно превращает `T?` в `T`, а при `null` выбрасывает панику `"unexpected null"`:

```shard
val int guaranteed = maybeInt!
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: гигиена `!` против `?: panic("пояснение")`
> [!IMPORTANT]
> Оператор `!` удобен для коротких проверок в тестах и прототипах, но в прикладном коде он превращает сбой в немое сообщение `"unexpected null"` без контекста. Идиоматика `shard-v0.2` предпочитает явный `?: panic("пояснение")` во всех инвариантах: когда программа упадёт в проде, в логе останется точная причина, а не загадочное `"unexpected null"`.
>
> Используйте `!` только в двух ситуациях:
> 1. в тестах (`*.tests.shard`), где падение само по себе локализовано именем тест-кейса;
> 2. в строке сразу после явной проверки `is not null` там, где flow-narrowing недоступен (например, для поля объекта, а не локальной переменной).

### Под капотом и тонкие углы: как работает flow-narrowing
1. **Только локальные идентификаторы.** Анализатор потока (`FlowNarrowing`) сужает тип исключительно у локальных переменных и параметров функции. Поля `data`-структур или интерфейсов (`obj.field`) и вызовы методов (`list.first()`) **не сужаются** после `if (obj.field is not null)`: между проверкой и использованием значение могло бы измениться, поэтому сохраните его в локальную `val` (`val f = obj.field; if (f is not null) ...`).
2. **Ранний выход сужает остаток блока.** В конструкциях вроде:
   ```shard
   if (raw is null) return
   // Отсюда и до конца блока raw имеет тип string
   val trimmed = raw.trim()
   ```
   работает любое гарантированное завершение ветки (`return`, `break`, `continue`, `panic(...)`).
3. **Логические связки `&&` и `||`.** Компилятор переносит сужение слева направо внутри одного составного условия:
   - при `&&` правая часть знает, что левая истинна: `if (text is not null && text.length() > 0)` — безопасно;
   - при `||` правая часть знает, что левая ложна: `if (text is null || text.isEmpty()) return` — после этого `if` ниже по блоку `text` сужен до `string`!
4. **Сброс при переприсваивании.** Если переменная объявлена как `var string? name`, и после `if (name is null) return` вы присвоите `name = maybeOther`, smart-cast немедленно **сбрасывается** обратно в `string?`.
5. **Осторожнее с `T?` внутри дженериков.** При подстановке nullable-типа вроде `string?` в параметр `T` у дженерика `List<string?>` или `ShardOption<T>` компилятор отличает пустоту опции от `Some(null)` — подробнее это разбирается в главе о дженериках.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `val qty = String::parseInt(rawQty) ?: return ParseError.InvalidQuantity(sku, rawQty)` — мгновенный ранний выход | Разворачивать `int?` через `if (maybeQty is null) ... else { val q = maybeQty! ... }` |
| `val item = map.getOrNull(key) ?: panic("Missing expected key '{key}'")` — информативная паника | Писать `map.getOrNull(key)!` в бизнес-логике, теряя контекст отказа |
| `if (s is null \|\| s.isEmpty()) return` — чистый flow-narrowing | Повторять `!` в каждой строке после ручной проверки |
| Захватить поле в локальную `val tag = item.tag` перед проверкой `is not null` | Ожидать smart-cast прямо на `item.tag` |

### В проекте `OrderEngine`
Посмотрите, как аккуратно `OrderEngine` обходится с `T?` без единого `!` в боевом коде:
- В [`services/implementations.shard`](../../../../examples/order-engine/services/implementations.shard#L9) чтение остатка на складе из `Map<string, int>` использует `getOrNull`:
  ```shard
  fun available(string sku) -> int = _stock.getOrNull(sku) ?: 0
  ```
- В [`engine/parser.shard`](../../../../examples/order-engine/engine/parser.shard#L38-L46) парсинг количества и цены объединяет `String::parseInt(...) -> int?` с доменным возвратом ошибки через `?: return`:
  ```shard
  val qty = String::parseInt(rawQty) ?: return ParseError.InvalidQuantity(sku, rawQty)
  if (qty <= 0) {
      return ParseError.InvalidQuantity(sku, rawQty)
  }

  val cents = String::parseInt(rawPrice) ?: return ParseError.InvalidPrice(sku, rawPrice)
  ```
- В [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L31-L37) компаратор `Ord<OrderReceipt>` принимает `OrderReceipt? a, OrderReceipt? b` и последовательно сужает оба параметра ранним выходом:
  ```shard
  if (a is null && b is null) return 0
  if (a is null) return -1
  if (b is null) return 1
  if (a.totalCents < b.totalCents) return -1
  ```
  После трёх проверок `a` и `b` ниже гарантированно имеют тип `OrderReceipt`.

---

## Практика и самопроверка

1. **Где сбросится или не сработает smart-cast?** Найдите строки, которые не скомпилируются в следующем фрагменте:
   ```shard
   data TagBox { string? tag }

   fun inspect(TagBox box, var string? cached) -> int {
       if (box.tag is not null) {
           val a = box.tag.length()
       }
       if (cached is null) return 0
       val b = cached.length()
       cached = null
       val c = cached.length()
       return a + b + c
   }
   ```
2. **Улучшение кода.** Перепишите функцию без использования `!` и лишних вложенных `if`:
   ```shard
   fun parseDiscountPercent(string? raw) -> int {
       if (raw is null) {
           return 0
       } else {
           val parsed = String::parseInt(raw)
           if (parsed is not null) {
               return parsed!
           } else {
               panic("Invalid discount literal")
           }
       }
   }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Проблемы две:
   - `box.tag.length()` не скомпилируется: `box.tag` — обращение к полю, а не локальный идентификатор, поэтому smart-cast на него не распространяется (нужно `val t = box.tag; if (t is not null) ...`). Кроме того, `val a` объявлена внутри блока `if` и не видна в `return a + b + c`, а модификатор `var` в списке параметров функции в Shard не используется.
   - `val c = cached.length()` после `cached = null` не скомпилируется: переприсваивание сбросило smart-cast, и `cached` снова имеет тип `string?`.
2. Идиоматичный вариант с ранним выходом и `?: panic(...)`:
   ```shard
   fun parseDiscountPercent(string? raw) -> int {
       val text = raw ?: return 0
       return String::parseInt(text) ?: panic("Invalid discount literal: {text}")
   }
   ```

</details>

> [← Глава 1.4](../01_Foundations/4_Functions_And_Local_Functions.md) · [Оглавление книги](../README.md) · [Следующая глава: Двумерная мутабельность →](2_Two_Dimensional_Mutability.md)
