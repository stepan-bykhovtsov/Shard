# Глава 4.1. Ментальная модель capabilities: `use`, `revoke`, `with`, `uses`

> [← Глава 3.4: Библиотеки и статические стратегии](../03_Data_Interfaces_And_Libraries/4_Libraries_And_Static_Strategies.md) · [Оглавление книги](../README.md) · [Следующая глава: Бизнес-сервисы как compile-time DI-контейнер →](2_Business_Services_And_DI_Architecture.md)

---

## Часть А. Быстрый старт и базовые механики

### Что такое capability-контейнер
В **Shard** нет глобальных переменных и глобальных точек доступа вроде `Console.WriteLine(...)` или `DateTime.Now`. Внешние эффекты и зависимости передаются через **контейнер capabilities** — статически проверяемый контекст текущего лексического блока `{ ... }`.

Входная точка `main(System sys)` получает системные ресурсы через объект `sys`:

```shard
import stl/system

fun greet(string name) with ConsoleOutput, Clock {
    val ts = Clock.now()
    ConsoleOutput.writeLine("[{ts}] Hello, {name}!")
}

fun main(System sys) {
    use sys.console
    use sys.clock
    greet("Shard")
}
```

Здесь работают две стороны одного контракта:
1. **`with ...`** на функции `greet` объявляет: *«чтобы меня вызвать, в активном контексте должны присутствовать `ConsoleOutput` и `Clock`»*.
2. **`use ...`** в `main` кладёт конкретные реализации в контейнер текущего блока, делая их доступными для всех вызовов ниже.

### Стандартные системные capabilities
Системные эффекты описаны в [`standard-capabilities.md`](../../../language/standard-capabilities.md) и не возникают автоматически — их нужно явно получить и зарегистрировать через `use`:

| Capability | Файл STL | Назначение |
|---|---|---|
| `System` | [`system.shard`](../../../../Shard.Cli/stl/system/system.shard) | Корень системных ресурсов (`Console console`, `Clock clock`) |
| `ConsoleInput` | [`console.shard`](../../../../Shard.Cli/stl/system/console.shard) | Чтение ввода (`fun readLine() -> string`) |
| `ConsoleOutput` | [`console.shard`](../../../../Shard.Cli/stl/system/console.shard) | Запись вывода (`fun writeLine(string str) -> void`) |
| `Console` | [`console.shard`](../../../../Shard.Cli/stl/system/console.shard) | Композитный интерфейс: `ConsoleInput, ConsoleOutput` |
| `Clock` | [`clock.shard`](../../../../Shard.Cli/stl/system/clock.shard) | Источник времени (`fun now() -> int`) |
| `Random` | [`random.shard`](../../../../Shard.Cli/stl/util/random.shard) | ГПСЧ (`mut fun nextIntBetween(int from, int to) -> int`) |
| `TestRunner` | [`test_runner.shard`](../../../../Shard.Cli/stl/testing/test_runner.shard) | Исполнитель проверок (предоставляется как `mut TestRunner` внутри `test`) |

### Четыре ключевых слова: `with`, `uses`, `use`, `revoke`

1. **`with [mut] Cap [alias]`** — требование на функции или методе (в момент **вызова**). Необязательный псевдоним полезен для коротких имён или при нескольких однотипных обращениях:
   ```shard
   fun logStep(string label) with ConsoleOutput out, Clock clk {
       out.writeLine("{clk.now()}: {label}")
   }
   ```
2. **`uses [mut] Cap [alias]`** — требование на реализации `Impl:Interface` (в момент **создания** экземпляра):
   ```shard
   Clocked:Random uses Clock {
       by Seeded:Random(Clock.now())
   }
   ```
   Когда вызывается `Clocked:Random()`, компилятор автоматически берёт `Clock` из текущего контекста конструктора.
3. **`use expr` и `use Interface { ... }`** — регистрация или временная подмена реализации в текущем лексическом блоке:
   ```shard
   use sys.clock
   use Seeded:Random(42)

   use Clock {
       fun now() -> int = 1700000000
   }
   ```
