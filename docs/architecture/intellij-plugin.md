# Плагин для IntelliJ IDEA (`Shard.IntelliJ/`)

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · **Архитектура:** [Пайплайн и парсер](compiler-pipeline-and-ast.md) · [Семантика](semantics-and-type-system.md) · [CodeGen](codegen-csharp.md) · [CLI и STL](cli-and-stl.md) · IntelliJ · [Тесты](tests-and-verification.md)

Gradle-проект (`dev.shard:Shard.IntelliJ`, `id = "dev.shard.lang"`, IntelliJ Platform SDK `2026.2.4`, `sinceBuild = "262"`, Kotlin JVM `2.4.0`, `jvmToolchain(25)`). Исходный код расположен в `Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/`.

## 1. Базовая регистрация языка

- [`ShardLanguage.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/ShardLanguage.kt) — синглтон `Language("Shard")`.
- [`ShardFileType.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/ShardFileType.kt) — тип файла для расширения `.shard`.
- [`ShardIcons.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/ShardIcons.kt) — иконка типа файла.
- Конфигурация плагина в [`build.gradle.kts`](../../Shard.IntelliJ/build.gradle.kts) и [`plugin.xml`](../../Shard.IntelliJ/src/main/resources/META-INF/plugin.xml).

## 2. Лексический слой (`lexer/`)

- [`ShardTokenTypes.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/lexer/ShardTokenTypes.kt):
  - Все ключевые слова (`KEYWORD_MAP` + `KEYWORDS` `TokenSet`, включая `import`, `revoke`, `select`, `use`, `by`, `uses`, `with`, `library`, `interface`, `data`, `error`, `mut`, `val`, `var`, `for`, `in`, `if`, `else`, `test` и т. д.), примитивные типы (`PRIMITIVE_TYPE`), токен `#` (`HASH`), операторы (`OPERATORS` longest-match-first, включая `===`, `!==`, `!!`, `::`, `..`, `...`, `?:`, `->`).
- [`LexerState.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/lexer/LexerState.kt):
  - Стек состояний лексера с сериализацией/восстановлением для инкрементальной перелексификации IDE: обычный код, ожидание/путь `import` (чтобы `import stl/*` не считался блочным комментарием), блочный комментарий (`/* ... */`), строковый литерал и вложенные уровни интерполяции `{ ... }`.
- [`ShardLexer.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/lexer/ShardLexer.kt) & [`ShardHighlightingLexer.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/lexer/ShardHighlightingLexer.kt):
  - `ShardLexer` реализует IntelliJ `LexerBase`; `ShardHighlightingLexer` дополнительно выделяет распознанные escape-последовательности внутри строк и контекстно различает примитивы от имён членов после `.` / `::`.

## 3. Парсер и PSI (`psi/`)

### Узлы и PSI-обёртки
- [`ShardElementTypes.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/ShardElementTypes.kt) — все `IElementType` узлы (директивы `IMPORT_DECL`/`IMPORT_ITEM`, декларации, инструкции `USE_STMT`/`REVOKE_STMT`/`SELECT_STMT`/`FOR_STMT`/`IF_STMT`/`TEST_STMT`/..., выражения `IMPL_EXPR`/`IF_EXPR`/`LAMBDA_EXPR`/`MEMBER_EXPR`/`CALL_EXPR`/`POSTFIX_EXPR`/`STRUCT_INIT_EXPR`/...).
- [`ShardPsiElements.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/ShardPsiElements.kt) — базовый класс `ShardPsiElement`, общие интерфейсы (`ShardNamedElement`, `ShardVariableDeclaration`, `ShardFieldContainer`), общий `ShardVariableDeclElement` и фабрика `createShardPsiElement(node)`.
- [`ShardDeclPsiElements.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/ShardDeclPsiElements.kt) — PSI-обёртки объявлений и типов (`ShardImportDecl`, `ShardImportItem`, `ShardInterfaceDecl`, `ShardLibraryDecl`, `ShardDataDecl`, `ShardErrorDecl`, `ShardErrorVariant`, `ShardImplDecl`, `ShardFunDecl`, `ShardFieldDecl`, `ShardTypeRef`, `ShardFunctionType` и др.).
- [`ShardStmtExprPsiElements.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/ShardStmtExprPsiElements.kt) — PSI-обёртки инструкций и выражений (`ShardBlock`, `ShardIfStmt`, `ShardForStmt`, `ShardVarDeclStmt`, `ShardUseStmt`, `ShardRevokeStmt`, `ShardSelectStmt`, `ShardTestStmt`, `ShardIfExpr`, `ShardImplExpr`, `ShardMemberExpr`, `ShardCallExpr`, `ShardLambdaExpr`, `ShardStructInitExpr`, `ShardParenExpr` и др.).
- [`ShardFile.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/ShardFile.kt) & [`ShardParserDefinition.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/ShardParserDefinition.kt).

### Модульный `PsiParser`
- [`ShardParser.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardParser.kt) — точка входа `ShardParser` и `ShardParserSession`, связывающая подпарсеры.
- [`ShardParserContext.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardParserContext.kt) — обёртка над `PsiBuilder` (lookahead, маркеры, потребление токенов, пропуски переводов строк, восстановление после ошибок).
- [`ShardParserLookahead.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardParserLookahead.kt) — предикаты разрешения неоднозначностей (`ForHeaderKind`, generic `<T>` vs `<`, `Impl:Interface`, лямбда vs блок vs анонимная реализация).
- [`ShardTypeParser.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardTypeParser.kt) — разбор `TypeRef`, дженериков, `mut`/`?`, функциональных типов и error-union.
- [`ShardDeclarationParser.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardDeclarationParser.kt) — разбор `import`, `interface`, `library`, `data`, `error`, `fun`, `Impl:Interface` и их членов.
- [`ShardStatementParser.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardStatementParser.kt) — разбор блоков, локальных объявлений, `use`/`revoke`/`select`, `for`/`while`/`if`, `test` и присваиваний.
- [`ShardExpressionParser.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/psi/parser/ShardExpressionParser.kt) — разбор выражений по приоритетам, `#`-квалификации, `if`-выражений, `Data::{ ... }`, `Interface { ... }`, лямбд, `!`/`!!` и `===`/`!==`.

