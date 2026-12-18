# Глава 5.4. Пространства имён, `import` и `#`-квалификация

> [← Глава 5.3. Лямбды, строки (`List`-подход) и рефлексия вызовов `Compiler`](3_Lambdas_Strings_And_Call_Reflection.md) · [Оглавление книги](../README.md) · [Следующая глава: Конструкция `test`, `*.tests.shard` и `immut`-граница изоляции →](../06_Testing_And_Capstone/1_Builtin_Testing_And_Immut_Isolation.md)

---

## Часть А. Быстрый старт и базовые механики

### Папка = `namespace`
В **Shard** нет объявлений `package ...` или `namespace ... {}` внутри исходного кода. Пространство имён файла определяется **его физическим относительным путём от корня проекта** (или от корня `Shard.Cli/stl/` для стандартной библиотеки):

- файлы в корне проекта (`main.shard`) принадлежат корневому namespace `""`;
- файл `domain/models.shard` принадлежит namespace `domain` (и файловому модулю `domain/models`);
- файл `Shard.Cli/stl/collections/list.shard` принадлежит namespace `stl/collections` (и файловому модулю `stl/collections/list`).

**Ключевое правило видимости:** все файлы, лежащие **в одной папке** (включая `*.tests.shard`), автоматически видят объявления друг друга **без `import`**. При этом дублировать одноимённые символы в одной папке нельзя, а в разных папках одноимённые символы сосуществуют независимо.

### Все формы `import`
Все директивы `import` располагаются **строго в самом начале файла**, до любых объявлений (`data`, `interface`, `error`, `library`, `fun`, `Impl:Iface`, top-level `use`, `test`):

| Форма | Что импортирует |
|---|---|
| `import stl` | Только файлы из папки `stl/` (нерекурсивно) |
| `import stl/*` | `stl` и **все** вложенные подпапки рекурсивно |
| `import stl/collections` | Все файлы в папке `stl/collections` |
| `import stl/collections/*` | `stl/collections` и все подпапки рекурсивно |
| `import stl/collections {list, set}` | Только конкретные файлы `list.shard` и `set.shard` |
| `import stl/collections/list` | Только один файл-модуль `list.shard` |
| `import stl/collections/list as stdlist` | Файл-модуль с псевдонимом `stdlist` (без замусоривания глобальной области) |
| `import services {interfaces, decorators as dec}` | Выборочные файлы, в том числе с псевдонимом для отдельного файла |

### Разрешение конфликтов через `#`
Если два неквалифицированных импорта вносят одноимённый символ (например, `User` из `billing` и `User` из `auth`), простое обращение к `User` вызовет ошибку неоднозначности. Разрешить конфликт можно квалификацией через **`#`** (`namespace#Symbol` или `alias#Symbol`):

```shard
import billing
import auth as a

fun mergeUsers(billing#User b, a#User u) -> string {
    val copy = billing#User::{ id = b.id, name = u.name }
    return "{copy.id}:{copy.name}"
}
```

Квалификатор `#` работает во **всех** позициях имён и типов:
- вызовы функций и библиотек: `ns#parse(...)`, `alias#List::empty<int>()`;
- конструкторы `data`: `domain#Money::{ cents = 100 }`;
- реализации: `services#InMemory:Inventory()`, `services#Inventory { ... }`;
- типы, проверки, `use`/`revoke`/`select`: `domain#OrderError`, `x is billing#User`, `use services#Inventory { ... }`, `select domain#Vip:DiscountRule`.

---

## Часть Б. Нюансы, идиоматика и архитектура

### Почему так устроено: папка как `namespace` и разделение `import` / `use Lib`
> [!IMPORTANT]
> Отказ от ручного `namespace X.Y` внутри файла устраняет рассинхрон между структурой каталогов и логической архитектурой проекта: дерево папок **и есть** карта модулей.
> При этом важно не путать два разных механизма на уровне файла:
> - **`import`** управляет **видимостью модулей** (какие типы, функции и библиотеки из других папок доступны в текущем файле);
> - **top-level `use Library`** (например, `use Expect` в начале тестового файла) раскрывает функции библиотеки внутри файла так, чтобы не писать префикс `Expect::` перед каждым `expect(...)`.

