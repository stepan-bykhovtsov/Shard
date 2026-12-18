# Пайплайн компиляции, лексический анализ, AST и парсер

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** Пайплайн и парсер · [Семантика](semantics-and-type-system.md) · [CodeGen](codegen-csharp.md) · [CLI и STL](cli-and-stl.md) · [IntelliJ](intellij-plugin.md) · [Тесты](tests-and-verification.md)

## 1. Фасад пайплайна (`Shard.Compiler/Pipeline/`)

- [`IShardCompiler`](../../Shard.Compiler/Pipeline/IShardCompiler.cs) / [`ShardCompiler`](../../Shard.Compiler/Pipeline/ShardCompiler.cs):
  - `CompileMode` (`Run`, `Test`) и `CompileOptions(CompileMode Mode = CompileMode.Run)`.
  - `Parse(IReadOnlyList<SourceFile> sources)` — для каждого исходника создаёт лексер (`ShardLexerFactory`) и парсер (`ShardParserFactory`), возвращая список `CompilationUnit`.
  - `Compile(IReadOnlyList<SourceFile> sources, bool skipCodeGen = false, CompileOptions? options = null)`:
    1. Парсит все файлы в `CompilationUnit` (при `ParseException` бросает исключение на уровне синтаксиса).
    2. Регистрирует все объявления верхнего уровня в одном общем `SymbolTable` (благодаря этому порядок файлов и объявлений не мешает взаимным ссылкам, включая STL + пользовательские файлы).
    3. Запускает `ShardSemanticAnalyzer(symbols).Analyze(units)`.
    4. Если нет ошибок (`DiagnosticSeverity.Error`) и `!skipCodeGen`, вызывает `ShardCSharpEmitter.Emit(symbols, options)`.
    5. Возвращает `CompilationOutput(Units, Symbols, Diagnostics, EmittedCode)`.

---

## 2. Лексический анализ (`Shard.Compiler/Lexing/`)

Файлы:
- [`ILexer.cs`](../../Shard.Compiler/Lexing/ILexer.cs) — интерфейсы `ILexer`, `ILexerFactory`.
- [`Token.cs`](../../Shard.Compiler/Lexing/Token.cs) — `TokenKind`, `SourceSpan`, `Token`.
- [`KeywordTable.cs`](../../Shard.Compiler/Lexing/KeywordTable.cs) — отображение ключевых слов в `TokenKind`.
- [`ShardLexer.cs`](../../Shard.Compiler/Lexing/ShardLexer.cs) — `ShardLexer`, `ShardLexerFactory`, `LexerCursor`.

Ключевые особенности лексера:
- **Ключевые слова:** `as`, `import`, `error`, `or`, `interface`, `library`, `data`, `fun`, `uses`, `with`, `use`, `revoke`, `select`, `by`, `val`, `var`, `mut`, `for`, `while`, `in`, `if`, `else`, `return`, `break`, `continue`, `is`, `not`, `null`, `true`, `false`, `test`. (`inner` и `panic` не зарезервированы в `KeywordTable` — обрабатываются контекстно на уровне парсера/семантики).
- **Пути импорта (`import stl/*`) и `#`:** лексер поддерживает токен `#` (`TokenKind.Hash`) и контекстно отслеживает путь после `import`, чтобы `/*` в `import stl/*` лексеризовался как `/` + `*`, а не как блочный комментарий.
- **Строковая интерполяция:** лексер поддерживает стек вложенности строк и фигурных скобок внутри `"hello {expr}"`, выдавая последовательность `StringStart`, `StringText`, `InterpolationStart`, токены выражения, `InterpolationEnd`, `StringEnd`. Поддерживаются экранирования (`\n`, `\t`, `\r`, `\"`, `\\`, `\{`).
- **Символьные литералы (`CharLiteral`):** `'a'`, экранированные `'\n'`, `'\''` и т. д.; невалидные преобразуются в `TokenKind.Error`.
- **Операторы longest-match:** `===`, `!==`, `==`, `!=`, `<=`, `>=`, `&&`, `||`, `?:`, `->`, `::`, `..`, `...`, `+=`, `-=`, `++`, `--`, `!!`, `!`, `?`.
- **Переводы строк (`TokenKind.NewLine`):** последовательные пустые строки схлопываются, а переводы строк служат разделителями инструкций (альтернатива `;`).

