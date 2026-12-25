# 7. Тестирование (`test`, `Expect`) и команды `Shard.Cli`

> [← Глава 6](6_Standard_Library.md) · [Оглавление](README.md) · [Следующая: Идиомы и антипаттерны →](8_Idioms.md)

## Встроенная конструкция `test`

```shard
import std/testing/expectations

use Expect

test "List" {
    mut val shared = [1, 2]                     // во вложенных test виден только как read-only (immut-граница)

    test "List.size: returns fixture length" {
        expect(shared).toHaveSize(2)
        // shared.add(3) здесь ЗАПРЕЩЁН семантикой!
    }

    test "List.add: mutates local list created inside leaf test" {
        mut val local = List::empty<int>()      // собственный mut-объект внутри test изменять можно
        local.add(10)
        expect(local).toEqual([10])
    }
}

// Краткая форма инструкции-утверждения
fun checkPositive(int x) { if (x <= 0) panic("must be > 0") }
test checkPositive(5)
```
- `test` разрешён только на верхнем уровне файла или внутри другого `test`.
- По умолчанию unit-тесты хранятся в `*.tests.shard` рядом с модулем (исключены из обычного запуска, подключаются при `--test`).
- Внутри `test` автоматически предоставляется `mut TestRunner` (можно звать `TestRunner.assert(stmt, msg, ok)`, `TestRunner.fail(msg)`, `TestRunner.runCatchingPanic(action)`).

## Каталог матчеров `Expect` (`std/testing/expectations.shard`)

| Тип цели | Доступные матчеры |
|---|---|
| Любой `T` (`GeneralExpectation`) | `toBe(expected)`, `toNotBe(unexpected)`, `toRef(expected)`, `toNotRef(unexpected)` |
| `bool` (`BoolExpectation`) | `toBe(b)`, `toNotBe(b)`, `toBeTrue()`, `toBeFalse()` |
| `string` (`StringExpectation`) | `toBe`, `toNotBe`, `toRef`, `toNotRef`, `toHaveLength(n)`, `toBeEmpty()`, `toNotBeEmpty()` |
| `T?` (`NullableExpectation`) | `toBeNull()`, `toNotBeNull()`, `toBeSome(val)`, `toBe(opt)`, `toNotBe(opt)` |
| `T : Sized` (`SizedExpectation`) | `toBe`, `toNotBe`, `toRef`, `toNotRef`, `toBeEmpty()`, `toNotBeEmpty()`, `toHaveSize(n)` |
| `T : Iterable<V>` | + `toContain(v)`, `toNotContain(v)`, `toContainAll(iter)`, `toContainExactlyUnordered(iter)` |
| `T : Collection<V>` | объединяет `SizedExpectation` и `IterableExpectation` |
| `List<V>` (`ListExpectation`) | + `toEqual(otherList)`, `toNotEqual(otherList)` (сравнивает поэлементно через `Eq<V>`) |
| `Map<K, V>` (`MapExpectation`) | `toBe`..`toHaveSize`, `toContainKey(k)`, `toNotContainKey(k)`, `toContainValue(v)`, `toContainEntry(k, v)`, `toNotContainEntry(k, v)`, `toHaveValueAt(k, expected)` |
| `() -> void` (`ActionExpectation`) | `toPanic()`, `toPanicWith(substr)`, `toNotPanic()` |

```shard
expect({ list.get(-1) }).toPanicWith("Index out of bounds!")
expect({ val _ = list.get(0) }).toNotPanic()
```

## Команды `Shard.Cli` (Windows PowerShell из корня репозитория)

```powershell
# Обычный запуск программы (путь относительный от Shard.Cli/ либо полный)
dotnet run --project Shard.Cli -- main.shard
dotnet run --project Shard.Cli -- ..\examples\order-engine\main.shard

# Вывод токенов и AST без генерации C#
dotnet run --project Shard.Cli -- --ast main.shard

# Запуск тестов (подключает *.tests.shard и строит дерево отчёта)
dotnet run --project Shard.Cli -- --test ..\examples\order-engine
```

---

> [← Глава 6](6_Standard_Library.md) · [Оглавление](README.md) · [Следующая: Идиомы и антипаттерны →](8_Idioms.md)
