# LANG_REQUIRMENTS.md — Требования к языку Shard из синтетических проектов

Этот файл ведётся координатором при разработке проектов в `synthetic_examples/`.
Если субагент упирается в ограничение языка, компилятора или STL, которое **невозможно обойти без костылей**, проект замораживается и удаляется из `synthetic_examples/`, а недостающая возможность фиксируется здесь.

---

## Замороженные / удалённые проекты

| Проект | Статус | Причина заморозки | Связанное требование |
| --- | --- | --- | --- |
| `kv-cache` | **FROZEN (удалён)** | Декоратор `Metered<K, V>:Cache<K, V>` с `by next` падает на генерации C# (`CS0305`), а вложенный `V?` для `Cache<string, string?>` схлопывает `(string?)?` в `string?`, не позволяя отличить `Some(null)` от промаха `None` без костыльной обёртки. | `LR-001`, `LR-002` |

---

## Зафиксированные требования к языку и STL

### `LR-001` — Делегирование `by` в обобщённых реализациях `Impl<...>:Interface<...>`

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

### `LR-002` — Различимая вложенная опциональность `(T?)?` / `Option<T>` на конкретных вызовах дженериков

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
- **Требуемый дизайн:** либо отслеживать глубину вложенной опциональности (`NullableDepth` / `OptionType`) в `ShardType`, не вызывая `__UnwrapOptionIdentity` поверх уже nullable `T?` и снимая `?:` только один внешний слой, либо ввести явный STL-тип `Option<T>` (`Some(T)` / `None`) для generic-контейнеров.
