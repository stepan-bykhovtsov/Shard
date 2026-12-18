# Семантический анализ и система типов (`Shard.Compiler/Semantics/`)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · Семантика · [CodeGen](codegen-csharp.md) · [CLI и STL](cli-and-stl.md) · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

> [!NOTE]
> Модуль `Shard.Compiler/Semantics/` находится в рефакторинге на ветке `semantics-refactor`. После её слияния списки файлов, разбиение крупных анализаторов и ссылки на символы будут обновлены по финальному состоянию кода.

## 1. Таблица символов и представления типов

- [`ModulePathHelper.cs`](../../Shard.Compiler/Semantics/ModulePathHelper.cs) & [`UnitImportScope.cs`](../../Shard.Compiler/Semantics/UnitImportScope.cs):
  - Папка файла задаёт его namespace (`stl/collections/list.shard` -> namespace `stl/collections`, модульный путь `stl/collections/list`, каноническое имя `ns#Name`).
  - `ModuleRegistry` и `UnitImportScope` обеспечивают взаимную видимость файлов одного namespace без `import`, разрешают все формы `import` (`ns`, `ns/*`, `ns {a, b}`, `ns/file`, `as alias`), `#`-квалификацию, top-level директивы `use <Library>` / `use <Impl>:<LibraryInterface>` (область действия — текущий файл) и диагностируют неоднозначность при конфликте имён.
- [`ISymbolTable.cs`](../../Shard.Compiler/Semantics/ISymbolTable.cs) & [`SymbolTable.cs`](../../Shard.Compiler/Semantics/SymbolTable.cs):
  - Хранит глобальные словари по каноническим ключам (`ns#Name` для не-корневых модулей): `Interfaces`, `Libraries`, `DataTypes`, `Functions`, `Implementations`, `Errors`, а также `Tests`.
  - **Ключи реализаций и библиотек:**
    - `ImplementationDecl` регистрируется под ключом `ImplKey(ImplName, InterfaceName)` = `"Impl:Interface"` (и в `_implementationsByKey`).
    - `LibraryDecl` регистрируется через `LibraryKey(lib)`: `"Lib:Interface"` для библиотек с интерфейсом и `"Lib"` для самостоятельных библиотек (`library List`). В одном namespace разрешены одноимённые `interface` и `library` — выбор при разрешении зависит от контекста (`::` -> библиотека/library-interface, `.` и типы -> интерфейс).
  - Поиск по иерархии интерфейсов и делегациям:
    - `GetInterfaceClosure`, `GetAtomicParts`, `CanCastUp`, `GetAllInterfaceMethods`, `GetAllInterfaceFields`, `FindField`, `FindMethod`.
    - `ResolveStaticLibrary` (учитывает `ImplRefExpr` вида `Fast:Math`, активный `select` для `IdentifierExpr`, а также самостоятельные библиотеки), `FindLibraryMethod` (включая цепочку `by`), `FindLibraryField`.
  - Побочные таблицы аннотаций семантики (по `ReferenceEqualityComparer`): `ExprTypes`, `ResolvedTypeRefs`, `ResolvedExprSymbols`, `ResolvedCallTargets`, `OrElseResolutions`, `NarrowedIdentifiers`, `StaticCallTypeArgs`, `CallTypeArgs`, `EqualityResolutions`, `UsedAmbientKeys`, а также таблица метаданных манглинга перегрузок `_functionMangleInfos` (`GetFunctionMangleInfo`) и перегрузки верхнего уровня `FunctionOverloads`.
- [`ShardType.cs`](../../Shard.Compiler/Semantics/ShardType.cs):
  - Варианты: `UnknownType`, `NullType`, `VoidType`, `NeverType`, `NamedType(Name, IsNullable, IsMutable, TypeArgs)`, `ImplType(ImplName, InterfaceName, IsNullable, IsMutable, TypeArgs)`, `ErrorUnionType`, `ErrorFamilyType`, `ErrorVariantType`, `FunctionType`.
  - `ToCapabilityKey()` — формирует канонический ключ capability (например `Eq<int>`, `Iterable<MapEntry<string, int>>`, с сохранением модификаторов на типовых аргументах при необходимости).

