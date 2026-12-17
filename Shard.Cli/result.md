---

`bin\Debug\net10.0\huge_sample.shard`
```c

// ==================== system definitions ====================

interface ConsoleInput {
    fun readLine() -> string
}

interface ConsoleOutput {
    fun writeLine(string) -> void
}

interface Console : ConsoleInput, ConsoleOutput

interface Clock {
    fun now() -> int
}

interface Random {
    fun nextIntBetween(int from, int to) -> int
}

interface System {
    Console console
    Clock clock
}

// ==================== libraries ====================

library interface Math {
    fun floor(double) -> int
    fun sqrt(double) -> double
}

library Stable:Math {
    fun floor(double x) -> int { ... }
    fun sqrt(double x) -> double { ... }
}

library Fast:Math {
    by Stable:Math                          // всё берём из Stable...
    fun sqrt(double x) -> double { ... }    // ...кроме быстрого приближения sqrt
}

// Совмещённый синтаксис: неявно создаёт library interface Scoring и Default:Scoring
library Scoring {
    fun throwPoints(ArrayOf<5, int> throw) -> int {
        var countOf = ArrayOf<6, int>()
        for (i = 1..5) {
            countOf[throw[i]]++
        }
        val sorted = countOf.sortedDescending()
        val top1 = sorted[1]
        val top2 = sorted[2]

        if (top1 == 5) return 7
        if (top1 == 4) return 6
        if (top1 == 3 && top2 == 2) return 5
        if (top1 == 3) return 4
        if (top1 == 2 && top2 == 2) return 3
        if (top1 == 2) return 2
        return 1
    }

    // Среднее значений, которые встречаются больше одного раза; 0.0, если повторов нет.
    // average() на пустом массиве возвращает double? — ошибку в виде null
    fun averageOfRepeated(ArrayOf<5, int> throw) -> double {
        return throw.filter { v -> throw.count(v) > 1 }.average() ?: 0.0
    }

    fun throwScore(int points, double avg) -> int {
        return points * 50 + Math::floor(avg * 10)
    }
}

library Report {
    fun winners(ArrayOf<player> players) -> ArrayOf<player> {
        val maxScore = players.maxOf { it.totalScore }
        return players.filter { it.totalScore == maxScore }
    }

    // Эффект указан в сигнатуре функции, сама библиотека ничего не требует.
    // ConsoleOutput берётся из контекста вызывающего
    fun printWinners(ArrayOf<player> players) with ConsoleOutput {
        val names = winners(players).map { it.name }.joinWith(", ")
        ConsoleOutput.writeLine("Winners: {names}")
    }
}

// ==================== domain ====================

data player {
    string name
    int totalScore
    int sevenPointThrows
}

interface Game {
    fun run() -> void?
}

interface GameConfig {
    int turnsCount
    int minPlayers
}

interface ThrowGenerator {
    fun generateThrow() -> ArrayOf<5, int>
}

// ==================== implementations ====================

// Random создаётся один раз при конструировании, а не на каждый бросок
Clocked:ThrowGenerator uses Clock {
    val rand = Seeded:Random(Clock.now())

    fun generateThrow() -> ArrayOf<5, int> {
        var throw = ArrayOf<5, int>()
        for (i = 1..5) {
            throw[i] = rand.nextIntBetween(1, 6)
        }
        return throw
    }
}

// Для тестов: заранее заданная последовательность бросков
Fixed:ThrowGenerator(ArrayOf<ArrayOf<5, int>> throws) {
    var next = 1

    fun generateThrow() -> ArrayOf<5, int> {
        val t = throws[next]
        next++
        return t
    }
}

Hard:GameConfig(int turns) {
    turnsCount = turns
    minPlayers = 3
}

// Game не знает про Clock: генератор приходит уже готовым из контекста
Interactive:Game uses Console, GameConfig, ThrowGenerator {
    fun run() -> void? {
        Console.writeLine("How many players?")
        val playersCount = int::parse(Console.readLine())
            ?: return null("Players count must be a number")

        if (playersCount < GameConfig.minPlayers) {
            return null("Not enough players: need at least {GameConfig.minPlayers}")
        }

        var players = ArrayOf<player>(playersCount)
        for (i = 1..playersCount) {
            Console.writeLine("Player {i} name: ")
            players[i] = player::{
                name = Console.readLine(),
                totalScore = 0,
                sevenPointThrows = 0
            }
        }

        for (turn = 1..GameConfig.turnsCount) {
            for (i = 1..playersCount) {
                Console.writeLine("Turn {turn}. {players[i].name}, press Enter to throw.")
                Console.readLine()

                val throw = ThrowGenerator.generateThrow()
                val points = Scoring::throwPoints(throw)
                val avg = Scoring::averageOfRepeated(throw)
                Console.writeLine("  {throw.joinWith(" ")} -> {points} points")

                // data — значения, поэтому меняем через индекс, а не через переменную цикла
                players[i].totalScore += Scoring::throwScore(points, avg)
                if (points == 7) {
                    players[i].sevenPointThrows++
                }
            }
        }

        for (i = 1..playersCount) {
            if (players[i].sevenPointThrows > 0) {
                players[i].totalScore += 100
            }
        }

        Report::printWinners(players)   // ConsoleOutput берётся из Console в контексте
    }
}

// ==================== entry point ====================

fun main(System sys) -> void {
    use sys.console     // кладёт Console, а с ним ConsoleInput и ConsoleOutput
    use sys.clock

    use GameConfig {
        turnsCount = 10
        minPlayers = 2
    }
    // или: use Hard:GameConfig(15)

    use Clocked:ThrowGenerator()    // захватывает Clock при конструировании

    val result = Interactive:Game().run()
    if (result is null) {
        Console.writeLine("Game aborted: {result.message}")   // заглушка модели ошибок
    }
}

// ==================== tests ====================

Scripted:ConsoleInput(ArrayOf<string> lines) {
    var next = 1

    fun readLine() -> string {
        val line = lines[next]
        next++
        return line
    }
}

Mixed:Console(ConsoleInput input, ConsoleOutput output) {
    ConsoleInput by input
    ConsoleOutput by output
}

// Сценарии тестирования будут перенесены на будущий фреймворк тестирования Shard.
```

