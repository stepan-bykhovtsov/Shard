# Руководство по созданию синтетических проектов на Shard (`synthetic_examples/`)

Этот документ — единая инструкция для субагентов, создающих небольшие, идиоматичные, компилируемые и протестированные проекты на языке **Shard (`shard-v0.2`)** в каталоге `synthetic_examples/` для пополнения обучающего датасета (`source_kind = "synthetic"`, попадает строго в `train`).

---

## 1. Справочник по языку Shard (`shard-v0.2`)

Если нужна дополнительная глубина по конкретной теме, читай исходники учебника и STD:
- [docs/guides/cheatsheet/8_Idioms.md](../docs/guides/cheatsheet/8_Idioms.md)
- [docs/guides/book/](../docs/guides/book/README.md)
- [docs/language/standard-capabilities.md](../docs/language/standard-capabilities.md)
- Эталонный проект: [examples/order-engine/](../examples/order-engine/main.shard)
- STD: [Shard.Cli/std/](../Shard.Cli/std/)

### 1.1 Базовые типы, переменные и выражения
- Примитивы: `int` (32-bit), `double`, `bool` (`true`/`false`), `char` (`'a'`, `'\n'`, `'\t'`, `'\\'`, `'\''`), `string`, `void`.
- Строковая интерполяция: `"Order {id}: total={qty * price}"`; экранирование фигурной скобки: `\{`.
- Переменные:
  - `val` (по умолчанию; `int x = 1` == `val int x = 1`) — нельзя переприсвоить привязку;
  - `var` — можно переприсвоить (`=`, `+=`, `-=`, `*=`, `/=`, `%=`, `++`, `--`);
  - `mut` — право изменять состояние объекта (`mut val items = List::empty<int>()`).
  - **Запрещено ставить `mut` на примитивы** (`mut var int x` — ошибка компиляции; для счётчика пиши `var int x = 0`).
  - **В полях `Impl:Interface` с обобщённой фабрикой всегда указывай явный тип поля:**
    ```shard
    mut val Map<string, int> _stock = Map::empty<string, int>()
    mut val List<string> _items = List::empty<string>()
    ```
  - **Конструктор `DataType::{ ... }` возвращает `mut DataType`.** В литерале списка `data`-записей указывай явный тип списка, иначе выведется `mut List<mut DataType>`:
    ```shard
    mut val List<TaskSpec> tasks = [ TaskSpec::{ id = "t1", ... } ]
    ```
- `if` работает и как инструкция, и как выражение (`val x = if (cond) a else b`). Условие обязано иметь тип `bool` (не `bool?` и не `bool or E`).
- Циклы:
  - `while (cond) { ... }`
  - `for (i = 1..5) { ... }` — **включительно** (`<= 5`); `..` допустим только в заголовке `for`!
  - `for (item in iterable) { ... }` — работает на `Iterable<T>`, `mut Iterator<T>`, `RawArray<T>`, `string` (по `char`).
  - `for (var int i = 0; i < n; i++) { ... }` — для полуоткрытого `[0, n)`.

### 1.2 Функции, локальные функции, перегрузки и лямбды
- Синтаксис: `fun name<T : Bound>(Type param) with Cap1, mut Cap2 -> RetType { ... }` или expression body `= expr`. Для `void` можно опустить `-> void`.
- Локальные функции внутри `fun`/`test` захватывают локальные переменные, параметры и активные capabilities лексически (на них запрещены `mut fun` и `by`).
- **Перегрузки разрешаются `first-match` сверху вниз** — от самого узкого типа к общему (`mut T` → конкретный тип → `<T : Bound>` → `T?` → `T`).
- Лямбды: `{ a, b -> a + b }`, `{ int x -> x * 2 }`, `{ -> "ok" }`, `{ doWork() }` (`() -> void`). В 0-параметрической лямбде `() -> void` (например для `expect({ ... }).toPanic()`) при возвращающем значение последнем вызове пиши `val _ = expr` или `return`.

