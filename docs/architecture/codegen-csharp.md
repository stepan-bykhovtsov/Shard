# Генерация C# кода и рантайм (`Shard.Backend.CSharp/`, deprecated)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · CodeGen (C#, опционально) · [CodeGen (C11, по умолчанию)](codegen-c-design.md) · [CLI и STD](cli-and-std.md) · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

Весь код компилируется в единый C#-файл в пространстве имён `ShardApp;` с директивами `#nullable enable` и `#pragma warning disable CS0162`.

> [!WARNING]
> **Deprecated и заморожен:** бэкендом по умолчанию и единственным активно развиваемым является C11 ([codegen-c-design.md](codegen-c-design.md)). C#-эмиттер (`Shard.Backend.CSharp`) помечен `[Obsolete]` и оставлен опциональным (`--backend csharp` / `CompileBackend.CSharp`) только для исторической проверки паритета. **Не дорабатывайте его под новые фичи языка, семантики или STD.** Допустимы лишь минимальные правки совместимости (например, заглушки новых полей `System` или фильтрация C11-only символов STD), если изменения фронтенда/STD ломают сборку решения или существующие тесты.

## 1. Главный оркестратор (`ShardCSharpEmitter`)

[`ShardCSharpEmitter.cs`](../../Shard.Backend.CSharp/ShardCSharpEmitter.cs) (реализует [`ICodeEmitter`](../../Shard.Backend.CSharp/ICodeEmitter.cs)) генерирует секции в следующем порядке:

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

- [`ITypeMapper.cs`](../../Shard.Backend.CSharp/Types/ITypeMapper.cs), [`CSharpTypeMapper.cs`](../../Shard.Backend.CSharp/Types/CSharpTypeMapper.cs) & [`TypeMapperExtensions.cs`](../../Shard.Backend.CSharp/Types/TypeMapperExtensions.cs):
  - Экранирует зарезервированные слова C# префиксом `@` и манглит канонические имена из не-корневых namespaces (`ns#Name` -> `ns_<seg>___<Name>`, включая функции, ошибки, `data`, интерфейсы, `Impl:Interface` и `library`) во избежание коллизий с `global::System` и между модулями.
  - Маппинг классов: `GetImplClassName` -> `__Impl_{implName}_{interfaceName}`, `GetLibraryClassName` -> `__Lib_{lib.Name}_{ifaceName}` (или `__Lib_{lib.Name}` для самостоятельной библиотеки, что исключает коллизии с одноимёнными `interface`).
  - Маппинг перегрузок (`GetEmittedTopLevelFunctionName`, `GetEmittedMethodName` и хелперы `TypeMapperExtensions`): неперегруженные функции и методы сохраняют базовое имя, а перегруженные получают суффикс `__ov<index>` (или `__<DisambiguatingOwner>__ov<index>` при коллизии с базовым интерфейсом/доп. методами `Impl`), что исключает C#-коллизии `CS0111` по `mut`/`where`. Вызовы направляются в точный выбранный семантикой `ResolvedCallTargets[call]`.
  - Специальные типы:
    - `RawArray<T>` -> `T[]` (с учётом `T?` внутри дженерика как `ShardOption<T>[]`).
    - `T or E` -> `ShardResult<T, E>` (для `void or E` -> `ShardResult<ShardUnit, E>`).
    - `(A, B) -> R` -> `global::System.Func<A, B, R>` / `global::System.Action<...>`.
    - Nullable type parameter `T?` (неизвестный глобально параметр типа `T`) -> `ShardOption<T>`.
- [`EmitterScope.cs`](../../Shard.Backend.CSharp/EmitterScope.cs):
  - Хранит локальные биндинги (`LocalBinding(TypeName, CsExpression, FullType)`), активные capabilities (`EmittedCapabilityEntry(Key, Parts, CsVar)`), параметры типа `TypeParams` и выбранные через `select` библиотеки (`SelectLibrary` / `LookupSelectedLibrary`).