---

## 3. Дерево абстрактного синтаксиса (`Shard.Compiler/Ast/`)

Все узлы наследуются от `AstNode` ([`AstBase.cs`](../../Shard.Compiler/Ast/AstBase.cs)):

### Типы и параметры ([`AstBase.cs`](../../Shard.Compiler/Ast/AstBase.cs))
- `CompilationUnit(string FilePath, List<TopLevelDecl> Declarations, IReadOnlyList<ImportDecl>? Imports)`
- `ImportDecl(Path, IsWildcard, Alias?, SelectedFiles?)` & `ImportItem(FileName, Alias?)`
- `TypeArg`: `TypeRefArg(TypeRef Type)` | `IntTypeArg(int Value)`
- `TypeRef(Name, TypeArgs, IsNullable, IsMutable, ErrorType, FunctionParamTypes, FunctionReturnType, Namespace?)` — поддерживает обычные типы, `#`-квалифицированные типы (`ns#Type`), дженерики, `T?`, `mut T`, error-union `T or E`, функциональные типы `(A, B) -> R`.
- `TypeParameter(Name, Constraint?)`, `Parameter(Type, Name?)`, `CapabilityRequirement(Type, Alias?, IsInner)`

### Объявления ([`Declarations.cs`](../../Shard.Compiler/Ast/Declarations.cs))
- `InterfaceDecl(Name, IsLibrary, BaseInterfaces, Members, TypeParams?)`
- `LibraryDecl(Name, InterfaceType?, Members)`
- `ImplementationDecl(Name, InterfaceType, ConstructorParams, UsesDependencies, Members, TypeParams?)`
- `DataDecl(Name, Fields, TypeParams?)`
- `ErrorDecl(Name, Variants)` (`ErrorVariantDecl(Name, Fields)`)
- `FunctionDecl(ReturnType?, Name, Parameters, WithCapabilities, Body?, IsMutable, TypeParams?)`
- `TopLevelUseDecl(Expr Target)` — директива верхнего уровня `use <Library>` / `use <Impl>:<LibraryInterface>`
- `TestDecl(TestNode Test)` с `TestNode(TestName Name, Stmt Body, SourceSpan Span)` и `TestName`: `LiteralTestName(Expr NameExpr)` | `SourceTestName(string Text)`
- Члены (`MemberDecl`): `MemberFieldDecl`, `MemberVarDecl`, `MemberAssignDecl`, `MemberMethodDecl`, `DelegateAllDecl` (`by ...`), `DelegateMemberDecl` (`Iface by ...`).
- Тела функций (`FunctionBody`): `BlockBody`, `ExpressionBody` (`= expr`), `DelegatedBody` (`by expr`).

### Инструкции ([`Statements.cs`](../../Shard.Compiler/Ast/Statements.cs))
- `BlockStmt`, `VarDeclStmt`, `AssignStmt` (`=`, `+=`, `-=`), `ExprStmt`, `PlaceholderStmt` (`...`)
- Локальные объявления и тесты: `LocalFunctionStmt(FunctionDecl Function)`, `TestStmt(TestNode Test)`
- Capabilities и библиотеки: `UseStmt(Target, AnonymousImplMembers?)`, `RevokeStmt(TargetName, TargetType?)`, `SelectStmt(Target)`
- Управление потоком: `IfStmt`, `WhileStmt`, `ForStmt` (`for (i = a..b)`), `ForInStmt` (`for ([val] x in col)`), `ForLoopStmt` (`for (init; cond; step)`), `ReturnStmt`, `BreakStmt`, `ContinueStmt`.

