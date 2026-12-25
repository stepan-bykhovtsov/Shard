package dev.shard.intellij.psi.parser

import com.intellij.psi.tree.IElementType
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.lexer.ShardTokenTypes
import dev.shard.intellij.psi.ShardElementTypes

internal class ShardDeclarationParser(private val session: ShardParserSession) {

    private val ctx = session.ctx
    private val lookahead = session.lookahead
    private val types = session.types

    fun parseFile() {
        while (ctx.tokenType == ShardTokenTypes.KW_IMPORT || ctx.tokenType == ShardTokenTypes.SEMICOLON) {
            if (ctx.tokenType == ShardTokenTypes.SEMICOLON) {
                ctx.advance()
            } else {
                parseImportDecl()
            }
        }
        while (!ctx.eof()) {
            val before = ctx.currentOffset
            parseTopLevelItem()
            if (ctx.currentOffset == before) {
                ctx.error("Unexpected token")
                ctx.advance()
            }
        }
    }

    private fun parseTopLevelItem() {
        when (ctx.tokenType) {
            ShardTokenTypes.KW_IMPORT -> {
                ctx.error("Import directives must appear at the top of the file before any declarations")
                parseImportDecl()
            }
            ShardTokenTypes.KW_INTERFACE -> parseInterfaceDecl()
            ShardTokenTypes.KW_LIBRARY -> {
                if (ctx.lookAhead(1) == ShardTokenTypes.KW_INTERFACE) {
                    parseInterfaceDecl()
                } else {
                    parseLibraryDecl()
                }
            }
            ShardTokenTypes.KW_DATA -> parseDataDecl()
            ShardTokenTypes.KW_ENUM -> parseEnumDecl()
            ShardTokenTypes.KW_UNION -> parseUnionDecl()
            ShardTokenTypes.KW_TYPEALIAS -> parseTypeAliasDecl()
            ShardTokenTypes.KW_ERROR -> parseErrorDecl()
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> session.statements.parseTestStmt()
            ShardTokenTypes.KW_USE -> session.statements.parseTopLevelUseStmt()
            ShardTokenTypes.KW_MUT -> {
                if (ctx.lookAhead(1) == ShardTokenTypes.KW_FUN) {
                    parseFunDecl()
                } else {
                    session.statements.parseStatement()
                }
            }
            ShardTokenTypes.SEMICOLON -> ctx.advance()
            else -> {
                if (lookahead.looksLikeImplDecl()) {
                    parseImplDecl()
                } else {
                    session.statements.parseStatement()
                }
            }
        }
    }