- [`EmissionContext.cs`](../../Shard.Backend.CSharp/EmissionContext.cs):
  - Счётчики временных переменных (`NextTempVar`, `NextCapabilityVar` -> `__cap_*`, `__iter_*`, `__elvis_*`, `__if_*`) и буфер `AnonymousClasses`.

---

## 3. Инструкции, вызовы, понижение выражений и захваты

- [`CSharpStatementEmitter.cs`](../../Shard.Backend.CSharp/Statements/CSharpStatementEmitter.cs) & [`CSharpControlFlowEmitter.cs`](../../Shard.Backend.CSharp/Statements/CSharpControlFlowEmitter.cs):
  - Генерируют функции, локальные функции, `use`/`revoke`/`select`, локальные переменные (`ShardOption<T>.None` для `null` в `T?`), присваивания, включая `EmitIndexAssignStmt` (`target[k] = v`, `target[k] += v`).
  - `CSharpControlFlowEmitter` инкапсулирует генерацию `if`, `while` (при наличии преамбулы в условии переписывается в `while (true) { <preamble>; if (!(cond)) break; ... }`), `for (a..b)`, `for (;;)` и `for-in` (через `foreach` для `RawArray<T>`/`string` или через `__iter_*`, `hasNext()` и `next()` для `Iterable<T>`/`Iterator<T>`).
- [`CSharpExpressionLowerer.cs`](../../Shard.Backend.CSharp/Expressions/CSharpExpressionLowerer.cs), [`CSharpOrElseLowerer.cs`](../../Shard.Backend.CSharp/Expressions/CSharpOrElseLowerer.cs) & [`CSharpExpressionTypeInferrer.cs`](../../Shard.Backend.CSharp/Expressions/CSharpExpressionTypeInferrer.cs):
  - Двухуровневая кодогенерация: выражения без управляющих конструкций эмитятся инлайново, а выражения с `BlockExpr`, `IfExpr`, `OrElseExpr`, `AnonImplExpr`, побочными эффектами индексации (`list[sideEffect()]++`) или оператором `!` понижаются в императивную преамбулу (`EmitReturn`, `LowerIfExpr`, `LowerBlockExpr`, `CSharpOrElseLowerer.Lower`, `EmitPostfixIndexStmt`).
  - `CSharpExpressionTypeInferrer` выводит C#-типы для временных переменных пониженных выражений и возвращаемый тип индексации `get(...)`.
- [`CSharpExpressionEmitter.cs`](../../Shard.Backend.CSharp/Expressions/CSharpExpressionEmitter.cs) & [`CSharpCallEmitter.cs`](../../Shard.Backend.CSharp/Expressions/CSharpCallEmitter.cs):
  - `CSharpExpressionEmitter`: литералы, интерполяция строк (`FormatInterpolatedExpr` экранирует выражения с `:`), операции `==`/`!=`, `===`/`!==`, индексация (`get`/`set`/`RawArray`), распаковка `!` (null-unwrap), smart-cast узких идентификаторов (`ApplyNarrowing`), лямбды и `AnonImplExpr`.
  - `CSharpCallEmitter`: генерация вызовов функций, методов, статических методов библиотек (`EmitCallWithArgs`, `FormatZeroArgMemberCall`, `EmitResolvedMemberCall`) и проброс `WithCapabilities` (`AppendCapabilityArgs`).
  - Делегирует строковые операции в [`CSharpStringEmitter.cs`](../../Shard.Backend.CSharp/Expressions/CSharpStringEmitter.cs).
- [`CSharpOptionHelper.cs`](../../Shard.Backend.CSharp/Types/CSharpOptionHelper.cs) & [`CSharpOptionBridgeEmitter.cs`](../../Shard.Backend.CSharp/Types/CSharpOptionBridgeEmitter.cs):
  - `CSharpOptionHelper` инкапсулирует проверки и генерацию обёрток `ShardOption<T>` (`WrapToOption`, `UnwrapFromOption`, `FormatUnwrapNotNull`, `FormatNullableEqCall`).
  - `CSharpOptionBridgeEmitter` генерирует адаптер-мосты методов реализаций, когда контракт интерфейса использует `T?` (`ShardOption<T>`), а реализация подставляет конкретный value/reference тип.
