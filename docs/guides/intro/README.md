# Введение в Shard для разработчиков C#, Java и Kotlin (`shard-v0.2`)

> [Все пособия](../README.md) · [Паспорт `shard-v0.2`](../checkpoint-v0.2.md) · [Шпаргалка](../cheatsheet/README.md) · [Полный учебник](../book/README.md)

Это пособие рассчитано на разработчиков с опытом в **C#, Java или Kotlin**. Мы не объясняем, что такое цикл или переменная: вместо этого за семь коротких глав переводим вашу интуицию из мира классов, исключений и runtime-DI на ментальную модель **Shard** (`shard-v0.2`).

---

## Оглавление

1. [Глава 1. Зачем ещё один язык: мир без классов, синглтонов и скрытых исключений](1_Introduction.md)
2. [Глава 2. Типы, null-безопасность и двумерная мутабельность](2_Types_Nullability_And_Mutability.md)
3. [Глава 3. Функции, лямбды, перегрузки и вывод типов](3_Functions_Lambdas_And_Overloads.md)
4. [Глава 4. `data`, `interface`, `Impl:Interface` и `library` вместо `class`](4_Data_Interfaces_And_Libraries.md)
5. [Глава 5. Capabilities как compile-time DI, `inner` и политики значений](5_Capabilities_And_CompileTime_DI.md)
6. [Глава 6. Триада ошибок (`T?`, `T or E`, `panic`), коллекции и строки](6_Errors_Collections_And_Strings.md)
7. [Глава 7. Встроенный `test`, шпионы без фреймворков и чеклист смены мышления](7_Testing_And_Idiomatic_Mindset.md)

---

## Быстрая карта перехода с C# / Java / Kotlin

| Привычка из C# / Java / Kotlin | Как это устроено в Shard (`shard-v0.2`) | Почему так |
|---|---|---|
| `class User` с полями и методами | `data User` (открытые поля без методов) + `interface` + `Impl:Interface` | Полное разделение данных, контракта и реализации |
| `extends BaseClass` / `virtual` / `override` | Композиция интерфейсов и делегирование `by target` | Наследование реализации запрещено; декораторы пишутся в 2 строки |
| `readonly` / `final` / `val` | Два независимых измерения: `val`/`var` (переменная) × `mut` (состояние объекта) | Можно отдельно защитить и ссылку, и объект внутри `List<mut User>` vs `mut List<User>` |
| `T?` в C# с ловушкой `default(T)` | В дженериках `T?` всегда `ShardOption<T>` (`Some(null)` ≠ `None`) | Обобщённая `Map<K, V?>` безопасно отличает «ключа нет» от «ключ есть, значение `null`» |
| `try / catch` / checked exceptions | `T?` (нет результата), `T or E` + `or` (причина), `panic` (баг) | Ошибки видны в типе возврата и обрабатываются прямо в точке вызова |
| Spring / `IServiceCollection` / Koin | Capabilities: `use`, `revoke`, `with`, `uses` | Компилятор проверяет граф зависимостей на этапе компиляции без рефлексии |
| `IEquatable<T>` / `IComparable<T>` на классе | Внешние политики `Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>` в контексте | Свой тип можно сравнивать и печатать по-разному в разных блоках `{ use ... }` |
| `namespace Foo.Bar;` + `using` | Физическая папка = `namespace`; видимость внутри папки без `import`; алиас `#` | Архитектура модулей совпадает с деревом каталогов |
| xUnit / JUnit + Moq / Mockito | Встроенный `test "name" { ... }`, `immut`-граница, `Expect`, `Iface { inner ... }` | Изоляция фикстур и spy-моки без сторонних библиотек |
