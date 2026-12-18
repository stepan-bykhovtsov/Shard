---

`main.shard`
```shard
data user {
    var string name
    var int age
}

fun main(System sys) {
    use sys.console
    mut var list = Sets::empty<mut user>()
    list.add(user::{name = "Alice", age = 18})
    list.add(user::{name = "Bob", age = 38})
    
    for (user in list) {
        Console.writeLine("User {user.name}, age: {user.age}")
    }
}
```

`stl\collections\array.shard`
```shard
interface RawArray<T> {
    fun length() -> int
    fun get(int index) -> T
    mut fun set(int index, T value) -> void
}

library interface RawArrays {
    fun alloc<T>(int size) -> mut RawArray<T?>

    fun filled<T>(int size, T value) -> mut RawArray<T>

    fun copy<T>(
        RawArray<T> src,
        int srcIndex,
        mut RawArray<T> dst,
        int dstIndex,
        int count
    ) -> void
}
```

`stl\collections\collections.shard`
```shard
interface Iterator<T> {
    fun hasNext() -> bool
    mut fun next() -> T
}

interface Iterable<T> {
    fun iterator() -> mut Iterator<T>
}

interface Sized {
    fun size() -> int
    fun isEmpty() -> bool
}

interface Eq<T> {
    fun eq(T a, T b) -> bool
}

interface Hash<T> {
    fun hash(T value) -> int
}

interface Ord<T> {
    fun compare(T? a, T? b) -> int
}

interface Display<T> {
    fun display(T value) -> string
}

interface Collection<T> : Iterable<T>, Sized {
    fun contains(T item) with Eq<T> -> bool
}

interface Indexed<T, K> {
    fun get(K index) -> T
    fun getOrNull(K index) -> T?
}
```

`stl\collections\list.shard`
```shard
interface List<T> : Collection<T>, Indexed<T, int> {
    fun first() -> T?
    fun last() -> T?
    fun slice(int from, int to) -> List<T> // if out of bounds or negative length, output list is empty
    mut fun add(T item)
    mut fun set(int index, T item)
    mut fun removeAt(int index)
    mut fun clear()
    mut fun insertBefore(int index, T item)
}

Array<T>:List<T> {
    var _size = 0
    mut var RawArray<T?> _data = RawArrays::alloc<T>(4)
    
    fun size() -> int = _size
    fun isEmpty() -> bool = _size == 0
    
    fun get(int index) -> T {
        if (index < 0 || index >= _size) {
            panic("Index was out of bounds!")
        }
        return _data.get(index) ?: panic("Unreachable state")
    }
    
    fun getOrNull(int index) -> T? {
        if (index < 0 || index >= _size) {
            return null
        }
        return _data.get(index)
    }

    fun iterator() -> mut Iterator<T> = Iterator<T> {
        var int index = 0
        fun hasNext() -> bool = index < _size
        mut fun next() -> T {
            if (index >= _size) panic("Iterator out of bounds!")
            return _data.get(index++) ?: panic("Unreachable state")
        }
    }
    
    fun first() -> T? {
        if (_size == 0) return null
        return _data.get(0)
    }
    
    fun last() -> T? {
        if (_size == 0) return null
        return _data.get(_size - 1)
    }
    
    mut fun extend() {
        int newAlloc = _data.length() * 2
        mut var newData = RawArrays::alloc<T>(newAlloc)
        RawArrays::copy(_data, 0, newData, 0, _data.length())
        _data = newData
    }
    
    fun slice(int from, int to) -> List<T> {
        mut var result = Lists::empty<T>()
        if (from < 0 || to > _size || from >= to) {
            return result
        }
        for (var int i = from; i < to; i++) {
            result.add(get(i))
        }
        return result
    }
    
    mut fun add(T item) {
        if (_size == _data.length()) {
            extend()
        }
        _data.set(_size, item)
        _size++
    }
    
    mut fun set(int index, T item) {
        if (index < 0 || index >= _size) {
            panic("Index out of bounds!")
        }
        _data.set(index, item)
    }

    mut fun removeAt(int index) {
        if (index < 0 || index >= _size) {
            panic("Index out of bounds!")
        }
        for (var int i = index; i < _size - 1; i++) {
            _data.set(i, _data.get(i + 1))
        }
        _size--
        _data.set(_size, null)
    }

    mut fun clear() {
        for (var int i = 0; i < _size; i++) {
            _data.set(i, null)
        }
        _size = 0
    }
    
    mut fun insertBefore(int index, T item) {
        if (index < 0 || index > _size) {
            panic("Index out of bounds!")
        }
        if (_size == _data.length()) {
            extend()
        }
        for (var int i = _size; i > index; i--) {
            _data.set(i, _data.get(i - 1))
        }
        _data.set(index, item)
        _size++
    }

    fun contains(T item) with Eq<T> -> bool {
        for (var i = 0; i < _size; i++) {
            val current = _data.get(i) ?: panic("Unreachable state")
            if (item == current) {
                return true
            }
        }
        return false
    }
}

library Lists {
    fun empty<T>() -> mut List<T> = Array<T>:List<T>()
}
```