### Выражения ([`Expressions.cs`](../../Shard.Compiler/Ast/Expressions.cs))
- Литералы и ссылки: `IdentifierExpr`, `QualifiedRefExpr` (`ns#Symbol`), `ErrorVarExpr`, `IntLiteralExpr`, `DoubleLiteralExpr`, `CharLiteralExpr`, `BoolLiteralExpr`, `NullLiteralExpr`, `StringLiteralExpr`, `InterpolatedStringExpr`, `ArrayLiteralExpr`, `GenericRefExpr` (с опциональным `Namespace`), `ImplRefExpr` (`Impl:Interface` / `ns#Impl:Interface`).
- Конструирование и доступ: `AnonImplExpr` (`Interface { ... }`), `TypedObjectInitExpr` (`Data::{ ... }`), `MemberAccessExpr` (`.`), `StaticAccessExpr` (`::`), `IndexExpr` (`[i]`), `CallExpr`.
- Функциональные и составные: `LambdaExpr`, `BlockExpr` (`{ ...; result }`), `IfExpr` (`if (...) ... else ...`).
- Операторы: `UnaryExpr`, `PostfixUnaryExpr` (`++`, `--`, `!`, `!!`), `BinaryExpr` (`?:`, арифметика, сравнения, логика, `..`), `IsExpr` (`is [not]`), `AsExpr` (`as`), `OrElseExpr` (`or`), `ReturnExpr` (`return` внутри выражений/ветвей).

---

## 4. Парсинг (`Shard.Compiler/Parsing/`)

Парсер построен без генераторов на интерфейсах (`IParser`, `ITokenStream`, `IDeclarationParser`, `IStatementParser`, `IExpressionParser`, `ITypeRefParser`, `IOperatorPrecedenceTable`) с взаимным делегированием:
- [`TokenStream.cs`](../../Shard.Compiler/Parsing/TokenStream.cs) / [`ITokenStream.cs`](../../Shard.Compiler/Parsing/ITokenStream.cs) — просмотр с lookahead (`Peek(offset)`, `PeekSkippingNewLines`), `Match`, `Consume`, `ExpectEndOfStatement`.
- [`ShardParser.cs`](../../Shard.Compiler/Parsing/ShardParser.cs) — верхний цикл `ParseCompilationUnit` (разбор секции `import` до любых объявлений).
- [`DeclarationParser.cs`](../../Shard.Compiler/Parsing/Structure/DeclarationParser.cs) — разбор `interface`, `library [interface]`, `data`, `error`, `fun`, `Impl:Interface`, `test`, верхнеуровневого `use`, их членов и списков параметров/ограничений (запрещает `import` после объявлений).
- [`StatementParser.cs`](../../Shard.Compiler/Parsing/Structure/StatementParser.cs) — инструкции, включая локальные `fun`, вложенный `test`, `use` (и с анонимным блоком), `revoke`, `select`, все 3 формы `for` (`for (i = a..b)`, `for ([val] x in col)`, `for (;;)`), `if`/`while`, объявления `val`/`var`/`mut`/`inner`.
- [`ExpressionParser.cs`](../../Shard.Compiler/Parsing/Expressions/ExpressionParser.cs), [`ExpressionParser.Primary.cs`](../../Shard.Compiler/Parsing/Expressions/ExpressionParser.Primary.cs), [`LambdaAndAnonImplParser.cs`](../../Shard.Compiler/Parsing/Expressions/LambdaAndAnonImplParser.cs) & [`OperatorPrecedenceTable.cs`](../../Shard.Compiler/Parsing/Expressions/OperatorPrecedenceTable.cs):
  - Pratt-парсер по приоритетам операторов (от `or` / `?:` / `||` / `&&` до `as` / `is` / постфиксных `.` `::` `()` `[]` `{}` `++` `--` `!` `!!`).
  - `ExpressionParser.Primary.cs` — partial-модуль для первичных выражений, интерполированных строк, литералов, `if`-выражений, `Impl:Interface(...)` и `Data::{ ... }`.
  - `LambdaAndAnonImplParser.cs` — выделенный разбор лямбд, trailing-лямбд и анонимных реализаций (`IsAnonImplBlockStart`, `LooksLikeArrowLambdaAtBrace`, `ParseLambdaExpr`, `ParseAnonImplPostfix`).
- [`TypeRefParser.cs`](../../Shard.Compiler/Parsing/Structure/TypeRefParser.cs) — типы, модификаторы `mut` / `?`, дженерик-аргументы, функциональные типы `(A) -> B`, error-unions `T or E`.
- [`ParsingHelpers.cs`](../../Shard.Compiler/Parsing/ParsingHelpers.cs) & [`ParseException.cs`](../../Shard.Compiler/Parsing/ParseException.cs) — общие хелперы разделителей списков, lookahead generic-аргументов и `TypeRef`, а также форматирование позиций ошибок.
