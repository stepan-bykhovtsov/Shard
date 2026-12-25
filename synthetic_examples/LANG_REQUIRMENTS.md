# LANG_REQUIRMENTS.md — Требования к языку Shard из синтетических проектов

Этот файл ведётся координатором при разработке проектов в `synthetic_examples/`.
Если субагент упирается в ограничение языка, компилятора или STD, которое **невозможно обойти без костылей**, проект замораживается и удаляется из `synthetic_examples/`, а недостающая возможность фиксируется здесь.

---

## Замороженные / удалённые проекты

| Проект | Статус | Причина заморозки | Связанное требование |
| --- | --- | --- | --- |
| `kv-cache` | **UNFROZEN (воскрешён в Волне 2)** | Ранее заморожен из-за `CS0305` в `Metered<K, V>:Cache<K, V>` с `by next` и схлопывания `(string?)?` в `string?`. Оба ограничения исправлены в коммите `d3ce74a`. | `LR-001` *(resolved)*, `LR-002` *(resolved)* |
| `rate-limiter` | **UNFROZEN (реализовано в Стадии 1, Волна A)** | Ранее заморожен из-за отсутствия `std/math` и конвертаций `double -> int`. Исправлено: `std/math/math.shard` и числовые типы/конвертации `§7`. | `LR-003` *(resolved)* |
| `state-machine` | **UNFROZEN (реализовано в Стадии 1, Волна A)** | Ранее заморожен из-за плоского whitelist в `ParsingHelpers.TryFindClosingGenericBracket`. Исправлено рекурсивным пропуском `TypeArg`/`TypeRef`. | `LR-004` *(resolved)* |

---

## Зафиксированные требования к языку и STD

### `LR-001` — Делегирование `by` в обобщённых реализациях `Impl<...>:Interface<...>` *(RESOLVED — commit `d3ce74a`)*

- **Источник:** `synthetic_examples/kv-cache` (заморожен и удалён).
- **Проблема в компиляторе:** в `Shard.Compiler/CodeGen/Statements/CSharpImplementationEmitter.cs` (`EmitDelegateAllField`, а также `EmitDelegatedMethods` / `EmitDelegatedInterfaceMethods` / `EmitDelegatedProxyMethod`) передаётся голое имя `string interfaceName` без аргументов типа `TypeRef`. В результате для `Metered<K, V>:Cache<K, V>(mut Cache<K, V> next) { by next ... }` генерируется невалидный C#:
  ```csharp
  private readonly ns_cache___Cache __delegate; // CS0305: requires 2 type arguments
  ```
  Кроме того, сигнатуры делегируемых методов не подставляют аргументы типа интерфейса для специализированных реализаций вида `StringCache:Cache<string, string>`.
- **Минимальный repro:**
  ```shard
  interface Cache<K, V> {
      mut fun get(K key) -> V?
      fun peek(K key) -> V?
  }

  Metered<K, V>:Cache<K, V>(mut Cache<K, V> next) {
      by next
      mut fun get(K key) -> V? = next.get(key)
  }
  ```
- **Почему без фичи возникают костыли:** приходится вручную переписывать все прокси-методы (`size`, `isEmpty`, `peek`, `invalidate`, `purgeExpired`, `clear`), теряя смысл `by`-делегирования.
- **Требуемый дизайн:** передавать полный `TypeRef` интерфейса и карту подстановки типовых параметров в `EmitDelegateAllField` и `EmitDelegatedMethods` / `EmitDelegatedProxyMethod`, корректно генерируя `ns_...___Interface<K, V>` и подставляя типы параметров/возвратов (включая `OptionBridge` при специализации `T?`).

---

### `LR-002` — Различимая вложенная опциональность `(T?)?` / `Option<T>` на конкретных вызовах дженериков *(RESOLVED — commit `d3ce74a`)*

- **Источник:** `synthetic_examples/kv-cache` (заморожен и удалён).
- **Проблема в компиляторе:**
  1. `Shard.Compiler/Semantics/Types/GenericTypeSubstitution.cs` (`ApplyModifiers`) хранит плоский флаг `bool IsNullable`, поэтому подстановка `V = string?` в `V?` схлопывает `(string?)?` в `string?`.
  2. На конкретных вызовах (`cache.get("k")` / `cache.peek("k")` для `Cache<string, string?>`) кодогенерация вставляет `__ShardRuntime.__UnwrapOptionIdentity(...)`, стирая различие между `Some(null)` (ключ есть, значение `null`) и `None` (ключа нет / TTL истёк).
  3. Оператор `?:` на `peeked` выводит тип `string` вместо `string?`.
- **Минимальный repro:**
  ```shard
  val peeked = cache.peek("present-null") // cache: mut Cache<string, string?>
  expect(peeked).toNotBeNull()
  val unwrappedPeek = peeked ?: panic("expected Some(null)")
  expect(unwrappedPeek).toBeNull() // ошибка: StringExpectation does not have method 'toBeNull'
  ```