### 1.3 Null-безопасность (`T?`) и триада сбоев (`T?`, `T or E`, `panic`)
- `T` никогда не бывает `null`; nullable записывается как `T?` (`void?` запрещён).
- Раскрытие `T?`:
  - `x ?: fallback`
  - `val v = parseInt(s) ?: return MyError.BadInt(s)`
  - `val v = maybe ?: panic("Explain invariant violation")`
  - `if (x is not null) { ... }` / `if (x is null) return` (flow-narrowing работает **только на локальных идентификаторах**, НЕ на полях `obj.field` — сначала сделай `val f = obj.field`).
  - `T?` в обобщённых контейнерах (`List<int?>.getOrNull`, `Map<string, string?>.put/remove/getOrNull`, `Cache<string, string?>.peek`) сохраняет вложенную опциональность `(T?)?` (`ShardOption<T?>`): `Some(null)` отличается от `None` (`== null` / `is null` / `expect(x).toNotBeNull()` / `expect(x).toBeSome(null)`), а `?:` и `!` и `if (x is not null)` снимают ровно один внешний слой, возвращая `T?`.
  - Не используй немой `!` в боевом коде (только в тестах или сразу после `if (x == null)` там, где narrowing недоступен).
- Ошибки `error`:
  ```shard
  error ParseError {
      EmptyInput
      InvalidNumber(string raw)
  }
  ```
- Возврат ошибок: `-> T or E`, `-> void or E` (выход в конце тела / голый `return` = успех), `-> T? or E`.
- Оператор `or` (7 форм):
  - `val x = call() or error` (проброс того же `E`)
  - `val x = call() or OuterError.Wrapped(error)` (оборачивание + ранний return)
  - `val x = call() or fallbackValue`
  - `val x = call() or null` (запрещено для `void or E`)
  - `val x = call() or return error`
  - `val x = call() or panic("reason")` (оператор `!` на `T or E` **запрещён**!)
  - `val x = call() or { ...; continue / return / fallback }`
- **КРИТИЧЕСКИЙ НЮАНС `error` и `is`:** ключевое слово `error` внутри `or { ... }` **не поддерживает smart-cast напрямую**! Всегда копируй в локальную переменную:
  ```shard
  call() or {
      val err = error
      if (err is MyError.BadFormat) { ... err.raw ... }
      return
  }
  ```
  То же для вложенных полей ошибок: `val cause = err.cause; if (cause is InnerError.Variant) ...`.
- Выбор из триады:
  - `T?` — однозначное отсутствие (`getOrNull`, `parseInt`);
  - `T or E` — ожидаемая предметная ошибка с различимыми причинами;
  - `panic("...")` — баг программиста / нарушение внутреннего инварианта (не на пользовательском вводе!).

### 1.4 Моделирование: `data`, `interface`, `Impl:Interface`, `by`, `library`
- **`data Name { ... }`**:
  - Всегда в `PascalCase` (иначе Roslyn warning `CS8981`!).
  - Поля по умолчанию `val`; допускаются значения по умолчанию (`string currency = "USD"`, `string? note = null`).
  - Методы (`fun`) внутри `data` **запрещены**.
  - Создание: `Name::{ field1 = v1, field2 = v2 }`.
  - Автосинтез: `Eq<T>`, `Hash<T>`, `Display<T>`, `Encode<T>`, `Decode<T>` (но **НЕ** `Ord<T>`!).
- **`interface` и `Impl:Interface`**:
  - Разделяй read-only `fun` и мутирующий `mut fun`.
  - Короткие составные имена без повтора интерфейса: `InMemory:TaskStore` (НЕ `InMemoryTaskStore:TaskStore`).
  - `as` — только апкаст (`Impl as Interface`, `ChildIface as BaseIface`); даункаст и `is` на интерфейсах **запрещены**!
  - Делегирование `by`:
    - `by next` (вся реализация; если делегируются `mut fun`, параметр обязан быть `mut Interface next`),
    - `SubInterface by part`,
    - `fun method(...) -> R by target`.
  - Анонимные реализации: `Ord<Task> { fun compare(Task? a, Task? b) -> int { ... } }`, `use Clock { fun now() -> int = 100 }`.
- **`library` и `library interface`:**
  - `library Name` — чистые неизменяемые статические функции и фабрики (`Name::fn(...)`). **Нет `library<T>`** (параметризуй отдельные методы). Запрещены `var`, `mut`, `mut fun`, `inner`.
  - `library interface Strategy` + `library Fast:Strategy` + `select Fast:Strategy` — чистые stateless-стратегии, выбираемые **строго лексически в текущем блоке** (`select` **не спускается** вниз по стеку вызовов!). Если стратегию нужно передавать сверху вниз по стеку вызовов — используй обычный `interface` + `use`.
