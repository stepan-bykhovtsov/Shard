# Генерация C# кода и рантайм (`Shard.Compiler/CodeGen/`)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · CodeGen · [CLI и STL](cli-and-stl.md) · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

> [!NOTE]
> Модуль `Shard.Compiler/CodeGen/` находится в рефакторинге на ветке `codegen-refactor` (декомпозиция `CSharpExpressionEmitter.cs`, `CSharpStatementEmitter.cs`, `CSharpExpressionLowerer.cs`, `CSharpImplementationEmitter.cs`). После её слияния списки файлов и методов будут синхронизированы.

Весь код компилируется в единый C#-файл в пространстве имён `ShardApp;` с директивами `#nullable enable` и `#pragma warning disable CS0162`.

## 1. Главный оркестратор (`ShardCSharpEmitter`)

[`ShardCSharpEmitter.cs`](../../Shard.Compiler/CodeGen/ShardCSharpEmitter.cs) (реализует [`ICodeEmitter`](../../Shard.Compiler/CodeGen/ICodeEmitter.cs)) генерирует секции в следующем порядке:

1. **Обычные `interface`** — `public interface ...` (generic-ограничения, свойства для полей, методы с синтезированными `with`-параметрами capabilities).
2. **`data`-классы** — `public sealed class ...` со свойствами `{ get; set; } = ...`.
3. **`error`-семейства** — `public abstract record <ErrorName>` и вложенные `public sealed record <Variant>(...) : <ErrorName>`.
4. **Именованные реализации (`Impl:Interface`)** — через `CSharpImplementationEmitter.EmitNamed`.
5. **Библиотеки (`library`)** — через `EmitLibrary`:
   - Статические поля генерятся как `public static readonly`.
   - Библиотеки с `library interface` (кроме интринсик-заглушек `"DONE BY COMPILER"`) получают класс `__Lib_<Name>_<Iface>`; делегирование `by Base:Iface` генерирует static-прокси методы с сохранением generic type params, ограничений и `with`-параметров.
6. **Поддержка рантайма и ambient-дефолты** — `CSharpRuntimeSupportEmitter.Emit` (включая `CSharpAmbientDefaultsEmitter.Emit`).
7. **Класс `public static class Program`** — `Main(string[] args)` (подставляет `new __RuntimeSystem()` при наличии параметра `System` у `main`, либо запускает `__ShardTests` в режиме `CompileMode.Test`) и глобальные функции `fun`.
8. **Анонимные реализации (`__AnonImpl_*`)** — накопленные в `EmissionContext.AnonymousClasses`.

---

## 2. Маппинг имён, типов и областей видимости

- [`ITypeMapper.cs`](../../Shard.Compiler/CodeGen/ITypeMapper.cs) & [`CSharpTypeMapper.cs`](../../Shard.Compiler/CodeGen/CSharpTypeMapper.cs):
  - Экранирует зарезервированные слова C# префиксом `@` и манглит канонические имена из не-корневых namespaces (`ns#Name` -> `ns_<seg>___<Name>`, включая функции, ошибки, `data`, интерфейсы, `Impl:Interface` и `library`) во избежание коллизий с `global::System` и между модулями.
  - Маппинг классов: `GetImplClassName` -> `__Impl_{implName}_{interfaceName}`, `GetLibraryClassName` -> `__Lib_{lib.Name}_{ifaceName}` (или `__Lib_{lib.Name}` для самостоятельной библиотеки, что исключает коллизии с одноимёнными `interface`).
  - Маппинг перегрузок (`GetEmittedTopLevelFunctionName`, `GetEmittedMethodName`): неперегруженные функции и методы сохраняют базовое имя, а перегруженные получают суффикс `__ov<index>` (или `__<DisambiguatingOwner>__ov<index>` при коллизии с базовым интерфейсом/доп. методами `Impl`), что исключает C#-коллизии `CS0111` по `mut`/`where`. Вызовы направляются в точный выбранный семантикой `ResolvedCallTargets[call]`.
  - Специальные типы:
    - `RawArray<T>` -> `T[]` (с учётом `T?` внутри дженерика как `ShardOption<T>[]`).
    - `T or E` -> `ShardResult<T, E>` (для `void or E` -> `ShardResult<ShardUnit, E>`).
    - `(A, B) -> R` -> `global::System.Func<A, B, R>` / `global::System.Action<...>`.
    - Nullable type parameter `T?` (неизвестный глобально параметр типа `T`) -> `ShardOption<T>`.
- [`EmitterScope.cs`](../../Shard.Compiler/CodeGen/EmitterScope.cs):
  - Хранит локальные биндинги (`LocalBinding(TypeName, CsExpression, FullType)`), активные capabilities (`EmittedCapabilityEntry(Key, Parts, CsVar)`), параметры типа `TypeParams` и выбранные через `select` библиотеки (`SelectLibrary` / `LookupSelectedLibrary`).
- [`EmissionContext.cs`](../../Shard.Compiler/CodeGen/EmissionContext.cs):
  - Счётчики временных переменных (`NextTempVar`, `NextCapabilityVar` -> `__cap_*`, `__iter_*`, `__elvis_*`, `__if_*`) и буфер `AnonymousClasses`.

---

## 3. Инструкции, понижение выражений и захваты