4. **`revoke Cap`** — явный отзыв capability в текущем лексическом блоке:
   ```shard
   fun runIsolated() with ConsoleOutput {
       ConsoleOutput.writeLine("before")
       {
           revoke ConsoleOutput
           // здесь ConsoleOutput недоступен: вызов функции с `with ConsoleOutput` не скомпилируется
       }
       ConsoleOutput.writeLine("after")    // снова доступен!
   }
   ```

### Мутабельность в контейнере: `use` и `mut`
Каждая запись в контейнере помнит, является ли переданный экземпляр мутабельным (`mut Cap`) или только для чтения (`Cap`):
- Свежесозданный экземпляр (`use Seeded:Random(42)` или `use Interface { ... }`) и `mut val`-переменная (`mut val rng = Seeded:Random(42); use rng`) регистрируются как **`mut`**. Они удовлетворяют и `with mut Random`, и read-only `with Random`.
- Немутабельная переменная (`val rng = ...; use rng`) регистрируется как **read-only**. Она подойдёт для `with Random`, но вызов функции с `with mut Random` не скомпилируется.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: compile-time контекст вместо глобалов и runtime-DI
> [!IMPORTANT]
> В традиционных языках есть два полюса: либо глобальные синглтоны (неявные зависимости, сложность изоляции в тестах), либо передача десятка сервисов параметрами вручную через все слои программы. **Capabilities в Shard** занимают золотую середину:
> - зависимости **прозрачны в сигнатуре** (`with ...` / `uses ...`),
> - проброс через промежуточные вызовы автоматизирован компилятором (если функция сама требует `with Cap`, она передаёт его дальше),
> - вся проверка выполняется **до запуска** программы.

### Под капотом и тонкие углы

1. **Строгий лексический скоуп и откат на выходе из `{ ... }`.**
   Любой `use` и `revoke` действует только до закрывающей фигурной скобки блока (`{ ... }`, ветки `if`, тела цикла `for`/`while`, тела функции или `test`). Под капотом компилятор делает `Fork()` контейнера при входе во вложенный блок, поэтому выход из блока гарантированно восстанавливает прежнее состояние — никаких «утекших» подмен после исключений или раннего `return`.

2. **Лексический захват локальными функциями и лямбдами.**
   Локальная функция и лямбда захватывают активные capabilities **в месте объявления**, а не в месте вызова:
   ```shard
   use Clock { fun now() -> int = 100 }
   val readAtDeclare = { -> Clock.now() }

   {
       use Clock { fun now() -> int = 999 }
       val x = readAtDeclare()    // 100, а не 999!
   }
   ```

3. **Композитные интерфейсы: правила `use` и `revoke`.**
   Интерфейс `Console` наследует `ConsoleInput, ConsoleOutput`. Когда вы пишете `use sys.console`, в контейнер регистрируется композит `Console`, который одновременно закрывает запросы `with Console`, `with ConsoleInput` и `with ConsoleOutput`.
   Отсюда следуют два жёстких ограничения:
   - **Нельзя отозвать часть композита:** `revoke ConsoleOutput` при активном `Console` — ошибка компиляции. Нужно отзывать композит целиком: `revoke Console`.
   - **Нельзя перезаписать часть композита без отзыва:** `use ConsoleOutput { ... }` поверх активного `Console` тоже запрещён. Правильный приём для подмены только вывода:
     ```shard
     {
         revoke Console
         use ConsoleOutput {
             fun writeLine(string str) { /* заглушка */ }
         }
         // ...
     }
     ```

4. **Перезапись в том же блоке vs во вложенном блоке.**
   Если в одном и том же блоке сделать `use Clock A` и тут же `use Clock B`, ни разу не прочитав `Clock` между ними, компилятор выдаст предупреждение о перезаписи неиспользованной capability. Подмена во вложенном блоке `{ use Clock B ... }` предупреждения не вызывает — это штатный способ локального скоупинга.