- **Этикет `inner`:** разрешён только в полях и `uses` реализаций (`inner var int calls = 0`, `inner mut val ...`, `inner uses mut ...`). По закону малого радиуса поражения используй `inner` в листовых тестовых spy-моках или наблюдаемо-чистых кэшах/адаптерах, но НЕ прячь бизнес-мутацию центрального сервиса за `inner`.

### 1.5 Capabilities (`use`, `revoke`, `with`, `uses`) и Ambient-политики
- Данные операции передаются параметрами функции; системные эффекты, бизнес-сервисы и политики — через `with` (в момент вызова) и `uses` (в момент создания `Impl:Interface`).
- `uses` — когда от зависимости зависит инвариант жизни объекта (`HashMap<K, V> uses Hash<K>, Eq<K>`, `Ttl:Cache<K, V> uses Hash<K>, Eq<K>, Clock`).
- `with` — для разовых операций и функций-сценариев (`Collection.contains(T) with Eq<T>`, `submitOrder(...) with mut Inventory, Clock`).
- Критерий `with Eq<...>`:
  1. Для `<T>` — всегда явно (`with Eq<T>` / `uses Eq<T>`).
  2. Для конкретного типа во внутренних инвариантах (`_size == 0`) — **НИКОГДА** не выноси `with Eq<int>`.
  3. Для конкретного типа как настраиваемой пользователем политики (например, эпсилон-допуск `with Eq<double>` или `with Eq<Money>`) — выноси!
- Операторы: `==`/`!=` используют `Eq<T>`; `===`/`!==` проверяют ссылочную идентичность без `Eq<T>` (запрещены на примитивах).
- Композитные capabilities (`Console : ConsoleInput, ConsoleOutput`): чтобы заменить `ConsoleOutput` поверх активного `Console`, сначала сделай `revoke Console`.

### 1.6 Стандартная библиотека (STD)
- `import std/system`: `System` (`sys.console`, `sys.clock`), `Console` (`ConsoleInput.readLine()`, `ConsoleOutput.writeLine(string)`), `Clock` (`now() -> int`).
- `import std/util`: `Random` (`mut fun nextIntBetween(int from, int to) -> int`), `Seeded:Random(int)`, `Clocked:Random uses Clock`.
- `import std/collections`:
  - `Iterator<T>`, `Iterable<T>`, `Sized`, `Collection<T>`, `Indexed<T, K>`, `Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>`.
  - `List<T>` (`List::empty<T>()`, `List::orderedEq<T>()`, `[1, 2, 3]`; `size`, `isEmpty`, `get`, `getOrNull`, `first`, `last`, `slice`, `contains`, `add`, `set`, `removeAt`, `clear`, `insertBefore`). **Нет `.sort()` — пиши внешнюю `fun sortList<T>(mut List<T>) with Ord<T>`!**
  - `Map<K, V>` (`Map::empty<K, V>()`, `Map::of<K, V>([MapEntry<K, V>::{ key = ..., value = ... }])`, `Map::eq<K, V>()`; `get`, `getOrNull`, `containsKey`, `containsValue`, `set`, `put`, `remove`, `clear`, `keys`, `values`, `m[k] = v`, `m[k] += 1`).
  - `Set<T>` (`Set::empty<T>()`, `Set::of([...])`, `Set::eq<T>()`; `add`, `remove`, `clear`, `contains`).
  - Не используй `RawArray<T>` в прикладном коде — только `List<T>`!
- `import std/string`:
  - `library String`: `empty`, `charRepeated`, `fromChar`, `fromChars`, `fromInt`, `fromDouble`, `fromBool`, `parseInt -> int?`, `parseDouble -> double?`, `parseBool -> bool?`, `join(sep, List<string>)`, `concat(List<string>)`, `isNullOrEmpty`, `isNullOrBlank`, `compare`, `equalsIgnoreCase`.
  - Методы `string`: `length()`, `isEmpty()`, `isBlank()`, `charAt(i)` / `s[i]`, `charAtOrNull(i) -> char?`, `toChars() -> mut List<char>`, `contains`, `startsWith`, `endsWith`, `indexOf -> int?`, `indexOfFrom -> int?`, `lastIndexOf -> int?`, `substringFrom`, `substring(start, len)`, `toLower`, `toUpper`, `trim`, `trimStart`, `trimEnd`, `padLeft`, `padRight`, `replace`, `remove`, `insert`, `split -> mut List<string>`, `splitChar(char) -> mut List<string>`, `splitLines -> mut List<string>`.
  - `StringBuilder` (`StringBuilder::empty()`, `StringBuilder::fromString(s)`, `append(string)`, `append(char)`, `compile() -> string`).
