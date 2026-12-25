# Архитектурная спецификация: многопоточность, файберы и `std/concurrency`

> **Статус:** утверждённая целевая модель для C11-бэкенда (`libshard_rt`).
> **Базовые опоры:** [c-design.md](c-design.md) (§2 RC/CC, §3 `scoped`/`capturing`, §4 изолированные потоки), [reference.md](../language/reference.md) (§7 capabilities, §15 `immut`-область `test`).

---

## 1. Модель исполнения: Thread-per-Core + Thread-Pinned Fibers

В Shard **нет раскраски функций (`async`/`await`)**. Любая обычная `fun` может прозрачно приостанавливаться на I/O, таймере, канале или `task.await()`.

Исполнение состоит из двух чётких уровней:

1. **Изолированные OS-потоки (Workers / Thread-per-Core):**
   - Каждый OS-поток — полностью изолированный остров памяти со своим неатомарным RC, своим thread-local `roots`/Bacon–Rajan CC, своим I/O-поллером (`epoll` / `kqueue` / `IOCP`) и своей очередью готовых файберов.
   - Между OS-потоками **нулевое общее изменяемое состояние**.
2. **Thread-Pinned файберы (Stackful Coroutines):**
   - Файбер создаётся на конкретном OS-потоке и **никогда не мигрирует на другой OS-поток** (нет work-stealing между ядрами).
   - Внутри одного OS-потока файберы выполняются **кооперативно** (в каждый момент времени активен ровно один файбер); переключение происходит только в точках ожидания рантайма (сеть/файл, `Channel`, `Async.sleep`, `Task.await`, `select`, `Async.yield`).
   - Благодаря привязке к OS-потоку неатомарный RC и thread-local CC из `c-design.md` работают **без изменений и без data races**.

---

## 2. Правила изоляции данных (без новых квалификаторов типов)

Новые квалификаторы (`Send`, `Sync`, `iso`, `move`) **не вводятся**. Работают ровно два правила:

| Контекст | Где выполняется | Захват внешних `val` | Захват внешних `var` / `mut` | Обмен данными |
|---|---|---|---|---|
| **`Async.scope` → `s.spawn { ... }`** | Файбер на **том же** OS-потоке | **Zero-copy** (прямое чтение через неатомарный RC) | **Запрещён** — переиспользуется лексическая **`immut`-проекция из `test` (§15)**: внешние `var`/`mut` видны как read-only | Возврат из `Task<T>.await()` или локальный `Channel<T>` (**0 мьютексов, 0 копий**) |
| **`Threads.spawn { ... }`** | Новый изолированный **OS-поток** | **Deep copy** (`string` и `Shared<T>` — **zero-copy** через атомарный RC) | **Запрещён** (и запрещены `Impl` с `inner`) | `ThreadHandle<T>.join()`, межпоточный `Channel<T>`, `Shared<T>` |

**Ключевые инварианты:**
- **Structured Concurrency:** `Async.scope { s -> ... }` **не завершается**, пока не остановятся все дочерние файберы. Ранний выход (`return`) или `panic` внутри скоупа или дочернего файбера **автоматически отменяет** все соседние задачи скоупа и дожидается их завершения.
- **Паники:** неперехваченная `panic` в дочернем файбере отменяет соседей и пробрасывается из `Async.scope` (в `ThreadHandle.join()` — возвращается как `ThreadError.Panicked(string message)`).
- **Почему `fun`, а не `mut fun` у `Async`, `Channel`, `Threads`:** системные примитивы синхронизации и I/O (как `ConsoleOutput.writeLine` в `reference.md` §5) являются потокобезопасными/файбер-безопасными хендлами рантайма. Благодаря `fun` дочерние файберы внутри `immut`-проекции `s.spawn { ... }` могут свободно вызывать `ch.send(...)`, `Async.sleep(...)` и сетевой I/O, но не могут мутировать бизнес-объекты снаружи.

---

## 3. Отмена (`Cancellation`) как capability и оператор `select`

### 3.1. `Cancellation` через `use` / `with`
Отмена и таймауты не протаскиваются аргументом `ctx` по всему стеку — они живут в контейнере capabilities:
- Корневой `sys.cancellation` отменяется при получении `SIGINT` / `SIGTERM` (graceful shutdown в Docker).
- `Async.withTimeout(Duration timeout)` / `use source.token()` создают дочерний токен отмены в текущем лексическом блоке (отмена родителя автоматически отменяет всех детей).
- Все блокирующие операции (`Channel.send`/`recv`, `Async.sleep`, сокеты, `select`) автоматически наблюдают активную `Cancellation` и при отмене немедленно пробуждают файбер.

