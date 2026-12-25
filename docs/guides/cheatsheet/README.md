# Настольная шпаргалка по Shard (`shard-v0.2`)

> [Все пособия](../README.md) · [Паспорт `shard-v0.2`](../checkpoint-v0.2.md) · [Введение](../intro/README.md) · [Полный учебник](../book/README.md)

Быстрый справочник синтаксиса, стандартной библиотеки и канонических идиом языка **Shard** на чекпоинте **`shard-v0.2`**. Минимум теории — только готовые конструкции, таблицы и рабочие сниппеты.

---

## Оглавление

1. [База, переменные, null-безопасность и управление потоком](1_Basics_Variables_And_ControlFlow.md)
2. [Функции, дженерики, перегрузки и лямбды](2_Functions_Generics_And_Lambdas.md)
3. [`data`, `interface`, `Impl:Interface`, `by`, `as` и `is`](3_Data_Interfaces_And_Implementations.md)
4. [Capabilities, `inner`, `library`, `select`, `namespace` и `import`](4_Capabilities_Libraries_And_Modules.md)
5. [Обработка ошибок: `error`, `T or E`, `or` и `panic`](5_Error_Handling.md)
6. [Стандартная библиотека (STD)](6_Standard_Library.md)
7. [Тестирование (`test`, `Expect`) и команды `Shard.Cli`](7_Testing_And_Cli.md)
8. [**Идиомы и антипаттерны `shard-v0.2`**](8_Idioms.md)

---

## Быстрый индекс по ключевым словам и операторам

| Конструкция | Раздел |
|---|---|
| `val`, `var`, `mut`, `int`, `double`, `string`, `bool`, `char`, `void` | [Глава 1](1_Basics_Variables_And_ControlFlow.md) |
| `T?`, `null`, `?:`, `!`, `is [not] null`, `if`, `while`, `for` (`..`, `in`, `;`) | [Глава 1](1_Basics_Variables_And_ControlFlow.md) |
| `fun`, `=`, `by`, `<T: Bound>`, `(A) -> R`, `{ x -> ... }` | [Глава 2](2_Functions_Generics_And_Lambdas.md) |
| `data`, `::{ ... }`, `interface`, `Impl:Iface`, `Iface { ... }`, `as`, `is` | [Глава 3](3_Data_Interfaces_And_Implementations.md) |
| `use`, `revoke`, `with`, `uses`, `inner`, `==`/`===`, `library`, `library interface`, `select`, `import`, `#` | [Глава 4](4_Capabilities_Libraries_And_Modules.md) |
| `error`, `T or E`, `or error`, `or Variant(...)`, `or null`, `or return`, `or panic`, `is Err.Var` | [Глава 5](5_Error_Handling.md) |
| `System`, `Console`, `Clock`, `Random`, `List`, `Set`, `Map`, `[]`, `String`, `Eq`/`Hash`/`Ord`/`Display`/`Compiler` | [Глава 6](6_Standard_Library.md) |
| `test`, `*.tests.shard`, `Expect`, `expect(...)`, `TestRunner`, `Shard.Cli` | [Глава 7](7_Testing_And_Cli.md) |
| Канонические паттерны, правила `with Eq`, `inner`, `library` vs `interface`, `List` vs `RawArray` | [Глава 8. Идиомы](8_Idioms.md) |
