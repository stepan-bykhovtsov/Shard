# Глава 5.1. Дженерики, ограничения и `ShardOption<T>` для `T?`

> [← Глава 4.4. Внутренняя мутабельность `inner` и закон малого радиуса зависимости](../04_Capabilities_And_CompileTime_DI/4_Inner_Mutability_And_Blast_Radius.md) · [Оглавление книги](../README.md) · [Следующая глава: Коллекции STD, протокол индексации `[]` и собственные итераторы →](2_Collections_Indexing_And_Iterators.md)

---

## Часть А. Быстрый старт и базовые механики

### Где живут параметры типа `<T>`
В **Shard** (`shard-v0.2`) параметризация типами работает в четырёх объявлениях и методах:

1. **Функции** (верхнего уровня, локальные и методы `library` / `interface` / `Impl`):
   ```shard
   fun identity<T>(T value) -> T = value

   val a = identity<int>(42)     // явный аргумент типа
   val b = identity("shard")     // вывод типа по аргументу вызова
   ```
2. **`data`-модели**:
   ```shard
   data Pair<A, B> {
       A first
       B second
   }

   val pair = Pair<string, int>::{ first = "SKU-BOOK", second = 2 }
   ```
3. **Контракты `interface`**:
   ```shard
   interface Indexed<T, K> {
       fun get(K index) -> T
       fun getOrNull(K index) -> T?
   }
   ```
4. **Именованные и анонимные реализации `Impl:Interface`**:
   ```shard
   Array<T>:List<T> {
       // ...
   }

   val iter = Iterator<int> {
       var int cursor = 0
       fun hasNext() -> bool = cursor < 3
       mut fun next() -> int = cursor++
   }
   ```

> [!NOTE]
> У `library` в `shard-v0.2` **нет** параметров типа уровня самой библиотеки (`library Box<T>` запрещено): библиотека — это безсостоянийное пространство функций, поэтому параметризуются отдельные её методы (`List::empty<T>()`, `Map::empty<K, V>()`).

### Ограничения типов (`<T : Interface>`) и вывод из ограничений
Чтобы внутри обобщённой функции вызывать методы значения типа `T`, на параметр типа накладывают ограничение интерфейсом:

```shard
fun isCollectionEmpty<T : Sized>(T box) -> bool {
    return box.isEmpty()
}
```

Если в сигнатуре есть несколько ограничений, часть параметров может вообще **не встречаться напрямую** в типах параметров функции, но участвовать в ограничении другого параметра:

```shard
fun toList<V, T : Iterable<V>>(T items) -> mut List<V> {
    mut val result = List::empty<V>()
    for (item in items) {
        result.add(item)
    }
    return result
}
```

При вызове `toList(mySet)` компилятор сам проходит иерархию интерфейсов аргумента `mySet` (`Set<string>` → `Collection<string>` → `Iterable<string>`), выводит `T = Set<string>`, а затем из ограничения `T : Iterable<V>` автоматически выводит скрытый параметр `V = string`.

### Совместимость `T?` в дженериках
В обычном коде `string?` — это nullable-ссылка, а `int?` — `Nullable<int>`. Но что происходит, когда обобщённая структура `List<T>` или `Map<K, V>` параметризуется nullable-типом `string?` или `int?`, и метод вроде `getOrNull(K key) -> V?` или `put(K key, V value) -> V?` должен отличить «ключа нет» от «ключ есть, но его значение равно `null`»?

В Shard эта проблема решена системно: для **обобщённого параметра `T?`** компилятор отображает `T?` на обёртку `ShardOption<T>` (`None` против `Some(value)`), поэтому `Some(null)` и `None` **не равны друг другу**.

