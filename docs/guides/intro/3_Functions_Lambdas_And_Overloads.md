# Глава 3. Функции, лямбды, перегрузки и вывод типов

> [← Глава 2](2_Types_Nullability_And_Mutability.md) · [Оглавление](README.md) · [Глава 4: `data`, `interface`, `Impl:Interface` и `library` →](4_Data_Interfaces_And_Libraries.md)

## Функции и локальные функции

Функции объявляются через `fun`, возвращаемый тип пишется после `->` (для `void` стрелку можно опустить):

```shard
fun add(int a, int b) -> int = a + b

fun sumWithFactor(List<int> items, int factor) -> int {
    var acc = 0
    fun addScaled(int x) {             // локальная функция
        acc += x * factor              // лексический захват переменных и capabilities
    }
    for (item in items) addScaled(item)
    return acc
}
```

Правила локальных функций:
- видны от точки объявления до конца блока, поддерживают саморекурсию;
- не могут иметь модификатор `mut` и делегирование `by`;
- `return` внутри локальной функции возвращает только из неё самой; `break`/`continue` не могут выпрыгнуть из неё в цикл снаружи.

---

## Функциональные типы и лямбды

Функциональный тип записывается как `(T1, T2) -> R` или `() -> void` (может быть nullable: `((int) -> int)?`).

Формы записи лямбд очень близки к Kotlin, но без неявного `it`:

```shard
fun apply(int x, (int) -> int fn) -> int = fn(x)

fun demo() {
    val (int) -> int inc = { x -> x + 1 }       // тип x выводится из (int) -> int
    val mul2 = { int x -> x * 2 }               // явный тип параметра
    val () -> int answer = { 42 }               // 0 параметров
    val () -> int explicitZero = { -> 42 }      // явный пустой список параметров

    val a = apply(10) { x -> x + 5 }            // trailing-лямбда
}
```

- Последнее выражение в теле не-`void` лямбды возвращается автоматически (явный `return` тоже поддерживается).
- Лямбды захватывают локальные переменные и **активные capabilities** из внешней лексической области.

---

## Дженерики, ограничения и вывод параметров из ограничений

Типовые параметры объявляются в `<T>` или с интерфейсным ограничением `<T: Sized>` (в Shard нет `where`, ограничение одно и всегда на интерфейс):

```shard
fun isBig<T: Sized>(T col) -> bool = col.size() > 100
```

Особенность Shard, которой не хватает в C# и Java — **вывод скрытых типовых параметров из ограничений**. Посмотрите на реальный код из [`expectations.shard`](../../../Shard.Cli/stl/testing/expectations.shard):

```shard
fun expect<V, T : Collection<V>>(T actual) -> CollectionExpectation<V, T>
```

При вызове `expect(myList)` достаточно передать `myList`: компилятор сам пройдёт иерархию интерфейсов `T`, найдёт `Collection<V>` и выведет и `T`, и `V` без явных `<int, List<int>>`.

---

## Перегрузки: правило `first-match` сверху вниз

Если вы привыкли к C#/Java, где выбор перегрузки ищет «наиболее специфичный» вариант независимо от порядка объявления, **будьте внимательны**:

> [!IMPORTANT]
> В Shard перегрузки (верхнего уровня, локальные, в `library` и `interface`) разрешаются **строго сверху вниз (`first-match`)**. Срабатывает **первый сверху** кандидат, прошедший проверку аргументов, мутабельности (`mut`) и ограничений типов.

Если поставить более общую перегрузку раньше частной — частная никогда не вызовется, и компилятор выдаст предупреждение о затенении. Посмотрите, как это сознательно используется в [`expectations.shard`](../../../Shard.Cli/stl/testing/expectations.shard#L673-L722):

```shard
library Expect {
    fun expect(() -> void action) -> ActionExpectation { ... }
    fun expect(bool actual) -> BoolExpectation { ... }
    fun expect(string actual) -> StringExpectation { ... }
    fun expect<K, V>(Map<K, V> actual) -> MapExpectation<K, V> { ... }
    fun expect<V>(List<V> actual) -> ListExpectation<V> { ... }
    fun expect<V, T : Collection<V>>(T actual) -> CollectionExpectation<V, T> { ... }
    fun expect<V, T : Iterable<V>>(T actual) -> IterableExpectation<V, T> { ... }
    fun expect<T : Sized>(T actual) -> SizedExpectation<T> { ... }
    fun expect<T>(T? actual) -> NullableExpectation<T> { ... }
    fun expect<T>(T actual) -> GeneralExpectation<T> { ... }   // catch-all строго внизу!
}
```

Правило для перегрузок: **всегда располагайте сигнатуры от самой узкой и специфичной сверху к самой общей внизу**.

---

> [← Глава 2](2_Types_Nullability_And_Mutability.md) · [Оглавление](README.md) · [Глава 4: `data`, `interface`, `Impl:Interface` и `library` →](4_Data_Interfaces_And_Libraries.md)