---

## 2. Поток анализа и области видимости

- [`ShardSemanticAnalyzer.cs`](../../Shard.Compiler/Semantics/ShardSemanticAnalyzer.cs) — точка входа `Analyze(units)`:
  - Проверяет дубликаты имён среди функций/типов/реализаций.
  - Разбирает `InterfaceDecl` (в т. ч. запрещает `mut`/`var` в `library interface`), `LibraryDecl` (запрещает `inner`, `var`, `mut`, `mut fun`, проверяет валидность `by Base:LibInterface`, полноту реализации интерфейса и инициализаторы `val`-полей), `DataDecl`, `ErrorDecl`, `FunctionDecl` (подсевает ambient capabilities), `ImplementationDecl` и верхнеуровневые `TestDecl`.
- [`SemanticScope.cs`](../../Shard.Compiler/Semantics/SemanticScope.cs):
  - Иерархия лексических скоупов: локальные переменные (`_declaredTypes`, `_isVarBindings`, `_isInnerBindings`, `_isMemberField`), smart-cast сужения (`_narrowedTypes`), параметры типа (`_typeParams`), методы текущей реализации (`Methods`), контейнер capabilities (`Capabilities`), текущий `select` (`_selectedLibraries`), контекст функции (`CurrentFunctionReturnType`, `ErrorVarType`, `IsInsideImpl`, `IsInsideMutableMethod`) и `immut`-граница `test` (`_isTestBoundary`, `CreateTestBoundaryChild()`, проецирующая внешние `mut`-значения и capabilities через `ForkReadOnly()` в read-only и запрещающая изменение внешних `var`).
- [`ImplementationAnalyzer.cs`](../../Shard.Compiler/Semantics/ImplementationAnalyzer.cs):
  - Проверяет `Impl:Interface`: арность интерфейса, ограничения параметров типа, `uses`-зависимости (включая `inner uses mut`), `by`-делегирование целиком и по отдельным интерфейсам (`Interface by expr`), конструкторы полей, соответствие мутабельности (`mut fun` vs `fun`), полноту методов и полей интерфейса.
  - В обычном (не-`mut`) методе `this` и не-`inner` поля/`uses`-зависимости проецируются как read-only.

---

## 3. Типизация выражений, совместимость и дженерики

- [`ExpressionTypeAnalyzer.cs`](../../Shard.Compiler/Semantics/ExpressionTypeAnalyzer.cs):
  - Анализирует все AST-выражения с пробросом ожидаемого типа (`AnalyzeExprWithExpected`) для `null`, пустых массивов `[]`, тернарных `if` (`IfExpr`), блок-выражений (`BlockExpr`) и лямбд (`LambdaExpr` с выводом типов параметров из целевого `FunctionType`).
  - Разрешает `==`/`!=` через поиск `Eq<T>` (записывая `EqualityResolution` и отмечая использованные ambient defaults), а `===`/`!==` — только для ссылочных типов.
  - Проверяет `!` (требует `T?`, распаковывает в `T`), `!!` (требует `T or E`, распаковывает в `T`), индексацию `target[key]` (`RawArray<T>` или любой тип с методом `get(K)`), вызовы `Lib:Interface::member(...)` и выбранного через `select` `Interface::member(...)`, анонимные реализации `AnonImplExpr`, проверки `is`/`as`.
- [`TypeCompatibility.cs`](../../Shard.Compiler/Semantics/TypeCompatibility.cs):
  - Присваивание, ковариация/модификаторы `mut -> readonly`, `T -> T?`, `null -> T?`, `ErrorVariant -> ErrorFamily`, апкасты `as` (запрет даункастов и `readonly -> mut`), ограничения type parameters.
- [`GenericTypeSubstitution.cs`](../../Shard.Compiler/Semantics/GenericTypeSubstitution.cs):
  - `BuildTypeMap`, `ValidateConstraints` / `CheckConstraints`, `Substitute`, `InferTypeArgs` (включая вывод `V` из ограничений вида `T: Collection<V>` методом неподвижной точки по иерархии интерфейсов), а также `BuildMemberTypeMap` — строит карту подстановки типовых параметров для `Data`, `Interface` (обходя цепочку базовых интерфейсов, например `Map<string, int>` -> `Iterable<MapEntry<string, int>>`) и `Impl:Interface`.