`bin\Debug\net10.0\main.shard`
```c
fun main(System sys) {
    use sys.console
    mut var list = Lists::empty<int>()
    list.add(1)
    list.add(2)
    list.add(3)
    for (var i = 0; i < list.size(); i++) {
        Console.writeLine(String::fromInt(list.get(i) ?: panic("index out of bounds")))
    }
}
```

`main.shard`
```c
fun main(System sys) {
    use sys.console
    mut var list = Lists::empty<int>()
    list.add(1)
    list.add(2)
    list.add(3)
    for (var i = 0; i < list.size(); i++) {
        Console.writeLine(String::fromInt(list.get(i) ?: panic("index out of bounds")))
    }
}
```

`stl\collections\array.shard`
```c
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
```c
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
    fun compare(T a, T b) -> int
}

interface Display<T> {
    fun display(T value) -> string
}

interface Collection<T> : Iterable<T>, Sized {
    fun contains(T item) with Eq<T> -> bool
}

interface Indexed<T> {
    fun get(int index) -> T?
}
```

`stl\collections\list.shard`
```c
interface List<T> : Collection<T>, Indexed<T> {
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
    var size = 0
    mut var RawArray<T?> _data = RawArrays::alloc<T>(4)
    
    fun size() -> int = size
    fun isEmpty() -> bool = size == 0
    
    fun get(int index) -> T? {
        if (index < 0 || index >= size) {
            return null
        }
        return _data.get(index) ?: panic("unreachable state")
    }
    
    fun iterator() -> mut Iterator<T> = Iterator<T> {
        var int index = 0
        fun hasNext() -> bool = index < size
        mut fun next() -> T = _data.get(index++) ?: panic("unreachable state") // If next is called when index >= allocated, panic is thrown. So it should be called.
    }
    
    fun first() -> T? {
        if (size == 0) return null
        return _data.get(0)
    }
    
    fun last() -> T? {
        if (size == 0) return null
        return _data.get(size - 1)
    }
    
    mut fun extend() {
        int newAlloc = _data.length() * 2
        mut var newData = RawArrays::alloc<T>(newAlloc)
        RawArrays::copy(_data, 0, newData, 0, _data.length())
        _data = newData
        // free(_data)
    }
    
    fun slice(int from, int to) -> List<T> = panic("Not implemented") // if out of bounds or negative length, output list is empty
    mut fun add(T item) {
        if (size == _data.length()) {
            extend()
        }
        _data.set(size, item)
        size++
    }
    
    mut fun set(int index, T item) {
        if (index < 0 || index >= size) {
            panic("Index out of bounds!")
        }
        _data.set(index, item)
    }
    
    mut fun removeAt(int index) {
        if (index < 0 || index >= size) {
            panic("Index out of bounds!")
        }
        for (var int i = index; i < size - 1; i++) {
            _data.set(i, _data.get(i+1))
        }
        size--
    }
    
    mut fun clear() {
        size = 0
    }
    
    mut fun insertBefore(int index, T item) {
        if (index < 0 || index > size) {
            panic("Index out of bounds!")
        }
        if (size == _data.length()) {
            extend()
        }
        for (var int i = size; i > index; i--) {
            _data.set(i+1, _data.get(i))
        }
        _data.set(index, item)
        size++
    }
    
    fun contains(T item) with Eq<T> -> bool {
        for (var i = 0; i < size; i++) {
            if (item == _data[i]) {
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

`stl\string\string.shard`
```c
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
```c
interface Clock {
    fun now() -> int
}
```

`stl\system\console.shard`
```c
interface ConsoleInput {
    fun readLine() -> string
}

interface ConsoleOutput {
    fun writeLine(string str) -> void
}

interface Console : ConsoleInput, ConsoleOutput
```

`stl\system\system.shard`
```c
interface System {
    Console console
    Clock clock
}
```

`stl\util\random.shard`
```c
interface Random {
    mut fun nextIntBetween(int from, int to) -> int
}

Seeded:Random(int seed) {
    var int state = seed

    mut fun nextRaw() -> int {
        if (state <= 0) {
            state = (state % 2147483646) + 2147483646
            if (state <= 0) state = 1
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
