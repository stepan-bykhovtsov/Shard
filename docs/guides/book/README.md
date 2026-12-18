# Язык программирования Shard: Полный учебник и идиоматика (`shard-v0.2`)

> [Все пособия](../README.md) · [Паспорт `shard-v0.2`](../checkpoint-v0.2.md) · [Введение](../intro/README.md) · [Шпаргалка](../cheatsheet/README.md) · [Сквозной проект `OrderEngine`](../../../examples/order-engine/main.shard)

Этот учебник — фундаментальное руководство по языку **Shard** на чекпоинте **[`shard-v0.2`](../checkpoint-v0.2.md)**. Его цель — не просто перечислить грамматику, а научить **думать на Shard**: понимать мотивы дизайна языка, обходить тонкие углы семантики и проектировать чистые модульные системы.

---

## Как устроена каждая глава

Чтобы книга одинаково хорошо работала и для быстрого освоения, и для глубокого инженерного чтения, каждая глава построена по **двухуровневой схеме**:
- **Часть А. Быстрый старт и базовые механики** — синтаксис, семантика, рабочие примеры.
- **Часть Б. Нюансы, идиоматика и архитектура** — врезки **«Почему так устроено»**, разборы **«Идиоматично vs Антипаттерн»**, блок **«Под капотом и тонкие углы»** и привязка к живому сквозному проекту **`OrderEngine`**.
- **Практика и самопроверка** — 2–3 задачи на понимание нюансов с разбором решений под спойлером.

---

## Содержание учебника

### Часть 1. Основы и модель выполнения (`01_Foundations/`)
1. [Глава 1.1. Философия Shard, устройство проекта и первый запуск](01_Foundations/1_Philosophy_And_First_Run.md)
2. [Глава 1.2. Значения, переменные (`val`/`var`) и базовые типы](01_Foundations/2_Values_Variables_And_Types.md)
3. [Глава 1.3. Выражения и управление потоком (`if`, `while`, `for`)](01_Foundations/3_Control_Flow_And_Expressions.md)
4. [Глава 1.4. Функции, локальные функции и `first-match` перегрузки](01_Foundations/4_Functions_And_Local_Functions.md)

### Часть 2. Null-безопасность, мутабельность и ошибки (`02_Nullability_Mutability_And_Errors/`)
5. [Глава 2.1. Null-безопасность, flow-narrowing и гигиена `!`](02_Nullability_Mutability_And_Errors/1_Null_Safety_And_Smart_Casts.md)
6. [Глава 2.2. Двумерная мутабельность: `val`/`var` × `mut`](02_Nullability_Mutability_And_Errors/2_Two_Dimensional_Mutability.md)
7. [Глава 2.3. Триада сбоев: `T?`, `T or E` и `panic`](02_Nullability_Mutability_And_Errors/3_Triad_Of_Failures.md)
8. [Глава 2.4. Мастерство оператора `or` и послойная обработка ошибок](02_Nullability_Mutability_And_Errors/4_Mastering_Or_And_Layered_Errors.md)

### Часть 3. Модели, интерфейсы и библиотеки (`03_Data_Interfaces_And_Libraries/`)
9. [Глава 3.1. Типы данных (`data`) и моделирование без методов](03_Data_Interfaces_And_Libraries/1_Data_Types_And_Modeling.md)
10. [Глава 3.2. Контракты `interface` и именованные реализации `Impl:Interface`](03_Data_Interfaces_And_Libraries/2_Interfaces_And_Implementations.md)
11. [Глава 3.3. Делегирование `by`, декораторы и анонимные реализации](03_Data_Interfaces_And_Libraries/3_Delegation_And_Anonymous_Implementations.md)
12. [Глава 3.4. `library`, `library interface`, `select` и выбор архитектуры](03_Data_Interfaces_And_Libraries/4_Libraries_And_Static_Strategies.md)

### Часть 4. Система capabilities и compile-time DI (`04_Capabilities_And_CompileTime_DI/`)
13. [Глава 4.1. Ментальная модель capabilities: `use`, `revoke`, `with`, `uses`](04_Capabilities_And_CompileTime_DI/1_Capabilities_Mental_Model.md)
14. [Глава 4.2. Бизнес-сервисы как compile-time DI-контейнер](04_Capabilities_And_CompileTime_DI/2_Business_Services_And_DI_Architecture.md)
15. [Глава 4.3. Ambient-политики (`Eq`, `Hash`, `Ord`, `Display`) и критерий `with Eq<...>`](04_Capabilities_And_CompileTime_DI/3_Ambient_Policies_And_Equality.md)
16. [Глава 4.4. Внутренняя мутабельность `inner` и закон малого радиуса зависимости](04_Capabilities_And_CompileTime_DI/4_Inner_Mutability_And_Blast_Radius.md)

### Часть 5. Дженерики, коллекции, строки и модули (`05_Generics_Collections_And_Modules/`)
17. [Глава 5.1. Дженерики, ограничения и `ShardOption<T>` для `T?`](05_Generics_Collections_And_Modules/1_Generics_Constraints_And_Option_Nuances.md)
18. [Глава 5.2. Коллекции STL, протокол индексации `[]` и собственные итераторы](05_Generics_Collections_And_Modules/2_Collections_Indexing_And_Iterators.md)
19. [Глава 5.3. Лямбды, строки (`List`-подход) и рефлексия вызовов `Compiler`](05_Generics_Collections_And_Modules/3_Lambdas_Strings_And_Call_Reflection.md)
20. [Глава 5.4. Пространства имён, `import` и `#`-квалификация](05_Generics_Collections_And_Modules/4_Namespaces_Modules_And_Imports.md)

### Часть 6. Встроенное тестирование и сквозной проект (`06_Testing_And_Capstone/`)
21. [Глава 6.1. Конструкция `test`, `*.tests.shard` и `immut`-граница изоляции](06_Testing_And_Capstone/1_Builtin_Testing_And_Immut_Isolation.md)
22. [Глава 6.2. Выразительные проверки `Expect` и spy-моки без фреймворков](06_Testing_And_Capstone/2_Expectations_And_Zero_Framework_Mocking.md)
23. [Глава 6.3. Сквозной разбор проекта `OrderEngine` и кодекс идиом `shard-v0.2`](06_Testing_And_Capstone/3_Capstone_OrderEngine_Walkthrough.md)

---

## Сквозной проект: `OrderEngine`

Все архитектурные приёмы учебника собраны в живом многомодульном проекте в [`examples/order-engine/`](../../../examples/order-engine/main.shard):
- [`domain/`](../../../examples/order-engine/domain/models.shard) — `data`-модели, послойные `error`-типы, `library MoneyFmt`, `library interface DiscountRule` и политики `Ord`/`Eq`.
- [`services/`](../../../examples/order-engine/services/interfaces.shard) — интерфейсы бизнес-сервисов, реализации и декоратор [`Audited:PaymentGateway`](../../../examples/order-engine/services/decorators.shard).
- [`engine/`](../../../examples/order-engine/engine/processor.shard) — парсер входных строк, процессор заказов с compile-time DI и форматирование отчёта.
- [`main.shard`](../../../examples/order-engine/main.shard) — composition root, запускаемый через `Shard.Cli`.
