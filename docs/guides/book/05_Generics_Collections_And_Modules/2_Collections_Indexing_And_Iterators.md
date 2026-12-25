# Глава 5.2. Коллекции STD, протокол индексации `[]` и собственные итераторы

> [← Глава 5.1. Дженерики, ограничения и `ShardOption<T>` для `T?`](1_Generics_Constraints_And_Option_Nuances.md) · [Оглавление книги](../README.md) · [Следующая глава: Лямбды, строки (`List`-подход) и рефлексия вызовов `Compiler` →](3_Lambdas_Strings_And_Call_Reflection.md)

---

## Часть А. Быстрый старт и базовые механики

### Иерархия интерфейсов коллекций (`std/collections`)
Стандартная библиотека коллекций в [`Shard.Cli/std/collections/`](../../../../Shard.Cli/std/collections/collections.shard) строится из маленьких ортогональных контрактов:

```
Iterator<T>         { hasNext() -> bool; mut fun next() -> T }
Iterable<T>         { iterator() -> mut Iterator<T> }
Sized               { size() -> int; isEmpty() -> bool }
Collection<T>       : Iterable<T>, Sized { contains(T item) with Eq<T> -> bool }
Indexed<T, K>       { get(K index) -> T; getOrNull(K index) -> T? }
```

Над ними определены три основные прикладные коллекции:
- **`List<T> : Collection<T>, Indexed<T, int>`** ([`list.shard`](../../../../Shard.Cli/std/collections/list.shard)) — упорядоченный список: `first() -> T?`, `last() -> T?`, `slice(from, to) -> List<T>`, `mut fun add(T)`, `mut fun set(int, T)`, `mut fun removeAt(int)`, `mut fun clear()`, `mut fun insertBefore(int, T)`. Реализация — `Array<T>:List<T>`, фабрика — `List::empty<T>() -> mut List<T>`.
- **`Set<T> : Collection<T>`** ([`set.shard`](../../../../Shard.Cli/std/collections/set.shard)) — множество уникальных элементов: `mut fun add(T) -> bool`, `mut fun remove(T) -> bool`, `mut fun clear()`. Реализация — `Hash<T>:Set<T> uses Hash<T>, Eq<T>`, фабрики — `Set::empty<T>()` и `Set::of<T>(...)`.
- **`Map<K, V> : Iterable<MapEntry<K, V>>, Sized, Indexed<V, K>`** ([`map.shard`](../../../../Shard.Cli/std/collections/map.shard)) — словарь: `containsKey(K)`, `containsValue(V) with Eq<V>`, `mut fun set(K, V)`, `mut fun put(K, V) -> V?`, `mut fun remove(K) -> V?`, `mut fun clear()`, `keys() -> Iterable<K>`, `values() -> Iterable<V>`. Реализация — `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>`, фабрики — `Map::empty<K, V>()` и `Map::of<K, V>(...)`.

### Литералы `[...]` и контекстный вывод
Литерал `[1, 2, 3]` в **Shard** (`shard-v0.2`) по умолчанию имеет тип `mut List<T>`. Пустой литерал `[]` выводится из ожидаемого типа (по умолчанию — `mut List<T>`, а если ожидается `RawArray<T>`, то `mut RawArray<T>`):

```shard
import std/collections

fun collectionQuickStart() -> void {
    mut val nums = [10, 20, 30]         // mut List<int>
    val List<string> empty = []         // List<string> (вывод из типа переменной)
    nums.add(40)

    mut val tags = Set::of(["vip", "fast", "vip"]) // size == 2
    mut val stock = Map::empty<string, int>()
    stock["SKU-BOOK"] = 5
    stock["SKU-BOOK"] += 3              // теперь 8

    for (entry in stock) {
        val sku = entry.key
        val qty = entry.value
    }
}
```

### Протокол индексации `target[key]`
Оператор `[]` в Shard — не магия только для массивов, а единый синтаксический протокол над методами:
- **Чтение `target[key]`** работает для `RawArray<T>` и **любого типа** с методом `get(K) -> V` (включая `List<T>`, `Map<K, V>`, `Indexed<T, K>` и ограничения `<C : Indexed<V, K>>`).
- **Запись `target[key] = value`** работает для `mut RawArray<T>` и **любых `mut`-объектов** с двухпараметрическим методом `mut fun set(K, V)`.
- **Составное присваивание и постфиксные операторы (`target[key] += x`, `-=`, `++`, `--`)** требуют наличия обоих методов (`get` и `mut fun set`) и выполняют чтение → вычисление → запись.