5. **Три разных `use` / `select`, которые не стоит путать:**
   - `use expr` внутри блока — регистрирует **экземпляр `Interface` / `Impl:Interface`** в контейнер (спускается в вызываемые функции с `with`).
   - `use Library` в начале файла (например `use Expect` в тестах) — импортирует статические функции **библиотеки** в локальную область видимости файла; к контейнеру это отношения не имеет.
   - `select Lib:LibInterface` внутри блока — выбирает реализацию **`library interface`** только для прямых вызовов вида `LibInterface::fn()` в текущем лексическом блоке (не передаётся вниз по стеку вызовов!).

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Открывать системные ресурсы в `main`: `use sys.console`, `use sys.clock`, `use Clocked:Random()` | Тащить `System sys` параметром в каждую прикладную функцию ради одного `sys.clock.now()` |
| Изолировать подмену в фигурных скобках `{ use ... }` или в конкретном `test` | Перезаписывать capability прямо в корневом блоке, оставляя предыдущую неиспользованной |
| Для точечной подмены `ConsoleOutput` писать `revoke Console`, затем `use ConsoleOutput { ... }` | Пытаться сделать `revoke ConsoleOutput` или `use ConsoleOutput { ... }` поверх активного `Console` |

### В проекте `OrderEngine`
Откройте [`main.shard`](../../../../examples/order-engine/main.shard#L8-L21) и [`services/implementations.shard`](../../../../examples/order-engine/services/implementations.shard#L29-L43):
- В `main(System sys)` композит `sys.console` разворачивается через `use sys.console`, а `sys.clock` через `use sys.clock`.
- Сразу после этого `use Clocked:Random()` автоматически подхватывает только что зарегистрированный `Clock` из контейнера (так как `Clocked:Random uses Clock`).
- Конструктор `Sandbox:PaymentGateway(100000)` в строке 21 аналогично получает `Clock` и `mut Random` через `uses Clock, mut Random`, не принимая их лишними позиционными аргументами.

---

## Практика и самопроверка

1. **Точность лексического скоупа.** Что выведет эта программа и скомпилируется ли последняя строка?
   ```shard
   fun ping() with ConsoleOutput {
       ConsoleOutput.writeLine("ping")
   }

   fun main(System sys) {
       use sys.console
       {
           revoke Console
           use ConsoleOutput {
               fun writeLine(string s) { }
           }
           ping()
       }
       ping()
       val line = ConsoleInput.readLine()
   }
   ```
2. **Локальная функция vs `with`.** Почему локальная функция `fun log()` без `with ConsoleOutput` внутри `fun main(System sys)` работает, если `use sys.console` написан до неё, а вынесенная на верхний уровень `fun log()` без `with ConsoleOutput` не скомпилируется?
3. **Заказная подмена `Clock`.** Напишите фрагмент кода, где функция `runBatch()` вызывается сначала с реальным `Clock`, затем внутри блока с замороженным временем `1700000000`, а после блока — снова с реальным временем.

<details>
<summary>Показать решение и разбор</summary>

1. Программа **скомпилируется и выведет `ping` один раз** (из второго вызова `ping()`).
   - Внутри вложенного блока `revoke Console` убирает композит целиком, а `use ConsoleOutput { ... }` ставит пустую заглушку, поэтому первый `ping()` молчит.
   - На выходе из `{ ... }` срабатывает откат: восстанавливается исходный `Console` из `sys.console`. Второй `ping()` печатает `"ping"`, а `ConsoleInput.readLine()` снова доступен и компилируется.
2. Локальная функция **захватывает лексический контекст** (включая активные capabilities) окружающего блока. Функция верхнего уровня такого контекста не имеет — она обязана явно запросить зависимость через `with ConsoleOutput`.
3. ```shard
   fun runBatch() with Clock, ConsoleOutput {
       ConsoleOutput.writeLine("ts={Clock.now()}")
   }

   fun main(System sys) {
       use sys.console
       use sys.clock
       runBatch()
       {
           use Clock {
               fun now() -> int = 1700000000
           }
           runBatch()
       }
       runBatch()
   }
   ```

</details>

> [← Глава 3.4: Библиотеки и статические стратегии](../03_Data_Interfaces_And_Libraries/4_Libraries_And_Static_Strategies.md) · [Оглавление книги](../README.md) · [Следующая глава: Бизнес-сервисы как compile-time DI-контейнер →](2_Business_Services_And_DI_Architecture.md)
