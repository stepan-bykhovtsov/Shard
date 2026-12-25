# 5. Обработка ошибок: `error`, `T or E`, `or` и `panic`

> [← Глава 4](4_Capabilities_Libraries_And_Modules.md) · [Оглавление](README.md) · [Следующая: Стандартная библиотека (STD) →](6_Standard_Library.md)

## Объявление `error` и сигнатуры функций

```shard
error NotFound                                  // одиночная ошибка без полей

error ParseError {                              // закрытое семейство вариантов
    EmptyInput
    InvalidQuantity(string sku, string rawQty)
}

error OrderError {
    InvalidInput(ParseError cause)              // имя варианта может совпадать с типом поля: ParseError(ParseError cause)
    OutOfStock(InventoryError cause)
}

fun parseQty(string raw) -> int or ParseError {
    if (raw.isEmpty()) return ParseError.EmptyInput
    return String::parseInt(raw) ?: return InvalidQuantity("?", raw) // голый вариант в return
}

fun validate(int n) -> void or ParseError {     // void or E: пустой return или конец тела = успех
    if (n <= 0) return EmptyInput
}

fun findOptional(string id) -> OrderDraft? or ParseError { ... }
```

## Все 7 форм оператора `or`

Справа от `or` автоматически доступна переменная `error : E`:

```shard
// 1. Прямой проброс при совпадении типа ошибки E
val a = parseQty(s) or error

// 2. Оборачивание в вариант ошибки текущей функции (и ранний return)
val draft = parseOrder(raw) or OrderError.InvalidInput(error)
// или кратко голым вариантом:
val draft2 = parseOrder(raw) or InvalidInput(error)

// 3. Значение по умолчанию типа T
val q1 = parseQty(s) or 1

// 4. Блочный fallback (или выход через return / panic)
val q2 = parseQty(s) or {
    log("parse failed")
    0
}

// 5. Преобразование T or E -> T? (запрещено для void or E)
val int? maybeQ = parseQty(s) or null

// 6. Явный ранний выход
val q3 = parseQty(s) or return

// 7. Эскалация в необрабатываемую панику
val q4 = parseQty(s) or panic("unexpected parse failure")
```

> [!NOTE]
> Оператор `!` применим только к `T? -> T`, но **не** к `T or E`. Для `T or E` всегда используйте `or`.

## Инспекция ошибки через `is`

```shard
val receipt = submitOrder(raw) or {
    val err = error                             // локальный идентификатор для smart-cast
    if (err is OrderError.InvalidInput) {
        val cause = err.cause                   // smart-cast открывает доступ к полю cause
        if (cause is ParseError.InvalidQuantity) {
            return "bad qty {cause.rawQty} for {cause.sku}"
        }
        return "invalid input"
    }
    if (err is OrderError.OutOfStock) {
        return "out of stock"
    }
    return "payment failed"
}
```

---

> [← Глава 4](4_Capabilities_Libraries_And_Modules.md) · [Оглавление](README.md) · [Следующая: Стандартная библиотека (STD) →](6_Standard_Library.md)