### Цикл `for (x in ...)` и собственные итераторы
Конструкция `for (item in source)` работает с четырьмя видами источников: `RawArray<T>`, `string` (перебирает `char`), любой `Iterable<T>` и уже созданный `mut Iterator<T>`.

Свой итератор легко вернуть с помощью анонимной реализации `Iterator<T> { ... }` (при желании завернутой в `Iterable<T> { ... }`):

```shard
fun countdown(int from) -> Iterable<int> = Iterable<int> {
    fun iterator() -> mut Iterator<int> = Iterator<int> {
        var int cur = from
        fun hasNext() -> bool = cur >= 0
        mut fun next() -> int {
            if (cur < 0) panic("Iterator out of bounds!")
            val out = cur
            cur--
            return out
        }
    }
}
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `RawArray<T>` — не для прикладного кода, а в `List<T>` нет `.sort()`
> [!WARNING]
> **`RawArray<T>`** ([`array.shard`](../../../../Shard.Cli/std/collections/array.shard)) — это **низкоуровневый системный хендл** (обёртка над примитивным массивом фиксированного размера с `RawArray::alloc<T>(n)`, `RawArray::filled<T>(n, v)`, `RawArray::copy(...)`). Он создан **исключительно для авторов структур данных и коллекций** (в STD он используется внутри `Array<T>:List<T>`, `Hash<T>:Set<T>`, `HashMap<K, V>:Map<K, V>` и `ExpectSupport`).
> В прикладном коде используйте **`List<T>`**: у него безопасное динамическое расширение, `getOrNull`, `first`, `last`, `slice`, `contains` и удобная совместимость с `Collection<T>`, `String::join`, `Expect`.

> [!NOTE]
> В `shard-v0.2` у `List<T>` **нет встроенного метода `.sort()`**. Сортировка пишется как обычная внешняя обобщённая функция `with Ord<T>` — именно так в `OrderEngine` реализована `sortList<T>(mut List<T> items) with Ord<T>`. Причина та же, что и для разделения `data` и функций: одна и та же коллекция в разных местах программы может сортироваться по разным порядкам `use Ord<T> { ... }`, не привязывая алгоритм сортировки к интерфейсу `List<T>`.

### Под капотом и тонкие углы
1. **Гарантии составных операторов на `target[key]`.** В `CSharpExpressionLowerer` для `target[key] += rhs` и `target[key]++`:
   - выражения `target` и `key` вычисляются **ровно один раз** (сохраняются во временные переменные до `get` и `set`), поэтому побочные эффекты в `getMap()[nextKey()] += 1` не дублируются;
   - если `get(key)` возвращает nullable-тип `T?` (например, в пользовательском типе), перед операцией выполняется unwrap и при `null` бросается `panic("unexpected null")`.
2. **Внутренности `Map` и `Set`: `uses` против `with`.**
   - `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>` и `Hash<T>:Set<T> uses Hash<T>, Eq<T>` фиксируют `Hash<K>` и `Eq<K>` **в момент создания** структуры. Если бы они брали `Hash`/`Eq` через `with` на методах, смена `use Eq<string>` в другом блоке сломала бы инвариант таблицы (ключи перестали бы находиться в своих бакетах!).
   - Напротив, `Collection<T>.contains(T item) with Eq<T>` и `Map<K, V>.containsValue(V value) with Eq<V>` используют `with`, потому что линейный скан не зависит от расположения элементов в памяти и может безопасно уважать политику равенства в месте вызова.
3. **Сравнение коллекций на равенство (`==`).** Для `List<T>`, `Set<T>` и `Map<K, V>` нет глобального ambient `Eq` (так как понятие равенства списков — по ссылке или поэлементно — зависит от задачи). В STD для этого есть фабрики:
   - `use List::orderedEq<int>()`
   - `use Set::eq<string>()`
   - `use Map::eq<string, int>()`
   При этом **ambient `Display`** компилятор синтезирует для `List<T>`, `Set<T>`/`Iterable<T>` и `Map<K, V>` автоматически (рекурсивно, с кавычками для `string`).
4. **Безопасное чтение `getOrNull` против `get` / `[]`.** Для `List` и `Map` квадратные скобки `list[i]` и `map[k]` вызывают `get(...)`, который **паникует** при отсутствии индекса/ключа (`"Index out of bounds!"` или `"Key not found in map!"`). Когда отсутствие элемента — нормальный сценарий, используйте `getOrNull(...) ?: fallback`.
5. **Осторожно с `var _size = 0` и `RawArray` при разработке своих коллекций.** Для полей `Impl:Interface` с обобщённым инициализатором (`RawArray::alloc<T>(4)`) всегда указывайте явный тип поля (`mut var RawArray<T?> _data = ...`), как в [`list.shard`](../../../../Shard.Cli/std/collections/list.shard#L14) и [`map.shard`](../../../../Shard.Cli/std/collections/map.shard#L21).

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Использовать `mut val items = List::empty<T>()` или `[...]` в прикладном коде | Использовать `RawArray::alloc<T>(n)` в бизнес-логике вместо `List<T>` |
| Писать `stock.getOrNull(sku) ?: 0` при возможном отсутствии ключа | Проверять `containsKey(sku)` и сразу же второй раз делать `stock[sku]` (или ловить панику) |
| Выносить сортировку в `fun sortList<T>(mut List<T> items) with Ord<T>` | Ждать несуществующего `items.sort()` или дублировать циклы сортировки под каждый `data`-тип |

### В проекте `OrderEngine`
- В [`services/implementations.shard`](../../../../examples/order-engine/services/implementations.shard#L6-L27) склад `InMemory:Inventory` хранит остатки в `mut val Map<string, int> _stock = Map::empty<string, int>()` и сочетает:
  - `available(sku)` → `_stock.getOrNull(sku) ?: 0` (нет ключа — это просто `0`);
  - `reserve(sku, qty)` → сначала проверяет `!_stock.containsKey(sku)` и при отсутствии возвращает `InventoryError.UnknownSku(sku)`, а затем читает `_stock.get(sku)` и уменьшает остаток.
- В [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L50-L61) определена `sortList<T>(mut List<T> items) with Ord<T>`, использующая индексацию `items[i]` как для чтения (`get`), так и для записи (`mut fun set`).
- В [`main.shard`](../../../../examples/order-engine/main.shard#L23-L47) список входных строк задаётся литералом `[...]`, принятые квитанции накапливаются в `mut val receipts = List::empty<OrderReceipt>()`, сортируются через `sortList<OrderReceipt>(receipts)` и выводятся циклом `for (r in receipts)`.

---

## Практика и самопроверка

1. **Протокол индексации.** Реализуйте свой интерфейс `CounterMap` с методами `fun get(string key) -> int?` и `mut fun set(string key, int value) -> void`, и его реализацию на `Map<string, int>`. Что произойдёт, если для неизвестного ключа `"hits"` выполнить `counters["hits"]++`?
2. **Сортировка без `.sort()`.** В вашем файле есть `List<LineItem>`. Как отсортировать `mut List<LineItem>` по убыванию `quantity`, не меняя `data LineItem` и не добавляя методов в `List<T>`?
3. **Почему `RawArray` не для всех.** Почему компилятор и STD в `Set::of<T>(RawArray<T> items)` используют `RawArray`, а в пользовательской функции `processLines(List<string> lines)` мы берём `List<string>`?

<details>
<summary>Показать решение и разбор</summary>

1. Так как `get(string key)` возвращает `int?`, составной оператор `counters["hits"]++` вычислит `counters` и `"hits"` один раз, вызовет `get("hits")`, получит `null` и выполнит unwrap с паникой `panic("unexpected null")`. Чтобы инкремент работал безопасно, `get` должен возвращать `int` (например, `0` по умолчанию) либо ключ должен быть предварительно инициализирован.
2. Завести фабрику политики `Ord<LineItem>` и передать её через `use` перед вызовом `sortList<LineItem>(items)`:
   ```shard
   fun lineItemByQtyDesc() -> Ord<LineItem> = Ord<LineItem> {
       fun compare(LineItem? a, LineItem? b) -> int {
           if (a is null && b is null) return 0
           if (a is null) return -1
           if (b is null) return 1
           if (a.quantity > b.quantity) return -1
           if (a.quantity < b.quantity) return 1
           return 0
       }
   }

   // В месте вызова:
   use lineItemByQtyDesc()
   sortList<LineItem>(items)
   ```
3. В `Set::of` и `Map::of` параметр `RawArray<T>` позволяет принимать литералы `[...]` без промежуточного списка внутри самой `std/collections` (где нужно избегать лишних зависимостей и выделений при построении базовых структур). При этом прикладные функции всегда работают с `List<T>`, так как `List<T>` — безопасный, расширяемый контракт с `Collection<T>`, `Indexed<T, int>`, `slice`, `add`/`removeAt` и поддержкой во всех функциях STD (включая `String::join` и `String::fromChars`).

</details>

> [← Глава 5.1. Дженерики, ограничения и `ShardOption<T>` для `T?`](1_Generics_Constraints_And_Option_Nuances.md) · [Оглавление книги](../README.md) · [Следующая глава: Лямбды, строки (`List`-подход) и рефлексия вызовов `Compiler` →](3_Lambdas_Strings_And_Call_Reflection.md)