### 3.2. Конструкция `select` (ключевое слово освобождено переименованием `select` → `uselib`)
Ожидает первого готового события среди каналов, таймера и отмены; при одновременной готовности нескольких веток выбор псевдослучайный (fairness):

```shard
select {
    val msg = inbox.recv()     -> handle(msg)
    outbox.send(nextItem)      -> onSent()
    after(Duration::seconds(5)) -> sendHeartbeat()
    cancelled                  -> break
}
```
- Опциональная ветка `else -> ...` делает `select` неблокирующим (выполняется немедленно, если ни одна ветка не готова).
- `select` может использоваться как выражение (аналогично `match`).

---

## 4. Сигнатуры `std/concurrency` (контракт компилятора и рантайма)

> Ниже — целевые сигнатуры модуля `std/concurrency`. Методы с пометкой `// DONE BY COMPILER` / `= panic("DONE BY COMPILER")` реализуются компилятором и `libshard_rt`.

```shard
// std/concurrency/concurrency.shard

// Минимальная заглушка длительности (переедет в std/time)
data Duration {
    int millis
}

library Duration {
    fun millis(int ms) -> Duration = Duration::{ millis = ms }
    fun seconds(int s) -> Duration = Duration::{ millis = s * 1000 }
    fun minutes(int m) -> Duration = Duration::{ millis = m * 60000 }
}

// --- Ошибки ---

error CancelledError {
    Cancelled
}

error ChannelError {
    Closed
    Cancelled
}

error ThreadError {
    Panicked(string message)
}

// --- Отмена (Capability) ---

interface Cancellation {
    fun isCancelled() -> bool
    fun check() -> void or CancelledError
}

interface CancellationSource {
    fun token() -> Cancellation
    mut fun cancel() -> void
}

library Cancellation {
    // Создаёт ручной источник отмены, привязанный к текущей родительской Cancellation (если активна)
    fun create() -> mut CancellationSource = panic("DONE BY COMPILER")
    // Дочерний токен, который отменится через timeout ИЛИ при отмене родителя
    fun withTimeout(Duration timeout) with Async, Cancellation -> Cancellation = panic("DONE BY COMPILER")
}

// --- Файберы и Structured Concurrency (внутри одного OS-потока) ---

interface Task<T> {
    // Приостанавливает текущий файбер до завершения задачи (без аллокаций стека)
    fun await() -> T
    fun cancel() -> void
    fun isDone() -> bool
}

interface TaskScope {
    // Запускает дочерний файбер на ТЕКУЩЕМ OS-потоке.
    // Тело work проверяется в `immut`-проекции (как `test`):
    // внешние val доступны zero-copy, внешние var/mut видны как read-only.
    // Замыкание: capturing (но без deep copy — тот же OS-поток).
    fun spawn<T>(() -> T work) -> Task<T>
}

interface Async {
    // Structured concurrency: block — scoped-лямбда (0 аллокаций).
    // Не выходит, пока все задачи из TaskScope не завершатся или не будут отменены.
    fun scope<R>((TaskScope) -> R block) -> R

    // Приостанавливает текущий файбер на duration (прерывается по Cancellation)
    fun sleep(Duration duration) with Cancellation -> void or CancelledError

    // Добровольно передаёт управление следующему готовому файберу на этом OS-потоке
    fun yield() -> void
}

// --- Каналы (работают и между файберами, и между OS-потоками) ---

interface Channel<T> {
    fun send(T value) with Cancellation -> void or ChannelError
    fun recv() with Cancellation -> T or ChannelError
    fun trySend(T value) -> bool
    fun tryRecv() -> T?
    fun close() -> void
    fun isClosed() -> bool
}

library Channel {
    // capacity > 0: буферизованный; capacity == 0: рандеву-канал
    fun bounded<T>(int capacity) -> Channel<T> = panic("DONE BY COMPILER")
    fun unbounded<T>() -> Channel<T> = panic("DONE BY COMPILER")
}

// --- Общие read-only данные между OS-потоками ---

interface Shared<T> {
    // Возвращает read-only T с нулём копирований (атомарный RC на всём подграфе)
    fun get() -> T
}

library Shared {
    // Компилятор проверяет отсутствие `inner` в графе T, делает 1 иммутабельную
    // копию и помечает все объекты подграфа флагом `is_atomic = 1, is_cyclic = 0`.
    fun of<T>(T value) -> Shared<T> = panic("DONE BY COMPILER")
}

// --- Изолированные OS-потоки (между ядрами CPU) ---

interface ThreadHandle<T> {
    // Приостанавливает текущий файбер до завершения OS-потока (не блокирует весь воркер!)
    fun join() -> T or ThreadError
}

interface Threads {
    // Запускает новый изолированный OS-поток (свой RC, CC, event loop).
    // Компилятор проверяет: work — capturing, нет захватов mut/var и Impl с inner;
    // захваченные данные передаются deep copy (string и Shared<T> — zero-copy).
    fun spawn<T>(() -> T work) -> ThreadHandle<T>

    // Число доступных логических ядер CPU (для Thread-per-Core серверов)
    fun cpuCount() -> int
}
```