- [`CSharpStatementEmitter.cs`](../../Shard.Compiler/CodeGen/CSharpStatementEmitter.cs):
  - Генерирует функции, локальные функции, `use`/`revoke`/`select`, локальные переменные (`ShardOption<T>.None` для `null` в `T?`), `if`, `while` (при наличии преамбулы в условии переписывается в `while (true) { <preamble>; if (!(cond)) break; ... }`), `for (a..b)`, `for (;;)`, присваивания, включая `EmitIndexAssignStmt` (`target[k] = v`, `target[k] += v`).
  - `EmitForInStmt`: для `RawArray<T>` и `string` использует `foreach`, а для `Iterable<T>` / `Iterator<T>` (через `StatementAnalyzer.ResolveForInPlan`) разворачивает цикл с `__iter_*`, `hasNext()` и `next()`, используя `FormatZeroArgMemberCall` (пробрасывая capabilities и опциональную распаковку).
- [`CSharpExpressionLowerer.cs`](../../Shard.Compiler/CodeGen/CSharpExpressionLowerer.cs):
  - Двухуровневая кодогенерация: выражения без управляющих конструкций эмитятся инлайново, а выражения с `BlockExpr`, `IfExpr` (с блоками/ранним выходом), `OrElseExpr`, `AnonImplExpr`, побочными эффектами индексации (`list[sideEffect()]++`) или операторами `!`/`!!` понижаются в императивную преамбулу перед использованием значения (`EmitReturn`, `LowerIfExpr`, `LowerBlockExpr`, `LowerOrElseExpr`, `EmitPostfixIndexStmt`).
- [`CSharpExpressionEmitter.cs`](../../Shard.Compiler/CodeGen/CSharpExpressionEmitter.cs):
  - Прямой эмиттер выражений: литералы, интерполяция строк (`FormatInterpolatedExpr` экранирует выражения с `:`), вызовы функций/методов/библиотек (`EmitStaticAccess`, `EmitStaticCall` с поддержкой `select`, `ImplRefExpr` и `WithCapabilities`), операции `==`/`!=` (через `__EqNullableVal`/`__EqNullableRef`/`__EqNullableOption` или `capVar.eq`), `===`/`!==`, индексация (`get`/`set`/`RawArray`), распаковка `!` (`__UnwrapNotNull*`) и `!!` (`__UnwrapOk`), smart-cast узких идентификаторов (`ApplyNarrowing`), лямбды и `AnonImplExpr`.
  - Делегирует строковые операции в [`CSharpStringEmitter.cs`](../../Shard.Compiler/CodeGen/CSharpStringEmitter.cs).
- [`CSharpImplementationEmitter.cs`](../../Shard.Compiler/CodeGen/CSharpImplementationEmitter.cs) & [`CaptureAnalyzer.cs`](../../Shard.Compiler/CodeGen/CaptureAnalyzer.cs) ([`ICaptureAnalyzer.cs`](../../Shard.Compiler/CodeGen/ICaptureAnalyzer.cs)):
  - `EmitNamed` и `EmitAnonymous`: генерируют поля конструктора, поля реализации (с манглингом `__cap_local_<name>` при коллизиях с именами членов интерфейса), `uses`-зависимости и прокси-методы делегирования (`by ...` / `Iface by ...`).
  - `CaptureAnalyzer`: собирает все свободные переменные, `this`-поля и `capabilities`, используемые внутри анонимной реализации `Interface { ... }`, исключая её собственные параметры/поля/локальные переменные.

---

## 4. Рантайм-поддержка и Ambient Defaults

- [`CSharpRuntimeSupportEmitter.cs`](../../Shard.Compiler/CodeGen/CSharpRuntimeSupportEmitter.cs):
  - Генерирует `ShardUnit`, `ShardOption<T>` (`None`, `Some(T)` — различает `Some(null)` и `None`), `ShardResult<T, E>` (`Ok`, `Err`), `ShardPanicException`.
  - Класс `__ShardRuntime`: `__ShardPanic<T>`, `__FillArray<T>`, `__UnwrapOption*`, `__ToOption*`, `__EqNullable*`, `__UnwrapNotNull*`, `__UnwrapOk`, а при использовании `Compiler` — стек аргументов вызовов (`__WithCallArgs`, `__WithCallArgsVoid`, `__GetCompilerArgName`, `__GetCompilerArgExpr`).
  - Адаптеры `__NullableEqVal<T>`, `__NullableEqRef<T>`.
  - Системные шимы при наличии соответствующих интерфейсов: `__RuntimeConsole`, `__RuntimeClock`, `__RuntimeSystem`.
  - В режиме `CompileMode.Test` генерируется `__ShardTests` (`Run`, `Report`, дерево узлов с изолированным выполнением) и при наличии `stl/testing#TestRunner` — реализация `RuntimeTestRunner` (`__ShardTests.Runner`) и исключение `ShardTestAssertionException` для проваленных `assert`/`expect`.
- [`CSharpAmbientDefaultsEmitter.cs`](../../Shard.Compiler/CodeGen/CSharpAmbientDefaultsEmitter.cs):
  - По `symbols.UsedAmbientKeys` генерирует ленивые синглтоны `__Default_Eq_*`, `__Default_Hash_*`, `__Default_Ord_*`, `__Default_Display_*`, `__Default_*_Compiler`.
