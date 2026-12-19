# Глава 6. Триада ошибок (`T?`, `T or E`, `panic`), коллекции и строки

> [← Глава 5](5_Capabilities_And_CompileTime_DI.md) · [Оглавление](README.md) · [Глава 7: Встроенный `test` и смена мышления →](7_Testing_And_Idiomatic_Mindset.md)

## Триада ошибок вместо `try / catch`

В Shard нет `throw` и `try/catch` для прикладного кода. Каждый сбой относится ровно к одной из трёх категорий:

| Категория | Механизм | Когда применять |
|---|---|---|
| 1. Ожидаемый отказ с единственной очевидной причиной | `T?` | `String::parseInt`, `indexOf`, `getOrNull` |
| 2. Ожидаемый отказ, где вызывающий должен различать **причины** | `T or E` (`error`) | I/O, парсинг сложного формата, доменные отказы оплаты/склада |
| 3. Непредвиденный баг или нарушение инварианта | `panic("...")` | Выход за границы массива, «невозможная» ветка |

### Проектирование узких `error`-типов и оператор `or`

```shard
error ParseError {
    EmptyInput
    InvalidQuantity(string sku, string rawQty)
}

error OrderError {
    InvalidInput(ParseError cause)
    OutOfStock(InventoryError cause)
}

fun submitOrder(string raw) with mut Inventory -> OrderReceipt or OrderError {
    val draft = parseOrder(raw) or OrderError.InvalidInput(error)
    // ...
}
```

Обратите внимание на детали:
- Справа от `or` автоматически доступна переменная `error` типа ошибки из левой части:
  - `or error` — прямой проброс, если типы ошибок совпадают;
  - `or OrderError.InvalidInput(error)` (или кратко `or InvalidInput(error)`) — оборачивание в ошибку верхнего слоя и ранний `return`;
  - `or fallbackValue` / `or { ...; fallback }` / `or null` / `or return` / `or panic("...")`.
- Оператор `!` **не работает** с `T or E` (он только для `T? -> T`).
- Для smart-cast к полям варианта ошибки внутри `or { ... }` сохраните `error` в локальную переменную: `val err = error; if (err is ParseError.InvalidQuantity) { ... err.sku ... }`.

---

## Коллекции STL: `List`, `Set`, `Map` и роль `RawArray`

Стандартная библиотека (`import stl/collections`) содержит интерфейсы `Iterator<T>`, `Iterable<T>`, `Sized`, `Collection<T>`, `Indexed<T, K>`, `List<T>`, `Set<T>`, `Map<K, V>`.

```shard
mut val nums = [1, 2, 3]                      // литерал по умолчанию даёт mut List<int>
val List<OrderReceipt> emptyList = []         // пустой литерал выводит тип из контекста

mut val scores = Map::empty<string, int>()
scores["alice"] = 10                          // синтаксический сахар для .set("alice", 10)
scores["alice"] += 5                          // чтение get + запись set (ключ вычисляется один раз)

mut val tags = Set::empty<string>()
tags.add("vip")
```

> [!IMPORTANT]
> **`RawArray<T>` — низкоуровневый системный хендл, а не прикладная коллекция.**
> `RawArray<T>` нужен авторам самой STL (`Array<T>:List<T>`, `Hash<T>:Set<T>`, `HashMap<K, V>:Map<K, V>`) как обёртка над сырым массивом с фиксированной длиной. В прикладном коде и даже в библиотеке строк (`String::join`, `String::concat`, `s.split`, `s.splitChar`, `s.splitLines`, `s.toChars`) идиоматичным контейнером всегда выступает `List<T>`.

Ещё две практические детали `shard-v0.2`:
- Литерал `[OrderReceipt::{ ... }]` выводит тип элемента `mut OrderReceipt` (`mut List<mut OrderReceipt>`). Если вам нужен `List<OrderReceipt>` с read-only элементами, укажите тип явно: `mut val List<OrderReceipt> list = [ ... ]`.
- В `List<T>` в версии `v0.2` нет встроенного `.sort()` — сортировку легко написать как свободную функцию `fun sortList<T>(mut List<T> items) with Ord<T>`, используя `Ord<T>.compare(...)`.

---

## Строки (`import stl/string`)

`string` сочетает богатый набор методов экземпляра и статические фабрики/утилиты в `library String`:

```shard
val parts = "ORD-101|VIP|SKU-BOOK:2".splitChar('|')     // mut List<string>
val joined = String::join(", ", parts)                  // принимает List<string>
val qty = String::parseInt("42") ?: return              // int? -> int
val chars = "Shard".toChars()                           // mut List<char>
val text = String::fromChars(chars)                     // List<char> -> string
```

---

> [← Глава 5](5_Capabilities_And_CompileTime_DI.md) · [Оглавление](README.md) · [Глава 7: Встроенный `test` и смена мышления →](7_Testing_And_Idiomatic_Mindset.md)