- `import std/reflection`: `Compiler` (`getMyArgumentName`, `getMyArgumentExpression`, `getTypeName<T>`), `Encode<T>`, `Decode<T>`, `Encoder`, `Decoder`, `DecodeError`.
- `import std/testing/expectations` + top-level `use Expect`:
  - `expect(x).toBe / toNotBe / toRef / toNotRef`
  - `bool`: `toBeTrue / toBeFalse`
  - `string`: `toHaveLength / toBeEmpty / toNotBeEmpty`
  - `T?`: `toBeNull / toNotBeNull / toBeSome(v) / toBe(opt) / toNotBe(opt)`
  - `Sized`: `toBeEmpty / toNotBeEmpty / toHaveSize(n)`
  - `Iterable` / `Collection`: `toContain / toNotContain / toContainAll / toContainExactlyUnordered`
  - `List<V>`: `toEqual(other) / toNotEqual(other)` (не требует `use List::orderedEq`)
  - `Map<K, V>`: `toContainKey / toNotContainKey / toContainValue / toContainEntry / toNotContainEntry / toHaveValueAt`
  - `() -> void`: `toPanic / toPanicWith(substr) / toNotPanic`

### 1.7 Модули, `import` и тестирование (`*.tests.shard`)
- **Папка = `namespace`.** Все файлы в одной папке (включая `*.tests.shard`) видят объявления друг друга без `import`.
- Все `import` строго вверху файла. Используй точечные импорты (`import std/collections`, `import domain`, `import services`).
- **Лимит файлов в папке:** не более 5–6 (максимум 10) `.shard`-файлов в одной директории.
- **Изоляция `test` (`immut`-граница):** вложенный `test` видит все внешние `var` и `mut`-объекты/capabilities из родительского `test` **только как read-only**! Read-only фикстуры и `Clock` можно ставить в родительском `test`, а `mut`-состояния (`InMemory:...`, `Seeded:Random`, `mut val` коллекции) создавай внутри каждого листового `test`.
- Стандарт именования тестов: родитель называет модуль/тип (`"Cache"`), лист использует префикс (`"Ttl:Cache.get: expires entry after ttl seconds"`).

---

## 2. Правила ML-разметки (`# Description`, `# Shard analysis`, `# File shard analysis`)

Каждый `.shard`-файл в `synthetic_examples/<project>/` **ОБЯЗАН** быть размечен по контракту [docs/ml/README.md](../docs/ml/README.md) и парсера [ml/src/shard_ml/parsers/shard_annotations.py](../ml/src/shard_ml/parsers/shard_annotations.py):

1. **Язык аннотаций — английский** (соответствует `sys_tests/`, `Shard.Cli/std/`, `examples/` и шаблонам `prompt_templates.py`).
2. **В начале каждого файла** (сразу после `import` / top-level `use`, с пустой строкой перед первым объявлением) добавляй блок:
   ```shard
   // # File shard analysis
   // High-level overview of the file's architecture and the Shard idioms it demonstrates.
   ```
3. **Над КАЖДЫМ объявлением** верхнего уровня и прямым членом внутри `library`, `library interface`, `interface`, `Impl:Interface` (`fun`, `data`, `interface`, `library`, `library interface`, `error`, `Impl:Interface`, верхнеуровневый `test`):
   - `// # Description` — обязателен на каждом объявлении: описание назначения, контракта, параметров, типов, возвращаемого значения и ошибок/паник (минимум 15 символов; **уникальный** текст в пределах файла — никакого копипаста!).
   - `// # Shard analysis` (или `// # Shard`) — добавляй везде, где есть нетривиальная идиома или специфика Shard (`val`/`var` × `mut`, `T?` / `T or E` / `panic`, `with` / `uses` / `use` / `select`, `by`, `inner`, `immut` test boundary, `ShardOption<T>`, `first-match`, flow-narrowing `val err = error`, `data` без методов и т.д.).
4. **КРИТИЧЕСКИЕ ПРАВИЛА ПАРСЕРА (чтобы было `0 errors / 0 warnings / 0 info`):**
   - **НЕ ставь пустую строку** между блоком `// # Description` / `// # Shard analysis` и самим объявлением!
   - **НЕ вешай `# Description` / `# Shard`** на поля (`var`, `val`, `mut val`, `inner var`), директивы `by ...`, `import`, `use`, `select`, а также на локальные `fun` внутри тела функции или вложенные `test` внутри `test` (парсер их не привязывает и выдаст `unattached_annotation` для полей/директив).

