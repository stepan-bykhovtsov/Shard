# Глава 1.3. Выражения и управление потоком (`if`, `while`, `for`)

> [← Глава 1.2](2_Values_Variables_And_Types.md) · [Оглавление книги](../README.md) · [Следующая глава: Функции и локальные функции →](4_Functions_And_Local_Functions.md)

---

## Часть А. Быстрый старт и базовые механики

### `if` как инструкция и как выражение
Условный оператор `if` работает в двух ролях:
1. **Как инструкция** (`else` необязателен):
```shard
if (qty <= 0) {
    return ParseError.InvalidQuantity(sku, rawQty)
}
```
2. **Как выражение** (`else` обязателен):
```shard
val pad = if (rem < 10) "0" else ""
val tierDiscount = if (isVip) {
    val rate = 10
    subtotal - (subtotal * rate / 100)
} else if (subtotal > 10000) {
    subtotal - 500
} else {
    subtotal
}
```
В ветках `if`-выражения допускаются одиночные выражения, блоки `{ ...; resultExpr }` и досрочные выходы (`return`, `panic(...)`), которые имеют тип `Never` и не мешают выводу общего типа `if`.

### Цикл `while` и три формы `for`
```shard
// 1. while
while (cursor < limit) {
    cursor++
}

// 2. Диапазонный for (границы включительные: a..b)
var total = 0
for (i = 1..5) {
    if (i == 3) continue
    total += i
}

// 3. Цикл по коллекции (for-in)
for (ch in "Shard") { ... }                    // string перебирается по char
for (item in draft.items) { ... }               // Iterable<T>, mut Iterator<T>, RawArray<T>

// 4. Классический C-подобный for
for (var int i = 0; i < n; i++) {
    if (items[i] < 0) break
}
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `..` только внутри `for`
> [!NOTE]
> В `shard-v0.2` оператор `a..b` не создаёт отдельный объект-диапазон в куче — он допустим **только** в заголовке `for (i = a..b)` и напрямую компилируется в счётчиковый цикл `for (var i = a; i <= b; i++)`. Это даёт нулевые аллокации и предсказуемую производительность без скрытого выделения итератора.

### Под капотом и тонкие углы
1. **Запрет nullable и error-union в условиях.** Условие в `if` и `while` обязано иметь тип `bool`. Если функция вернула `bool?` или `bool or MyError`, компилятор не позволит написать `if (check())` напрямую — сначала сузьте тип (`?: false`) или обработайте ошибку (`or false` / `or error`).
2. **Лексическая область тела цикла и блока.** Каждый блок `{ ... }` и тело `for` / `while` открывает собственный лексический скоуп для локальных переменных, `use`, `revoke` и `select`. Подменённая на одной итерации цикла capability автоматически откатывается в конце итерации!
3. **Защита от преждевременного затенения и `return` внутри `if`-выражения.** Поскольку `return` имеет тип `Never`, выражение `val qty = String::parseInt(raw) ?: return InvalidQuantity(sku, raw)` или `val x = if (ok) 1 else return` корректно типизируется как `int`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| `val absDiff = if (diff < 0) -diff else diff` — `if`-выражение с `val` | Объявлять `var int absDiff = 0`, а потом мутировать его в ветках `if`/`else` |
| `for (item in items)` когда индекс не нужен | Писать `for (var int i = 0; i < items.size(); i++)` ради простого обхода |
| Для перебора с 0 до `n - 1` (полуоткрытый интервал) использовать `for (var int i = 0; i < n; i++)` | Использовать `for (i = 0..n)` и забывать, что `..` **включает** правую границу `n` |

### В проекте `OrderEngine`
- В [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard) `MoneyFmt::formatCents` и `moneyToleranceEq` используют компактные `if`-выражения (`val pad = if (rem < 10) "0" else ""`, `val absDiff = if (diff < 0) -diff else diff`).
- В [`engine/processor.shard`](../../../../examples/order-engine/engine/processor.shard) перебор позиций заказа идёт через `for (item in draft.items)`, а в [`main.shard`](../../../../examples/order-engine/main.shard) цикл по `inputs` при ошибке заказа делает ранний `continue` прямо из блока `or { ...; continue }`.

---

## Практика и самопроверка

1. **Внимание на границы.** Сколько раз выполнится цикл `for (i = 0..3)` и какие значения примет `i`?
2. **Рефакторинг.** Перепишите следующий фрагмент с `var` на идиоматичный `val` через `if`-выражение:
   ```shard
   var string label = ""
   if (cents >= 10000) {
       label = "large"
   } else {
       label = "regular"
   }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. Цикл выполнится **4 раза**: `i` примет значения `0, 1, 2, 3`, так как диапазон `a..b` в Shard включает обе границы (`<=`).
2. `val label = if (cents >= 10000) "large" else "regular"`. Отпадает необходимость в `var` и фиктивном начальном значении `""`.

</details>

> [← Глава 1.2](2_Values_Variables_And_Types.md) · [Оглавление книги](../README.md) · [Следующая глава: Функции и локальные функции →](4_Functions_And_Local_Functions.md)
