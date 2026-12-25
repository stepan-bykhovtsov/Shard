# Семантический анализ и система типов (`Shard.Compiler/Semantics/`)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · Семантика · [CodeGen](codegen-csharp.md) · [CLI и STD](cli-and-std.md) · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

## 1. Таблица символов и представления типов

- [`ModulePathHelper.cs`](../../Shard.Compiler/Semantics/Symbols/ModulePathHelper.cs) & [`UnitImportScope.cs`](../../Shard.Compiler/Semantics/Symbols/UnitImportScope.cs):
  - Папка файла задаёт его namespace (`std/collections/list.shard` -> namespace `std/collections`, модульный путь `std/collections/list`, каноническое имя `ns#Name`).
  - `ModuleRegistry` и `UnitImportScope` обеспечивают взаимную видимость файлов одного namespace без `import`, разрешают все формы `import` (`ns`, `ns/*`, `ns {a, b}`, `ns/file`, `as alias`), `#`-квалификацию, top-level директивы `use <Library>` / `use <Impl>:<LibraryInterface>` (область действия — текущий файл) и диагностируют неоднозначность при конфликте имён.
- [`ISymbolTable.cs`](../../Shard.Compiler/Semantics/Symbols/ISymbolTable.cs) & [`SymbolTable.cs`](../../Shard.Compiler/Semantics/Symbols/SymbolTable.cs):
  - Хранит глобальные словари по каноническим ключам (`ns#Name` для не-корневых модулей): `Interfaces`, `Libraries`, `DataTypes`, `Functions`, `Implementations`, `Errors`, а также `Tests` (`RegisteredTest`).
  - **Ключи реализаций и библиотек:**
    - `ImplementationDecl` регистрируется под ключом `ImplKey(ImplName, InterfaceName)` = `"Impl:Interface"` (и в `_implementationsByKey`).
    - `LibraryDecl` регистрируется через `LibraryKey(lib)`: `"Lib:Interface"` для библиотек с интерфейсом и `"Lib"` для самостоятельных библиотек (`library List`). В одном namespace разрешены одноимённые `interface` и `library` — выбор при разрешении зависит от контекста (`::` -> библиотека/library-interface, `.` и типы -> интерфейс).
  - Побочные таблицы аннотаций семантики (по `ReferenceEqualityComparer`): `ExprTypes`, `ResolvedTypeRefs`, `ResolvedExprSymbols`, `ResolvedCallTargets`, `OrElseResolutions`, `NarrowedIdentifiers`, `StaticCallTypeArgs`, `CallTypeArgs`, `EqualityResolutions`, `UsedAmbientKeys`, а также таблица метаданных манглинга перегрузок (`GetFunctionMangleInfo`) и `FunctionOverloads`.
- Вспомогательные модули таблицы символов:
  - [`SymbolTablePreparation.cs`](../../Shard.Compiler/Semantics/Symbols/SymbolTablePreparation.cs) — подготовка `ModuleRegistry`, разрешение импортов/алиасов по `CompilationUnit` и пересборка индексов символов.
  - [`SymbolHierarchyResolver.cs`](../../Shard.Compiler/Semantics/Symbols/SymbolHierarchyResolver.cs) — обход иерархии интерфейсов и делегаций: `GetInterfaceClosure`, `GetAtomicParts`, `CanCastUp`, `GetAllInterfaceMethods`, `GetAllInterfaceFields`, `FindField`, `GetMethodOverloads`.
  - [`FunctionMangleBuilder.cs`](../../Shard.Compiler/Semantics/Symbols/FunctionMangleBuilder.cs) — расчёт `FunctionMangleInfo(OverloadIndex, DisambiguatingOwner)` для перегруженных функций и методов реализаций.