---

## 3. Команды сборки и проверки

Перед запуском субагентов `Shard.Cli` уже собран. Используй флаг `--no-build`, чтобы параллельные прогоны не конфликтовали за файлы MSBuild:

```powershell
# Собрать и запустить программу (из корня репозитория)
dotnet run --no-build --project Shard.Cli -- ..\synthetic_examples\<project>\main.shard

# Если проект состоит из нескольких файлов в корневой папке без подпапок, запускай папку:
dotnet run --no-build --project Shard.Cli -- ..\synthetic_examples\<project>

# Запустить все unit-тесты (*.tests.shard) проекта
dotnet run --no-build --project Shard.Cli -- --test ..\synthetic_examples\<project>
```

---

## 4. Политика «Без костылей» (Эскалация в `LANG_REQUIRMENTS.md`)

**Категорически запрещено** писать уродливые костыли (магические sentinel-числа вместо нормальной фичи, ручную эмуляцию отсутствующей конструкции языка через 100 строк хаков, обход багов компилятора грязными трюками), если задача естественно требует отсутствующей возможности языка или STD!

Если в процессе реализации ты столкнулся с тем, что **без костылей задача не реализуется** (например, не хватает конструкции языка, метода STD, поддержки компилятора или есть баг компилятора):
1. **Немедленно остановись** (не пытайся дотянуть костылями).
2. Подробно отчитайся координатору в формате:
   - `STATUS: BLOCKED_BY_LANG_GAP`
   - **Необходимая фича / ограничение компилятора**: точное описание.
   - **Почему без неё возникают костыли**: что именно невозможно выразить идиоматично.
   - **Минимальный пример кода (repro)** и текст ошибки компилятора (если есть).
   - **Предлагаемый дизайн фичи в духе Shard**.
3. Координатор зафиксирует требование в [`LANG_REQUIRMENTS.md`](LANG_REQUIRMENTS.md), заморозит идею и удалит незавершённую папку проекта.

---

## 5. Критерии приёмки проекта

Проект принимается только если **все** пункты выполнены:
1. Структура проекта чистая (слои по папкам-`namespace`, ≤ 6 файлов в папке, `main.shard` как composition root + `*.tests.shard` рядом с кодом).
2. Программа компилируется и выполняется без ошибок (`dotnet run --no-build --project Shard.Cli -- ..\synthetic_examples\<project>\main.shard` — exit code `0`, осмысленный вывод).
3. Все unit-тесты компилируются и проходят (`dotnet run --no-build --project Shard.Cli -- --test ..\synthetic_examples\<project>` — `0 failed`, exit code `0`).
4. Все объявления типов, интерфейсов, библиотек, реализаций, функций и верхнеуровневых `test` покрыты `# Description` и `# Shard analysis` (где есть специфика Shard), а каждый файл имеет `# File shard analysis`.
5. Код идиоматичен для `shard-v0.2` (нет костылей, нет `RawArray` в прикладном коде, нет немого `!` в бизнес-логике, нет `inner` в центральных бизнес-сервисах, соблюдена двумерная мутабельность и триада сбоев).
6. Нет ошибок/предупреждений от `ml/build_dataset.py audit` (`0 errors, 0 warnings, 0 info`).

---

## 6. Банк идей проектов (реализуемых текущими силами `shard-v0.2`)

### Волна 1 (завершена)

1. **`task-scheduler`** *(ACCEPTED — 12 файлов, 25/25 тестов)* — Планировщик задач с приоритетами, дедлайнами, зависимостями и политиками планирования.
   - *Слои:* `domain/` (`TaskSpec`, `TaskResult`, `ScheduleReport`, `ScheduleError`/`ValidationError`/`ExecError`, `library interface SchedulingPolicy` с `Fifo:SchedulingPolicy` и `DeadlineFirst:SchedulingPolicy` + `select`, `Ord<TaskSpec>`, `sortList`), `services/` (`TaskStore`, `TaskExecutor`, `ExecutionLog`, `InMemory:TaskStore`, `Retrying:TaskExecutor` декоратор с `by next`), `engine/` (валидация DAG/циклов, выполнение очереди с `Clock`), `main.shard`.
