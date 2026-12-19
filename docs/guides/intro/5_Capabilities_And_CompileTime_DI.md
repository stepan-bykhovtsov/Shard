# Глава 5. Capabilities как compile-time DI, `inner` и политики значений

> [← Глава 4](4_Data_Interfaces_And_Libraries.md) · [Оглавление](README.md) · [Глава 6: Ошибки, коллекции и строки →](6_Errors_Collections_And_Strings.md)

В C# и Java для инверсии зависимостей подключают `IServiceCollection` или Spring, регистрируют интерфейсы в runtime и узнают о забытой зависимости при старте или в тесте. В Shard **DI-контейнер встроен в язык и проверяется при компиляции**.

## Как работает поток зависимостей (`use`, `revoke`, `with`, `uses`)

В идиоматичном Shard capabilities используются **максимально широко** — и для системных эффектов (`Console`, `Clock`, `Random`), и для **бизнес-сервисов приложения** (`Inventory`, `PaymentGateway`, `AuditLog`, `UserRepository`):
- **Данные задачи** (номер заказа, сумма, SKU) передавайте обычными аргументами.
- **Сервисы и политики** объявляйте как capabilities:
  - `with Cap` / `with mut Cap` на функции или методе — требование контекста в момент **вызова**;
  - `uses Cap` / `uses mut Cap` на `Impl:Interface` — захват зависимости в момент **создания** реализации;
  - `use expr` или `use Cap { ... }` — регистрация/подмена capability в **текущем лексическом блоке `{ ... }`**;
  - `revoke Cap` — отзыв capability в текущем блоке (нельзя отозвать отдельный подинтерфейс композита — отзывается сам композит, например `revoke Console`).

```shard
fun submitOrder(string rawOrder)
    with mut Inventory, mut PaymentGateway, mut AuditLog, Clock -> OrderReceipt or OrderError { ... }

fun main(System sys) {
    use sys.console
    use sys.clock
    use Memory:AuditLog()
    use InMemory:Inventory()
    use Audited:PaymentGateway(Sandbox:PaymentGateway(100000))

    val receipt = submitOrder("ORD-101|VIP|SKU-BOOK:2:1500") or { ... }
}
```

Все изменения от `use` и `revoke` автоматически откатываются при выходе из `{ ... }`.

### `uses` на типе vs `with` на методе

- Если от зависимости или политики зависит **инвариант внутреннего состояния** объекта на всём времени жизни — фиксируйте её при конструировании через `uses` (пример: `HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K>` гарантирует, что `put` и `get` используют один и тот же хеш и компаратор).
- Если политика нужна для **разовой операции** — запрашивайте через `with` на методе (пример: `Collection<T>.contains(T item) with Eq<T>`).

---

## Модификатор `inner` и закон малого радиуса зависимости

Бывает, что метод по контракту должен быть read-only (`fun`), но внутри ему нужно обновить кеш или счётчик вызовов в тестовом шпионе. Для этого у полей и `uses`-зависимостей внутри `Impl:Interface` и `use Interface { ... }` есть модификатор `inner`:

```shard
use PaymentGateway {
    inner var int calls = 0            // можно менять даже из не-mut методов
    fun providerName() -> string = "spy"
    mut fun charge(string orderId, int cents) -> string or PaymentError {
        calls++
        return "mock-{orderId}-{calls}"
    }
}
```

> [!WARNING]
> **Этикет `inner` и blast radius:**
> 1. `inner` допустим только для наблюдаемо-чистых технических деталей (кеш, ленивая инициализация, счётчик spy-мока).
> 2. **Главный архитектурный закон:** от типа, использующего `inner`, должно зависеть как можно меньше кода. В тестовом моке на краю графа зависимостей `inner` идеален; в центральном сервисе сложной бизнес-логики — это антипаттерн (лучше написать лишние 30 строк явного кода, чем прятать мутацию за `inner`).

---

## Ambient-политики (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`) и `==` vs `===`

В отличие от C#/Java, где равенство (`Equals`) и сравнение (`CompareTo`) прибиты к самому классу, в Shard это **обычные интерфейсы-политики**:
- В корневой области каждой функции и реализации компилятор автоматически предоставляет ambient defaults для примитивов (`Eq`, `Hash`, `Ord`, `Display`), структурные `Eq`/`Hash`/`Display` для `data` и `error`, рекурсивный `Display` для `List`/`Map`/`Iterable`, а также `Compiler`.
- `a == b` (если ни один операнд не `null`) транслируется в `Eq<T>.eq(a, b)` из активного контекста!
- `a === b` и `a !== b` проверяют **ссылочную идентичность** без участия `Eq<T>` (для интерфейсов и `Impl` встроенного `Eq` нет — без `use Eq<...>` разрешён только `===`).

### Точный критерий: когда писать `with Eq<...>`, а когда брать ambient

1. **Обобщённый параметр `<T>`:** всегда указывайте `with Eq<T>` (или `uses Eq<T>`), иначе `==` не скомпилируется.
2. **Конкретный тип (`int`, `double`, `string`, `data`, `interface`):**
   - Если `==` проверяет **внутреннюю механику или инварианты** самой функции/реализации (индекс, счётчик размера `_size == 0`) — **не выносите `with Eq<int>` в сигнатуру!** Опирайтесь на ambient (или локальный `use`), чтобы внешний код не мог подменить равенство и сломать инвариант.
   - Если сравнение — **настраиваемая пользователем внешняя политика**, не ломающая инвариантов — **выносите `with Eq<ConcreteType>` даже для примитивов**:

```shard
fun estimateSinByTaylorSeries(double arg) with Eq<double> -> double {
    // ...
    while (delta != 0.0) { /* шаг ряда; точность нуля задаёт вызывающий через use Eq<double> */ }
    return sum
}
```

---

> [← Глава 4](4_Data_Interfaces_And_Libraries.md) · [Оглавление](README.md) · [Глава 6: Ошибки, коллекции и строки →](6_Errors_Collections_And_Strings.md)
