# 2. Функции, дженерики, перегрузки и лямбды

> [← Глава 1](1_Basics_Variables_And_ControlFlow.md) · [Оглавление](README.md) · [Следующая: `data`, `interface`, `Impl` →](3_Data_Interfaces_And_Implementations.md)

## Объявления функций и `main`

```shard
// Точки входа
fun main(System sys) -> void { ... }            // классическая (или без -> void)
fun main(System sys) -> int { return 0 }        // с кодом возврата
fun main() { ... }                              // без зависимостей (или с Console/Clock)

// Обычная и краткая форма
fun add(int a, int b) -> int = a + b
fun log(string msg) with ConsoleOutput {
    ConsoleOutput.writeLine(msg)
}
```

## Локальные функции

```shard
fun processBatch(List<int> items) -> int {
    var total = 0

    fun fact(int n) -> int = if (n <= 1) 1 else n * fact(n - 1) // рекурсия
    fun addItem(int v) {
        total += v                              // захват локальных переменных и активных capabilities
    }

    for (x in items) addItem(fact(x))
    return total
}
```
- Видимы с точки объявления до конца блока; `mut fun` и `by` запрещены; `return` возвращает из локальной функции; `break`/`continue` не пересекают её границу.

## Дженерики, ограничения и вывод из ограничений

```shard
fun identity<T>(T value) -> T = value
val n = identity<int>(42)                       // явный аргумент типа
val s = identity("ok")                          // вывод по аргументу

fun countItems<T : Sized>(T box) -> int = box.size()

// Вывод скрытого V через ограничение T : Collection<V>
fun firstMatch<V, T : Collection<V>>(T items, V target) with Eq<V> -> bool {
    return items.contains(target)
}
val found = firstMatch([1, 2, 3], 2)            // V = int, T = List<int> выводятся автоматически
```

## Перегрузки (`first-match` сверху вниз)

```shard
// Строго от частного (сверху) к общему (снизу)!
fun describe(bool flag) -> string = if (flag) "yes" else "no"
fun describe(string text) -> string = "str:{text}"
fun describe<T>(T? maybe) with Display<T> -> string = if (maybe is null) "null" else Display<T>.display(maybe)
fun describe<T>(T value) with Display<T> -> string = Display<T>.display(value)
```
- Разрешение идёт сверху вниз до **первого** подходящего кандидата.
- Одинаковые сигнатуры — ошибка компиляции; более ранняя общая сигнатура, затеняющая нижнюю — предупреждение.

## Функциональные типы и лямбды

```shard
val (int, int) -> int sumFn = { a, b -> a + b } // типы параметров из целевого типа
val mul2 = { int x -> x * 2 }                   // явные типы параметров
val () -> string ping = { -> "pong" }           // 0 параметров (явная стрелка)
val () -> int zero = { 42 }                     // 0 параметров (краткая форма)
val ((int) -> int)? optionalFn = null           // nullable функциональный тип

fun mapInt(int x, (int) -> int f) -> int = f(x)
val res = mapInt(10) { x ->                     // trailing-лямбда
    val squared = x * x
    squared + 1                                 // последнее выражение возвращается автоматически
}
```

---

> [← Глава 1](1_Basics_Variables_And_ControlFlow.md) · [Оглавление](README.md) · [Следующая: `data`, `interface`, `Impl` →](3_Data_Interfaces_And_Implementations.md)