- [`ShardType.cs`](../../Shard.Compiler/Semantics/Types/ShardType.cs):
  - Варианты: `UnknownType`, `NullType`, `VoidType`, `NeverType`, `NamedType(Name, IsNullable, IsMutable, TypeArgs)`, `ImplType(ImplName, InterfaceName, IsNullable, IsMutable, TypeArgs)`, `ErrorUnionType`, `ErrorFamilyType`, `ErrorVariantType`, `FunctionType`.
  - `ToCapabilityKey()` — формирует канонический ключ capability (например `Eq<int>`, `Iterable<MapEntry<string, int>>`, с сохранением модификаторов на типовых аргументах при необходимости).

---

## 2. Поток анализа и области видимости

- [`ShardSemanticAnalyzer.cs`](../../Shard.Compiler/Semantics/ShardSemanticAnalyzer.cs) (реализует [`ISemanticAnalyzer`](../../Shard.Compiler/Semantics/ISemanticAnalyzer.cs)) — точка входа `Analyze(units)`:
  - Проверяет дубликаты имён среди функций/типов/реализаций.
  - Разбирает `InterfaceDecl` (в т. ч. запрещает `mut`/`var` в `library interface`), `LibraryDecl` (запрещает `inner`, `var`, `mut`, `mut fun`, проверяет валидность `by Base:LibInterface`, полноту реализации интерфейса и инициализаторы `val`-полей), `DataDecl`, `ErrorDecl`, `FunctionDecl` (подсевает ambient capabilities), `ImplementationDecl` и верхнеуровневые `TestDecl`.
- [`SemanticScope.cs`](../../Shard.Compiler/Semantics/SemanticScope.cs):
  - Иерархия лексических скоупов: локальные переменные (`_declaredTypes`, `_isVarBindings`, `_isInnerBindings`, `_isMemberField`), smart-cast сужения (`_narrowedTypes`), параметры типа (`_typeParams`), методы текущей реализации (`Methods`), контейнер capabilities (`Capabilities`), текущий `select` (`_selectedLibraries`), контекст функции (`CurrentFunctionReturnType`, `ErrorVarType`, `IsInsideImpl`, `IsInsideMutableMethod`) и `immut`-граница `test` (`_isTestBoundary`, `CreateTestBoundaryChild()`, проецирующая внешние `mut`-значения и capabilities через `ForkReadOnly()` в read-only и запрещающая изменение внешних `var`).
- [`ImplementationAnalyzer.cs`](../../Shard.Compiler/Semantics/Statements/ImplementationAnalyzer.cs):
  - Проверяет `Impl:Interface`: арность интерфейса, ограничения параметров типа, `uses`-зависимости (включая `inner uses mut`), `by`-делегирование целиком и по отдельным интерфейсам (`Interface by expr`), конструкторы полей, соответствие мутабельности (`mut fun` vs `fun`), полноту методов и полей интерфейса.
  - В обычном (не-`mut`) методе `this` и не-`inner` поля/`uses`-зависимости проецируются как read-only.

---

## 3. Типизация выражений, совместимость и дженерики

