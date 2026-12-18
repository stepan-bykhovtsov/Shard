# 3. `data`, `interface`, `Impl:Interface`, `by`, `as` и `is`

> [← Глава 2](2_Functions_Generics_And_Lambdas.md) · [Оглавление](README.md) · [Следующая: Capabilities, библиотеки и модули →](4_Capabilities_Libraries_And_Modules.md)

## `data` — структуры данных

```shard
data Money {
    int cents
    string currency = "USD"
}

data Box<T> {
    T value
    string? tag
}

val m = Money::{ cents = 1500 }                  // currency = "USD"; тип m: Money (создаётся mut Money)
mut val bm = Box<int>::{ value = 7, tag = null } // T?-поле нужно указывать или инициализировать
```
- Методы внутри `data` запрещены. По умолчанию поля `val`. Имена типов — в `PascalCase`.

## `interface` и `Impl:Interface`

```shard
interface Greeter {
    string prefix                               // явный тип обязателен, инициализатор запрещён
    fun greet(string name) -> string
    mut fun setPrefix(string next) -> void
}

interface Auditable : Greeter {                 // композиция нескольких базовых интерфейсов
    fun callCount() -> int
}

// Короткое имя реализации без суффикса интерфейса: Formal:Greeter (не FormalGreeter:Greeter)
Formal:Greeter(string initPrefix) {
    var string prefix = initPrefix              // реализация поля интерфейса
    inner var int _calls = 0                    // внутреннее поле для не-mut методов

    fun greet(string name) -> string {
        _calls++
        return "{prefix}, {name}."
    }

    mut fun setPrefix(string next) {
        prefix = next                           // здесь this имеет тип mut
    }
}

mut val g = Formal:Greeter("Hello")
g.setPrefix("Dear")
```
- В `fun` ссылка `this` read-only (менять можно только `inner`-поля); в `mut fun` ссылка `this` имеет тип `mut`.
- `fun` интерфейса реализуется только как `fun`; `mut fun` — как `mut fun` или более строгая `fun`.

## Делегирование `by` и анонимные реализации

```shard
// Делегирование всей реализации + переопределение одного метода
Audited:PaymentGateway(mut PaymentGateway next) uses mut AuditLog {
    by next

    mut fun charge(string orderId, int cents) -> string or PaymentError {
        val tx = next.charge(orderId, cents) or return error
        AuditLog.record("charged:{orderId}:{tx}")
        return tx
    }
}

// Частичное делегирование подинтерфейсов
Mixed:Console(ConsoleInput inp, ConsoleOutput out) {
    ConsoleInput by inp
    ConsoleOutput by out
}

// Делегирование одного метода
Wrapper:Clock(Clock source) {
    fun now() -> int by source
}

// Анонимная реализация (выражение, возвращает свежий mut-экземпляр)
val cmp = Ord<int> {
    fun compare(int? a, int? b) -> int = ...
}
```

## Приведение (`as`) и проверка типа (`is`, `is not`)

```shard
val out = Console as ConsoleOutput              // только апкаст (даункаст и T -> mut T запрещены)

if (x is not null) { ... }                      // smart-cast T? -> T
if (obj is Money) { ... }                       // разрешено для data и error
if (err is OrderError.PaymentFailed) {          // smart-cast к варианту ошибки (доступ к err.cause)
    val cause = err.cause
}
// Запрещено: obj is Console (is для интерфейсов запрещён)
```

---

> [← Глава 2](2_Functions_Generics_And_Lambdas.md) · [Оглавление](README.md) · [Следующая: Capabilities, библиотеки и модули →](4_Capabilities_Libraries_And_Modules.md)
