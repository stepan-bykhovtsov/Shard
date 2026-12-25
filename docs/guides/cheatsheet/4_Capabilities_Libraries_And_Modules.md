# 4. Capabilities, `inner`, `library`, `select`, `namespace` и `import`

> [← Глава 3](3_Data_Interfaces_And_Implementations.md) · [Оглавление](README.md) · [Следующая: Обработка ошибок →](5_Error_Handling.md)

## Capabilities (`use`, `revoke`, `with`, `uses`, `inner`)

```shard
// Требование на функции / методе (с необязательным псевдонимом)
fun saveOrder(OrderDraft d) with mut Inventory, Clock clk -> void {
    val ts = clk.now()
    // ...
}

// Захват при создании реализации
Sandbox:PaymentGateway(int maxCents) uses Clock, mut Random { ... }

// Spy / кеш с inner-зависимостью (доступна для мутации даже из не-mut fun)
Cached:Repo() inner uses mut Cache { ... }

// Управление контекстом в лексическом блоке { ... }
{
    use sys.console
    use InMemory:Inventory()
    use PaymentGateway {
        inner var int calls = 0
        fun providerName() -> string = "mock"
        mut fun charge(string id, int c) -> string or PaymentError {
            calls++
            return "tx-{calls}"
        }
    }
    runApp()
    {
        revoke Console                          // отзывается композит целиком, не отдельный подинтерфейс
        // здесь Console/ConsoleInput/ConsoleOutput недоступны
    }
    // здесь Console снова доступен
}
```

## Равенство (`==`, `!=`) против идентичности (`===`, `!==`)

```shard
a == b                  // Eq<T>.eq(a, b) (ambient для примитивов/data/error; для interface требует use/with Eq<...>)
a != b                  // !Eq<T>.eq(a, b)
a === b                 // ссылочная идентичность (работает даже для interface без Eq; запрещена для примитивов значения)
a !== b
```

## `library`, `library interface`, `select` и top-level `use`

```shard
// Закрытая статическая библиотека (без var, mut, inner и без library<T>)
library MoneyFmt {
    val string defaultCurrency = "USD"
    fun format(int cents) -> string = "{cents} {defaultCurrency}"
}

// Полиморфная stateless-библиотека
library interface DiscountRule {
    fun ruleName() -> string
    fun apply(int subtotalCents) -> int
}

library Standard:DiscountRule {
    fun ruleName() -> string = "standard"
    fun apply(int subtotalCents) -> int = subtotalCents
}

library Vip:DiscountRule {
    by Standard:DiscountRule                  // делегирует ruleName()
    fun apply(int subtotalCents) -> int = subtotalCents - (subtotalCents / 10)
}

fun calcTotal(bool isVip, int cents) -> int {
    val direct = Standard:DiscountRule::apply(cents) // полный вызов
    if (isVip) {
        select Vip:DiscountRule                 // лексический выбор для DiscountRule::... в текущем блоке
        return DiscountRule::apply(cents)
    }
    return direct
}

// Top-level use Library (в начале файла, импортирует функции библиотеки в область видимости файла)
use Expect
// теперь можно писать expect(x).toBe(1) вместо Expect::expect(x).toBe(1)
```

## Пространства имён, `import` и `#`-квалификация

```shard
// В начале файла, до всех объявлений:
import std                                      // только папка std (нерекурсивно)
import std/*                                    // std и все вложенные папки
import domain                                   // все файлы в папке domain
import services {interfaces, decorators}        // выбранные файлы
import std/collections/list as lst              // алиас модуля

// Разрешение конфликта имён через #
val list = lst#List::empty<int>()
val m = domain#Money::{ cents = 500 }
fun build(domain#OrderDraft d) -> std/collections#List<int> = []
```
- Файлы в одной папке имеют один `namespace` и видят друг друга без `import`.

---

> [← Глава 3](3_Data_Interfaces_And_Implementations.md) · [Оглавление](README.md) · [Следующая: Обработка ошибок →](5_Error_Handling.md)
