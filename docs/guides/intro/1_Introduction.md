# Глава 1. Зачем ещё один язык: мир без классов, синглтонов и скрытых исключений

> [Оглавление](README.md) · [Следующая глава: Типы, null и мутабельность →](2_Types_Nullability_And_Mutability.md)

На первый взгляд **Shard** похож на гибрид Kotlin и C#: знакомые `val`/`var`, фигурные скобки, строковая интерполяция `"Hello, {name}"`, компиляция в C# / `.NET 10`. Но если писать на нём как на «упрощённом C#», компилятор начнёт сопротивляться на каждом шагу.

Shard убирает сразу три привычных источника скрытой сложности:
1. **Классы и наследование реализации** — вместо них чёткое деление на `data`, `interface`, `Impl:Interface` и `library`.
2. **Неконтролируемые мутации и глобальное состояние** — вместо них двумерная мутабельность (`val`/`var` × `mut`) и система capabilities.
3. **Исключения для ожидаемых отказов** — вместо `try/catch` триада `T?`, `T or E` и `panic`.

---

## Точка входа: никаких глобальных `Console` и `DateTime.Now`

В C# или Java любой метод в глубине стека может вызвать `Console.WriteLine` или `DateTime.UtcNow`. В Shard глобальных синглтонов нет: внешние эффекты приходят в `main(System sys)` и спускаются вниз явно:

```shard
import stl/system

fun greet(string name) with ConsoleOutput {
    ConsoleOutput.writeLine("Hello, {name}!")
}

fun main(System sys) {
    use sys.console
    greet("Shard")
}
```

Что здесь важно:
- `use sys.console` кладёт `Console` в контекст текущего блока. Поскольку `Console : ConsoleInput, ConsoleOutput`, функция с требованием `with ConsoleOutput` получает нужный интерфейс автоматически.
- Если убрать `use sys.console`, код **не скомпилируется**: компилятор не позволит вызывать ввод-вывод «втихую».
- Возможные сигнатуры `main`: `fun main(System sys)` (возврат `void` или `int`), `fun main()` или с capabilities (`Console`, `ConsoleOutput`, `ConsoleInput`, `Clock`).

---

## Папка = `namespace`, файл ≠ граница видимости

В C# и Java имя `namespace` / `package` пишут руками в каждом файле, и файл может лежать в другой папке. В Shard всё жёстче и проще:

- **Относительный путь к папке** от корня проекта и есть `namespace` (корень проекта — `""`, папка `domain/models.shard` — `domain`).
- Все `.shard`-файлы в **одной папке видят друг друга без `import`**. Разделяйте крупные модули на несколько файлов внутри одной папки — они автоматически образуют единое пространство имён.
- `import` нужен только для подключения **других** папок или файлов, и пишется строго в начале файла:

```shard
import stl/collections             // всё из папки stl/collections (нерекурсивно)
import stl/*                       // stl и все вложенные подпапки рекурсивно
import stl/collections {list, set} // только list.shard и set.shard
import stl/collections/list as lst // алиас для разрешения конфликтов
```

При коллизии имён используйте квалификатор `#`: `lst#List::empty<int>()` или `domain#Money::{ cents = 100 }`.

---

## Быстрый старт через `Shard.Cli`

Компилятор и раннер запускаются из корня репозитория (`Shard/`):

```powershell
# Сгенерировать C#, собрать и запустить программу
dotnet run --project Shard.Cli -- main.shard

# Посмотреть разобранные токены/AST без запуска
dotnet run --project Shard.Cli -- --ast main.shard

# Запустить встроенные тесты (*.tests.shard + блоки test)
dotnet run --project Shard.Cli -- --test ..\examples\order-engine
```

> [!NOTE]
> Относительные пути `Shard.Cli` резолвит относительно каталога `Shard.Cli/`. Поэтому для проекта вне `Shard.Cli/` (как `examples/order-engine/`) указывайте `..\examples\order-engine\...` или абсолютный путь.

---

> [Оглавление](README.md) · [Следующая глава: Типы, null и мутабельность →](2_Types_Nullability_And_Mutability.md)