[`ExpressionTypeAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/ExpressionTypeAnalyzer.cs) выступает тонким фасадом, координирующим специализированные анализаторы выражений:

- [`ExpressionAccessAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/ExpressionAccessAnalyzer.cs) — идентификаторы, `#`-квалифицированные ссылки (`QualifiedRefExpr`), `ImplRefExpr`, `AnonImplExpr`, `GenericRefExpr`, доступ к членам (`.`) и индексация (`target[key]`).
- [`CallExpressionAnalyzer.cs`](../../Shard.Compiler/Semantics/Calls/CallExpressionAnalyzer.cs) & [`CallInferenceAnalyzer.cs`](../../Shard.Compiler/Semantics/Calls/CallInferenceAnalyzer.cs) — диспетчеризация вызовов, выбор перегрузок, вывод типовых аргументов (в т. ч. с учётом ожидаемого типа `AnalyzeCallWithExpected` и ограничений вида `T: Collection<V>`), проверка `with`-capabilities и функциональных значений.
- [`MemberAndStaticCallAnalyzer.cs`](../../Shard.Compiler/Semantics/Calls/MemberAndStaticCallAnalyzer.cs) & [`StaticAndObjectInitAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/StaticAndObjectInitAnalyzer.cs) — вызовы методов экземпляров и библиотек (`Lib:Interface::member(...)` и выбранного через `select` `Interface::member(...)`), статический доступ `::` и конструирование `Data::{ ... }`.
- [`OperatorAndCastAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/OperatorAndCastAnalyzer.cs) — унарные/постфиксные операторы (`!`, `++`, `--`), бинарные операторы (включая `==`/`!=` через `Eq<T>`, `===`/`!==` для ссылок, `?:`), `is [not]` и `as`.
- [`CollectionAndControlExprAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/CollectionAndControlExprAnalyzer.cs) — интерполяция строк, `error`, лямбды с пробросом ожидаемого `FunctionType`, `ReturnExpr`, `BlockExpr`, `IfExpr` и литералы массивов `[]`.
- [`MatchAndPatternAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/MatchAndPatternAnalyzer.cs) — фасад для `match`, pattern `is`, контекстных вариантов и членов enum/union, делегирующий подмодулям в `Expressions/Patterns/`: [`VariantMemberAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/Patterns/VariantMemberAnalyzer.cs), [`PatternMatcher.cs`](../../Shard.Compiler/Semantics/Expressions/Patterns/PatternMatcher.cs) и [`PatternExhaustivenessChecker.cs`](../../Shard.Compiler/Semantics/Expressions/Patterns/PatternExhaustivenessChecker.cs).
- [`TypeCompatibility.cs`](../../Shard.Compiler/Semantics/Types/TypeCompatibility.cs):
  - Присваивание, ковариация/модификаторы `mut -> readonly`, `T -> T?`, `null -> T?`, `ErrorVariant -> ErrorFamily`, апкасты `as` (запрет даункастов и `readonly -> mut`), ограничения type parameters.
- [`GenericTypeSubstitution.cs`](../../Shard.Compiler/Semantics/Types/GenericTypeSubstitution.cs) & [`TypeArgumentHelper.cs`](../../Shard.Compiler/Semantics/Types/TypeArgumentHelper.cs):
  - `BuildTypeMap`, `ValidateConstraints` / `CheckConstraints`, `Substitute`, `InferTypeArgs` (включая вывод `V` из ограничений вида `T: Collection<V>` методом неподвижной точки по иерархии интерфейсов), `BuildMemberTypeMap` и `ResolveTypeArgs` / `ValidateAndBuildTypeMap`.
- [`OverloadResolver.cs`](../../Shard.Compiler/Semantics/Calls/OverloadResolver.cs):
  - Нормализация сигнатур (`BuildSignatureKey`, `MatchesInterfaceContract`, `MatchesInterfaceContractForTarget`), выбор первой подходящей перегрузки сверху вниз (`SelectFirstMatchingOverload`, `TryMatchCandidate`, `CanAcceptDeferredArgs`) и диагностика дублей/затенения (`CheckOverloadDuplicateAndShadowing`).

---

## 4. Capabilities, `select`, null-safety, ошибки и циклы

- [`CapabilityContainer.cs`](../../Shard.Compiler/Semantics/Capabilities/CapabilityContainer.cs) ([`ICapabilityContainer.cs`](../../Shard.Compiler/Semantics/Capabilities/ICapabilityContainer.cs)), [`CapabilityValidation.cs`](../../Shard.Compiler/Semantics/Capabilities/CapabilityValidation.cs) & [`CapabilityCheckHelper.cs`](../../Shard.Compiler/Semantics/Capabilities/CapabilityCheckHelper.cs):
  - Хранит активные провайдеры с замыканием подинтерфейсов (`Parts`) и флагом `IsMutable`.
  - `TryUse` (замена точного ключа, запрет частичного перекрытия с композитом, сброс `_revokedParts`), `TryRevoke`, проверка `with`-требований (`CheckRequiredCapabilities`) и подсевание implicit capabilities (`FindOrSeedCapability`).
- [`CapabilityStatementAnalyzer.cs`](../../Shard.Compiler/Semantics/Capabilities/CapabilityStatementAnalyzer.cs):
  - Семантика инструкций `use` (включая анонимный блок `use Interface { ... }`), `revoke` и `select` (связывает интерфейс с выбранной `Lib:LibraryInterface` в `SemanticScope`).
- [`AmbientCapabilities.cs`](../../Shard.Compiler/Semantics/Capabilities/AmbientCapabilities.cs) & [`CodecSynthesizability.cs`](../../Shard.Compiler/Semantics/Capabilities/CodecSynthesizability.cs):
  - Автоматические стандартные capabilities (`Eq`, `Hash`, `Ord`, `Display`, `Compiler`, а также структурные `Encode<T>` / `Decode<T>`) для примитивов (`int`, `double`, `string`, `bool`, `char`), `data`-классов (для `Encode`/`Decode` — включая вложенные, рекурсивные и generic с проверкой достижимости полей, `T?`, `List<T>`, `Set<T>`, `Map<K, V>` и `Iterable<T>` для `Encode`) и `error`-типов; дополнительно разрешает `Eq<T?>` при наличии `Eq<T>`.
- [`ConcurrencyValidator.cs`](../../Shard.Compiler/Semantics/Capabilities/ConcurrencyValidator.cs) & [`FreeIdScanner.cs`](../../Shard.Compiler/Semantics/Capabilities/FreeIdScanner.cs):
  - Проверки `immut`-границ (`TaskScope.spawn`, `Threads.spawn`), запрет захвата мутабельных переменных/capabilities и типов с `inner`-состоянием в `Shared<T>`, `Channel<T>` и `Threads.spawn`. `FreeIdScanner` вынесен для обхода свободных идентификаторов и `this`.
- [`StatementAnalyzer.cs`](../../Shard.Compiler/Semantics/Statements/StatementAnalyzer.cs), [`MutabilityValidator.cs`](../../Shard.Compiler/Semantics/Statements/MutabilityValidator.cs) & [`ForInPlanResolver.cs`](../../Shard.Compiler/Semantics/Statements/ForInPlanResolver.cs):
  - Запрещает `test` вне верхнего уровня файла и вне других `test`; проверяет локальные `fun`.
  - `MutabilityValidator`: проверка мутабельности при присваивании и вывод типа `var`/`val` с учётом `mut`.
  - Составное присваивание по индексу `target[key] += v` / `target[key] = v` через `set(K, V)` + `get(K)`.
  - `ForInPlanResolver`: строит `ForInPlan` (`CSharpForeach`, `IteratorCall`, `DirectIterator`) для `RawArray<T>`, `string`, `Iterable<T>` / `iterator()` и `mut Iterator<T>`.
- [`FlowNarrowing.cs`](../../Shard.Compiler/Semantics/FlowNarrowing.cs):
  - Извлекает позитивные/негативные сужения (`NarrowingSet`) из `x is [not] null`, `x == null` / `!= null`, `x is [not] Error.Variant` с комбинацией через `&&`/`||` и post-exit narrowing после ветвей с `AlwaysExits`.
- [`OrElseAnalyzer.cs`](../../Shard.Compiler/Semantics/Expressions/OrElseAnalyzer.cs):
  - Классифицирует правую часть `or` в одно из 6 разрешений: `PropagateError`, `WrapVariant`, `EarlyReturn`, `Fallback`, `ToNull`, `Panic`.
- [`ReturnValidator.cs`](../../Shard.Compiler/Semantics/Statements/ReturnValidator.cs) & [`StringBuiltins.cs`](../../Shard.Compiler/Semantics/Types/StringBuiltins.cs):
  - Валидация аргументов вызовов, возвратов из функций/лямбд и сигнатуры встроенных методов `string`.
- [`Diagnostic.cs`](../../Shard.Compiler/Semantics/Diagnostic.cs) & [`DiagnosticSink.cs`](../../Shard.Compiler/Semantics/DiagnosticSink.cs):
  - Модель диагностик (`DiagnosticSeverity`, `SourceSpan`) и накопитель ошибок/предупреждений.