- **Почему без фичи возникают костыли:** для контейнеров и кэшей с nullable-значениями (`Cache<string, string?>`, `Map<string, string?>`) невозможно отличить `Some(null)` от `None` в вызывающем коде без создания искусственных обёрток `data Box<V> { V value }`.
- **Требуемый дизайн:** либо отслеживать глубину вложенной опциональности (`NullableDepth` / `OptionType`) в `ShardType`, не вызывая `__UnwrapOptionIdentity` поверх уже nullable `T?` и снимая `?:` только один внешний слой, либо ввести явный STD-тип `Option<T>` (`Some(T)` / `None`) для generic-контейнеров.

---

### `LR-003` — Числовые конвертации (`double -> int`, `int -> double`) и `std/math` (`floor`, `ceil`, `round`, `trunc`, `min`, `max`, `abs`) *(RESOLVED — Стадия 1, Волна A)*

- **Источник:** `synthetic_examples/rate-limiter` (заморожен и удалён в Волне 2).
- **Проблема в компиляторе / STD:**
  1. В `Shard.Cli/std/` отсутствует библиотека `std/math` (`floor`, `ceil`, `round`, `trunc`, `min`, `max`, `abs`).
  2. В `Shard.Compiler/Semantics/Types/TypeCompatibility.cs` (`IsNamedAssignable`) `int` и `double` строго несовместимы, а `as` (`OperatorAndCastAnalyzer.CanCastUp`) разрешён только для апкастов интерфейсов/реализаций. В итоге при наличии арифметического промоушена `(int, double) -> double` нет ни одного легального способа конвертировать `double` обратно в `int` (кроме O(n)-циклов или парсинга `String::fromDouble`).
- **Минимальный repro:**
  ```shard
  fun testNumericGaps(int capacity, double refillPerSecond, int elapsed) -> int {
      val double capAsDouble = capacity         // Error: Cannot assign 'int' to 'double'
      val double tokens = capacity * 1.0 + elapsed * refillPerSecond
      val int flooredByAssign = tokens          // Error: Cannot assign 'double' to 'int'
      val int flooredByCast = tokens as int     // Error: Cannot cast 'double' to 'int' with 'as'
      return flooredByCast
  }
  ```
- **Почему без фичи возникают костыли:** для алгоритмов с дробными скоростями/округлением (`TokenBucket` с `double refillPerSecond` и целочисленными `remaining`/`retryAfterSeconds`, финансовые расчёты с центами) приходится либо писать O(value)-циклы `while (n + 1 <= x) n++`, либо парсить `String::fromDouble(x)` (ломается на `1E-05`/`1E+12`).
- **Требуемый дизайн:** добавить компиляторный интринсик `Shard.Cli/std/math/math.shard` (`library Math`: `floor`, `ceil`, `round`, `trunc`, `min`, `max`, `abs`, а также явные `floorToInt`/`ceilToInt`/`roundToInt`/`truncToInt` с проверкой `NaN`/`Infinity`/overflow или `int?`, и `Double::fromInt(int) -> double`), сохраняя `as` исключительно для апкастов интерфейсов/реализаций.

---

### `LR-004` — Функциональные типы `(T) -> R` внутри обобщённых аргументов `<...>` в lookahead парсера *(RESOLVED — Стадия 1, Волна A)*

- **Источник:** `synthetic_examples/state-machine` (заморожен и удалён в Волне 2).
- **Проблема в компиляторе:** `Shard.Compiler/Parsing/ParsingHelpers.cs` (`TryStepGenericDepth` / `TryFindClosingGenericBracket`) не пропускает токены функциональных типов (`LParen`, `RParen`, `Arrow`) внутри `<...>`. Из-за этого `LooksLikeGenericArgs` в `ExpressionParser.cs`, `IsDelegateMemberStart` в `DeclarationParser.cs`, `ParseUseTarget` в `StatementParser.cs` и `TrySkipPrimaryTypeRef` возвращают `false` и `<` парсится как оператор сравнения.
- **Минимальный repro:**
  ```shard
  import std/collections

  data TransitionContext { string actor }

  Map:GuardRegistry {
      mut val Map<string, (TransitionContext) -> bool> _guards = Map::empty<string, (TransitionContext) -> bool>()
  }
  ```
  Ошибка: `Expected end of statement (new line, ';' or '}') at ... (got Comma ',')`.
- **Почему без фичи возникают костыли:** нельзя хранить first-class функции/предикаты в `Map<string, (Ctx) -> bool>` или `List<(T) -> void>` (нет `typealias` и нет обратного вывода типовых аргументов `Map::empty()`), приходится плодить искусственные однометодные интерфейсы-обёртки вместо лямбд.
- **Требуемый дизайн:** заменить плоский whitelist токенов в `ParsingHelpers.TryFindClosingGenericBracket` на рекурсивный пропуск типовых аргументов через `TrySkipTypeRef` (который уже поддерживает `(T, U) -> R` и `((T) -> R)?`), не путая обычные сравнения `a < (b - c)` с дженериками; добавить тесты для `Map::empty<string, (T) -> bool>()`, `List::empty<(T) -> void>()`, `((T) -> bool)?` и `use I<(T) -> R> { ... }`.
