# Глава 4.2. Бизнес-сервисы как compile-time DI-контейнер

> [← Глава 4.1: Ментальная модель capabilities](1_Capabilities_Mental_Model.md) · [Оглавление книги](../README.md) · [Следующая глава: Ambient-политики и критерий with Eq<...> →](3_Ambient_Policies_And_Equality.md)

---

## Часть А. Быстрый старт и базовые механики

### Capabilities — не только для `Console` и `Clock`
Частое заблуждение новичков в Shard — считать capabilities «системой для `Console`, `Clock` и `Random`», а прикладные сервисы (`Inventory`, `PaymentGateway`, `AuditLog`, `UserRepository`) передавать обычными аргументами функций.

В идиоматичном **Shard** всё иначе: **capabilities — это полноценный compile-time DI-контейнер для всей архитектуры приложения**. Правило разделения выглядит предельно просто:
- **Данные операции** (строка заказа, сумма, SKU, `OrderDraft`) передаются **обычными параметрами**.
- **Сервисы и политики** (репозитории, платёжные шлюзы, журнал аудита, часы) передаются **через `with` и `uses`**.

```shard
interface UserRepository {
    fun findByEmail(string email) -> User?
    mut fun save(User user) -> void or RepoError
}

fun registerUser(string email, string name) with mut UserRepository, Clock -> User or RepoError {
    if (UserRepository.findByEmail(email) is not null) {
        return RepoError.AlreadyExists(email)
    }
    val user = User::{ email = email, name = name, createdAt = Clock.now() }
    UserRepository.save(user) or return error
    return user
}
```

### Composition root в `main` и в тестах
Сборка графа зависимостей происходит в корневой точке (`main` или в конкретном `test`):

```shard
fun main(System sys) {
    use sys.console
    use sys.clock
    use Clocked:Random()

    mut val audit = Memory:AuditLog()
    mut val inventory = InMemory:Inventory()
    inventory.restock("SKU-BOOK", 10)

    use audit
    use inventory
    use Audited:PaymentGateway(Sandbox:PaymentGateway(100000))

    val receipt = submitOrder("ORD-101|VIP|SKU-BOOK:2:1500") or {
        Console.writeLine("Error: {formatOrderError(error)}")
        return
    }
}
```

Обратите внимание на порядок строк:
1. Сначала регистрируется `audit` (`use audit`), потому что конструктор `Audited:PaymentGateway(...)` требует `uses mut AuditLog`.
2. Затем регистрируется `Audited:PaymentGateway(Sandbox:PaymentGateway(100000))` — и `Sandbox:PaymentGateway` сам подхватывает `Clock` и `mut Random` из контейнера.
3. Если вы забудете `use audit` или положите `val audit = Memory:AuditLog()` без `mut`, **программа не скомпилируется** — ошибка DI обнаружится ещё до запуска.

### Два механизма связывания: `uses` vs `with`
- **`uses` на реализации `Impl:Interface(...)`** фиксирует зависимости **в момент создания объекта** и сохраняет их внутри экземпляра на всё время его жизни:
  ```shard
  Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog {
      by next
      mut fun charge(string orderId, int cents) -> string or PaymentError { ... }
  }
  ```
- **`with` на функции или методе интерфейса** запрашивает зависимость **в момент вызова** операции:
  ```shard
  fun submitOrder(string rawOrder)
      with mut Inventory, mut PaymentGateway, mut AuditLog, Clock -> OrderReceipt or OrderError
  ```

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: compile-time DI без контейнеров времени выполнения
> [!IMPORTANT]
> В C# (`IServiceCollection`) и Java (Spring) ошибки графа зависимостей — забытая регистрация, несовпадение времени жизни, нехватка прав на изменение — нередко всплывают только при старте приложения или в отдельном тесте контейнера. В **Shard** `use`/`uses`/`with` проверяются компилятором:
> - сигнатура функции `submitOrder` является самодокументируемым списком всех её сервисных зависимостей;
> - `mut` в `with mut Inventory` гарантирует, что в контейнер нельзя случайно передать read-only заглушку, если операция меняет склад.

### Точный критерий выбора: `uses` или `with`?
Эта дилемма регулярно возникает и в STD, и в прикладных сервисах:

