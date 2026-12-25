# Спецификация: `enum`, `union`, `match`, `is`

### 1. `enum` — перечисления

#### 1.1. Обычный `enum`
```shard
enum LogLevel {
    Debug
    Info
    Warn
    Error
}
```
- Всегда плоское значение без аллокаций и без RC (`GREEN`).
- Автоматические члены: `ordinal() -> int`, `LogLevel::fromOrdinal(int) -> LogLevel?`, `LogLevel::values() -> List<LogLevel>`.
- Автоматические ambient-политики: `Eq`, `Hash`, `Ord` (по порядку объявления), `Display` (имя варианта), `Encode`/`Decode` (строка с именем варианта).

#### 1.2. Типизированный `enum` (с привязанным значением)
Допустимые типы значений: целочисленные (`int`, `int8`..`int64`, `uint8`..`uint64`, `byte`), `char`, `string`.
```shard
enum HttpCode(int) {
    Ok = 200
    Created = 201
    BadRequest = 400
    NotFound = 404
    InternalError = 500
}

enum OrderStatus(string) {
    PendingPayment = "pending_payment"
    Paid = "paid"
    Cancelled = "cancelled"
}
```
**Инварианты:**
- **Нет неявных приведений:** `HttpCode` несовместим с `int` (`HttpCode.Ok + 1` — ошибка компиляции). Доступ к значению только явно через `.value`.
- **Нет авто-инкремента:** значение должно быть явно указано у каждого варианта (защита от случайного сдвига кодов протокола/БД).
- **Уникальность значений:** проверяется на этапе компиляции.
- **Разделение `.` и `::`:** доступ к варианту — строго через точку (`HttpCode.Ok`, `LogLevel.Warn`); статические методы — строго через `::` (`HttpCode::fromValue(200)`, `HttpCode::fromOrdinal(0)`, `HttpCode::values()`).
- **Автогенерация:** `.value -> V`, `T::fromValue(V) -> T?` ($O(1)$ `switch` для чисел / сравнение для строк), `T::values()`.
- **Сериализация (`codec`):** автоматически кодируется/декодируется через `.value` (число `200`, строка `"pending_payment"`). При невалидном значении возвращается существующий `DecodeError.InvalidValue`.

---

### 2. `union` — закрытые алгебраические типы (ADT)

#### 2.1. Синтаксис и унификация с `error`
`union` и `error` используют **единый механизм вариантов и раскладки в памяти**. Поддерживается единый синтаксис вариантов `Variant` и `Variant(Type field, ...)` (форма `Variant { ... }` удалена) + дженерики:
```shard
union JsonValue {
    Null                                      // 1. Unit-вариант
    Bool(bool value)                          // 2. Вариант с именованными полями
    Number(double value)
    String(string value)
    Array(List<JsonValue> items)
    Object(Map<string, JsonValue> entries)
}

union HttpEvent {
    Connected(string remoteAddr, int port)
    Closed(int code, string? reason)
}

union Tree<T> {
    Leaf(T value)
    Node(Tree<T> left, Tree<T> right)         // Прямая рекурсия без ручного Box<T>
}
```
Конструирование: `JsonValue.Null`, `JsonValue.Number(42.0)`, `HttpEvent.Closed(1000, null)` (при известном ожидаемом типе — коротко `.Null`, `.Number(42.0)`, `.Closed(1000, null)`).

#### 2.2. Границы функциональности (`union` = чистые данные)
- **Разрешено:**
    - дженерики (`union Tree<T>`);
    - глубокое распространение `mut`/`val` при распаковке (`mut JsonValue` при `match` `.Array(items)` или `if (doc is JsonValue.Array)` даёт `mut`-доступ к ссылочным полям варианта, read-only `JsonValue` — только read-only);
    - автоматические ambient-политики `Eq`, `Hash`, `Display`, `Encode`/`Decode`.
- **Запрещено (осознанно):**
    - реализация интерфейсов (`union` не реализует `interface`, полиморфизм и vtable остаются строго за `Impl:Interface`);
    - наследование `union` от `union`;
    - `inner`-поля и общее мутабельное состояние вне вариантов;
    - методы на `union` (вся логика живёт в `library`, как у `data`).

