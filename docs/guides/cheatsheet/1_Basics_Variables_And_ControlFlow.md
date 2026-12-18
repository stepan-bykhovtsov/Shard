# 1. База, переменные, null-безопасность и управление потоком

> [Оглавление](README.md) · [Следующая: Функции, дженерики и лямбды →](2_Functions_Generics_And_Lambdas.md)

## Комментарии и литералы

```shard
// Однострочный комментарий
/* Многострочный комментарий (невложенный) */

val int i = 42
val double d = 3.14
val bool ok = true
val char c = 'S'           // '\n', '\t', '\r', '\'', '\"', '\\', '\0'
val string s = "i={i}, next={i + 1}, brace=\{"
```

## Переменные: `val` / `var` × `mut`

```shard
val x = 10                 // неизменяемая привязка, тип выведен (int)
int y = 20                 // без val/var по умолчанию val
var count = 0              // изменяемая переменная примитивного типа (mut для примитивов запрещён)
count += 2
count++

// Ссылочные / интерфейсные / data типы
val User ro = User::{ name = "Alice" }          // мутация и переприсваивание запрещены
mut val list = List::empty<int>()               // list.add(...) можно; list = ... нельзя
var List<int> refOnly = [1, 2]                  // refOnly = [3] можно; refOnly.add(...) нельзя
mut var List<int> both = [1, 2]                 // можно и переприсвоить, и мутировать

// Ортогональность в дженериках
val List<mut User> roListMutItems = []          // список read-only, элементы изменяемые
mut val List<User> mutListRoItems = []          // список изменяемый, элементы read-only
```

## Null-безопасность (`T?`, `?:`, `!`, `is [not] null`)

```shard
string? maybeName = null
val len = if (maybeName is not null) maybeName.length() else 0

fun greetOrExit(string? raw) -> string {
    if (raw is null) return "anonymous"         // ранний выход сужает raw до string ниже
    return "hi, {raw.trim()}"
}

fun parsePort(string? raw) -> int {
    val text = raw ?: return 8080               // ?: return
    return String::parseInt(text) ?: panic("bad port: {text}") // ?: panic(...)
}

val int forced = maybeInt!                      // T? -> T (при null: panic("unexpected null"))
```

- Неявно `T -> T?` разрешено; `T? -> T` напрямую запрещено; `void?` запрещён.
- Smart-cast работает на локальных идентификаторах в `if`, `&&`, `||`, после `return`/`panic`, и **сбрасывается** при переприсваивании переменной.

## Управляющие конструкции

```shard
// if как инструкция
if (x > 0) {
    process(x)
} else if (x == 0) {
    skip()
} else {
    fail()
}

// if как выражение (else обязателен; ветки поддерживают блоки { ...; result })
val label = if (score >= 90) "A" else if (score >= 70) "B" else "C"
val bonus = if (isVip) {
    val base = 100
    base * 2
} else {
    0
}

// Циклы
while (hasMore()) {
    step()
}

for (i = 1..5) {                                // 1..5 включительно; '..' допустим только здесь
    if (i == 2) continue
    if (i == 5) break
    sum += i
}

for (item in collection) {                      // RawArray<T>, string (char), Iterable<T>, mut Iterator<T>
    handle(item)
}

for (var int i = 0; i < n; i++) {               // классический C-style for
    handleIndex(i)
}
```

---

> [Оглавление](README.md) · [Следующая: Функции, дженерики и лямбды →](2_Functions_Generics_And_Lambdas.md)