1. **Выбирайте `uses` на типе (`Impl:Interface uses ...`), если от зависимости зависит инвариант состояния объекта на всём времени его жизни:**
   - В [`map.shard`](../../../../Shard.Cli/std/collections/map.shard#L18) объявлено:
     ```shard
     HashMap<K, V>:Map<K, V> uses Hash<K>, Eq<K> { ... }
     ```
     Если бы `put` и `get` брали `Eq<K>` через `with` при каждом вызове, в одном блоке можно было бы положить ключ с одним компаратором, а в другом — искать с другим, разрушив инвариант таблицы.
   - В [`set.shard`](../../../../Shard.Cli/std/collections/set.shard#L8): `Hash<T>:Set<T> uses Hash<T>, Eq<T>`.
   - В [`services/decorators.shard`](../../../../examples/order-engine/services/decorators.shard#L3): `Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog` — декоратор обязан вести аудит в тот самый журнал, с которым его сконструировали, независимо от того, какой `AuditLog` окажется активен в точке вызова `charge`.
2. **Выбирайте `with` на функции или методе, если зависимость нужна для разовой операции или должна гибко подменяться в месте вызова:**
   - В [`collections.shard`](../../../../Shard.Cli/std/collections/collections.shard#L31-L33):
     ```shard
     interface Collection<T> : Iterable<T>, Sized {
         fun contains(T item) with Eq<T> -> bool
     }
     ```
     Благодаря `with Eq<T>` на методе вы можете создать `List<Console>` (для интерфейса `Console` нет встроенного `Eq`) и вызвать `contains` только тогда, когда в блоке явно задан `Eq<T>` — либо временно подменить политику сравнения в локальном `{ use ... }`.
   - Свободные функции-сценарии (`submitOrder`, `sortList`) также принимают зависимости через `with`.

### Под капотом и тонкие углы

1. **`uses` под капотом — скрытое поле реализации.**
   Когда вы пишете `Sandbox:PaymentGateway(int maxLimitCents) uses Clock, mut Random`, компилятор проверяет наличие `Clock` и `mut Random` в точке вызова конструктора `Sandbox:PaymentGateway(100000)` и сохраняет ссылки на них внутри экземпляра. Вызывающий код потом передаёт этот `PaymentGateway` дальше (например, в `use Audited:PaymentGateway(...)`) и может даже сделать `revoke Random` в другом блоке — `Sandbox:PaymentGateway` продолжит работать со своим захваченным `Random`.
2. **Права `mut` на `uses`-зависимостях.**
   Зависимость `uses mut AuditLog` ведёт себя как `mut`-поле реализации:
   - мутировать её (вызывать `AuditLog.record(...)`) разрешено **только из `mut fun`** этой реализации (например, `mut fun charge(...)` в `Audited:PaymentGateway`);
   - внутри обычной read-only `fun` все обычные `uses mut`-зависимости видны как read-only (исключение — `inner uses mut`, о котором речь в [главе 4.4](4_Inner_Mutability_And_Blast_Radius.md)).
3. **Несколько экземпляров одного интерфейса.**
   Контейнер хранит ровно одну активную реализацию на каждый ключ интерфейса (`PaymentGateway`). Когда декоратору или маршрутизатору нужны **две** реализации одного интерфейса (внешний декоратор и оборачиваемый шлюз), базовый шлюз передают **обычным параметром конструктора**, а не через `uses`:
   ```shard
   Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog {
       by next
       ...
   }
   ```
   Именно так `Audited:PaymentGateway` оборачивает `Sandbox:PaymentGateway` без конфликта ключей в контейнере!
4. **Когда всё-таки нужно перенести `mut`-реализацию через переменную.**
   Если после выполнения сценария нужно прочитать состояние сервиса напрямую (как `audit.entries()` или `inv.available(...)` в `main.shard` и тестах), сохраните его в `mut val` перед `use`:
   ```shard
   mut val audit = Memory:AuditLog()
   use audit
   // ... работаем через DI ...
   for (entry in audit.entries()) { ... }
   ```
   А если доступ к экземпляру потом не нужен, достаточно сразу написать `use Audited:PaymentGateway(Sandbox:PaymentGateway(100000))`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| Передавать данные заказа аргументами, а `Inventory`, `PaymentGateway`, `AuditLog` — через `with` / `uses` | Таскать `mut Inventory, mut PaymentGateway, mut AuditLog, Clock` обычными параметрами через 5 промежуточных функций |
| Оборачивать однотипный сервис (`PaymentGateway`) через параметр конструктора декоратора (`next`) + `by next` | Пытаться зарегистрировать в одном блоке два `PaymentGateway` и гадать, какой сработает |
| Фиксировать `uses Hash<K>, Eq<K>` в конструкторе хеш-структуры и `with Eq<T>` в методе `contains` | Делать `List<T>` зависимым от `uses Eq<T>`, запрещая списки интерфейсов |

### В проекте `OrderEngine`
Посмотрите на сквозную DI-цепочку в `OrderEngine`:
- [`services/interfaces.shard`](../../../../examples/order-engine/services/interfaces.shard) определяет три чистых контракта: `Inventory`, `PaymentGateway`, `AuditLog`.
- [`services/implementations.shard`](../../../../examples/order-engine/services/implementations.shard) реализует их, причём [`Sandbox:PaymentGateway`](../../../../examples/order-engine/services/implementations.shard#L29-L43) захватывает `uses Clock, mut Random` при создании.
- [`services/decorators.shard`](../../../../examples/order-engine/services/decorators.shard) строит декоратор [`Audited:PaymentGateway`](../../../../examples/order-engine/services/decorators.shard#L3-L14) с `mut PaymentGateway next` в конструкторе, `by next` для делегирования `providerName()` и `uses mut AuditLog` для записи аудита при каждой попытке списания.
- [`engine/processor.shard`](../../../../examples/order-engine/engine/processor.shard#L15-L35) объявляет `submitOrder(string rawOrder) with mut Inventory, mut PaymentGateway, mut AuditLog, Clock`, вообще не зная о `Sandbox`, `Memory`, `InMemory` или `Random`.
- [`main.shard`](../../../../examples/order-engine/main.shard#L8-L21) и [`engine/engine.tests.shard`](../../../../examples/order-engine/engine/engine.tests.shard#L29-L90) собирают разные конфигурации одного и того же `submitOrder` простыми строками `use ...`.

---

## Практика и самопроверка

1. **Проектирование контракта.** Вы пишете сервис отправки уведомлений `Email:Notifier`, которому нужен транспорт `SmtpClient` и источник текущего времени `Clock`. Что должно стать параметром конструктора, что — `uses`, а что — параметром метода `mut fun send(string to, string body)`?
2. **`uses` vs `with`.** Вы проектируете кеш с TTL (`TtlCache<K, V>`). Какие зависимости нужно зафиксировать через `uses`, а какие (если нужно) вынести в `with` на методе: `Hash<K>`, `Eq<K>`, `Clock`, `Display<V>` (для отладочного дампа `fun dump() -> string`)?
3. **Найдите ошибку компиляции.** Почему этот фрагмент не соберётся?
   ```shard
   fun testFlow() {
       val audit = Memory:AuditLog()
       use audit
       use Audited:PaymentGateway(Sandbox:PaymentGateway(5000))
   }
   ```

<details>
<summary>Показать решение и разбор</summary>

1. - `SmtpClient` (если декоратор/адаптер или конкретный транспорт может заменяться или их несколько) можно передать через `uses mut SmtpClient` (если в контейнере один клиент) или параметром конструктора `(mut SmtpClient client)`;
   - `Clock` — через `uses Clock` на `Email:Notifier`, чтобы сервис инкапсулировал зависимость от времени и вызывающий код не обязан был носить `Clock` при каждом `Notifier.send(...)`;
   - `string to, string body` — обычные параметры метода `mut fun send(...)`, так как это данные конкретной операции.
2. - `Hash<K>`, `Eq<K>` и `Clock` — в `uses Hash<K>, Eq<K>, Clock` на `TtlCache<K, V>:Cache<K, V>`, потому что от единого хеширования/сравнения и единых часов зависит целостность хранения и протухания записей на всём времени жизни кеша.
   - `Display<V>` — через `with Display<V>` на методе `fun dump() with Display<V> -> string`: от форматирования отладочного вывода инварианты кеша не зависят, а без `uses Display<V>` кеш можно создать для любых `V`, даже без `Display`.
3. Две ошибки компиляции:
   - `val audit = Memory:AuditLog()` создаёт **read-only** переменную `AuditLog`, поэтому `use audit` регистрирует read-only `AuditLog`, а `Audited:PaymentGateway` требует `uses mut AuditLog` (нужно `mut val audit = Memory:AuditLog()`).
   - `Sandbox:PaymentGateway(5000)` требует `uses Clock, mut Random`, которые в функции `testFlow()` вообще не зарегистрированы через `use`.

</details>

> [← Глава 4.1: Ментальная модель capabilities](1_Capabilities_Mental_Model.md) · [Оглавление книги](../README.md) · [Следующая глава: Ambient-политики и критерий with Eq<...> →](3_Ambient_Policies_And_Equality.md)