`stl\collections\map.shard`
```shard
data MapEntry<K, V> {
    K key
    V value
}

interface Map<K, V> : Iterable<MapEntry<K, V>>, Sized, Indexed<V, K> {
    fun containsKey(K key) -> bool
    fun containsValue(V value) with Eq<V> -> bool
    mut fun set(K key, V value) -> void
    mut fun put(K key, V value) -> V?
    mut fun remove(K key) -> V?
    mut fun clear() -> void
    fun keys() -> Iterable<K>
    fun values() -> Iterable<V>
}

// _states: 0 = empty, 1 = occupied, 2 = tombstone
HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K> {
    var _size = 0
    var _used = 0
    mut var RawArray<K?> _keys = RawArrays::alloc<K>(8)
    mut var RawArray<V?> _values = RawArrays::alloc<V>(8)
    mut var RawArray<int> _states = RawArrays::filled<int>(8, 0)

    fun size() -> int = _size
    fun isEmpty() -> bool = _size == 0

    fun bucketIndex(K key, int cap) -> int {
        var idx = Hash<K>.hash(key) % cap
        if (idx < 0) idx += cap
        return idx
    }

    fun findSlot(K key) -> int {
        val cap = _keys.length()
        var idx = bucketIndex(key, cap)
        while (true) {
            val st = _states.get(idx)
            if (st == 0) return -1
            if (st == 1) {
                val existing = _keys.get(idx) ?: panic("Unreachable state")
                if (Eq<K>.eq(existing, key)) return idx
            }
            idx = (idx + 1) % cap
        }
        return -1
    }

    mut fun rehash(int newCap) {
        val oldCap = _keys.length()
        val oldKeys = _keys
        val oldValues = _values
        val oldStates = _states

        _keys = RawArrays::alloc<K>(newCap)
        _values = RawArrays::alloc<V>(newCap)
        _states = RawArrays::filled<int>(newCap, 0)
        _size = 0
        _used = 0

        for (var int i = 0; i < oldCap; i++) {
            if (oldStates.get(i) == 1) {
                val k = oldKeys.get(i) ?: panic("Unreachable state")
                val v = oldValues.get(i) ?: panic("Unreachable state")
                put(k, v)
            }
        }
    }

    fun get(K key) -> V {
        val idx = findSlot(key)
        if (idx == -1) panic("Key not found in map!")
        return _values.get(idx) ?: panic("Unreachable state")
    }

    fun getOrNull(K key) -> V? {
        val idx = findSlot(key)
        if (idx == -1) return null
        return _values.get(idx)
    }

    fun containsKey(K key) -> bool {
        return findSlot(key) != -1
    }

    fun containsValue(V value) with Eq<V> -> bool {
        val cap = _keys.length()
        for (var int i = 0; i < cap; i++) {
            if (_states.get(i) == 1) {
                val existing = _values.get(i) ?: panic("Unreachable state")
                if (Eq<V>.eq(existing, value)) return true
            }
        }
        return false
    }

    mut fun set(K key, V value) {
        put(key, value)
    }

    mut fun put(K key, V value) -> V? {
        val cap = _keys.length()
        if ((_used + 1) * 4 >= cap * 3) {
            var int nextCap = cap
            if (_size * 2 >= cap) {
                nextCap = cap * 2
            }
            rehash(nextCap)
        }

        val currentCap = _keys.length()
        var idx = bucketIndex(key, currentCap)
        var firstTombstone = -1

        while (true) {
            val st = _states.get(idx)
            if (st == 0) {
                var target = idx
                if (firstTombstone != -1) {
                    target = firstTombstone
                }
                if (_states.get(target) == 0) {
                    _used++
                }
                _keys.set(target, key)
                _values.set(target, value)
                _states.set(target, 1)
                _size++
                return null
            }
            if (st == 1) {
                val existing = _keys.get(idx) ?: panic("Unreachable state")
                if (Eq<K>.eq(existing, key)) {
                    val prev = _values.get(idx)
                    _values.set(idx, value)
                    return prev
                }
            } else if (firstTombstone == -1) {
                firstTombstone = idx
            }
            idx = (idx + 1) % currentCap
        }
        return null
    }

    mut fun remove(K key) -> V? {
        val idx = findSlot(key)
        if (idx == -1) return null
        val prev = _values.get(idx)
        _keys.set(idx, null)
        _values.set(idx, null)
        _states.set(idx, 2)
        _size--
        return prev
    }

    mut fun clear() {
        val cap = _keys.length()
        for (var int i = 0; i < cap; i++) {
            _keys.set(i, null)
            _values.set(i, null)
            _states.set(i, 0)
        }
        _size = 0
        _used = 0
    }

    fun iterator() -> mut Iterator<MapEntry<K, V>> = Iterator<MapEntry<K, V>> {
        var int cursor = 0

        fun hasNext() -> bool {
            val cap = _keys.length()
            var scan = cursor
            while (scan < cap && _states.get(scan) != 1) {
                scan++
            }
            return scan < cap
        }

        mut fun next() -> MapEntry<K, V> {
            val cap = _keys.length()
            while (cursor < cap && _states.get(cursor) != 1) {
                cursor++
            }
            if (cursor >= cap) panic("Iterator out of bounds!")
            val k = _keys.get(cursor) ?: panic("Unreachable state")
            val v = _values.get(cursor) ?: panic("Unreachable state")
            cursor++
            return MapEntry<K, V>::{ key = k, value = v }
        }
    }

    fun keys() -> Iterable<K> = Iterable<K> {
        fun iterator() -> mut Iterator<K> = Iterator<K> {
            var int cursor = 0

            fun hasNext() -> bool {
                val cap = _keys.length()
                var scan = cursor
                while (scan < cap && _states.get(scan) != 1) {
                    scan++
                }
                return scan < cap
            }

            mut fun next() -> K {
                val cap = _keys.length()
                while (cursor < cap && _states.get(cursor) != 1) {
                    cursor++
                }
                if (cursor >= cap) panic("Iterator out of bounds!")
                val k = _keys.get(cursor) ?: panic("Unreachable state")
                cursor++
                return k
            }
        }
    }

    fun values() -> Iterable<V> = Iterable<V> {
        fun iterator() -> mut Iterator<V> = Iterator<V> {
            var int cursor = 0

            fun hasNext() -> bool {
                val cap = _keys.length()
                var scan = cursor
                while (scan < cap && _states.get(scan) != 1) {
                    scan++
                }
                return scan < cap
            }

            mut fun next() -> V {
                val cap = _keys.length()
                while (cursor < cap && _states.get(cursor) != 1) {
                    cursor++
                }
                if (cursor >= cap) panic("Iterator out of bounds!")
                val v = _values.get(cursor) ?: panic("Unreachable state")
                cursor++
                return v
            }
        }
    }
}

library Maps {
    fun empty<K, V>() with Hash<K>, Eq<K> -> mut Map<K, V> = HashMap<K, V>:Map<K, V>()
}
```