---

### 3. `match` и `is`

#### 3.1. Правила `match`
- **`match` является выражением** (возвращает значение; все ветки должны приводиться к общему типу, ветки с `return`/`break`/`panic` имеют тип `Never`).
- **Контекстный префикс `.Variant`:** когда тип scrutinee известен (`enum`, `union`, `error`), имя типа слева можно опускать: `.Ok`, `.Object(map)`, `.Closed(code, _)`. (Для `error` сохраняется обратная совместимость с `return Missing("empty")` и `or IoError(error)`.)
- **Строгая исчерпываемость (exhaustiveness):**
    - для `enum`, `union`, `error`, `bool` компилятор требует покрыть все варианты;
    - если все варианты уже покрыты, лишняя ветка `else` вызывает ошибку/предупреждение *unreachable branch*;
    - ветки с `if`-гардом не засчитываются в покрытие исчерпываемости.

#### 3.2. Поддерживаемые паттерны
1. **Варианты и деструктуризация:**
    - `.Null`
    - `.Number(n)`
    - позиционная деструктуризация и частичный пропуск `_`: `.Closed(code, reason)`, `.Closed(code, _)`, `.Closed(1000, null)`
    - именованный доступ через биндинг варианта: `.Closed as c -> c.code`
2. **Or-паттерны (`|`):** `.Get | .Head -> true` (при наличии биндингов их имена и типы в обеих частях `|` должны совпадать).
3. **Литералы и диапазоны:** `'a'..'z'`, `200..299`, `"true"`, `null` (семантика границ `a..b` строго включительная `[a, b]`, идентично `for (i = a..b)`).
4. **Guards (`if`):** `.Number(n) if n < 0.0 -> ...`
5. **Мульти-матч без аллокации кортежа:**
   ```shard
   val next = match (state, event) {
       (.Draft, .Submit)             -> .Pending
       (.Draft | .Pending, .Cancel)  -> .Cancelled
       else -> return .InvalidTransition(state, event)
   }
   ```
6. **Не включаем в v0.3:** слайс-паттерны (`[head, ..tail]`), кастомные экстракторы (`unapply`), `match` без аргумента.

#### 3.3. Паттерн-проверка `is`
Интерфейсы по-прежнему **не** поддерживают `is` (zero-RTTI). Для `enum`, `union` и `error` оператор `is` выполняет smart-cast с прямым доступом к полям варианта, а также поддерживает короткую форму, `|` и деструктуризацию:
```shard
if (node is JsonValue.Object) {
    // smart-cast: прямой доступ к node.entries (как err.path после if (err is IoError.Missing))
}

if (method is .Get | .Head) { ... }

if (doc is .Object(entries)) {
    // `entries` доступен в этом блоке с корректной mut/val-семантикой
}
```

---

### 4. Представление в C11-бэкенде

- **`enum`:**
    - обычный и целочисленный типизированный `enum` → нативный C integer/enum (`uint8_t`/`int64_t`), `.value` = 0 инструкций, `fromValue` = C `switch`;
    - строковый `enum` → `uint8_t`/`uint16_t` тег + `static const ShardString*` таблица в `.rodata` (`IMMORTAL`).
- **`union` / `error`:**
    - **Не-рекурсивный по размеру** (включая `JsonValue`, где рекурсия идёт через `List`/`Map` по указателю) → плоский `struct { uint8_t tag; union { ... } payload; }` **на стеке** без кучи и RC на самом `union`.
    - **Прямо рекурсивный по размеру** (`Tree<T>`) → определяется компилятором автоматически на этапе whole-program SCC-анализа и компилируется в RC-объект в куче (`ShardRcHeader + tag + payload`).
    - **`GREEN`-анализ:** `union` участвует в графе достижимости типов на общих основаниях; плоские ациклические `union` (например `HttpBody`) автоматически получают `GREEN` и не попадают в Bacon–Rajan CC.
- **`match`:** понижается в backend-IR в чистый C `switch` (по тегам, `enum`, целым, `char`) либо в компактный decision tree из `if`/`else` (для строк, гардов и мульти-матча) с использованием существующего expression lowerer.