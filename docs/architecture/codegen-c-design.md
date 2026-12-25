# Архитектурная спецификация целевого C11-бэкенда

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · CodeGen (C11, по умолчанию) · [CodeGen (C#, `--backend csharp`)](codegen-csharp.md) · [CLI и STD](cli-and-std.md) · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

> **Статус:** **реализовано и используется по умолчанию** (`CompileBackend.C` в `ShardCompiler`, `Shard.Cli`, `ShardTestHarness`).
> Опциональный C#-бэкенд (`--backend csharp` / `CompileBackend.CSharp`, описан в [codegen-csharp.md](codegen-csharp.md)) сохранён для проверки паритета.
>
> **Модули реализации (`Shard.Backend.C/`):**
> - **Backend IR (`Shard.Backend.C/Ir/`):** `IrMangler.cs`, `IrTypes.cs`, `IrTypeConverter.cs`, `IrProgram.cs`, `IrMonomorphizer.cs` (координатор для `Ir/Monomorphization/`: `MonomorphizerState.cs`, `TypeDeclMonomorphizer.cs`, `ImplAndSlotMonomorphizer.cs`, `AmbientMonomorphizer.cs`, `BodyWalker.cs`, `CallWalker.cs`), `IrEscapeAnalyzer.cs` (координатор для `Ir/EscapeAnalysis/`: `EscapeMarker.cs`, `IdUsageScanner.cs`), `IrCyclicAnalyzer.cs`, `IrPassRunner.cs`.
> - **C11-эмиттер (`Shard.Backend.C/` и подпапки):** `CEmissionState.cs`, `ShardCEmitter.cs`, `CNumericEmitter.cs`, `CImplAndLambdaEmitter.cs`, `CTypeEmitter.cs` (`Types/`: `CTypeDefEmitter.cs`, `CRcAndGcEmitter.cs`, `CTypeConversionEmitter.cs`), `CAmbientEmitter.cs` (`Ambients/`: `CValuePolicyEmitter.cs`, `CCodecEmitter.cs`), `CCallEmitter.cs` (`Calls/`: `InvocationEmitter.cs`, `BuiltinCallEmitter.cs`), `CExpressionEmitter.cs` (`Expressions/`: `CAccessAndInitEmitter.cs`, `COperatorAndControlEmitter.cs`), `CStatementEmitter.cs` (`Statements/`: `CLoopAndAssignEmitter.cs`, `CLocalAndTestEmitter.cs`), `Adt/` (`CAdtEmitter.cs`, `CMatchEmitter.cs`), `Concurrency/` (`CDeepCopyEmitter.cs`, `CConcurrencyEmitter.cs`, `CSelectEmitter.cs`).
> - **Встроенный рантайм (`Shard.Backend.C/Runtime/`, embedded resources):** `shard_rt.h`, `shard_rt_mem.c`, `shard_rt_unicode.c` (сгенерированные таблицы Unicode 16.0.0), `shard_rt_str.c`, `shard_rt_io.c`, `shard_rt_num.c`, `ShardCRuntimeResources.cs`.
>
> **За рамками первой фазы (будущие этапы языка):** синтаксис и семантика многопоточности (`spawn`, `Channel<T>`, `Shared<T>`) и пользовательский синтаксис `weak`-ссылок (примитивы `shard_weak_*` в `libshard_rt` уже реализованы).

## 1. Цели и базовые принципы

- **Закрытый мир (whole-program compilation):** компилятор видит все `.shard`-файлы проекта и STD при финальной сборке исполняемого файла.
- **Чистый C11 без расширений GCC:** отсутствие `({ ... })`, nested functions и `-fwrapv`-зависимостей — сборка под Clang, GCC, MSVC и `zig cc`.
- **Без глобального stop-the-world GC и без `type erasure`:** предсказуемая память, отсутствие второго «стёртого» мира типов, минимальное число новых концепций в языке.
- **Нулевое общее изменяемое состояние между потоками:** изоляция потоков без усложнения системы типов квалификаторами вроде `immut`, `iso` или `move`.
- **Независимость проверки паритета:** соответствие C#- и C-бэкендов проверяется через [контракт CLI](../testing/compiler-cli-contract.md) и чёрно-ящиковые системные тесты [`Shard.SysTests`](../../Shard.SysTests/Shard.SysTests.csproj).

---

## 2. Управление памятью: RC + thread-local Bacon–Rajan CC + опциональный `weak`

### 2.1. Базовая модель

- **Подсчёт ссылок (RC):** для локальных объектов потока — быстрый **неатомарный RC**.
- **Автоматическая сборка циклов (CC):** синхронный **Bacon–Rajan Cycle Collector** («пробное удаление»), работающий **только** по буферу подозрительных корней `roots` (без сканирования всей кучи).
- **Невидимая оптимизация `GREEN`-типов (подход Nim ORC):** в закрытом мире компилятор строит граф достижимости типов и автоматически помечает все доказуемо ациклические типы флагом `GREEN`:
  - `GREEN`-объекты **никогда** не попадают в `roots`;
  - их `release` вырождается в `if (--rc == 0) drop(p);`;
  - проходы `MarkGray` и `ScanBlack` в `GREEN`-подграфы не заходят.
- **Опциональный `weak`:** оставляется не как обязательный костыль для обхода циклов, а как семантический инструмент управления временем жизни (например, чтобы колбэк или кэш не продлевали жизнь владельцу до очередного прохода CC).
- **Размещение на стеке без кучи:** примитивы, плоские `Option<T>`, `Result<T, E>` и `error`-варианты без ссылочных полей живут по значению на стеке (в отличие от текущего C#-эмиттера, где `error` представлен `record`-классами в куче).

### 2.2. Заголовок объекта и метаданные типа

В `ShardRcHeader` хранятся:
- **`strong_rc`** (`_Atomic int64_t`) — число сильных ссылок;
- **`weak_rc`** (`_Atomic int64_t`) — число слабых ссылок (схема inline-счётчиков с начальным `weak_rc = 1` для коллективного владения сильными ссылками, чтобы `shard_release` и `shard_weak_release` не давали UAF при одновременном `drop_fn`);
- упакованные служебные биты (2 бита `color` + `buffered` + `is_cyclic` + `immortal` + `is_atomic`):
  - `BLACK` — обычное живое состояние;
  - `PURPLE` — возможный корень мусорного цикла (в `roots`);
  - `GRAY` — временно «пробно декрементирован»;
  - `WHITE` — подтверждённый мусор в недостижимом цикле;
  - `SHARD_RC_IMMORTAL` — бессмертный объект (литералы, синглтоны);
  - `SHARD_RC_IS_ATOMIC` (`0x20`) — атомарный RC без участия в `roots`/перекраске и с пропуском в `MarkGray`/`Scan`/`ScanBlack` (унифицирует `ShardString` и будущие вложенные объекты внутри `Shared<T>`; хелперы `shard_alloc_atomic`, `shard_rc_is_atomic`, `shard_rc_mark_atomic`);
- указатель на `ShardTypeInfo` (`type_name`, `is_cyclic`, `trace_fn` только для сильных ссылок, `drop_fn`).

Для неатомарных объектов (`is_atomic == 0`) обращение к `strong_rc`/`weak_rc` выполняется через `memory_order_relaxed` load/store (без `lock`-префиксов и барьеров); для атомарных (`is_atomic == 1`) — через `atomic_fetch_add_explicit(..., relaxed)`, `atomic_fetch_sub_explicit(..., acq_rel)` и CAS в `shard_weak_upgrade`.

**Защита от переполнения стека в `release()`/`drop()`:** `shard_release()` отслеживает глубину рекурсии `drop_depth` в thread-local `ShardCcState`. При достижении порога `SHARD_RC_DROP_DEPTH_LIMIT` (по умолчанию `64`) объекты с `strong_rc == 0` откладываются в явный heap-стек `deferred_drops` и доочищаются итеративно на корневом `shard_release()`.

### 2.3. Операции `retain` / `release` и `collect_cycles()`

- **`retain(S)`:** `S.strong_rc++`; `S.color = BLACK`. *(Если `S` всё ещё лежит в `roots`, сборщик просто снимет `buffered` при следующем проходе.)*
- **`release(S)`:**
  - `S.strong_rc--`.
  - Если `S.strong_rc == 0`: немедленное удаление (`release` на детях, `S.color = BLACK`, освобождение внутренних буферов; сама оболочка объекта освобождается, только если `!S.buffered && S.weak_rc == 0`).
  - Если `S.strong_rc > 0` и `S.is_cyclic`: если `S.color != PURPLE`, красим в `PURPLE` и добавляем в `roots` (при `!S.buffered`).
- **`collect_cycles()`** запускается по порогу размера `roots` (не на каждом `release`). Перед стартом текущий `roots` **забирается (`swap`)** в локальный список, чтобы новые `PURPLE`-кандидаты, возникшие при освобождении `GREEN`-детей, ушли в следующий проход.

```mermaid
stateDiagram-v2
    [*] --> BLACK
    BLACK --> PURPLE : "release() и rc > 0 (is_cyclic)"
    PURPLE --> BLACK : "retain()"
    PURPLE --> GRAY : "Pass 1: MarkGray"
    GRAY --> BLACK : "Pass 2: rc > 0 (жив снаружи)"
    GRAY --> WHITE : "Pass 2: rc == 0 (кандидат в мусор)"
    WHITE --> BLACK : "Pass 2: достижим из ScanBlack"
    WHITE --> [*] : "Pass 3: CollectWhite (free)"
```

Три прохода сборщика (все **строго итеративные через явный work-stack в куче**, без рекурсии по C-стеку):
1. **`MarkRoots` → `MarkGray`:** для каждого `PURPLE` из `roots` красит достижимые циклические узлы в `GRAY` и вычитает `T.strong_rc--` для внутренних рёбер `S -> T` (`GREEN`-дети пропускаются). Если `S` уже не `PURPLE`, сбрасывает `buffered = 0` и освобождает оболочку при `color == BLACK && strong_rc == 0 && weak_rc == 0`.
2. **`ScanRoots` → `Scan` / `ScanBlack`:** для каждого `GRAY`: если `strong_rc > 0` (есть внешняя ссылка), запускает `ScanBlack` (возвращает `BLACK` и восстанавливает `T.strong_rc++` для циклических детей); если `strong_rc == 0`, помечает `WHITE` и рекурсивно проверяет детей.
3. **`CollectRoots` → `CollectWhite`:** снимает `buffered = 0`; для каждого `WHITE && !buffered` красит `BLACK`, обходит остальных `WHITE`-детей, вызывает **обычный `release(G)` на каждом `GREEN`-ребёнке**, рвёт сильные ссылки/внутренние буферы (`RawArray` и т. п.) и освобождает оболочку объекта при `weak_rc == 0`.

### 2.4. Ключевые инварианты

- **`weak`-ссылки** не обходятся в `trace_fn` и не удерживают циклы. В `CollectWhite` сильные связи рвутся до освобождения оболочек, а память оболочки живёт до `weak_rc == 0` (это сохраняет корректность `===` и предотвращает UAF при `upgrade()`).
- **Нет пользовательских деструкторов/финализаторов**, поэтому воскрешение объектов и re-entrancy во время `CollectWhite` невозможны.
- **CC строго thread-local:** каждый поток имеет свой `roots`-буфер и собирает только собственные неатомарные объекты; это полностью исключает гонки `MarkGray` с параллельным `release`.
- **На уровне абстракций кодогенератора:** переходы владения выражаются через `SHARD_ALLOC`, `SHARD_RETAIN`, `SHARD_RELEASE` и `drop_fn`. (Оптимизации вроде thread-local size-class freelist / `mimalloc` и borrow-elision `retain`/`release` относятся к оптимизациям компилятора, а не к базовой концепции.)

---

## 3. Лямбды, локальные функции и анонимные реализации: `scoped` vs `capturing`

В C нет автоматического heap-боксинга замыканий (`DisplayClass` в C#). Вводится явное разделение на два вида:

| Вид | Представление в C | Допустимые захваты | Где допустимо |
|---|---|---|---|
| **`scoped`** *(по умолчанию для параметров функций, `local fun` и `use { ... }`)* | Fat pointer `{ void* env; fn_or_vtable* }` с указателем на стековый фрейм родителя (**0 аллокаций, 0 RC**) | Локальные `var` **по ссылке** (разрешена мутация), `this`, `capabilities` | Вызовы с `scoped`-параметрами, лексические блоки `use Interface { ... }`, локальные циклы. **Нельзя** возвращать, класть в коллекции, в `capturing`-поля и в `spawn` |
| **`capturing`** *(если значение сохраняется или возвращается)* | RC-объект в куче `{ rc_header, fn_or_vtable*, captured_fields... }` | Только по значению/ссылке (`retain`), **нельзя** мутировать локальный `var`. При захвате полей `this` захватывается **весь `this` с `retain`** | Можно возвращать (например, `iterator()`), хранить в полях `data`/`Impl` и в коллекциях, передавать в `spawn` при соблюдении правил потоков |

- **Правило совместимости:** `capturing -> scoped` (неявное расширение, симметрично `mut T -> T`). Обратное преобразование `scoped -> capturing` запрещено.
- **Текущие конструкции STD:**
  - `use Interface { ... }` всегда является **`scoped`** (живёт строго в лексическом блоке, spy-моки с `inner var` и локальными `var` работают без кучи).
  - Возвращаемые анонимные реализации — `Array<T>.iterator()` ([list.shard](../../Shard.Cli/std/collections/list.shard#L33-L40)), `HashMap` ([map.shard](../../Shard.Cli/std/collections/map.shard#L168-L243)), `Hash` ([set.shard](../../Shard.Cli/std/collections/set.shard#L111-L136)) — являются **`capturing`**. При переезде захват `this` делается целиком через `retain`, устраняя текущую особенность [CaptureAnalyzer.cs](../../Shard.Backend.CSharp/Statements/CaptureAnalyzer.cs#L65-L73) / [CSharpImplementationEmitter.cs](../../Shard.Backend.CSharp/Statements/CSharpImplementationEmitter.cs#L250-L269), где поля вроде `_size` копируются в `readonly`-поле снимком.
  - `TestRunner.runCatchingPanic` ([test_runner.shard](../../Shard.Cli/std/testing/test_runner.shard#L5)) принимает `scoped`-лямбду.
  - `Default:ActionExpectation` ([expectations.shard](../../Shard.Cli/std/testing/expectations.shard#L236-L267)) сейчас сохраняет `action` в поле; см. открытый вопрос в разделе 10.

---

## 4. Многопоточность: изолированные потоки (модель Erlang / Web Workers)

**Принцип:** каждый поток — полностью изолированный остров со своим неатомарным RC и своим thread-local `roots`/CC. Новые квалификаторы типов (`immut`, `iso`, `move`, `SHARED`-флаги на каждом объекте, `FrozenRegion`) **не вводятся**.

1. **Внутри потока:** остаются существующие правила `val`/`var`, `mut`/`T`, `inner`.
2. **На границе потока (`spawn`, `Channel<T>`):**
   - Никакие общие мутабельные объекты не шарятся.
   - Передача данных выполняется **глубокой копией** для `data`, примитивов, `string`, `error`, `List`, `Map`, `Set`, `RawArray` (без `Impl` с `inner`).
   - `spawn` принимает только **`capturing`**-лямбду без `mut`/не-копируемых захватов (`scoped` запрещены).
3. **Невидимое исключение для строк:** `string` иммутабельна — строковые литералы в `.rodata` помечаются `IMMORTAL`, динамические строки используют атомарный RC для бесплатного шаринга без копирования байт.
4. **Большие общие read-only данные:** вместо изменения всей системы типов предоставляется библиотечный тип **`Shared<T>`** — при создании проверяет отсутствие `inner`, делает одну иммутабельную копию под атомарным RC и выдаёт наружу только read-only `T`.
5. **Общее изменяемое состояние:** реализуется через поток-владелец (актор) и `Channel<T>`. Системные ресурсы рантайма (`Console` и т. п.) защищаются мьютексом внутри `libshard_rt`.
6. **Тестовый раннер (`__ShardTests`):** глобальные `_roots` и `_stack` из текущего [CSharpRuntimeSupportEmitter.cs](../../Shard.Backend.CSharp/CSharpRuntimeSupportEmitter.cs#L393-L394) заменяются на `_Thread_local` контекст узла теста с агрегацией отчёта после завершения задач.

*(При реальной необходимости в будущем можно добавить точечную оптимизацию `move` на границе `Channel.send`/`spawn`, не ломая простую модель.)*

---

## 5. Дженерики и интерфейсы (без `type erasure`)

### 5.1. Полная мономорфизация + whole-program vtable-слоты

- **Обычные generic-типы, функции и методы** (`data<T>`, `List<T>`, `RawArray<T>`, `Option<T>`, `Result<T, E>`) **мономорфизируются** целиком.
- **`type erasure` (`ShardValue`) отвергнут осознанно:**
  - он создаёт два разных мира типов внутри компилятора (мономорфизированный остальной код vs стёртый `T` внутри реализаций generic-методов интерфейсов), из-за чего нельзя естественно использовать `List<T>` или `Option<T>` внутри реализации вроде `StructEncoder.field<T>`;
  - в Shard есть 16-байтные fat pointers интерфейсов и составные `Option<Interface>` / `Result<Interface, Error>` (≥24 байт), что потребовало бы `void* arg` / `void* out` и `ShardTypeDesc*` (с `retain`/`release`/`copy`/`drop`) на каждом вызове;
  - добавляет упаковку/распаковку и блокирует инлайнинг в горячих путях `Encoder`/`Decoder`.
- **Решение для generic-методов интерфейсов** (`StructEncoder.field<T>`, `SeqEncoder.item<T>`, `MapEncoder.entry<K, V>`, `StructDecoder.field<T>`, `SeqDecoder.next<T>`, `MapDecoder.nextKey<K>`/`nextValue<V>` в [codec.shard](../../Shard.Cli/std/reflection/codec.shard#L8-L51), а также `Compiler.getTypeName<T>()`):
  - используется **whole-program генерация vtable-слотов**: worklist мономорфизации крутится до неподвижной точки, и в vtable интерфейса генерируется отдельный типизированный слот на каждую реально вызванную в программе пару `(метод, конкретные <T>)`;
  - для `Compiler.getTypeName<T>()` подставляется константа `const char*` из мономорфизации;
  - полиморфная рекурсия ограничивается порогом глубины мономорфизации с диагностикой компилятора.

### 5.2. `T?` внутри дженериков (`ShardOption<T>`)

Чтобы сохранить семантическое различие `Some(null)` и `None` (как в [CSharpRuntimeSupportEmitter.cs](../../Shard.Backend.CSharp/CSharpRuntimeSupportEmitter.cs#L136-L150)):
- для value-типов и вложенного nullable (`T = U?`) генерируется явная структура `{ bool has_value; T value; }`;
- для плоских ссылочных `U?` без вложенности допускается голый указатель (`NULL` = `None`).

### 5.3. Представление интерфейсов, `by`-делегирование и `===`

- **Fat pointer:** `{ void* data; const VTable* vtable; }`.
- **`===` / `!==`:** сравнивают **только `data`** (не `vtable`), с учётом `data == NULL`.
- **Поля интерфейсов (`val`/`var`):** компилируются в геттеры/сеттеры в vtable — это единообразно работает с композицией и делегированием `SubIface by expr`.
- **Отсутствие RTTI:** по [reference.md](../language/reference.md#L396-L398) `is` запрещён для интерфейсов, а `as` разрешает только апкаст. Поэтому апкаст `Console as ConsoleOutput` сводится к подмене указателя `vtable` на вложенную/сгенерированную под-vtable базового интерфейса.

---

## 6. Ошибки, `panic` и `runCatchingPanic`

- `T?` и `T or E` (`ShardResult`) возвращаются **по значению**; `error`-варианты без ссылочных полей — тегированные `struct` без аллокаций в куче.
- Контракт необработанной паники ([compiler-cli-contract.md](../testing/compiler-cli-contract.md#L88-L99)): строка `panic: <message>` в `stderr` и код выхода **`101`**.
- **В `CompileMode.Run`** (если в программе нет `runCatchingPanic`): прямой `fprintf(stderr, "panic: %s\n", msg); exit(101);` — нулевой оверхед.
- **В `CompileMode.Test` (и при перехвате в `TestRunner.runCatchingPanic`):** вместо `setjmp`/`longjmp` (который теряет RC-объекты на раскручиваемых фреймах и грозит UB на не-`volatile` локалах) используется **скрытый unwind-флаг** (thread-local `panic_pending` с проверкой после вызовов и обычным детерминированным `release` всех локальных переменных).

---

## 7. Числовые типы

- **`int` фиксируется как `int64_t`** (алиас `int64`).
- **Добавляются явные целочисленные типы:** `int8`, `int16`, `int32`, `int64`, `uint8`, `uint16`, `uint32`, `uint64`.
- **Правила семантики и арифметики:**
  - запрещены неявные сужающие и `signed ↔ unsigned` преобразования (только явная конверсия);
  - целочисленная арифметика в C выполняется с **wrapping-семантикой через беззнаковые касты** (одинаковое поведение на GCC, Clang и MSVC без опоры на `-fwrapv`);
  - явные проверки `/ 0`, `% 0` и `MIN / -1` → `panic`;
  - `RawArray::alloc`/`length` и индексы работают с `int` (`int64_t`);
  - `Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>`, `Encode<T>`, `Decode<T>` поддерживаются для всех 8 новых типов;
  - `double` ↔ `string` — строго **независимо от `LC_NUMERIC`**.
- **Затронутые места текущей STD:**
  - [random.shard](../../Shard.Cli/std/util/random.shard#L11) — сейчас зашит 32-битный LCG (`2147483647`), потребуется адаптация под `int32` или 64-битный алгоритм;
  - `Clock.now()` ([CSharpRuntimeSupportEmitter.cs](../../Shard.Backend.CSharp/CSharpRuntimeSupportEmitter.cs#L295)) — сейчас режет timestamp через `unchecked((int)...)`, перейдёт на полноценный `int64` Unix timestamp.

---

## 8. Строки и символы: везде UTF-8

**Решение:** единая кодировка во всём рантайме, STD и I/O — **UTF-8**.

- **`ShardString`:** унифицирован с общим заголовком `ShardRcHeader` (первым полем структуры с битом `SHARD_RC_IS_ATOMIC` и `type_info` для учёта живых строк) + `byte_len`, `char_len`, `is_ascii`, `bytes` (UTF-8 с завершающим `\0`).
  - Литералы размещаются в `.rodata` с `SHARD_RC_HEADER_IMMORTAL` (`SHARD_RC_IMMORTAL | SHARD_RC_IS_ATOMIC`).
  - Динамические строки выделяются через `shard_alloc_atomic`, а `shard_str_retain` / `shard_str_release` делегируют напрямую в `shard_retain` / `shard_release`.
- **Byte/cursor API в `libshard_rt`:** для парсеров и последовательного обхода без $O(n^2)$ на не-ASCII `s[i]` предоставлены байтовые примитивы (`shard_str_byte_len`, `shard_str_bytes`, `shard_str_is_ascii`, `shard_str_byte_at`, `shard_str_byte_at_or_null`, `shard_str_slice_bytes` с проверкой границ UTF-8, `shard_utf8_decode_one`) и курсор `ShardStrCursor` (`shard_str_cursor_new`, `at_byte`, `has_next`, `peek`, `next`, `prev` с ограниченным $O(1)$-откатом, `byte_pos`, `char_pos`). Цикл `for (ch in s)` в `CStatementEmitter` использует `ShardStrCursor` без промежуточного `malloc`/`free`.
- **`char`:** **Unicode code point (`uint32_t`)**, а не один байт UTF-8 (чтобы кириллица и другие символы корректно представлялись в `char`).
- **Индексация и длина:** `s.length()`, `s[i]`, `s.charAt(i)`, `for (ch in s)` оперируют **символами (code points)**, а не байтами (с быстрым путём по `is_ascii`).
- **Unicode-операции STD** ([string.shard](../../Shard.Cli/std/string/string.shard)): `toLower`, `toUpper`, `isBlank`, `trim`, `equalsIgnoreCase` реализуются поверх вшитого **`utf8proc`** (компактный `.c`/`.h` без внешних зависимостей).
- **Интерполяция, `String::join`, `String::concat`:** собираются через `ShardStringBuilder` в один итоговый `ShardString`.
- **I/O и Windows:** `stdin`/`stdout`/`stderr` переводятся в UTF-8 без BOM и бинарный режим с `\n` по [контракту CLI](../testing/compiler-cli-contract.md#L40-L43).

---

## 9. Прочие обязательные решения и структура пайплайна

1. **Промежуточный IR между `SymbolTable` и C-эмиттером:**
   Эмитить RC, `GREEN`, whole-program vtable-слоты, `scoped`/`capturing`, hoisting и unwind напрямую из raw AST в строки C нежелательно. Между семантикой и `ShardCEmitter` вводится тонкий backend-IR, выполняющий:
   - мономорфизацию и сбор whole-program vtable-слотов;
   - классификацию и escape-проверку `scoped`/`capturing`;
   - расчёт SCC и разметку `GREEN`-типов;
   - hoisting побочных эффектов (порядок вычисления аргументов слева направо — в C он не специфицирован);
   - понижение `if`-/`block`-/`or`-выражений в преамбулу (развитие паттерна [`CSharpExpressionLowerer.cs`](../../Shard.Backend.CSharp/Expressions/CSharpExpressionLowerer.cs), так как в ISO C нет statement expressions);
   - расстановку `SHARD_RETAIN`/`SHARD_RELEASE` и unwind-проверок (`Test`/catching).
2. **`RawArray<T>`:** flexible array member `{ rc_header; size_t length; T data[]; }`; обязательные bounds checks (`panic`); `memmove` (не `memcpy`) в `RawArray::copy` из-за возможного перекрытия.
3. **`Compiler` ambient capability:** вместо `_Thread_local` стека `__callArgStack` имена и тексты аргументов передаются **скрытыми параметрами** только в функции, транзитивно использующие `Compiler`; `getTypeName<T>()` — константа `const char*`.
4. **Статические `val`-поля `library`:** в C нельзя вызывать функции в глобальных инициализаторах — генерируется `__shard_static_init()`, вызываемая из `main()`.
5. **Библиотечные проекты без `main()`:** по [compiler-cli-contract.md](../testing/compiler-cli-contract.md#L23) сборка библиотек должна завершаться с кодом `0`; финальная whole-program генерация vtable и `GREEN`-разметка выполняются при сборке бинарника.

---

## 10. Статус открытых вопросов

1. **`Expect` / `ActionExpectation` ([expectations.shard](../../Shard.Cli/std/testing/expectations.shard#L236-L267)):** **решено.** Поле `Default:ActionExpectation.action` помечается как `IsScopedField = true` (`scoped` fat pointer на живой стековый фрейм вызывающей функции), а сама оболочка `Default:ActionExpectation` выделяется на RC-куче (`GREEN`, освобождается в конце инструкции), поэтому возврат из `Expect::expect(...)` не даёт висячий указатель.
2. **Явные числовые преобразования (`int8..uint64`, `byte = uint8`, `std/math`):** **решено.** Типы добавлены во фронтенд (`NumericTypes`, `NumericBuiltins`), IR/C11-эмиттер (`CNumericEmitter`, `shard_rt_num.c`), `std/math/math.shard` и `Shard.Backend.CSharp` с wrapping-арифметикой через беззнаковые касты/bit-copy, проверками `/ 0`, `% 0`, `MIN / -1`, checked-конвертациями через `T?` (строгая верхняя граница `2^63` / `2^64` для `double`), явными `*Wrapping()`-методами и поддержкой `Eq`/`Hash`/`Ord`/`Display`/`Encode`/`Decode`.
3. **Порог полиморфной рекурсии:** **решено.** В `IrMonomorphizer` задан лимит `MaxMonomorphizationDepth = 32` с генерацией диагностики компилятора при превышении.
4. **Unicode и C11-тулчейн:** **решено.** Вместо внешнего `utf8proc` в `libshard_rt` встроены компактные таблицы Unicode 16.0.0 (`shard_rt_unicode.c`, 185 `lower`-диапазонов, 198 `upper`-диапазонов, 8 `ws`-диапазонов). Выбор компилятора: переменная окружения `SHARD_CC` либо автоопределение `gcc` / `clang` / `cc` / `C:\msys64\ucrt64\bin\gcc.exe` со строгими флагами `-std=c11 -O1 -Wall -Wextra -Werror -lm`.
5. **Алгебраические типы (`enum`, `union`, `match`, расширенный `is`, `StringCursor`):** **решено (Stage 2 Wave B).**
   - `enum`: плоские `uint8_t`/`uint16_t` (обычные) либо типизированные (`int`/`int8..64`/`uint8..64`/`byte`/`char`/`string`) с `static inline` хелперами (`ordinal`, `name`, `value`, `from_ordinal`, `from_value`, `values`) и ambient `Eq`/`Hash`/`Ord`/`Display`/`Encode`/`Decode` (`Adt/CAdtEmitter.cs`).
   - `union`: плоская стековая структура `{ uint8_t tag; union { ... } u; }` для нерекурсивных по размеру (`JsonValue`) и RC heap-объект (`ShardRcHeader + tag + u` + `trace_fn`/`drop_fn`, участие в `GREEN`) для рекурсивных по размеру (`Tree<T>`).
   - `match` и расширенный `is`: быстрый `switch` для простых enum/union/int/char сопоставлений и дерево `if`/`else if` для диапазонов, guard-условий, структурных/вложенных/or- и мульти-паттернов (`Adt/CMatchEmitter.cs`).
   - `StringCursor` (`s.cursor()`): стековая структура `ShardStrCursor` без аллокаций; при захвате в локальные функции или scoped-лямбды передаётся по указателю (`ByRef`).