2. **`expr-evaluator`** *(ACCEPTED — 11 файлов, 29/29 тестов)* — Лексер, рекурсивный парсер и вычислитель арифметических/логических выражений с переменными и окружением.
   - *Слои:* `ast/` (`interface Expr` + `Literal:Expr`, `Var:Expr`, `Unary:Expr`, `Binary:Expr` + `Base:Expr` с `by`, `error LexError`/`ParseError`/`EvalError`/`CalcError`), `parser/` (`library Lexer`, `library Parser` с локальными функциями и `StringBuilder`), `eval/` (`Environment` на `Map<string, double>`, вычисление с настраиваемой точностью `with Eq<double>` для сравнения `==`, послойное оборачивание `or CalcError.*(error)`), `main.shard`.

### Волна 2 (завершена — 8 принято, 2 заморожено/удалено)

3. **`kv-cache`** *(ACCEPTED — воскрешён после фикса `LR-001`/`LR-002`, 9 файлов, 24/24 тестов)* — Обобщённый TTL-кэш с ограничением ёмкости, вытеснением, статистикой и декоратором метрик.
   - *Слои:* `cache/` (`CacheEntry<V>`, `interface Cache<K, V>`, `Ttl<K, V>:Cache<K, V> uses Hash<K>, Eq<K>, Clock`, `Manual:ManualClock`, `library Cache` фабрики, вложенный `ShardOption<V>` для `Cache<string, string?>`), `metrics/` (`interface CacheMetrics`, `Memory:CacheMetrics`, декоратор `Metered<K, V>:Cache<K, V>(mut Cache<K, V> next) uses mut CacheMetrics` с `by next`), `codec/` (текстовый дамп и `select` форматы), `main.shard`.
4. **`ledger-accounting`** *(ACCEPTED — 10 файлов, 27/27 тестов)* — Двойная бухгалтерия (счета, проводки, баланс, проверка сходимости дебета/кредита, послойные ошибки `AccountError`/`PostingError`/`LedgerError`, `with Eq<Money>` допуск сверки).
5. **`rate-limiter`** *(FROZEN / удалён — см. `LR-003` в [`LANG_REQUIRMENTS.md`](LANG_REQUIRMENTS.md))* — Ограничители частоты запросов (Fixed Window и Token Bucket через `interface RateLimiter` + `uses Clock`, декоратор аудита с `by next`, симуляция трафика с детерминированным `Clock` в тестах).
6. **`state-machine`** *(FROZEN / удалён — см. `LR-004` в [`LANG_REQUIRMENTS.md`](LANG_REQUIRMENTS.md))* — Движок конечного автомата (переходы состояний заказа/тикета, `TransitionError`, таблица правил на `Map`, аудит-лог переходов, валидация достижимости).
7. **`graph-pathfinder`** *(ACCEPTED — 9 файлов, 25/25 тестов)* — Поиск кратчайших путей и топологическая сортировка взвешенного графа (`Graph`, `Edge`, `PathResult`, Dijkstra / BFS, детекция циклов через `GraphError.CycleDetected`).
8. **`markdown-toc`** *(ACCEPTED — 8 файлов, 26/26 тестов)* — Парсер заголовков Markdown и генератор оглавления (slug-нормализация на `std/string`, дедупликация якорей через `Map<string, int>`, `library interface SlugStyle` + `select`).
9. **`config-validator`** *(ACCEPTED — 9 файлов, 25/25 тестов)* — Парсер и валидатор `.ini`/`.env`-подобной конфигурации с типизированной схемой, обязательными/опциональными полями (`T?`), накопителем ошибок `ConfigError` и `Encode`/`Decode`.
10. **`csv-analytics`** *(ACCEPTED — 9 файлов, 24/24 тестов)* — Парсер CSV (с экранированием кавычек) и агрегатор табличных метрик (группировка через `Map<string, List<SalesRecord>>`, `Ord<GroupSummary>` сортировка, форматирование сводной таблицы через `StringBuilder`).
11. **`booking-calendar`** *(ACCEPTED — 10 файлов, 37/37 тестов)* — Движок бронирования переговорных комнат и временных интервалов (поиск пересечений, `Ord<Reservation>`, `BookingError`, `RoomCatalog` + `Audited:BookingService` декоратор с `by next` и `Clock`).
12. **`rule-engine`** *(ACCEPTED — 9 файлов, 21/21 тестов)* — Конвейер бизнес-правил и скоринга заявок/антифрода (композируемый `interface Rule<T>`, комбинаторы `AllOf`/`AnyOf`/`Not`, generic `Traced<T>:Rule<T>` с `by next`, `library interface DecisionPolicy` + `select`, трассировка сработавших правил).
