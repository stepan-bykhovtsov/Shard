# 6. Стандартная библиотека (STD)

> [← Глава 5](5_Error_Handling.md) · [Оглавление](README.md) · [Следующая: Тестирование и CLI →](7_Testing_And_Cli.md)

## Системные capabilities и утилиты (`std/system`, `std/util`)

```shard
import std/system
import std/util

fun main(System sys) {
    use sys.console                             // Console : ConsoleInput, ConsoleOutput
    use sys.clock                               // Clock: fun now() -> int (unix seconds)
    use Clocked:Random()                        // Random: mut fun nextIntBetween(int from, int to) -> int
    // либо детерминированный: use Seeded:Random(42)

    val line = Console.readLine()
    val roll = Random.nextIntBetween(1, 6)
    Console.writeLine("{Clock.now()}: {line} -> {roll}")
}
```

## Коллекции (`std/collections`)

```shard
import std/collections

// List<T> : Collection<T>, Indexed<T, int>
mut val List<string> items = ["a", "b"]         // литерал по умолчанию: mut List<T>
val List<int> empty = []                        // вывод из целевого типа
mut val list = List::empty<int>()
list.add(10)
list.insertBefore(0, 5)
list.set(1, 20)
list[1] = 25                                    // индексация: чтение get(i), запись mut fun set(i, v)
list[1] += 5
val int? head = list.first()                    // last(), getOrNull(i)
val roSlice = list.slice(0, 1)                  // List<int>
list.removeAt(0)
list.clear()

// Set<T> : Collection<T> (реализация Hash<T>:Set<T> uses Hash<T>, Eq<T>)
mut val tags = Set::empty<string>()             // или Set::of<string>(...)
val added = tags.add("vip")                     // bool
val has = tags.contains("vip")                  // with Eq<T>
tags.remove("vip")

// Map<K, V> : Iterable<MapEntry<K, V>>, Sized, Indexed<V, K> (реализация HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>)
mut val scores = Map::empty<string, int>()
scores.put("alice", 10)                         // -> int? (предыдущее значение)
scores["bob"] = 20                              // -> set(k, v)
scores["bob"] += 5                              // -> get + set
val int s = scores["bob"]                       // panic при отсутствии ключа
val int? maybeS = scores.getOrNull("charlie")   // null при отсутствии ключа
if (scores.containsKey("alice")) { ... }
for (entry in scores) { val k = entry.key; val v = entry.value }
for (k in scores.keys()) { ... }
for (v in scores.values()) { ... }
```
- **Замечание по `RawArray<T>`:** `RawArray::alloc<T>(n)` / `RawArray::filled<T>(n, v)` / `RawArray::copy(...)` — низкоуровневый системный хендл для реализации структур данных вроде `Array<T>:List<T>`; в прикладном коде используйте `List<T>`.
- **Сравнение коллекций:** в `List` и `Set` есть фабрики компараторов `List::orderedEq<T>()`, `Set::eq<T>()`, `Map::eq<K, V>()` (подключаются через `use List::orderedEq<int>()`).

## Строки (`std/string`)

```shard
import std/string

// Фабрики и статические утилиты library String
val empty = String::empty()
val stars = String::charRepeated('*', 5)
val one = String::fromChar('A')
val rebuilt = String::fromChars("ab".toChars())  // List<char> -> string
val sInt = String::fromInt(42)                  // также fromDouble, fromBool
val int? n = String::parseInt("42")             // также parseDouble, parseBool
val joined = String::join(", ", ["a", "b"])     // принимает List<string>
val merged = String::concat(["a", "b"])         // принимает List<string>
val blank = String::isNullOrBlank(maybeStr)     // также isNullOrEmpty
val cmp = String::compare("a", "b")
val eqI = String::equalsIgnoreCase("Ab", "ab")

// Методы экземпляра string
val len = text.length()                         // isEmpty(), isBlank()
val ch = text.charAt(0)                         // charAtOrNull(i) -> char?
val chars = text.toChars()                      // mut List<char>
val has = text.contains("Shard")                // startsWith, endsWith
val int? idx = text.indexOf("ab")               // indexOfFrom(sub, start), lastIndexOf(sub)
val sub = text.substring(0, 3)                  // substringFrom(start)
val clean = text.trim()                         // trimStart(), trimEnd(), toLower(), toUpper()
val pad = text.padLeft(5, '0')                  // padRight(width, ch)
val rep = text.replace("old", "new")            // remove(start, count), insert(start, str)
val parts = "a|b|c".splitChar('|')              // mut List<string>; также split(sep), splitLines()
```

## Политики значений и рефлексия (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`)

```shard
interface Eq<T>      { fun eq(T a, T b) -> bool }
interface Hash<T>    { fun hash(T value) -> int }
interface Ord<T>     { fun compare(T? a, T? b) -> int }
interface Display<T> { fun display(T value) -> string }
interface Compiler   { fun getMyArgumentName(int argumentNo) -> string; fun getMyArgumentExpression(int argumentNo) -> string }
```
- Ambient defaults уже есть для примитивов (`Eq`, `Hash`, `Ord`, `Display`), для `data`/`error` (структурные `Eq`, `Hash`, `Display`), для коллекций `List`/`Map`/`Iterable` (рекурсивный `Display`) и для `Compiler`.

---

> [← Глава 5](5_Error_Handling.md) · [Оглавление](README.md) · [Следующая: Тестирование и CLI →](7_Testing_And_Cli.md)