### Под капотом и тонкие углы
1. **Точечные `import` против `import .../*`.** Хотя рекурсивный `import .../*` удобен в точке сборки `main.shard` или для подключения всей `stl/*`, в рабочих модулях предметной области идиоматично писать **точечные импорты** (`import domain`, `import services {interfaces}`): так по шапке файла сразу видно реальные зависимости модуля и нет риска случайного затенения имён при добавлении новой подпапки.
2. **Алиас отключает неквалифицированный импорт.** Если вы написали `import stl/collections/list as stdlist`, символ `List` попадает только под квалификатор `stdlist#List`, не конфликтуя с вашим локальным `List`.
3. **Точечный `import` для пакета — только если в нём есть `.shard`-файлы.** Попытка написать `import emptyDir/*` или указать несуществующий модуль приведёт к ошибке компиляции (`Unknown namespace or empty wildcard import`).
4. **Относительный путь аргумента `Shard.Cli`.** Помните, что при запуске `dotnet run --project Shard.Cli -- ..\examples\order-engine\main.shard` корнем пользовательского проекта становится каталог `examples/order-engine/` (родитель `main.shard`), а `Shard.Cli/stl/` монтируется параллельно под корнем `stl/`. Поэтому импорты в `OrderEngine` выглядят так: `import stl/collections`, `import domain`, `import services`, `import engine`.
5. **Лимит файлов и связность папки.** В репозитории принята дисциплина держать в одной папке не более ~5–6 (максимум 10) тесно связанных файлов, поэтому деление на `domain/`, `services/`, `engine/` естественно ложится на границы `namespace`.

### Идиоматично vs Антипаттерн

| Идиоматично ✓ | Антипаттерн ✗ |
|---|---|
| В рабочих файлах импортировать только нужные папки/файлы: `import domain`, `import stl/string` | В каждом файле проекта копировать `import stl/*` и `import app/*` |
| Держать файлы одного слоя в одной папке (`domain/models.shard`, `domain/errors.shard`, `domain/policies.shard`), не импортируя соседей | Пытаться писать `import domain/models` внутри `domain/policies.shard` |
| При коллизии имён завести алиас `import legacy/pricing as legacy` и обращаться через `legacy#...` | Переименовывать доменные типы в `LegacyPricingOrderDiscountRule` ради обхода конфликта |

### В проекте `OrderEngine`
Посмотрите на карту импортов в [`examples/order-engine/`](../../../../examples/order-engine/main.shard):
- [`domain/models.shard`](../../../../examples/order-engine/domain/models.shard) импортирует только `stl/collections`; [`domain/errors.shard`](../../../../examples/order-engine/domain/errors.shard) вообще не имеет импортов; [`domain/policies.shard`](../../../../examples/order-engine/domain/policies.shard) напрямую использует `Money`, `OrderReceipt` из `models.shard` **без `import`**, так как оба лежат в папке `domain/`.
- [`services/decorators.shard`](../../../../examples/order-engine/services/decorators.shard) не импортирует `services/interfaces.shard` (они в одной папке `services/`), но явно импортирует `domain`.
- [`engine/processor.shard`](../../../../examples/order-engine/engine/processor.shard) импортирует `stl/collections`, `stl/system`, `domain`, `services`, а функции `parseOrder` и `formatOrderError` берёт напрямую от соседей по папке `engine/`.
- [`main.shard`](../../../../examples/order-engine/main.shard) выступает как composition root и импортирует все три слоя (`domain`, `services`, `engine`) и нужные модули `stl/*`.

---

## Практика и самопроверка

1. **Карта видимости.** В папке `billing/` лежат `models.shard`, `tax.shard` и `tax.tests.shard`. В папке `app/` лежит `main.shard`. Какие `import`-директивы нужны в `tax.shard`, а какие — в `main.shard`?
2. **Коллизия символов.** В `v1/pricing.shard` и `v2/pricing.shard` есть функция `calculate(int cents) -> int`. Напишите файл `compare.shard`, который импортирует оба модуля без конфликта и вызывает обе версии функции.
3. **Запрет импортов в середине файла.** Почему компилятор запрещает писать `import stl/string` после объявления `data User { ... }`?

<details>
<summary>Показать решение и разбор</summary>

1. `tax.shard` и `tax.tests.shard` лежат в той же папке `billing/`, поэтому видят объявления `models.shard` (и друг друга при `--test`) **автоматически без `import`**. Импорт понадобится только для внешних модулей (например, `import stl/collections`). В `app/main.shard` для доступа к биллингу нужен `import billing` (или `import billing {models, tax}`).
2. ```shard
   import v1/pricing as v1
   import v2/pricing as v2

   fun diff(int cents) -> int {
       return v2#calculate(cents) - v1#calculate(cents)
   }
   ```
   При желании можно обойтись и без `as`, используя полную квалификацию `v1/pricing#calculate(cents)`, если импортированы оба файла.
3. Расположение всех `import` в шапке файла делает зависимости модуля обозримыми с первых строк и гарантирует, что вся таблица видимых имён в файле едина для всех объявлений (включая взаимно рекурсивные типы и функции внутри файла).

</details>

> [← Глава 5.3. Лямбды, строки (`List`-подход) и рефлексия вызовов `Compiler`](3_Lambdas_Strings_And_Call_Reflection.md) · [Оглавление книги](../README.md) · [Следующая глава: Конструкция `test`, `*.tests.shard` и `immut`-граница изоляции →](../06_Testing_And_Capstone/1_Builtin_Testing_And_Immut_Isolation.md)