`stl\collections\set.shard`
```shard
interface Set<T> : Collection<T> {
    mut fun add(T item) -> bool
    mut fun remove(T item) -> bool
    mut fun clear() -> void
}

// _states: 0 = empty, 1 = occupied, 2 = tombstone
HashSet<T>:Set<T> uses Hash<T>, Eq<T> {
    var _size = 0
    var _used = 0
    mut var RawArray<T?> _keys = RawArrays::alloc<T>(8)
    mut var RawArray<int> _states = RawArrays::filled<int>(8, 0)

    fun size() -> int = _size
    fun isEmpty() -> bool = _size == 0

    fun bucketIndex(T item, int cap) -> int {
        var idx = Hash<T>.hash(item) % cap
        if (idx < 0) idx += cap
        return idx
    }

    fun findSlot(T item) -> int {
        val cap = _keys.length()
        var idx = bucketIndex(item, cap)
        while (true) {
            val st = _states.get(idx)
            if (st == 0) return -1
            if (st == 1) {
                val existing = _keys.get(idx) ?: panic("Unreachable state")
                if (existing == item) return idx
            }
            idx = (idx + 1) % cap
        }
        return -1
    }

    mut fun rehash(int newCap) {
        val oldCap = _keys.length()
        val oldKeys = _keys
        val oldStates = _states

        _keys = RawArrays::alloc<T>(newCap)
        _states = RawArrays::filled<int>(newCap, 0)
        _size = 0
        _used = 0

        for (var int i = 0; i < oldCap; i++) {
            if (oldStates.get(i) == 1) {
                val item = oldKeys.get(i) ?: panic("Unreachable state")
                add(item)
            }
        }
    }

    fun contains(T item) with Eq<T> -> bool {
        return findSlot(item) != -1
    }

    mut fun add(T item) -> bool {
        val cap = _keys.length()
        if ((_used + 1) * 4 >= cap * 3) {
            val nextCap = if (_size * 2 >= cap) cap * 2 else cap
            rehash(nextCap)
        }

        val currentCap = _keys.length()
        var idx = bucketIndex(item, currentCap)
        var firstTombstone = -1

        while (true) {
            val st = _states.get(idx)
            if (st == 0) {
                val target = if (firstTombstone != -1) firstTombstone else idx
                if (_states.get(target) == 0) _used++
                _keys.set(target, item)
                _states.set(target, 1)
                _size++
                return true
            }
            if (st == 1) {
                val existing = _keys.get(idx) ?: panic("Unreachable state")
                if (existing == item) return false
            } else if (firstTombstone == -1) {
                firstTombstone = idx
            }
            idx = (idx + 1) % currentCap
        }
        return false
    }

    mut fun remove(T item) -> bool {
        val idx = findSlot(item)
        if (idx == -1) return false
        _keys.set(idx, null)
        _states.set(idx, 2)
        _size--
        return true
    }

    mut fun clear() {
        val cap = _keys.length()
        for (var int i = 0; i < cap; i++) {
            _keys.set(i, null)
            _states.set(i, 0)
        }
        _size = 0
        _used = 0
    }

    fun iterator() -> mut Iterator<T> = Iterator<T> {
        var int cursor = 0
        val cap = _keys.length()

        mut fun advance() {
            while (cursor < cap && _states.get(cursor) != 1) {
                cursor++
            }
        }

        fun hasNext() -> bool {
            var scan = cursor
            while (scan < cap && _states.get(scan) != 1) {
                scan++
            }
            return scan < cap
        }

        mut fun next() -> T {
            advance()
            if (cursor >= cap) panic("Iterator out of bounds!")
            val value = _keys.get(cursor) ?: panic("Unreachable state")
            cursor++
            return value
        }
    }
}

library Sets {
    fun empty<T>() with Hash<T>, Eq<T> -> mut Set<T> = HashSet<T>:Set<T>()
}
```