## 4. Подсветка, семантический аннотатор, форматер и редактор

- `highlight/`:
  - [`ShardTextAttributes.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/highlight/ShardTextAttributes.kt) — цветовые ключи (`KEYWORD`, `FUNCTION_DECLARATION`, `FUNCTION_CALL`, `LOCAL_VARIABLE`, `MUTABLE_VARIABLE`, `PARAMETER`, `FIELD`, `PRIMITIVE_TYPE`, `TYPE_NAME` и др.).
  - [`ShardSyntaxHighlighter.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/highlight/ShardSyntaxHighlighter.kt) & [`ShardSyntaxHighlighterFactory.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/highlight/ShardSyntaxHighlighterFactory.kt) — лексическая подсветка.
  - [`ShardAnnotator.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/highlight/ShardAnnotator.kt) — PSI-аннотатор: подсвечивает объявления и вызовы функций, поля (`ShardFieldContainer` для `with`/`uses`/`data`/`impl`/`library`/`use`), параметры (`fun`/лямбды), переменные (`val`/`var`/`mut`/`for` с учётом порядка объявления в блоке и контекстного `inner`).
  - [`ShardColorSettingsPage.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/highlight/ShardColorSettingsPage.kt) — страница настроек цветов в IDE.
- `editor/`:
  - [`ShardBraceMatcher.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/editor/ShardBraceMatcher.kt) — парные скобки `{}`, `()`, `[]` и `${...}`/`{...}` интерполяции.
  - [`ShardCommenter.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/editor/ShardCommenter.kt) — `//` и `/* ... */`.
- `formatter/`:
  - [`ShardFormattingModelBuilder.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/formatter/ShardFormattingModelBuilder.kt) & [`ShardFormattingBlocks.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/formatter/ShardFormattingBlocks.kt) — пробелы вокруг операторов/ключевых слов (в т. ч. `select`, `===`, `!==`, `!!`), правила отступов и иерархия блоков (`ShardRootBlock`, `DELIMITER_PAIRS`).
  - [`ShardCodeStyleSettingsProvider.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/formatter/ShardCodeStyleSettingsProvider.kt) & [`ShardLanguageCodeStyleSettingsProvider.kt`](../../Shard.IntelliJ/src/main/kotlin/dev/shard/intellij/formatter/ShardLanguageCodeStyleSettingsProvider.kt) — настройки отступов (4 пробела).