### Интеграция в `System` (`std/system/system.shard`)
```shard
interface System {
    Console console
    Clock clock
    Async async
    Threads threads
    Cancellation cancellation   // Корневая отмена процесса (SIGINT / SIGTERM)
}
```

---

## 5. Реализация в C11-рантайме (`libshard_rt`)

### 5.1. Ключевые структуры рантайма
- **`ShardRcHeader` (дополнение к `c-design.md` §2.2):**
  Добавить 1 бит **`is_atomic`** в упакованные служебные биты заголовка:
  - `0` (по умолчанию, 99% объектов) → быстрый неатомарный `strong_rc++`/`--`;
  - `1` (динамические `ShardString` и объекты внутри `Shared<T>`) → `_Atomic` операции `atomic_fetch_add_explicit(..., memory_order_relaxed)` / `atomic_fetch_sub_explicit(..., memory_order_acq_rel)`, всегда `is_cyclic = 0`.
- **`ShardFiber` (на каждый файбер):**
  - контекст переключения стека (`mco_coro` из вендорного single-header **`minicoro.h`**: Windows Fibers на MSVC, ~30 нс asm context-switch на Linux/macOS `x86_64`/`aarch64`);
  - виртуальный стек через `mmap` / `VirtualAlloc` (256 КБ виртуально + 4 КБ guard page; физическая память коммитится ОС лениво по 4 КБ);
  - **per-fiber состояние** (переносится из `_Thread_local` в `tl_worker->current_fiber`): `panic_pending`, `panic_message`, узел тестового раннера, текущий указатель отмены.
- **`ShardWorker` (`_Thread_local` — ровно один на OS-поток):**
  - `ShardFiber* current_fiber`;
  - очередь готовых файберов (`ready_queue`);
  - таймерная куча (`timer_heap`, min-heap по monotonic timestamp);
  - OS I/O-поллер (`epoll` на Linux, `kqueue` на macOS, `IOCP`/`WSAPoll` на Windows);
  - локальный буфер **`roots`** для Bacon–Rajan CC (`c-design.md` §2.3).

### 5.2. Инварианты памяти и CC при файберах
1. **Сборка циклов не сканирует стеки файберов:** живые объекты на стеках приостановленных файберов удерживают `strong_rc >= 1`, поэтому `MarkGray` не может обнулить их счётчики.
2. **Неделимость `collect_cycles()`:** запуск CC синхронный и никогда не вызывает `yield()`, поэтому для всех файберов данного `ShardWorker` проход CC атомарен.
3. **Умный `Channel<T>`:**
   - хранит `ShardWorker* home_worker` и флаг `is_shared_across_threads`;
   - если отправитель и получатель на одном `ShardWorker` (типичный случай внутри `Async.scope`) — работает **без мьютекса и без deep copy**;
   - при передаче канала в `Threads.spawn` переключается в межпоточный режим (мьютекс + deep copy + пробуждение поллера целевого воркера через `eventfd`/`pipe`/Win32 event).

---

## 6. Пример: конкурентный запрос + детерминированный тест

```shard
fun loadDashboard(int userId)
    with UserApi, OrderApi, Async, Cancellation -> Dashboard or ApiError {

    use Cancellation::withTimeout(Duration::seconds(3))

    return Async.scope { s ->
        val userTask  = s.spawn { UserApi.getUser(userId) }
        val orderTask = s.spawn { OrderApi.getOrders(userId) }

        val user   = userTask.await() or { return error }
        val orders = orderTask.await() or { return error }
        Dashboard::{ user = user, orders = orders }
    }
}
```

А в `test` подставляются `Virtual:Async()` + `Fake:Clock()` (через `use`): таймаут в 3 секунды и отмена соседнего файбера тестируются **детерминированно за < 1 мс** без реального ожидания.
