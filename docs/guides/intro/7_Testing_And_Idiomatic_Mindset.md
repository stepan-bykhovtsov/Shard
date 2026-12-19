# Глава 7. Встроенный `test`, шпионы без фреймворков и чеклист смены мышления

> [← Глава 6](6_Errors_Collections_And_Strings.md) · [Оглавление](README.md) · [Настольная шпаргалка →](../cheatsheet/README.md)

## Встроенный `test`, файлы `*.tests.shard` и `immut`-граница

Юнит-тесты в Shard живут рядом с кодом в файлах `*.tests.shard` (в той же папке-namespace, поэтому видят внутренние символы без `import`, но полностью игнорируются при обычном запуске программы).

```shard
import stl/testing/expectations

use Expect

test "OrderProcessor" {
    use Clock { fun now() -> int = 1700000100 }  // read-only фикстура для всех вложенных тестов

    test "OrderProcessor.submitOrder: spy gateway counts calls" {
        use Seeded:Random(7)                     // mut-реализация создаётся в листовом тесте
        use PaymentGateway {
            inner var int calls = 0
            fun providerName() -> string = "spy"
            mut fun charge(string orderId, int cents) -> string or PaymentError {
                calls++
                return "mock-{orderId}-{calls}"
            }
        }

        val tx = PaymentGateway.charge("ORD-1", 500) or panic("unexpected")
        expect(tx).toBe("mock-ORD-1-1")
    }
}
```

Ключевые особенности тестовой модели:
1. **`immut`-граница вложенного `test`:** любой внешний `mut`-объект и любая внешняя `mut`-capability, объявленная во внешнем `test`, внутри вложенного `test` проецируется как **read-only**. Это гарантирует изоляцию без повторного перезапуска рантайма: один дочерний `test` не сможет испортить общую фикстуру для соседнего.
2. **Изоляция паник и ассертов:** падение проверки или `panic` внутри одного узла не роняет остальные ветки дерева тестов.
3. **Магия `Expect` без рефлексии:** `expect(x).toBe(expected)` использует ambient capability `Compiler.getMyArgumentExpression(0)`, поэтому при падении теста печатает исходные выражения `x` и `expected` прямо из точки вызова.
4. **Стандарт именования:** именуйте ветки по пути символа (`"OrderProcessor"`), а листовые тесты — с полным префиксом (`"OrderProcessor.submitOrder: ..."`), чтобы одиночная строка упавшего теста в консоли читалась без контекста.

---

## Финальный чеклист переключения мышления на Shard

- [ ] Не ищу `class` и `extends`: моделирую данные через `data` (с `val`-полями), поведение через `interface` + короткое `Impl:Interface`, декораторы через `by`, чистые утилиты через `library`.
- [ ] Проверяю оба измерения мутабельности: пишу `mut val` вместо `mut var`, когда ссылка на список не меняется; принимаю read-only `T` в функциях чтения, отдаю `mut T` из фабрик.
- [ ] Использую `List<T>` вместо `RawArray<T>` в прикладном коде.
- [ ] Спускаю системные эффекты и бизнес-сервисы сверху через `use`/`with`/`uses`, не создаю скрытых синглтонов.
- [ ] Выбираю `with Eq<T>` / `with Eq<Concrete>` только там, где политика сравнения принадлежит вызывающему коду, а внутренние инварианты держу на ambient или локальном `use`.
- [ ] Оставляю `inner` для кеша и тестовых spy-моков на краю архитектуры, не вношу его в ядро бизнес-логики.
- [ ] Делю сбои строго на `T?`, узкие послойные `error` (`T or E` + `or`) и `panic("причина")` для багов; вместо немого `!` предпочитаю `?: panic("...")`.
- [ ] Помню про порядок перегрузок `first-match` сверху вниз и лексическую область действия `use`, `revoke` и `select`.

---

**Куда двигаться дальше:**
- Держите под рукой [Настольную шпаргалку и каталог идиом](../cheatsheet/README.md).
- Погрузитесь в детали, подкапотную механику и сквозной проект `OrderEngine` в [Полном учебнике по Shard](../book/README.md).

> [← Глава 6](6_Errors_Collections_And_Strings.md) · [Оглавление](README.md) · [Настольная шпаргалка →](../cheatsheet/README.md)