```shard
import std/collections

fun demoNullableMap() -> void {
    mut val notes = Map::empty<string, string?>()
    val firstPrev = notes.put("k1", null)    // ключа не было -> None (null)
    val secondPrev = notes.put("k1", "ok")   // ключ был со значением null -> Some(null)!

    val hasKey = notes.containsKey("k1")     // true
    val direct = notes.get("k1")             // "ok"
}
```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: `ShardOption<T>` против плоского `null`
> [!IMPORTANT]
> В языках с «плоским» `null` (Java, C# без обёртки) выражение типа `T?` при подстановке `T = string?` схлопывается в `string?`: различить `None` («элемент отсутствует») и `Some(null)` («элемент найден и его значение — `null`») становится невозможно. В `Shard` обобщённый `T?` транслируется в `ShardOption<T>` (`HasValue`, `Value`, `None`, `Some(value)`), поэтому контейнеры вроде `Map<string, string?>` и `List<string?>` сохраняют честную семантику обоих уровней.

Посмотрите, как это работает в [`Shard.Cli/std/collections/map.shard`](../../../../Shard.Cli/std/collections/map.shard) и проверяется в [`map.tests.shard`](../../../../Shard.Cli/std/collections/map.tests.shard#L568-L614):
- В интерфейсе `Map<K, V>` сигнатура `put(K key, V value) -> V?` и `remove(K key) -> V?` использует `V?`.
- Когда пользователь создаёт `Map::empty<string, int?>()` или `Map::empty<string, string?>()`, тип `V` подставляется как `int?` / `string?`, а возвращаемый тип `V?` становится `ShardOption<int?>` / `ShardOption<string?>`.
- Поэтому `m.put("a", null)` возвращает `None` (внешний `null`), `m.containsKey("a")` становится `true`, `m.get("a")` возвращает `null` (значение типа `string?`), а `m.remove("a")` удаляет запись и возвращает `Some(null)`.
- При этом внутри кода Shard пользователь не пишет руками `ShardOption<T>` — синтаксисом остаётся привычный `T?`, `null`, `?:`, `is null` и `expect(...).toBeNull()` / `expect(...).toBeSome(...)`.

Аналогично устроена и [`Expect` в `expectations.shard`](../../../../Shard.Cli/std/testing/expectations.shard#L31-L37):
```shard
interface NullableExpectation<T> {
    fun toBeNull() with mut TestRunner, Display<T>
    fun toNotBeNull() with mut TestRunner
    fun toBeSome(T expected) with mut TestRunner, Display<T>, Eq<T>
    // ...
}
```
Когда `expect(m.getOrNull("a")).toBeSome(1)` вызывается для `Map<string, int>`, `NullableExpectation<int>` проверяет, что обёртка не пуста, а внутри лежит `1`.

### Под капотом и тонкие углы
1. **Мост для конкретных реализаций (`OptionBridge`).** Если интерфейс объявляет метод с параметром или возвращаемым значением `T?` (например, `Indexed<T, K>.getOrNull(K) -> T?`), а реализация фиксирует `T` конкретным типом (`string`), компилятор автоматически генерирует адаптер-мост между плоским `string?` реализации и `ShardOption<string>` контракта интерфейса.
2. **Адаптеры `Eq<T?>` и `Hash<T?>`.** Когда вы создаёте `List<string?>` или `Set<int?>` (или пишете `a == b` для `T?` в дженерике), компилятор использует `with Eq<T>` и автоматически строит адаптер равенства/хеширования для `T?` (если вы не подменили `use Eq<T?>` явно). По этой причине в обобщённых тестах достаточно требовать `with Eq<T>, Display<T>`, а не `Eq<T?>` — как это сделано в [`list.tests.shard`](../../../../Shard.Cli/std/collections/list.tests.shard#L467-L486).
3. **Не смешивайте `T?` и `library<T>`.** В Shard нет обобщённых библиотек — вместо `library List<T>` используется пара: интерфейс `interface List<T>` и обычная библиотека `library List` с обобщённым методом `fun empty<T>() -> mut List<T>`.
4. **Двунаправленный вывод типа для отложенных аргументов.** Пустой литерал `[]` и лямбда `{ x -> x + 1 }` в аргументах обобщённого вызова анализируются во второй проход — после того, как параметры типа `T`, `R` выведены из ожидаемого типа возврата или из остальных аргументов вызова.
5. **Осторожно с выводом ограничений в `first-match` перегрузках.** В перегруженной функции (например, `Expect::expect`) компилятор проверяет кандидатов сверху вниз: сначала `expect<V>(List<V>)`, затем `expect<V, T : Collection<V>>(T)`, затем `expect<V, T : Iterable<V>>(T)`, затем `expect<T : Sized>(T)`, и лишь в самом конце `expect<T?>(T?)` и `expect<T>(T)`. Если нарушить порядок, более общая ветка перехватит вызов.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Требовать в обобщённой функции узкие интерфейсы и политики: `fun sortList<T>(mut List<T> items) with Ord<T>` | Требовать `List<T>` там, где достаточно `Iterable<T>` или `Sized` |
| Использовать `V, T : Collection<V>` для обобщённых алгоритмов по элементам произвольной коллекции | Ограничивать все утилиты только `List<V>`, отрезая `Set<V>` и пользовательские коллекции |
| Использовать `T?` в дженериках для честного различения отсутствия значения и `null` | Вводить магические sentinel-значения вроде `""` или `-1` внутри обобщённого кода |

### В проекте `OrderEngine`
В [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard#L50-L61) функция сортировки написана максимально компактно и без лишних зависимостей:
```shard
fun sortList<T>(mut List<T> items) with Ord<T> {
    val n = items.size()
    for (var int i = 0; i < n; i++) {
        for (var int j = i + 1; j < n; j++) {
            if (Ord<T>.compare(items[i], items[j]) > 0) {
                val tmp = items[i]
                items[i] = items[j]
                items[j] = tmp
            }
        }
    }
}
```
А в [`main.shard`](../../../../examples/order-engine/main.shard#L40-L42) вызывающий код передаёт политику сравнения через `use receiptOrdByTotal()` и вызывает `sortList<OrderReceipt>(receipts)`.

---

## Практика и самопроверка

1. **Вывод скрытого параметра.** Напишите обобщённую функцию `countMatches<V, T : Iterable<V>>(T items, V target) with Eq<V> -> int`, которая подсчитывает, сколько раз `target` встречается в `items`. Проверьте, какие типы выведет компилятор при вызове `countMatches(Set::of(["a", "b", "a"]), "a")`.
2. **Семантика `ShardOption<T>`.** Объясните, что вернёт каждый вызов в следующем фрагменте для `mut val cache = Map::empty<string, string?>()`:
   ```shard
   val a = cache.put("user", null)
   val b = cache.put("user", "alice")
   val c = cache.getOrNull("missing")
   ```
3. **Почему не `List<T>`?** Почему в [`expectations.shard`](../../../../Shard.Cli/std/testing/expectations.shard#L694-L712) перегрузка `expect<V>(List<V> actual)` объявлена **выше**, чем `expect<V, T : Collection<V>>(T actual)`?

<details>
<summary>Показать решение и разбор</summary>

1. ```shard
   fun countMatches<V, T : Iterable<V>>(T items, V target) with Eq<V> -> int {
       var int hits = 0
       for (item in items) {
           if (item == target) hits++
       }
       return hits
   }
   ```
   При вызове `countMatches(Set::of(["a", "b", "a"]), "a")` компилятор выводит `T = Set<string>` из первого аргумента, `V = string` из ограничения `T : Iterable<V>` (и второго аргумента), а `item == target` использует переданную capability `Eq<V>`.
2. - `a` имеет тип `(string?)?` (`ShardOption<string?>`) и равно `None` (ключ `"user"` отсутствовал).
   - `b` также имеет тип `(string?)?` (`ShardOption<string?>`) и равно `Some(null)` (ключ `"user"` уже существовал, и в нём лежало значение `null`).
   - `c` равно `None` (ключа `"missing"` нет).
3. Перегрузки в Shard разрешаются по правилу `first-match` сверху вниз. Так как `List<V>` реализует `Collection<V>`, размещение `expect<V, T : Collection<V>>` выше `expect<V>(List<V>)` полностью затенило бы `ListExpectation<V>` — и у списков пропали бы специфичные матчеры `toEqual` и `toNotEqual`.

</details>

> [← Глава 4.4. Внутренняя мутабельность `inner` и закон малого радиуса зависимости](../04_Capabilities_And_CompileTime_DI/4_Inner_Mutability_And_Blast_Radius.md) · [Оглавление книги](../README.md) · [Следующая глава: Коллекции STD, протокол индексации `[]` и собственные итераторы →](2_Collections_Indexing_And_Iterators.md)
