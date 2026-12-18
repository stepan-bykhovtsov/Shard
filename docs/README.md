# Документация Shard

> [Главная](../README.md) · [Архитектура (CODE_DOCS)](../CODE_DOCS.md) · [AGENTS.md](../AGENTS.md)

Каталог `docs/` объединяет пользовательскую спецификацию языка Shard и техническую документацию внутренней архитектуры проекта.

## Язык и стандартная библиотека (`docs/language/`)

- [Справочник языка Shard](language/reference.md) — синтаксис, система типов (`T?`, `mut`, `T or E`), функции и лямбды, интерфейсы и `Impl:Interface`, система capabilities, `library` и `select`, пространства имён и `import`, стандартная библиотека, локальные функции и встроенная конструкция `test`.
- [Стандартные capabilities](language/standard-capabilities.md) — системные эффекты (`System`, `Console`, `Clock`, `Random`, `TestRunner`) и встроенные политики значений / рефлексии (`Eq<T>`, `Hash<T>`, `Ord<T>`, `Display<T>`, `Compiler`), правила `==`/`!=` и `===`/`!==`, а также их применение в STL.

## Архитектура кодовой базы (`docs/architecture/`)

- [Пайплайн, лексер, AST и парсер](architecture/compiler-pipeline-and-ast.md)
- [Семантический анализ и система типов](architecture/semantics-and-type-system.md)
- [Генерация C# кода и рантайм](architecture/codegen-csharp.md)
- [CLI-раннер и стандартная библиотека (STL)](architecture/cli-and-stl.md)
- [Плагин для IntelliJ IDEA](architecture/intellij-plugin.md)
- [Тестирование и верификация](architecture/tests-and-verification.md)
