# TODO: Пространства имён и модульная система (`namespace` vs `package`)

## 1. Мотивация и текущая проблема

Сейчас весь проект компилируется в единую глобальную таблицу символов (`SymbolTable`) и транслируется в единый C#-неймспейс `namespace ShardApp;`:
- Все типы, функции и библиотеки (`String`, `RawArrays`, `Console`, `Random`, пользовательские типы) живут в общем плоском пространстве имён — любая коллизия имён перезаписывает символ в `SymbolTable`.
- `ShardCliRunner` и `ShardTestHarness` автоматически подгружают **все** `*.shard` файлы из `Shard.Cli/stl/` и целевого каталога без изоляции и явных импортов.
- По мере роста STL (`collections`, `string`, `system`, `util`, в перспективе `io`, `math`, `net`, `testing`) и пользовательских проектов нужна явная структура модулей, импортов и области видимости.

---

## 2. Варианты дизайна: `namespace` vs `package`

### Вариант A: `namespace` (логические пространства имён, стиль C# / C++)
- Вверху файла (опционально file-scoped):
  ```shard
  namespace shard.collections
  ```
- Привязка к структуре каталогов **рекомендательная**, не жёсткая; несколько файлов вносят символы в один `namespace` (или один файл может иметь вложенные блоки `namespace foo { ... }`).
- Импорт:
  ```shard
  import shard.collections.*
  import shard.collections.RawArray
  import shard.collections.List as ShardList
  ```
- **Плюсы:**
  - Прямой 1:1 маппинг на C# `namespace` и `using` в CodeGen.
  - Гибкость для небольших проектов и однофайловых скриптов (файл без `namespace` попадает в корневой/глобальный или проектный неймспейс).
- **Минусы:**
  - Без соглашения о структуре каталогов сложнее быстро находить файл по имени символа без индексации всего проекта.

### Вариант B: `package` (пакеты, привязанные к дереву файлов, стиль Kotlin / Go)
- Заголовок файла:
  ```shard
  package shard.collections
  ```
- Каждый файл принадлежит ровно одному пакету; структура подкаталогов (например, `stl/collections/` ↔ `shard.collections`) задаёт путь пакета (по аналогии с Kotlin/Java или Go).
- **Плюсы:**
  - Дисциплина структуры репозитория и STL из коробки; проще для IntelliJ PSI-резолвинга и инкрементальной сборки.
- **Минусы:**
  - Строже для быстрых примеров и одиночных `.shard`-файлов (если требовать строгое соответствие пути).

### Рекомендация для Shard
Использовать **`namespace` с file-scoped синтаксисом** (`namespace shard.collections`) как логическую единицу + опциональное правило проекта/линтера на соответствие каталогу (как в C#). Это сочетает простоту скриптов, органичный маппинг на C# и чистую иерархию STL (`shard.system`, `shard.collections`, `shard.string`, `shard.util`).

---

## 3. Предлагаемый синтаксис и семантика

### Объявление и импорты
```shard
namespace app.services

import shard.system.*
import shard.collections.RawArrays
import shard.string.String as Str
```
- **Квалифицированные имена в выражениях и типах:** `shard.collections.RawArray<int>` или `shard.string.String::fromInt(42)` — нужно разграничить в парсере доступ к пакету/неймспейсу (`.`) и доступ к члену типа/значения.
- **Алиасы:** `import X as Y` решает конфликты одноимённых типов из разных пространств имён.
- **Авто-импорт (prelude):** базовые примитивы (`int`, `double`, `string`, `bool`, `char`, `void`) и при необходимости `shard.system` / `shard.string` могут импортироваться неявно или через явный prelude.

### Взаимодействие с ключевыми конструкциями Shard
1. **Capabilities (`use`, `with`, `uses`, `revoke`):**
   - Ключом в `CapabilityContainer` должно стать **полное квалифицированное имя интерфейса** (FQN: `shard.system.ConsoleOutput`), а не короткое имя строки! Это исключит коллизию двух разных интерфейсов `Logger` из разных пространств имён.
   - При этом `use ConsoleOutput` и `with ConsoleOutput` разрешают короткое имя через активные `import` текущего файла.
2. **Реализации (`Impl:Interface`):**
   - Реализация может находиться в другом `namespace`, чем реализуемый `interface` (`namespace app; import shard.system.Clock; Custom:Clock { ... }`).
   - Внутри `SymbolTable` ключ реализации становится `(ImplFQN, InterfaceFQN)`.
3. **Ошибки (`error`):**
   - `error` объявляется на уровне `namespace`, импортируется как тип; варианты `Error.Variant` по-прежнему живут в пространстве имён самого `error`.
4. **Видимость (на будущее / этап 2):**
   - По умолчанию `public` в рамках модуля/пространства или ввести модификатор `internal` (видим внутри сборки/корня проекта) и `private` (видим внутри файла).

---

## 4. Целевая раскладка STL

| Файл | Предлагаемый `namespace` | Содержимое |
|---|---|---|
| `stl/system/clock.shard` | `shard.system` | `Clock` |
| `stl/system/console.shard` | `shard.system` | `ConsoleInput`, `ConsoleOutput`, `Console` |
| `stl/system/system.shard` | `shard.system` | `System` |
| `stl/collections/array.shard` | `shard.collections` | `RawArray<T>`, `RawArrays` |
| `stl/collections/list.shard` | `shard.collections` | `List<T>`, `Array<T>:List<T>`, `Lists` |
| `stl/string/string.shard` | `shard.string` | `String` |
| `stl/util/random.shard` | `shard.util` | `Random`, `Seeded:Random`, `Clocked:Random` |

---

## 5. План реализации по компонентам

1. **Lexer / Parser (`Shard.Compiler`):**
   - Добавить ключевые слова `namespace` (или `package`) и `import`.
   - Добавить поля `Namespace` и `Imports` в `CompilationUnit` (`AstBase.cs`).
2. **Semantics (`SymbolTable`, `Scope`):**
   - Ввести `SymbolResolver` с резолвингом коротких имён с учётом текущего `namespace`, явных `import` (включая `as`-алиасы и `.*`) и FQN.
   - Перевести ключи в `SymbolTable`, `CapabilityContainer` и `ShardType` на FQN (отделяя `Namespace` от `ShortName`).
3. **CodeGen (`ShardCSharpEmitter`):**
   - Группировать декларации по `namespace` и эмиттить соответствующие C#-неймспейсы (или корневой `ShardApp` для файлов без `namespace`), используя полные или импортированные имена, избегая конфликтов.
   - В `ShardRuntimeSupportEmitter` генерировать `ShardUnit`, `ShardResult`, `ShardPanicException` в общем корневом неймспейсе `Shard.Runtime` (или `ShardApp.Runtime`), а `__RuntimeConsole` / `__RuntimeClock` / `__RuntimeSystem` привязывать к FQN интерфейсов `shard.system.*`.
4. **IntelliJ Plugin (`Shard.IntelliJ`):**
   - Обновить лексер и PSI-дерево для `namespace`/`import`, поддержать разрешение ссылок (`PsiReference`) по импортам и автодополнение имён из других пространств имён.

---

## 6. Вопросы на согласование перед реализацией

1. Выбор ключевого слова и модели: **`namespace`** (логический, как в C#) или **`package`** (привязка к структуре папок, как в Kotlin)?
2. Нужен ли неявный prelude (например, автоматический импорт `shard.system` и `shard.string`), или все STL-модули должны импортироваться явно?
3. Ограничиваем ли первый этап одним file-scoped объявлением `namespace a.b.c` на файл, и какие модификаторы видимости (`internal` / `private`) нужны сразу?