- [`OverloadResolver.cs`](../../Shard.Compiler/Semantics/OverloadResolver.cs):
  - Нормализация сигнатур (`BuildSignatureKey`, `MatchesInterfaceContract`, `MatchesInterfaceContractForTarget`), выбор первой подходящей перегрузки сверху вниз (`SelectFirstMatchingOverload`, `TryMatchCandidate`, `CanAcceptDeferredArgs`) и диагностика дублей/затенения (`CheckOverloadDuplicateAndShadowing`).

---

## 4. Capabilities, `select`, null-safety, ошибки и циклы

- [`CapabilityContainer.cs`](../../Shard.Compiler/Semantics/CapabilityContainer.cs) & [`CapabilityValidation.cs`](../../Shard.Compiler/Semantics/CapabilityValidation.cs):
  - Хранит активные провайдеры с замыканием подинтерфейсов (`Parts`) и флагом `IsMutable`.
  - `TryUse`: заменяет тот же ключ, запрещает частичное перекрытие с другим активным композитным интерфейсом, сбрасывает `_revokedParts`.
  - `TryRevoke`: удаляет точный ключ или запрещает частичный отзыв подинтерфейса композита.
- [`AmbientCapabilities.cs`](../../Shard.Compiler/Semantics/AmbientCapabilities.cs):
  - Автоматические стандартные capabilities (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`) для примитивов (`int`, `double`, `string`, `bool`, `char`), `data`-классов и `error`-типов; дополнительно разрешает `Eq<T?>` при наличии `Eq<T>`.
- [`StatementAnalyzer.cs`](../../Shard.Compiler/Semantics/StatementAnalyzer.cs):
  - Запрещает `test` вне верхнего уровня файла и вне других `test`; проверяет локальные `fun`.
  - `use`, `revoke`, `select` (проверяет, что цель является `Lib:LibraryInterface` и связывает имя интерфейса с полным ключом библиотеки в `SemanticScope`).
  - Составное присваивание по индексу `target[key] += v` / `target[key] = v` через `set(K, V)` + `get(K)`.
  - `AnalyzeForIn` / `ResolveForInPlan`: поддерживает `RawArray<T>`, `string`, любой `Iterable<T>` / тип с `iterator()` (проверяет `hasNext() -> bool`, `next()`, мутабельность и capabilities) и прямой `mut Iterator<T>`.
- [`FlowNarrowing.cs`](../../Shard.Compiler/Semantics/FlowNarrowing.cs):
  - Извлекает позитивные/негативные сужения из `x is [not] null`, `x == null` / `!= null`, `x is [not] Error.Variant`, а также комбинирует их через `&&`/`||`.
  - Используется в `IfStmt`, `WhileStmt` и `IfExpr`, включая post-exit narrowing после ветвей с `AlwaysExits` (`return` / `panic`).
- [`OrElseAnalyzer.cs`](../../Shard.Compiler/Semantics/OrElseAnalyzer.cs):
  - Классифицирует правую часть `or` в одно из 6 разрешений: `PropagateError`, `WrapVariant`, `EarlyReturn`, `Fallback`, `ToNull`, `Panic`.
- [`ReturnValidator.cs`](../../Shard.Compiler/Semantics/ReturnValidator.cs) & [`StringBuiltins.cs`](../../Shard.Compiler/Semantics/StringBuiltins.cs):
  - Валидация аргументов вызовов, возвратов из функций/лямбд и сигнатуры встроенных методов `string`.
- [`Diagnostic.cs`](../../Shard.Compiler/Semantics/Diagnostic.cs) & [`DiagnosticSink.cs`](../../Shard.Compiler/Semantics/DiagnosticSink.cs):
  - Модель диагностик (`DiagnosticSeverity`, `SourceSpan`) и накопитель ошибок/предупреждений.