- [`CSharpImplementationEmitter.cs`](../../Shard.Backend.CSharp/Statements/CSharpImplementationEmitter.cs), [`CaptureAnalyzer.cs`](../../Shard.Backend.CSharp/Statements/CaptureAnalyzer.cs) ([`ICaptureAnalyzer.cs`](../../Shard.Backend.CSharp/Statements/ICaptureAnalyzer.cs)) & [`ErrorVarUsageAnalyzer.cs`](../../Shard.Compiler/Ast/ErrorVarUsageAnalyzer.cs):
  - `EmitNamed` и `EmitAnonymous`: генерируют поля конструктора, поля реализации (с манглингом `__cap_local_<name>` при коллизиях с именами членов интерфейса), `uses`-зависимости и прокси-методы делегирования (`by ...` / `Iface by ...`).
  - `CaptureAnalyzer`: собирает все свободные переменные, `this`-поля и `capabilities`, используемые внутри анонимной реализации `Interface { ... }`, исключая её собственные параметры/поля/локальные переменные.
  - `ErrorVarUsageAnalyzer`: определяет использование неявной переменной `error` в выражениях для корректной генерации `or`-обработчиков.

---

## 4. Рантайм-поддержка и Ambient Defaults

- [`CSharpRuntimeSupportEmitter.cs`](../../Shard.Backend.CSharp/CSharpRuntimeSupportEmitter.cs):
  - Генерирует `ShardUnit`, `ShardOption<T>` (`None`, `Some(T)` — различает `Some(null)` и `None`), `ShardResult<T, E>` (`Ok`, `Err`), `ShardPanicException`.
  - Класс `__ShardRuntime`: `__ShardPanic<T>`, `__FillArray<T>`, `__UnwrapOption*`, `__ToOption*`, `__EqNullable*`, `__UnwrapNotNull*`, `__UnwrapOk`, а при использовании `Compiler` — стек аргументов вызовов (`__WithCallArgs`, `__WithCallArgsVoid`, `__GetCompilerArgName`, `__GetCompilerArgExpr`).
  - Адаптеры `__NullableEqVal<T>`, `__NullableEqRef<T>`.
  - Системные шимы при наличии соответствующих интерфейсов: `__RuntimeConsole`, `__RuntimeClock`, `__RuntimeSystem`.
  - В режиме `CompileMode.Test` генерируется `__ShardTests` (`Run`, `Report`, дерево узлов с изолированным выполнением) и при наличии `std/testing#TestRunner` — реализация `RuntimeTestRunner` (`__ShardTests.Runner`) и исключение `ShardTestAssertionException` для проваленных `assert`/`expect`.
- [`CSharpAmbientDefaultsEmitter.cs`](../../Shard.Backend.CSharp/CSharpAmbientDefaultsEmitter.cs), [`StructuralDataModel.cs`](../../Shard.Backend.CSharp/StructuralDataModel.cs) & [`CSharpCodecEmitter.cs`](../../Shard.Backend.CSharp/CSharpCodecEmitter.cs):
  - `StructuralDataModel` унифицирует обход полей `data`-типов (включая generic-подстановку и `ShardOption<T>`) для синтезируемых `Eq<T>`, `Hash<T>`, `Display<T>`, `Encode<T>` и `Decode<T>`.
  - По `symbols.UsedAmbientKeys` генерирует ленивые синглтоны `__Default_Eq_*`, `__Default_Hash_*`, `__Default_Ord_*`, `__Default_Display_*`, `__Default_Encode_*`, `__Default_Decode_*`, `__Default_*_Compiler` и таблицу имён типов `__ShardTypeNames` (для `Compiler.getTypeName<T>()`, без `System.Reflection`).
  - `CSharpCodecEmitter` синтезирует `Encode<T>` / `Decode<T>` статически (без `System.Reflection`), поддерживая примитивы, `T?`, `data` (в т. ч. generic с `ShardOption<T>` через `StructuralDataModel`), `List<T>`, `Set<T>`, `Map<K, V>` и `Iterable<T>` (для `Encode`).