`stl\string\string.shard`
```shard
library String {
    fun empty() -> string = "DONE BY COMPILER"
    fun charRepeated(char c, int times) -> string = "DONE BY COMPILER"
    fun fromChar(char c) -> string = "DONE BY COMPILER"
    fun fromChars(RawArray<char> chars) -> string = "DONE BY COMPILER"

    fun fromInt(int value) -> string = "DONE BY COMPILER"
    fun fromDouble(double value) -> string = "DONE BY COMPILER"
    fun fromBool(bool value) -> string = "DONE BY COMPILER"

    fun parseInt(string s) -> int? = "DONE BY COMPILER"
    fun parseDouble(string s) -> double? = "DONE BY COMPILER"
    fun parseBool(string s) -> bool? = "DONE BY COMPILER"

    fun join(string separator, RawArray<string> parts) -> string = "DONE BY COMPILER"
    fun concat(RawArray<string> parts) -> string = "DONE BY COMPILER"

    fun isNullOrEmpty(string? s) -> bool = "DONE BY COMPILER"
    fun isNullOrBlank(string? s) -> bool = "DONE BY COMPILER"
    fun compare(string a, string b) -> int = "DONE BY COMPILER"
    fun equalsIgnoreCase(string a, string b) -> bool = "DONE BY COMPILER"
}

/*

Real string is not an interface, but you can use this as a doc

interface string {
    fun length() -> int = "DONE BY COMPILER"
    fun isEmpty() -> bool = "DONE BY COMPILER"
    fun isBlank() -> bool = "DONE BY COMPILER"

    fun charAt(int index) -> char = "DONE BY COMPILER"
    fun charAtOrNull(int index) -> char? = "DONE BY COMPILER"
    fun toChars() -> RawArray<char> = "DONE BY COMPILER"

    fun contains(string value) -> bool = "DONE BY COMPILER"
    fun startsWith(string prefix) -> bool = "DONE BY COMPILER"
    fun endsWith(string suffix) -> bool = "DONE BY COMPILER"
    fun indexOf(string value) -> int? = "DONE BY COMPILER"
    fun indexOfFrom(string value, int startIndex) -> int? = "DONE BY COMPILER"
    fun lastIndexOf(string value) -> int? = "DONE BY COMPILER"

    fun substringFrom(int startIndex) -> string = "DONE BY COMPILER"
    fun substring(int startIndex, int length) -> string = "DONE BY COMPILER"

    fun toLower() -> string = "DONE BY COMPILER"
    fun toUpper() -> string = "DONE BY COMPILER"
    fun trim() -> string = "DONE BY COMPILER"
    fun trimStart() -> string = "DONE BY COMPILER"
    fun trimEnd() -> string = "DONE BY COMPILER"
    fun padLeft(int totalWidth, char paddingChar) -> string = "DONE BY COMPILER"
    fun padRight(int totalWidth, char paddingChar) -> string = "DONE BY COMPILER"
    fun replace(string oldValue, string newValue) -> string = "DONE BY COMPILER"
    fun remove(int startIndex, int count) -> string = "DONE BY COMPILER"
    fun insert(int startIndex, string value) -> string = "DONE BY COMPILER"

    fun split(string separator) -> RawArray<string> = "DONE BY COMPILER"
    fun splitChar(char separator) -> RawArray<string> = "DONE BY COMPILER"
    fun splitLines() -> RawArray<string> = "DONE BY COMPILER"
}

*/
```

`stl\system\clock.shard`
```shard
interface Clock {
    fun now() -> int
}
```

`stl\system\console.shard`
```shard
interface ConsoleInput {
    fun readLine() -> string
}

interface ConsoleOutput {
    fun writeLine(string str) -> void
}

interface Console : ConsoleInput, ConsoleOutput
```

`stl\system\system.shard`
```shard
interface System {
    Console console
    Clock clock
}
```

`stl\util\random.shard`
```shard
interface Random {
    mut fun nextIntBetween(int from, int to) -> int
}

Seeded:Random(int seed) {
    var int state = seed
    
    mut fun nextRaw() -> int {
        if (state <= 0 || state >= 2147483647) {
            state = state % 2147483647
            if (state <= 0) state += 2147483646
        }
        val hi = state / 44488
        val lo = state % 44488
        state = 48271 * lo - 3399 * hi
        if (state <= 0) state += 2147483647
        return state
    }

    mut fun nextIntBetween(int from, int to) -> int {
        val span = to - from + 1
        if (span <= 0) return from
        return from + (nextRaw() % span)
    }
}

Clocked:Random uses Clock {
    by Seeded:Random(Clock.now())
}
```

---