    // import <seg>(/<seg>)* [/* | { item [, item]* } | as <alias>]
    private fun parseImportDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_IMPORT, "Expected 'import'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected module or namespace name in import")
        var isWildcard = false
        while (ctx.tokenType == ShardTokenTypes.SLASH) {
            ctx.advance()
            if (ctx.tokenType == ShardTokenTypes.STAR) {
                ctx.advance()
                isWildcard = true
                break
            }
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected path segment in import")
        }
        if (isWildcard) {
            if (ctx.tokenType == ShardTokenTypes.KW_AS) {
                ctx.error("Wildcard import cannot have an alias")
                ctx.advance()
                if (ctx.tokenType == ShardTokenTypes.IDENTIFIER) {
                    ctx.advance()
                }
            }
            mark.done(ShardElementTypes.IMPORT_DECL)
            return
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseDelimitedList(
                openToken = ShardTokenTypes.LBRACE,
                openError = "Expected '{'",
                closeToken = ShardTokenTypes.RBRACE,
                closeError = "Expected '}'",
                itemError = "Expected file name in import list",
                skipLeadingSeparators = ShardParserContext.COMMA_OR_SEMICOLON,
            ) {
                parseImportItem()
            }
        } else if (ctx.tokenType == ShardTokenTypes.KW_AS) {
            ctx.advance()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected alias name after 'as'")
        }
        mark.done(ShardElementTypes.IMPORT_DECL)
    }

    private fun parseImportItem() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected file name in import list")
        if (ctx.tokenType == ShardTokenTypes.KW_AS) {
            ctx.advance()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected alias name after 'as'")
        }
        mark.done(ShardElementTypes.IMPORT_ITEM)
    }

    // [library] interface Name[<T[: Constraint]>] [: Base1, Base2] [{ ... }]
    private fun parseInterfaceDecl() {
        val mark = ctx.mark()
        if (ctx.tokenType == ShardTokenTypes.KW_LIBRARY) {
            ctx.advance()
        }
        ctx.expect(ShardTokenTypes.KW_INTERFACE, "Expected 'interface'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected interface name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeParamList()
        }
        if (ctx.tokenType == ShardTokenTypes.COLON) {
            ctx.advance()
            types.parseTypeRefList()
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock { parseInterfaceMember() }
        }
        mark.done(ShardElementTypes.INTERFACE_DECL)
    }

    private fun parseInterfaceMember() {
        when (ctx.tokenType) {
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> session.statements.parseTestStmt()
            ShardTokenTypes.KW_USE -> session.statements.parseTopLevelUseStmt()
            ShardTokenTypes.KW_MUT -> {
                if (ctx.lookAhead(1) == ShardTokenTypes.KW_FUN) parseFunDecl() else parseFieldDecl()
            }
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR -> parseFieldDecl()
            ShardTokenTypes.SEMICOLON -> ctx.advance()
            else -> {
                if (lookahead.isInnerModifierInDeclAhead() || lookahead.hasTypeBeforeVarName()) {
                    parseFieldDecl()
                } else {
                    ctx.error("Unexpected member in interface")
                    ctx.advance()
                }
            }
        }
    }

    // library Name[: Interface] { ... }
    private fun parseLibraryDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_LIBRARY, "Expected 'library'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected library name")
        if (ctx.tokenType == ShardTokenTypes.COLON) {
            ctx.advance()
            types.parseTypeRef(allowOrUnion = false)
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock { parseLibraryOrImplMember() }
        }
        mark.done(ShardElementTypes.LIBRARY_DECL)
    }

    // data Name[<T[: Constraint]>] { [mut] [val|var] Type name [= expr], ... }
    private fun parseDataDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_DATA, "Expected 'data'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected data name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeParamList()
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock {
                parseDataFieldDecl()
                if (ctx.tokenType == ShardTokenTypes.COMMA) {
                    ctx.advance()
                }
            }
        }
        mark.done(ShardElementTypes.DATA_DECL)
    }

    private fun parseDataFieldDecl() {
        when (ctx.tokenType) {
            ShardTokenTypes.KW_MUT,
            ShardTokenTypes.KW_VAL,
            ShardTokenTypes.KW_VAR,
            ShardTokenTypes.IDENTIFIER,
            ShardTokenTypes.LPAREN -> parseFieldDecl()
            ShardTokenTypes.SEMICOLON, ShardTokenTypes.COMMA -> ctx.advance()
            else -> {
                ctx.error("Expected field declaration")
                ctx.advance()
            }
        }
    }

    // error Name | error Family { Variant(Type field, ...), UnitVariant }
    private fun parseErrorDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_ERROR, "Expected 'error'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected error name")
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock {
                when (ctx.tokenType) {
                    ShardTokenTypes.IDENTIFIER -> {
                        parseErrorVariant()
                        if (ctx.tokenType == ShardTokenTypes.COMMA) ctx.advance()
                    }
                    ShardTokenTypes.COMMA, ShardTokenTypes.SEMICOLON -> ctx.advance()
                    else -> {
                        ctx.error("Expected error variant")
                        ctx.advance()
                    }
                }
            }
        }
        mark.done(ShardElementTypes.ERROR_DECL)
    }

    private fun parseErrorVariant() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected variant name")
        when (ctx.tokenType) {
            ShardTokenTypes.LPAREN -> parseParamList()
            ShardTokenTypes.LBRACE -> ctx.parseMemberBlock {
                parseDataFieldDecl()
                if (ctx.tokenType == ShardTokenTypes.COMMA) ctx.advance()
            }
        }
        mark.done(ShardElementTypes.ERROR_VARIANT)
    }

    // enum Name[(ValueType)] { Variant [= expr], ... }
    private fun parseEnumDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_ENUM, "Expected 'enum'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected enum name")
        if (ctx.tokenType == ShardTokenTypes.LPAREN) {
            ctx.advance()
            types.parseTypeRef(allowOrUnion = false)
            ctx.expect(ShardTokenTypes.RPAREN, "Expected ')'")
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock {
                when (ctx.tokenType) {
                    ShardTokenTypes.IDENTIFIER -> {
                        val vMark = ctx.mark()
                        ctx.advance()
                        if (ctx.tokenType == ShardTokenTypes.EQUALS) {
                            ctx.advance()
                            session.expressions.parseExpr()
                        }
                        vMark.done(ShardElementTypes.ENUM_VARIANT)
                        if (ctx.tokenType == ShardTokenTypes.COMMA) ctx.advance()
                    }
                    ShardTokenTypes.COMMA, ShardTokenTypes.SEMICOLON -> ctx.advance()
                    else -> {
                        ctx.error("Expected enum variant")
                        ctx.advance()
                    }
                }
            }
        }
        mark.done(ShardElementTypes.ENUM_DECL)
    }

    // union Name[<T>] { Variant | Variant(Type [name]) | Variant { ... } }
    private fun parseUnionDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_UNION, "Expected 'union'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected union name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeParamList()
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock {
                when (ctx.tokenType) {
                    ShardTokenTypes.IDENTIFIER -> {
                        val vMark = ctx.mark()
                        ctx.advance()
                        when (ctx.tokenType) {
                            ShardTokenTypes.LPAREN -> parseParamList()
                            ShardTokenTypes.LBRACE -> ctx.parseMemberBlock {
                                parseDataFieldDecl()
                                if (ctx.tokenType == ShardTokenTypes.COMMA) ctx.advance()
                            }
                        }
                        vMark.done(ShardElementTypes.UNION_VARIANT)
                        if (ctx.tokenType == ShardTokenTypes.COMMA) ctx.advance()
                    }
                    ShardTokenTypes.COMMA, ShardTokenTypes.SEMICOLON -> ctx.advance()
                    else -> {
                        ctx.error("Expected union variant")
                        ctx.advance()
                    }
                }
            }
        }
        mark.done(ShardElementTypes.UNION_DECL)
    }

    // typealias Name[<T>] = TargetType
    private fun parseTypeAliasDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_TYPEALIAS, "Expected 'typealias'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected alias name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeParamList()
        }
        ctx.expect(ShardTokenTypes.EQUALS, "Expected '='")
        types.parseTypeRef(allowOrUnion = true)
        mark.done(ShardElementTypes.TYPEALIAS_DECL)
    }

    // ImplName[<T[: Constraint]>]:InterfaceName[<...>](params) [[inner] uses [inner] [mut] Cap [alias], ...] { ... }
    private fun parseImplDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected impl name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeParamList()
        }
        ctx.expect(ShardTokenTypes.COLON, "Expected ':'")
        ctx.consumeOptionalNamespacePrefix()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected interface name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeArgList()
        }
        if (ctx.tokenType == ShardTokenTypes.LPAREN) {
            parseParamList()
        }
        while (lookahead.isUsesClauseStart()) {
            parseUsesClause()
        }
        if (ctx.tokenType == ShardTokenTypes.LBRACE) {
            ctx.parseMemberBlock { parseLibraryOrImplMember() }
        }
        mark.done(ShardElementTypes.IMPL_DECL)
    }

    fun parseLibraryOrImplMember() {
        when (ctx.tokenType) {
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> session.statements.parseTestStmt()
            ShardTokenTypes.KW_USE -> session.statements.parseTopLevelUseStmt()
            ShardTokenTypes.KW_MUT -> {
                if (ctx.lookAhead(1) == ShardTokenTypes.KW_FUN) parseFunDecl() else parseFieldDecl()
            }
            ShardTokenTypes.KW_BY -> parseByClause()
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR -> parseFieldDecl()
            ShardTokenTypes.SEMICOLON -> ctx.advance()
            ShardTokenTypes.IDENTIFIER -> when {
                lookahead.looksLikeDelegateBy() -> parseByClause()
                ctx.lookAhead(1) == ShardTokenTypes.EQUALS -> parseAssignFieldDecl()
                else -> parseFieldDecl()
            }
            ShardTokenTypes.LPAREN -> parseFieldDecl()
            else -> {
                ctx.error("Unexpected member")
                ctx.advance()
            }
        }
    }

    private fun parseByClause() {
        val mark = ctx.mark()
        if (ctx.tokenType != ShardTokenTypes.KW_BY) {
            ctx.consumeOptionalNamespacePrefix()
            ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected interface name before 'by'")
            if (ctx.tokenType == ShardTokenTypes.LESS) {
                types.parseTypeArgList()
            }
        }
        ctx.expect(ShardTokenTypes.KW_BY, "Expected 'by'")
        session.expressions.parseExpr()
        mark.done(ShardElementTypes.BY_CLAUSE)
    }

    private fun parseAssignFieldDecl() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected field name")
        ctx.expect(ShardTokenTypes.EQUALS, "Expected '='")
        session.expressions.parseExpr()
        mark.done(ShardElementTypes.ASSIGN_FIELD_DECL)
    }

    // [mut] fun name[<T[: Constraint]>](Type1 [name1], ...) [with ...] [-> ReturnType] [with ...] ({ ... } | = expr | by expr)
    fun parseFunDecl() {
        val mark = ctx.mark()
        if (ctx.tokenType == ShardTokenTypes.KW_MUT) {
            ctx.advance()
        }
        ctx.expect(ShardTokenTypes.KW_FUN, "Expected 'fun'")
        ctx.expect(ShardTokenTypes.IDENTIFIER, "Expected function name")
        if (ctx.tokenType == ShardTokenTypes.LESS) {
            types.parseTypeParamList()
        }
        if (ctx.tokenType == ShardTokenTypes.LPAREN) {
            parseParamList()
        } else {
            ctx.error("Expected '('")
        }
        while (ctx.tokenType == ShardTokenTypes.KW_WITH) {
            parseWithClause()
        }
        if (ctx.tokenType == ShardTokenTypes.ARROW) {
            ctx.advance()
            types.parseTypeRef(allowOrUnion = true)
        }
        while (ctx.tokenType == ShardTokenTypes.KW_WITH) {
            parseWithClause()
        }
        when (ctx.tokenType) {
            ShardTokenTypes.LBRACE -> session.statements.parseBlock()
            ShardTokenTypes.EQUALS, ShardTokenTypes.KW_BY -> {
                ctx.advance()
                session.expressions.parseExpr()
            }
        }
        mark.done(ShardElementTypes.FUN_DECL)
    }

    private fun parseFieldDecl() {
        parseTypedBinding(
            elementType = ShardElementTypes.FIELD_DECL,
            isInnerAhead = lookahead::isInnerModifierInDeclAhead,
            missingNameMessage = "Expected field name",
            requireInitExpr = false,
        )
    }

    fun parseTypedBinding(
        elementType: IElementType,
        isInnerAhead: () -> Boolean,
        missingNameMessage: String,
        requireInitExpr: Boolean,
    ) {
        val mark = ctx.mark()
        if (isInnerAhead()) {
            ctx.advance()
        }
        if (ctx.tokenType == ShardTokenTypes.KW_MUT) {
            ctx.advance()
        }
        if (ctx.tokenType == ShardTokenTypes.KW_VAL || ctx.tokenType == ShardTokenTypes.KW_VAR) {
            ctx.advance()
        }
        if (lookahead.hasTypeBeforeVarName()) {
            types.parseTypeRef(allowOrUnion = true)
        }
        if (ctx.tokenType == ShardTokenTypes.IDENTIFIER) {
            ctx.advance()
        } else {
            ctx.error(missingNameMessage)
        }
        if (ctx.tokenType == ShardTokenTypes.EQUALS) {
            ctx.advance()
            if (!requireInitExpr || !ctx.isAtStatementTerminator()) {
                session.expressions.parseExpr()
            } else {
                ctx.error("Expected initializer expression")
            }
        }
        mark.done(elementType)
    }

    private fun parseParamList() {
        val mark = ctx.mark()
        ctx.parseDelimitedList(
            openToken = ShardTokenTypes.LPAREN,
            openError = "Expected '('",
            closeToken = ShardTokenTypes.RPAREN,
            closeError = "Expected ')'",
            itemError = "Expected parameter",
            skipLeadingSeparators = ShardParserContext.COMMA_ONLY,
            stopTokens = BRACE_STOP_TOKENS,
        ) {
            parseParam()
        }
        mark.done(ShardElementTypes.PARAM_LIST)
    }

    // [mut] Type [name]
    private fun parseParam() {
        val mark = ctx.mark()
        types.parseTypeRef(allowOrUnion = true)
        if (ctx.tokenType == ShardTokenTypes.IDENTIFIER && !ctx.hasNewlineBeforeCurrent()) {
            ctx.advance()
        }
        mark.done(ShardElementTypes.PARAM)
    }

    private fun parseWithClause() {
        val mark = ctx.mark()
        ctx.expect(ShardTokenTypes.KW_WITH, "Expected 'with'")
        parseCapabilitySpecList()
        mark.done(ShardElementTypes.WITH_CLAUSE)
    }

    private fun parseUsesClause() {
        val mark = ctx.mark()
        if (lookahead.isContextualInner() && ctx.lookAhead(1) == ShardTokenTypes.KW_USES) {
            ctx.advance()
        }
        ctx.expect(ShardTokenTypes.KW_USES, "Expected 'uses'")
        parseCapabilitySpecList()
        mark.done(ShardElementTypes.USES_CLAUSE)
    }

    private fun parseCapabilitySpecList() {
        ctx.parseCommaSeparated { parseCapabilitySpec() }
    }

    // [inner] [mut] Type [alias]
    private fun parseCapabilitySpec() {
        val mark = ctx.mark()
        if (lookahead.isContextualInner() &&
            (ctx.lookAhead(1) == ShardTokenTypes.KW_MUT || ctx.lookAhead(1) == ShardTokenTypes.IDENTIFIER)
        ) {
            ctx.advance()
        }
        types.parseTypeRef(allowOrUnion = false)
        if (ctx.tokenType == ShardTokenTypes.IDENTIFIER && !ctx.hasNewlineBeforeCurrent()) {
            ctx.advance()
        }
        mark.done(ShardElementTypes.CAPABILITY_SPEC)
    }

    private companion object {
        val BRACE_STOP_TOKENS = TokenSet.create(ShardTokenTypes.LBRACE, ShardTokenTypes.RBRACE)
    }
}
