package dev.shard.intellij.psi

import com.intellij.lang.ASTNode
import com.intellij.lang.PsiBuilder
import com.intellij.lang.PsiParser
import com.intellij.psi.TokenType
import com.intellij.psi.tree.IElementType
import dev.shard.intellij.lexer.ShardTokenTypes

class ShardParser : PsiParser {

    override fun parse(root: IElementType, builder: PsiBuilder): ASTNode {
        val rootMarker = builder.mark()
        val parser = ShardParserImpl(builder)
        parser.parseFile()
        rootMarker.done(root)
        return builder.treeBuilt
    }
}

private class ShardParserImpl(private val builder: PsiBuilder) {

    fun parseFile() {
        while (builder.tokenType == ShardTokenTypes.KW_IMPORT || builder.tokenType == ShardTokenTypes.SEMICOLON) {
            if (builder.tokenType == ShardTokenTypes.SEMICOLON) {
                builder.advanceLexer()
            } else {
                parseImportDecl()
            }
        }
        while (!builder.eof()) {
            val before = builder.currentOffset
            parseTopLevelItem()
            if (builder.currentOffset == before) {
                builder.error("Unexpected token")
                builder.advanceLexer()
            }
        }
    }

    private fun parseTopLevelItem() {
        when (builder.tokenType) {
            ShardTokenTypes.KW_IMPORT -> {
                builder.error("Import directives must appear at the top of the file before any declarations")
                parseImportDecl()
            }
            ShardTokenTypes.KW_INTERFACE -> parseInterfaceDecl()
            ShardTokenTypes.KW_LIBRARY -> {
                if (builder.lookAhead(1) == ShardTokenTypes.KW_INTERFACE) {
                    parseInterfaceDecl()
                } else {
                    parseLibraryDecl()
                }
            }
            ShardTokenTypes.KW_DATA -> parseDataDecl()
            ShardTokenTypes.KW_ERROR -> parseErrorDecl()
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> parseTestStmt()
            ShardTokenTypes.KW_MUT -> {
                if (builder.lookAhead(1) == ShardTokenTypes.KW_FUN) {
                    parseFunDecl()
                } else {
                    parseStatement()
                }
            }
            ShardTokenTypes.SEMICOLON -> builder.advanceLexer()
            else -> {
                if (looksLikeImplDecl()) {
                    parseImplDecl()
                } else {
                    parseStatement()
                }
            }
        }
    }

    // import <seg>(/<seg>)* [/* | { item [, item]* } | as <alias>]
    private fun parseImportDecl() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_IMPORT, "Expected 'import'")
        expect(ShardTokenTypes.IDENTIFIER, "Expected module or namespace name in import")
        var isWildcard = false
        while (builder.tokenType == ShardTokenTypes.SLASH) {
            builder.advanceLexer()
            if (builder.tokenType == ShardTokenTypes.STAR) {
                builder.advanceLexer()
                isWildcard = true
                break
            }
            expect(ShardTokenTypes.IDENTIFIER, "Expected path segment in import")
        }
        if (isWildcard) {
            if (builder.tokenType == ShardTokenTypes.KW_AS) {
                builder.error("Wildcard import cannot have an alias")
                builder.advanceLexer()
                if (builder.tokenType == ShardTokenTypes.IDENTIFIER) {
                    builder.advanceLexer()
                }
            }
            mark.done(ShardElementTypes.IMPORT_DECL)
            return
        }
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            builder.advanceLexer()
            while (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
                val before = builder.currentOffset
                if (builder.tokenType == ShardTokenTypes.COMMA || builder.tokenType == ShardTokenTypes.SEMICOLON) {
                    builder.advanceLexer()
                    continue
                }
                parseImportItem()
                if (builder.tokenType == ShardTokenTypes.COMMA) {
                    builder.advanceLexer()
                }
                if (builder.currentOffset == before) {
                    builder.error("Expected file name in import list")
                    builder.advanceLexer()
                }
            }
            expect(ShardTokenTypes.RBRACE, "Expected '}'")
        } else if (builder.tokenType == ShardTokenTypes.KW_AS) {
            builder.advanceLexer()
            expect(ShardTokenTypes.IDENTIFIER, "Expected alias name after 'as'")
        }
        mark.done(ShardElementTypes.IMPORT_DECL)
    }

    private fun parseImportItem() {
        val mark = builder.mark()
        expect(ShardTokenTypes.IDENTIFIER, "Expected file name in import list")
        if (builder.tokenType == ShardTokenTypes.KW_AS) {
            builder.advanceLexer()
            expect(ShardTokenTypes.IDENTIFIER, "Expected alias name after 'as'")
        }
        mark.done(ShardElementTypes.IMPORT_ITEM)
    }

    // [library] interface Name[<T[: Constraint]>] [: Base1, Base2] [{ ... }]
    private fun parseInterfaceDecl() {
        val mark = builder.mark()
        if (builder.tokenType == ShardTokenTypes.KW_LIBRARY) {
            builder.advanceLexer()
        }
        expect(ShardTokenTypes.KW_INTERFACE, "Expected 'interface'")
        expect(ShardTokenTypes.IDENTIFIER, "Expected interface name")
        if (builder.tokenType == ShardTokenTypes.LESS) {
            parseTypeParamList()
        }
        if (builder.tokenType == ShardTokenTypes.COLON) {
            builder.advanceLexer()
            parseTypeRefList()
        }
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            parseMemberBlock { parseInterfaceMember() }
        }
        mark.done(ShardElementTypes.INTERFACE_DECL)
    }

    private fun parseInterfaceMember() {
        when (builder.tokenType) {
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> parseTestStmt()
            ShardTokenTypes.KW_MUT -> {
                if (builder.lookAhead(1) == ShardTokenTypes.KW_FUN) {
                    parseFunDecl()
                } else {
                    parseFieldDecl()
                }
            }
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR -> parseFieldDecl()
            ShardTokenTypes.SEMICOLON -> builder.advanceLexer()
            else -> {
                if (isInnerModifierInDeclAhead() || hasTypeBeforeVarName()) {
                    parseFieldDecl()
                } else {
                    builder.error("Unexpected member in interface")
                    builder.advanceLexer()
                }
            }
        }
    }

    // library Name[: Interface] { ... }
    private fun parseLibraryDecl() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_LIBRARY, "Expected 'library'")
        expect(ShardTokenTypes.IDENTIFIER, "Expected library name")
        if (builder.tokenType == ShardTokenTypes.COLON) {
            builder.advanceLexer()
            parseTypeRef(allowOrUnion = false)
        }
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            parseMemberBlock { parseLibraryOrImplMember() }
        }
        mark.done(ShardElementTypes.LIBRARY_DECL)
    }

    // data Name[<T[: Constraint]>] { [mut] [val|var] Type name [= expr], ... }
    private fun parseDataDecl() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_DATA, "Expected 'data'")
        expect(ShardTokenTypes.IDENTIFIER, "Expected data name")
        if (builder.tokenType == ShardTokenTypes.LESS) {
            parseTypeParamList()
        }
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            parseMemberBlock {
                parseDataFieldDecl()
                if (builder.tokenType == ShardTokenTypes.COMMA) {
                    builder.advanceLexer()
                }
            }
        }
        mark.done(ShardElementTypes.DATA_DECL)
    }

    private fun parseDataFieldDecl() {
        when (builder.tokenType) {
            ShardTokenTypes.KW_MUT,
            ShardTokenTypes.KW_VAL,
            ShardTokenTypes.KW_VAR,
            ShardTokenTypes.IDENTIFIER,
            ShardTokenTypes.LPAREN -> parseFieldDecl()
            ShardTokenTypes.SEMICOLON, ShardTokenTypes.COMMA -> builder.advanceLexer()
            else -> {
                builder.error("Expected field declaration")
                builder.advanceLexer()
            }
        }
    }

    // error Name | error Family { Variant(Type field, ...), UnitVariant }
    private fun parseErrorDecl() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_ERROR, "Expected 'error'")
        expect(ShardTokenTypes.IDENTIFIER, "Expected error name")
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            parseMemberBlock {
                if (builder.tokenType == ShardTokenTypes.IDENTIFIER) {
                    parseErrorVariant()
                    if (builder.tokenType == ShardTokenTypes.COMMA) {
                        builder.advanceLexer()
                    }
                } else if (builder.tokenType == ShardTokenTypes.COMMA || builder.tokenType == ShardTokenTypes.SEMICOLON) {
                    builder.advanceLexer()
                } else {
                    builder.error("Expected error variant")
                    builder.advanceLexer()
                }
            }
        }
        mark.done(ShardElementTypes.ERROR_DECL)
    }

    private fun parseErrorVariant() {
        val mark = builder.mark()
        expect(ShardTokenTypes.IDENTIFIER, "Expected variant name")
        if (builder.tokenType == ShardTokenTypes.LPAREN) {
            parseParamList()
        }
        mark.done(ShardElementTypes.ERROR_VARIANT)
    }

    // ImplName[<T[: Constraint]>]:InterfaceName[<...>](params) [[inner] uses [inner] [mut] Cap [alias], ...] { ... }
    private fun parseImplDecl() {
        val mark = builder.mark()
        expect(ShardTokenTypes.IDENTIFIER, "Expected impl name")
        if (builder.tokenType == ShardTokenTypes.LESS) {
            parseTypeParamList()
        }
        expect(ShardTokenTypes.COLON, "Expected ':'")
        consumeOptionalNamespacePrefix()
        expect(ShardTokenTypes.IDENTIFIER, "Expected interface name")
        if (builder.tokenType == ShardTokenTypes.LESS) {
            parseTypeArgList()
        }
        if (builder.tokenType == ShardTokenTypes.LPAREN) {
            parseParamList()
        }
        while (isUsesClauseStart()) {
            parseUsesClause()
        }
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            parseMemberBlock { parseLibraryOrImplMember() }
        }
        mark.done(ShardElementTypes.IMPL_DECL)
    }

    private fun parseLibraryOrImplMember() {
        when (builder.tokenType) {
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> parseTestStmt()
            ShardTokenTypes.KW_MUT -> {
                if (builder.lookAhead(1) == ShardTokenTypes.KW_FUN) {
                    parseFunDecl()
                } else {
                    parseFieldDecl()
                }
            }
            ShardTokenTypes.KW_BY -> parseByClause()
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR -> parseFieldDecl()
            ShardTokenTypes.SEMICOLON -> builder.advanceLexer()
            ShardTokenTypes.IDENTIFIER -> {
                when {
                    looksLikeDelegateBy() -> parseByClause()
                    builder.lookAhead(1) == ShardTokenTypes.EQUALS -> parseAssignFieldDecl()
                    isInnerModifierInDeclAhead() || hasTypeBeforeVarName() -> parseFieldDecl()
                    else -> parseFieldDecl()
                }
            }
            ShardTokenTypes.LPAREN -> parseFieldDecl()
            else -> {
                builder.error("Unexpected member")
                builder.advanceLexer()
            }
        }
    }

    private fun parseByClause() {
        val mark = builder.mark()
        if (builder.tokenType != ShardTokenTypes.KW_BY) {
            consumeOptionalNamespacePrefix()
            expect(ShardTokenTypes.IDENTIFIER, "Expected interface name before 'by'")
            if (builder.tokenType == ShardTokenTypes.LESS) {
                parseTypeArgList()
            }
        }
        expect(ShardTokenTypes.KW_BY, "Expected 'by'")
        parseExpr()
        mark.done(ShardElementTypes.BY_CLAUSE)
    }

    private fun parseAssignFieldDecl() {
        val mark = builder.mark()
        expect(ShardTokenTypes.IDENTIFIER, "Expected field name")
        expect(ShardTokenTypes.EQUALS, "Expected '='")
        parseExpr()
        mark.done(ShardElementTypes.ASSIGN_FIELD_DECL)
    }

    // [mut] fun name[<T[: Constraint]>](Type1 [name1], ...) [with ...] [-> ReturnType] [with ...] ({ ... } | = expr | by expr)
    private fun parseFunDecl() {
        val mark = builder.mark()
        if (builder.tokenType == ShardTokenTypes.KW_MUT) {
            builder.advanceLexer()
        }
        expect(ShardTokenTypes.KW_FUN, "Expected 'fun'")
        expect(ShardTokenTypes.IDENTIFIER, "Expected function name")
        if (builder.tokenType == ShardTokenTypes.LESS) {
            parseTypeParamList()
        }
        if (builder.tokenType == ShardTokenTypes.LPAREN) {
            parseParamList()
        } else {
            builder.error("Expected '('")
        }
        while (builder.tokenType == ShardTokenTypes.KW_WITH) {
            parseWithClause()
        }
        if (builder.tokenType == ShardTokenTypes.ARROW) {
            builder.advanceLexer()
            parseTypeRef(allowOrUnion = true)
        }
        while (builder.tokenType == ShardTokenTypes.KW_WITH) {
            parseWithClause()
        }
        when (builder.tokenType) {
            ShardTokenTypes.LBRACE -> parseBlock()
            ShardTokenTypes.EQUALS, ShardTokenTypes.KW_BY -> {
                builder.advanceLexer()
                parseExpr()
            }
        }
        mark.done(ShardElementTypes.FUN_DECL)
    }

    // [inner] [mut] [val|var] [Type] name [= expr]
    private fun parseFieldDecl() {
        val mark = builder.mark()
        if (isInnerModifierInDeclAhead()) {
            builder.advanceLexer()
        }
        if (builder.tokenType == ShardTokenTypes.KW_MUT) {
            builder.advanceLexer()
        }
        if (builder.tokenType == ShardTokenTypes.KW_VAL || builder.tokenType == ShardTokenTypes.KW_VAR) {
            builder.advanceLexer()
        }
        if (hasTypeBeforeVarName()) {
            parseTypeRef(allowOrUnion = true)
        }
        if (builder.tokenType == ShardTokenTypes.IDENTIFIER) {
            builder.advanceLexer()
        } else {
            builder.error("Expected field name")
        }
        if (builder.tokenType == ShardTokenTypes.EQUALS) {
            builder.advanceLexer()
            parseExpr()
        }
        mark.done(ShardElementTypes.FIELD_DECL)
    }

    private fun parseTypeParamList() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LESS, "Expected '<'")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.GREATER) {
            val before = builder.currentOffset
            parseTypeParam()
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else if (builder.tokenType != ShardTokenTypes.GREATER) {
                if (builder.tokenType == ShardTokenTypes.LBRACE ||
                    builder.tokenType == ShardTokenTypes.LPAREN ||
                    builder.tokenType == ShardTokenTypes.RBRACE
                ) {
                    builder.error("Expected '>'")
                    break
                }
            }
            if (builder.currentOffset == before) {
                builder.error("Expected type parameter")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.GREATER) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '>'")
        }
        mark.done(ShardElementTypes.TYPE_PARAM_LIST)
    }

    private fun parseTypeParam() {
        val mark = builder.mark()
        expect(ShardTokenTypes.IDENTIFIER, "Expected type parameter name")
        if (builder.tokenType == ShardTokenTypes.COLON) {
            builder.advanceLexer()
            parseTypeRef(allowOrUnion = false)
        }
        mark.done(ShardElementTypes.TYPE_PARAM)
    }

    private fun parseParamList() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RPAREN) {
            val before = builder.currentOffset
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
                continue
            }
            parseParam()
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else if (builder.tokenType != ShardTokenTypes.RPAREN) {
                if (builder.tokenType == ShardTokenTypes.LBRACE || builder.tokenType == ShardTokenTypes.RBRACE) {
                    builder.error("Expected ')'")
                    break
                }
            }
            if (builder.currentOffset == before) {
                builder.error("Expected parameter")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        mark.done(ShardElementTypes.PARAM_LIST)
    }

    // [mut] Type [name]
    private fun parseParam() {
        val mark = builder.mark()
        parseTypeRef(allowOrUnion = true)
        if (builder.tokenType == ShardTokenTypes.IDENTIFIER && !hasNewlineBeforeCurrent()) {
            builder.advanceLexer()
        }
        mark.done(ShardElementTypes.PARAM)
    }

    private fun parseWithClause() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_WITH, "Expected 'with'")
        parseCapabilitySpecList()
        mark.done(ShardElementTypes.WITH_CLAUSE)
    }

    private fun parseUsesClause() {
        val mark = builder.mark()
        if (isContextualInner() && builder.lookAhead(1) == ShardTokenTypes.KW_USES) {
            builder.advanceLexer()
        }
        expect(ShardTokenTypes.KW_USES, "Expected 'uses'")
        parseCapabilitySpecList()
        mark.done(ShardElementTypes.USES_CLAUSE)
    }

    private fun parseCapabilitySpecList() {
        while (!builder.eof()) {
            parseCapabilitySpec()
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else {
                break
            }
        }
    }

    // [inner] [mut] Type [alias]
    private fun parseCapabilitySpec() {
        val mark = builder.mark()
        if (isContextualInner() &&
            (builder.lookAhead(1) == ShardTokenTypes.KW_MUT || builder.lookAhead(1) == ShardTokenTypes.IDENTIFIER)
        ) {
            builder.advanceLexer()
        }
        parseTypeRef(allowOrUnion = false)
        if (builder.tokenType == ShardTokenTypes.IDENTIFIER && !hasNewlineBeforeCurrent()) {
            builder.advanceLexer()
        }
        mark.done(ShardElementTypes.CAPABILITY_SPEC)
    }

    private fun parseTypeRefList() {
        while (!builder.eof()) {
            parseTypeRef(allowOrUnion = false)
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else {
                break
            }
        }
    }

    // [mut] Ident[<TypeArg, ...>][?] | FunctionType[?] | PrimaryType or ErrorType
    private fun parseTypeRef(allowOrUnion: Boolean) {
        val mark = builder.mark()
        parsePrimaryTypeRef()
        if (allowOrUnion && builder.tokenType == ShardTokenTypes.KW_OR) {
            builder.advanceLexer()
            parseTypeRef(allowOrUnion = true)
        }
        mark.done(ShardElementTypes.TYPE_REF)
    }

    private fun parsePrimaryTypeRef() {
        if (builder.tokenType == ShardTokenTypes.LPAREN) {
            if (looksLikeFunctionTypeAfterParen()) {
                parseFunctionType()
            } else {
                builder.advanceLexer()
                parseTypeRef(allowOrUnion = true)
                expect(ShardTokenTypes.RPAREN, "Expected ')'")
            }
            if (builder.tokenType == ShardTokenTypes.QUESTION) {
                builder.advanceLexer()
            }
            return
        }

        if (builder.tokenType == ShardTokenTypes.KW_MUT) {
            builder.advanceLexer()
        }
        consumeOptionalNamespacePrefix()
        expect(ShardTokenTypes.IDENTIFIER, "Expected type name")
        if (builder.tokenType == ShardTokenTypes.LESS) {
            parseTypeArgList()
        }
        if (builder.tokenType == ShardTokenTypes.QUESTION) {
            builder.advanceLexer()
        }
    }

    private fun parseFunctionType() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RPAREN) {
            val before = builder.currentOffset
            parseTypeRef(allowOrUnion = true)
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else if (builder.tokenType != ShardTokenTypes.RPAREN) {
                break
            }
            if (builder.currentOffset == before) {
                builder.error("Expected parameter type")
                builder.advanceLexer()
            }
        }
        expect(ShardTokenTypes.RPAREN, "Expected ')'")
        expect(ShardTokenTypes.ARROW, "Expected '->'")
        parseTypeRef(allowOrUnion = true)
        mark.done(ShardElementTypes.FUNCTION_TYPE)
    }

    private fun parseTypeArgList() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LESS, "Expected '<'")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.GREATER) {
            val before = builder.currentOffset
            parseTypeRef(allowOrUnion = true)
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else if (builder.tokenType != ShardTokenTypes.GREATER) {
                break
            }
            if (builder.currentOffset == before) {
                builder.error("Expected type argument")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.GREATER) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '>'")
        }
        mark.done(ShardElementTypes.TYPE_ARG_LIST)
    }

    private fun parseMemberBlock(parseMember: () -> Unit) {
        expect(ShardTokenTypes.LBRACE, "Expected '{'")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            val before = builder.currentOffset
            parseMember()
            if (builder.currentOffset == before) {
                builder.error("Unexpected token")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RBRACE) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '}'")
        }
    }

    private fun parseBlock() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LBRACE, "Expected '{'")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            val before = builder.currentOffset
            if (builder.tokenType == ShardTokenTypes.SEMICOLON) {
                builder.advanceLexer()
                continue
            }
            parseStatement()
            if (builder.currentOffset == before) {
                builder.error("Unexpected token in block")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RBRACE) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '}'")
        }
        mark.done(ShardElementTypes.BLOCK)
    }

    private fun parseStatement() {
        when (builder.tokenType) {
            ShardTokenTypes.LBRACE -> parseBlock()
            ShardTokenTypes.KW_IF -> parseIfStmt()
            ShardTokenTypes.KW_WHILE -> parseWhileStmt()
            ShardTokenTypes.KW_FOR -> parseForStmt()
            ShardTokenTypes.KW_USE -> parseUseStmt()
            ShardTokenTypes.KW_REVOKE -> parseRevokeStmt()
            ShardTokenTypes.KW_SELECT -> parseSelectStmt()
            ShardTokenTypes.KW_RETURN -> parseReturnStmt()
            ShardTokenTypes.KW_BREAK -> parseSimpleStmt(ShardElementTypes.BREAK_STMT)
            ShardTokenTypes.KW_CONTINUE -> parseSimpleStmt(ShardElementTypes.CONTINUE_STMT)
            ShardTokenTypes.ELLIPSIS -> parseSimpleStmt(ShardElementTypes.ELLIPSIS_STMT)
            ShardTokenTypes.KW_FUN -> parseFunDecl()
            ShardTokenTypes.KW_TEST -> parseTestStmt()
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR -> parseVarDeclStmt()
            ShardTokenTypes.KW_MUT -> {
                if (builder.lookAhead(1) == ShardTokenTypes.KW_FUN) {
                    builder.error("Local function cannot be declared 'mut'")
                    parseFunDecl()
                } else {
                    parseVarDeclStmt()
                }
            }
            ShardTokenTypes.SEMICOLON -> builder.advanceLexer()
            else -> {
                if (isInnerModifierInStmtAhead() || looksLikeTypedVarDecl()) {
                    parseVarDeclStmt()
                } else {
                    parseAssignOrExprStmt()
                }
            }
        }
    }

    private fun parseIfStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_IF, "Expected 'if'")
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
            parseExpr()
        }
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            parseStatement()
        }
        if (builder.tokenType == ShardTokenTypes.KW_ELSE) {
            builder.advanceLexer()
            if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
                parseStatement()
            }
        }
        mark.done(ShardElementTypes.IF_STMT)
    }

    private fun parseTestStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_TEST, "Expected 'test'")

        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            builder.error("Block test requires a name")
            parseBlock()
            mark.done(ShardElementTypes.TEST_STMT)
            return
        }

        if (builder.tokenType == ShardTokenTypes.STRING_START) {
            val probe = builder.mark()
            parseStringExpr()
            val afterType = builder.tokenType
            val afterNewline = hasNewlineBeforeCurrent()
            val isNamed = !afterNewline &&
                afterType != null &&
                afterType != ShardTokenTypes.SEMICOLON &&
                afterType != ShardTokenTypes.RBRACE &&
                (afterType == ShardTokenTypes.LBRACE || !isTestStringContinuation(afterType))

            if (isNamed) {
                probe.drop()
                if (builder.tokenType == ShardTokenTypes.LBRACE) {
                    parseBlock()
                } else {
                    parseExpr()
                }
                mark.done(ShardElementTypes.TEST_STMT)
                return
            } else {
                probe.rollbackTo()
            }
        }

        if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            parseExpr()
        }
        mark.done(ShardElementTypes.TEST_STMT)
    }

    private fun isTestStringContinuation(type: IElementType): Boolean = type == ShardTokenTypes.DOT ||
        type == ShardTokenTypes.DOUBLE_COLON ||
        type == ShardTokenTypes.LPAREN ||
        type == ShardTokenTypes.LBRACKET ||
        type == ShardTokenTypes.ELVIS ||
        type == ShardTokenTypes.KW_OR ||
        type == ShardTokenTypes.KW_IS ||
        type == ShardTokenTypes.KW_AS ||
        type == ShardTokenTypes.RANGE ||
        type == ShardTokenTypes.PLUS ||
        type == ShardTokenTypes.MINUS ||
        type == ShardTokenTypes.STAR ||
        type == ShardTokenTypes.SLASH ||
        type == ShardTokenTypes.PERCENT ||
        type == ShardTokenTypes.EQUALS_EQUALS ||
        type == ShardTokenTypes.EQUALS_EQUALS_EQUALS ||
        type == ShardTokenTypes.BANG_EQUALS ||
        type == ShardTokenTypes.BANG_EQUALS_EQUALS ||
        type == ShardTokenTypes.LESS ||
        type == ShardTokenTypes.LESS_EQUALS ||
        type == ShardTokenTypes.GREATER ||
        type == ShardTokenTypes.GREATER_EQUALS ||
        type == ShardTokenTypes.AND_AND ||
        type == ShardTokenTypes.OR_OR ||
        type == ShardTokenTypes.PLUS_PLUS ||
        type == ShardTokenTypes.MINUS_MINUS ||
        type == ShardTokenTypes.BANG_BANG ||
        type == ShardTokenTypes.EQUALS ||
        type == ShardTokenTypes.PLUS_EQUALS ||
        type == ShardTokenTypes.MINUS_EQUALS

    private fun parseWhileStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_WHILE, "Expected 'while'")
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
            parseExpr()
        }
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            parseStatement()
        }
        mark.done(ShardElementTypes.WHILE_STMT)
    }

    private fun parseForStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_FOR, "Expected 'for'")
        if (builder.tokenType != ShardTokenTypes.LPAREN) {
            builder.error("Expected '('")
            mark.done(ShardElementTypes.FOR_STMT)
            return
        }
        builder.advanceLexer()

        val headerKind = detectForHeaderKind()
        when (headerKind) {
            ForHeaderKind.C_STYLE -> {
                if (builder.tokenType != ShardTokenTypes.SEMICOLON) {
                    parseForInitOrStep()
                }
                expect(ShardTokenTypes.SEMICOLON, "Expected ';'")
                if (builder.tokenType != ShardTokenTypes.SEMICOLON && builder.tokenType != ShardTokenTypes.RPAREN) {
                    parseExpr()
                }
                expect(ShardTokenTypes.SEMICOLON, "Expected ';'")
                if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
                    parseForInitOrStep()
                }
            }
            ForHeaderKind.FOR_IN -> {
                if (builder.tokenType == ShardTokenTypes.KW_VAL || builder.tokenType == ShardTokenTypes.KW_VAR) {
                    builder.advanceLexer()
                }
                expect(ShardTokenTypes.IDENTIFIER, "Expected loop variable")
                expect(ShardTokenTypes.KW_IN, "Expected 'in'")
                if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
                    parseExpr()
                }
            }
            ForHeaderKind.RANGE -> {
                expect(ShardTokenTypes.IDENTIFIER, "Expected loop variable")
                expect(ShardTokenTypes.EQUALS, "Expected '='")
                if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
                    parseExpr()
                }
            }
            ForHeaderKind.OTHER -> {
                if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
                    parseExpr()
                }
            }
        }

        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RPAREN && builder.tokenType != ShardTokenTypes.LBRACE) {
            builder.error("Unexpected token in for header")
            builder.advanceLexer()
        }
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            parseStatement()
        }
        mark.done(ShardElementTypes.FOR_STMT)
    }

    private fun parseForInitOrStep() {
        when (builder.tokenType) {
            ShardTokenTypes.KW_VAL, ShardTokenTypes.KW_VAR, ShardTokenTypes.KW_MUT -> parseVarDeclStmt()
            else -> {
                if (isInnerModifierInStmtAhead() || looksLikeTypedVarDecl()) {
                    parseVarDeclStmt()
                } else {
                    parseAssignOrExprStmt()
                }
            }
        }
    }

    private fun parseVarDeclStmt() {
        val mark = builder.mark()
        if (isInnerModifierInStmtAhead()) {
            builder.advanceLexer()
        }
        if (builder.tokenType == ShardTokenTypes.KW_MUT) {
            builder.advanceLexer()
        }
        if (builder.tokenType == ShardTokenTypes.KW_VAL || builder.tokenType == ShardTokenTypes.KW_VAR) {
            builder.advanceLexer()
        }
        if (hasTypeBeforeVarName()) {
            parseTypeRef(allowOrUnion = true)
        }
        if (builder.tokenType == ShardTokenTypes.IDENTIFIER) {
            builder.advanceLexer()
        } else {
            builder.error("Expected variable name")
        }
        if (builder.tokenType == ShardTokenTypes.EQUALS) {
            builder.advanceLexer()
            if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE && builder.tokenType != ShardTokenTypes.SEMICOLON) {
                parseExpr()
            } else {
                builder.error("Expected initializer expression")
            }
        }
        mark.done(ShardElementTypes.VAR_DECL_STMT)
    }

    private fun parseUseStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_USE, "Expected 'use'")
        if (looksLikeUseInterfaceImpl()) {
            parseTypeRef(allowOrUnion = false)
            parseMemberBlock { parseLibraryOrImplMember() }
        } else if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE && builder.tokenType != ShardTokenTypes.SEMICOLON) {
            parseExpr()
        } else {
            builder.error("Expected expression or interface implementation")
        }
        mark.done(ShardElementTypes.USE_STMT)
    }

    private fun parseRevokeStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_REVOKE, "Expected 'revoke'")
        parseTypeRef(allowOrUnion = false)
        mark.done(ShardElementTypes.REVOKE_STMT)
    }

    private fun parseSelectStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_SELECT, "Expected 'select'")
        if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE && builder.tokenType != ShardTokenTypes.SEMICOLON) {
            parseExpr()
        } else {
            builder.error("Expected library selection")
        }
        mark.done(ShardElementTypes.SELECT_STMT)
    }

    private fun parseReturnStmt() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_RETURN, "Expected 'return'")
        if (!builder.eof() &&
            !hasNewlineBeforeCurrent() &&
            builder.tokenType != ShardTokenTypes.RBRACE &&
            builder.tokenType != ShardTokenTypes.SEMICOLON
        ) {
            parseExpr()
        }
        mark.done(ShardElementTypes.RETURN_STMT)
    }

    private fun parseSimpleStmt(elementType: IElementType) {
        val mark = builder.mark()
        builder.advanceLexer()
        mark.done(elementType)
    }

    private fun parseAssignOrExprStmt() {
        val mark = builder.mark()
        parseExpr()
        val op = builder.tokenType
        if (op == ShardTokenTypes.EQUALS || op == ShardTokenTypes.PLUS_EQUALS || op == ShardTokenTypes.MINUS_EQUALS) {
            builder.advanceLexer()
            if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE && builder.tokenType != ShardTokenTypes.SEMICOLON) {
                parseExpr()
            } else {
                builder.error("Expected expression")
            }
            mark.done(ShardElementTypes.ASSIGN_STMT)
        } else {
            mark.done(ShardElementTypes.EXPR_STMT)
        }
    }

    // Expressions: lowest precedence = `or`
    private fun parseExpr() {
        parseOrExpr()
    }

    private fun parseOrExpr() {
        var mark = builder.mark()
        parseLogicalOrExpr()
        while (builder.tokenType == ShardTokenTypes.KW_OR) {
            builder.advanceLexer()
            if (builder.tokenType == ShardTokenTypes.LBRACE) {
                parseLambdaExpr()
            } else if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE && builder.tokenType != ShardTokenTypes.SEMICOLON) {
                parseLogicalOrExpr()
            } else {
                builder.error("Expected error handler")
            }
            mark.done(ShardElementTypes.OR_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseLogicalOrExpr() {
        var mark = builder.mark()
        parseLogicalAndExpr()
        while (builder.tokenType == ShardTokenTypes.OR_OR) {
            builder.advanceLexer()
            parseLogicalAndExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseLogicalAndExpr() {
        var mark = builder.mark()
        parseEqualityExpr()
        while (builder.tokenType == ShardTokenTypes.AND_AND) {
            builder.advanceLexer()
            parseEqualityExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseEqualityExpr() {
        var mark = builder.mark()
        parseComparisonExpr()
        while (
            builder.tokenType == ShardTokenTypes.EQUALS_EQUALS ||
            builder.tokenType == ShardTokenTypes.BANG_EQUALS ||
            builder.tokenType == ShardTokenTypes.EQUALS_EQUALS_EQUALS ||
            builder.tokenType == ShardTokenTypes.BANG_EQUALS_EQUALS
        ) {
            builder.advanceLexer()
            parseComparisonExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseComparisonExpr() {
        var mark = builder.mark()
        parseElvisExpr()
        while (true) {
            when (builder.tokenType) {
                ShardTokenTypes.LESS,
                ShardTokenTypes.LESS_EQUALS,
                ShardTokenTypes.GREATER,
                ShardTokenTypes.GREATER_EQUALS -> {
                    builder.advanceLexer()
                    parseElvisExpr()
                    mark.done(ShardElementTypes.BINARY_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.KW_IS -> {
                    builder.advanceLexer()
                    if (builder.tokenType == ShardTokenTypes.KW_NOT) {
                        builder.advanceLexer()
                    }
                    if (builder.tokenType == ShardTokenTypes.KW_NULL) {
                        val litMark = builder.mark()
                        builder.advanceLexer()
                        litMark.done(ShardElementTypes.LITERAL_EXPR)
                    } else {
                        parseTypeRef(allowOrUnion = false)
                    }
                    mark.done(ShardElementTypes.IS_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.KW_AS -> {
                    builder.advanceLexer()
                    parseTypeRef(allowOrUnion = false)
                    mark.done(ShardElementTypes.AS_EXPR)
                    mark = mark.precede()
                }
                else -> break
            }
        }
        mark.drop()
    }

    private fun parseElvisExpr() {
        var mark = builder.mark()
        parseRangeExpr()
        while (builder.tokenType == ShardTokenTypes.ELVIS) {
            builder.advanceLexer()
            parseRangeExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseRangeExpr() {
        var mark = builder.mark()
        parseAdditiveExpr()
        while (builder.tokenType == ShardTokenTypes.RANGE) {
            builder.advanceLexer()
            parseAdditiveExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseAdditiveExpr() {
        var mark = builder.mark()
        parseMultiplicativeExpr()
        while (builder.tokenType == ShardTokenTypes.PLUS || builder.tokenType == ShardTokenTypes.MINUS) {
            builder.advanceLexer()
            parseMultiplicativeExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseMultiplicativeExpr() {
        var mark = builder.mark()
        parseUnaryExpr()
        while (builder.tokenType == ShardTokenTypes.STAR ||
            builder.tokenType == ShardTokenTypes.SLASH ||
            builder.tokenType == ShardTokenTypes.PERCENT
        ) {
            builder.advanceLexer()
            parseUnaryExpr()
            mark.done(ShardElementTypes.BINARY_EXPR)
            mark = mark.precede()
        }
        mark.drop()
    }

    private fun parseUnaryExpr() {
        if (builder.tokenType == ShardTokenTypes.BANG || builder.tokenType == ShardTokenTypes.MINUS) {
            val mark = builder.mark()
            builder.advanceLexer()
            parseUnaryExpr()
            mark.done(ShardElementTypes.UNARY_EXPR)
        } else {
            parsePostfixExpr()
        }
    }

    private fun parsePostfixExpr() {
        var mark = builder.mark()
        parsePrimaryExpr()
        while (true) {
            when (builder.tokenType) {
                ShardTokenTypes.DOT -> {
                    builder.advanceLexer()
                    expect(ShardTokenTypes.IDENTIFIER, "Expected member name")
                    mark.done(ShardElementTypes.MEMBER_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.DOUBLE_COLON -> {
                    builder.advanceLexer()
                    if (builder.tokenType == ShardTokenTypes.LBRACE) {
                        parseStructInitBody()
                        mark.done(ShardElementTypes.STRUCT_INIT_EXPR)
                        mark = mark.precede()
                    } else {
                        expect(ShardTokenTypes.IDENTIFIER, "Expected static member name")
                        if (builder.tokenType == ShardTokenTypes.LESS && looksLikeTypeArgListForExpr()) {
                            parseTypeArgList()
                        }
                        mark.done(ShardElementTypes.MEMBER_EXPR)
                        mark = mark.precede()
                    }
                }
                ShardTokenTypes.LPAREN -> {
                    if (hasNewlineBeforeCurrent()) break
                    parseArgList()
                    if (builder.tokenType == ShardTokenTypes.LBRACE && !hasNewlineBeforeCurrent()) {
                        parseLambdaExpr()
                    }
                    mark.done(ShardElementTypes.CALL_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.LBRACE -> {
                    if (hasNewlineBeforeCurrent()) break
                    if (looksLikeAnonImplMemberBlock()) {
                        parseMemberBlock { parseLibraryOrImplMember() }
                        mark.done(ShardElementTypes.IMPL_EXPR)
                        mark = mark.precede()
                    } else {
                        parseLambdaExpr()
                        mark.done(ShardElementTypes.CALL_EXPR)
                        mark = mark.precede()
                    }
                }
                ShardTokenTypes.LBRACKET -> {
                    builder.advanceLexer()
                    if (builder.tokenType != ShardTokenTypes.RBRACKET && !builder.eof()) {
                        parseExpr()
                    }
                    if (builder.tokenType == ShardTokenTypes.RBRACKET) {
                        builder.advanceLexer()
                    } else {
                        builder.error("Expected ']'")
                    }
                    mark.done(ShardElementTypes.INDEX_EXPR)
                    mark = mark.precede()
                }
                ShardTokenTypes.PLUS_PLUS,
                ShardTokenTypes.MINUS_MINUS,
                ShardTokenTypes.BANG,
                ShardTokenTypes.BANG_BANG -> {
                    builder.advanceLexer()
                    mark.done(ShardElementTypes.POSTFIX_EXPR)
                    mark = mark.precede()
                }
                else -> break
            }
        }
        mark.drop()
    }

    private fun parseArgList() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RPAREN) {
            val before = builder.currentOffset
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
                continue
            }
            parseExpr()
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else if (builder.tokenType != ShardTokenTypes.RPAREN) {
                if (builder.tokenType == ShardTokenTypes.RBRACE || builder.tokenType == ShardTokenTypes.SEMICOLON) {
                    builder.error("Expected ')'")
                    break
                }
            }
            if (builder.currentOffset == before) {
                builder.error("Expected argument")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        mark.done(ShardElementTypes.ARG_LIST)
    }

    private fun parseStructInitBody() {
        expect(ShardTokenTypes.LBRACE, "Expected '{'")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            val before = builder.currentOffset
            if (builder.tokenType == ShardTokenTypes.COMMA || builder.tokenType == ShardTokenTypes.SEMICOLON) {
                builder.advanceLexer()
                continue
            }
            val fieldMark = builder.mark()
            expect(ShardTokenTypes.IDENTIFIER, "Expected field name")
            expect(ShardTokenTypes.EQUALS, "Expected '='")
            if (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE && builder.tokenType != ShardTokenTypes.COMMA) {
                parseExpr()
            }
            fieldMark.done(ShardElementTypes.FIELD_INIT)
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            }
            if (builder.currentOffset == before) {
                builder.error("Expected field initializer")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RBRACE) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '}'")
        }
    }

    private fun parsePrimaryExpr() {
        when (builder.tokenType) {
            ShardTokenTypes.INT_LITERAL,
            ShardTokenTypes.DOUBLE_LITERAL,
            ShardTokenTypes.CHAR_LITERAL,
            ShardTokenTypes.KW_TRUE,
            ShardTokenTypes.KW_FALSE,
            ShardTokenTypes.KW_NULL,
            ShardTokenTypes.KW_ERROR -> {
                val mark = builder.mark()
                builder.advanceLexer()
                mark.done(ShardElementTypes.LITERAL_EXPR)
            }
            ShardTokenTypes.STRING_START -> parseStringExpr()
            ShardTokenTypes.LBRACKET -> parseArrayExpr()
            ShardTokenTypes.LPAREN -> parseParenExpr()
            ShardTokenTypes.LBRACE -> parseLambdaExpr()
            ShardTokenTypes.KW_IF -> parseIfExpr()
            ShardTokenTypes.IDENTIFIER -> parseIdentifierOrImplExpr()
            else -> {
                builder.error("Expected expression")
                if (!builder.eof() &&
                    builder.tokenType != ShardTokenTypes.RPAREN &&
                    builder.tokenType != ShardTokenTypes.RBRACKET &&
                    builder.tokenType != ShardTokenTypes.RBRACE &&
                    builder.tokenType != ShardTokenTypes.COMMA &&
                    builder.tokenType != ShardTokenTypes.SEMICOLON
                ) {
                    builder.advanceLexer()
                }
            }
        }
    }

    private fun parseIfExpr() {
        val mark = builder.mark()
        expect(ShardTokenTypes.KW_IF, "Expected 'if'")
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        parseExpr()
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        parseIfExprBranch()
        expect(ShardTokenTypes.KW_ELSE, "Expected 'else' in 'if' expression")
        parseIfExprBranch()
        mark.done(ShardElementTypes.IF_EXPR)
    }

    private fun parseIfExprBranch() {
        if (builder.tokenType == ShardTokenTypes.LBRACE) {
            parseLambdaExpr()
        } else {
            parseExpr()
        }
    }

    private fun parseIdentifierOrImplExpr() {
        val mark = builder.mark()
        consumeOptionalNamespacePrefix()
        expect(ShardTokenTypes.IDENTIFIER, "Expected identifier")
        if (builder.tokenType == ShardTokenTypes.LESS && looksLikeTypeArgListForExpr()) {
            parseTypeArgList()
        }
        if (builder.tokenType == ShardTokenTypes.COLON && builder.lookAhead(1) == ShardTokenTypes.IDENTIFIER) {
            builder.advanceLexer()
            consumeOptionalNamespacePrefix()
            expect(ShardTokenTypes.IDENTIFIER, "Expected interface name")
            if (builder.tokenType == ShardTokenTypes.LESS && looksLikeTypeArgListForExpr()) {
                parseTypeArgList()
            }
            mark.done(ShardElementTypes.IMPL_EXPR)
        } else {
            mark.done(ShardElementTypes.REF_EXPR)
        }
    }

    private fun parseStringExpr() {
        val mark = builder.mark()
        expect(ShardTokenTypes.STRING_START, "Expected '\"'")
        while (!builder.eof()) {
            val before = builder.currentOffset
            when (builder.tokenType) {
                ShardTokenTypes.STRING_TEXT, ShardTokenTypes.VALID_STRING_ESCAPE -> builder.advanceLexer()
                ShardTokenTypes.INTERPOLATION_START -> parseStringInterpolation()
                ShardTokenTypes.STRING_END -> {
                    builder.advanceLexer()
                    mark.done(ShardElementTypes.STRING_EXPR)
                    return
                }
                else -> {
                    builder.error("Unexpected token in string")
                    builder.advanceLexer()
                }
            }
            if (builder.currentOffset == before) {
                builder.advanceLexer()
            }
        }
        builder.error("Unterminated string literal")
        mark.done(ShardElementTypes.STRING_EXPR)
    }

    private fun parseStringInterpolation() {
        val mark = builder.mark()
        expect(ShardTokenTypes.INTERPOLATION_START, "Expected '{'")
        if (builder.tokenType != ShardTokenTypes.INTERPOLATION_END &&
            builder.tokenType != ShardTokenTypes.STRING_END &&
            !builder.eof()
        ) {
            parseExpr()
        }
        while (!builder.eof() &&
            builder.tokenType != ShardTokenTypes.INTERPOLATION_END &&
            builder.tokenType != ShardTokenTypes.STRING_END
        ) {
            val before = builder.currentOffset
            builder.error("Expected '}'")
            builder.advanceLexer()
            if (builder.currentOffset == before) break
        }
        if (builder.tokenType == ShardTokenTypes.INTERPOLATION_END) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '}'")
        }
        mark.done(ShardElementTypes.STRING_INTERPOLATION)
    }

    private fun parseArrayExpr() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LBRACKET, "Expected '['")
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACKET) {
            val before = builder.currentOffset
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
                continue
            }
            parseExpr()
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else if (builder.tokenType != ShardTokenTypes.RBRACKET) {
                if (builder.tokenType == ShardTokenTypes.RBRACE || builder.tokenType == ShardTokenTypes.SEMICOLON) {
                    builder.error("Expected ']'")
                    break
                }
            }
            if (builder.currentOffset == before) {
                builder.error("Expected array element")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RBRACKET) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ']'")
        }
        mark.done(ShardElementTypes.ARRAY_EXPR)
    }

    private fun parseParenExpr() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LPAREN, "Expected '('")
        if (builder.tokenType != ShardTokenTypes.RPAREN && !builder.eof()) {
            parseExpr()
        }
        if (builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
        } else {
            builder.error("Expected ')'")
        }
        mark.done(ShardElementTypes.PAREN_EXPR)
    }

    private fun parseLambdaExpr() {
        val mark = builder.mark()
        expect(ShardTokenTypes.LBRACE, "Expected '{'")
        if (hasLambdaParamsArrow()) {
            if (builder.tokenType == ShardTokenTypes.LPAREN) {
                builder.advanceLexer()
                parseLambdaParams()
                expect(ShardTokenTypes.RPAREN, "Expected ')'")
            } else {
                parseLambdaParams()
            }
            expect(ShardTokenTypes.ARROW, "Expected '->'")
        }
        while (!builder.eof() && builder.tokenType != ShardTokenTypes.RBRACE) {
            val before = builder.currentOffset
            if (builder.tokenType == ShardTokenTypes.SEMICOLON) {
                builder.advanceLexer()
                continue
            }
            parseStatement()
            if (builder.currentOffset == before) {
                builder.error("Unexpected token in lambda")
                builder.advanceLexer()
            }
        }
        if (builder.tokenType == ShardTokenTypes.RBRACE) {
            builder.advanceLexer()
        } else {
            builder.error("Expected '}'")
        }
        mark.done(ShardElementTypes.LAMBDA_EXPR)
    }

    private fun parseLambdaParams() {
        while (!builder.eof() &&
            builder.tokenType != ShardTokenTypes.ARROW &&
            builder.tokenType != ShardTokenTypes.RPAREN
        ) {
            val before = builder.currentOffset
            val paramMark = builder.mark()
            if (hasTypeBeforeVarName()) {
                parseTypeRef(allowOrUnion = true)
            }
            expect(ShardTokenTypes.IDENTIFIER, "Expected lambda parameter name")
            paramMark.done(ShardElementTypes.LAMBDA_PARAM)
            if (builder.tokenType == ShardTokenTypes.COMMA) {
                builder.advanceLexer()
            } else {
                break
            }
            if (builder.currentOffset == before) break
        }
    }

    // ---- Lookahead helpers ----

    private fun isContextualInner(): Boolean =
        builder.tokenType == ShardTokenTypes.IDENTIFIER && builder.tokenText == "inner"

    private fun isUsesClauseStart(): Boolean =
        builder.tokenType == ShardTokenTypes.KW_USES ||
            (isContextualInner() && builder.lookAhead(1) == ShardTokenTypes.KW_USES)

    private fun isInnerModifierInDeclAhead(): Boolean {
        if (!isContextualInner()) return false
        val next = builder.lookAhead(1)
        return next == ShardTokenTypes.KW_MUT ||
            next == ShardTokenTypes.KW_VAL ||
            next == ShardTokenTypes.KW_VAR ||
            next == ShardTokenTypes.IDENTIFIER ||
            next == ShardTokenTypes.LPAREN
    }

    private fun isInnerModifierInStmtAhead(): Boolean {
        if (!isContextualInner()) return false
        val next = builder.lookAhead(1)
        if (next == ShardTokenTypes.KW_MUT || next == ShardTokenTypes.KW_VAL || next == ShardTokenTypes.KW_VAR) {
            return true
        }
        val mark = builder.mark()
        builder.advanceLexer()
        val ok = tryConsumeTypeRefForLookahead() &&
            builder.tokenType == ShardTokenTypes.IDENTIFIER &&
            !hasNewlineBeforeCurrent()
        mark.rollbackTo()
        return ok
    }

    private fun looksLikeAnonImplMemberBlock(): Boolean {
        if (builder.tokenType != ShardTokenTypes.LBRACE) return false
        val mark = builder.mark()
        builder.advanceLexer()
        var depth = 1
        var atLineStart = true
        while (!builder.eof() && depth > 0) {
            val tt = builder.tokenType
            if (tt == ShardTokenTypes.LBRACE) {
                depth++
                atLineStart = false
                builder.advanceLexer()
                continue
            }
            if (tt == ShardTokenTypes.RBRACE) {
                depth--
                atLineStart = false
                builder.advanceLexer()
                continue
            }
            if (depth == 1) {
                if (tt == ShardTokenTypes.SEMICOLON || hasNewlineBeforeCurrent()) {
                    atLineStart = true
                }
                if (atLineStart) {
                    if (tt == ShardTokenTypes.KW_FUN ||
                        (tt == ShardTokenTypes.KW_MUT && builder.lookAhead(1) == ShardTokenTypes.KW_FUN) ||
                        tt == ShardTokenTypes.KW_BY ||
                        (tt == ShardTokenTypes.IDENTIFIER && builder.lookAhead(1) == ShardTokenTypes.KW_BY)
                    ) {
                        mark.rollbackTo()
                        return true
                    }
                    atLineStart = false
                }
            }
            builder.advanceLexer()
        }
        mark.rollbackTo()
        return false
    }

    private fun looksLikeImplDecl(): Boolean {
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) return false
        val mark = builder.mark()
        builder.advanceLexer()
        if (builder.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = true)) {
            mark.rollbackTo()
            return false
        }
        val ok = builder.tokenType == ShardTokenTypes.COLON && builder.lookAhead(1) == ShardTokenTypes.IDENTIFIER
        mark.rollbackTo()
        return ok
    }

    private fun looksLikeTypedVarDecl(): Boolean {
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER && builder.tokenType != ShardTokenTypes.LPAREN) {
            return false
        }
        val mark = builder.mark()
        var ok = tryConsumeTypeRefForLookahead() &&
            builder.tokenType == ShardTokenTypes.IDENTIFIER &&
            !hasNewlineBeforeCurrent()
        if (ok) {
            builder.advanceLexer()
            ok = builder.eof() ||
                builder.tokenType == ShardTokenTypes.EQUALS ||
                builder.tokenType == ShardTokenTypes.SEMICOLON ||
                builder.tokenType == ShardTokenTypes.RBRACE ||
                hasNewlineBeforeCurrent()
        }
        mark.rollbackTo()
        return ok
    }

    private fun hasTypeBeforeVarName(): Boolean {
        val mark = builder.mark()
        val ok = tryConsumeTypeRefForLookahead() &&
            builder.tokenType == ShardTokenTypes.IDENTIFIER &&
            !hasNewlineBeforeCurrent()
        mark.rollbackTo()
        return ok
    }

    private fun looksLikeDelegateBy(): Boolean {
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) return false
        val mark = builder.mark()
        trySkipOptionalNamespacePrefix()
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) {
            mark.rollbackTo()
            return false
        }
        builder.advanceLexer()
        if (builder.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = false)) {
            mark.rollbackTo()
            return false
        }
        val ok = builder.tokenType == ShardTokenTypes.KW_BY
        mark.rollbackTo()
        return ok
    }

    private fun looksLikeUseInterfaceImpl(): Boolean {
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) return false
        val mark = builder.mark()
        trySkipOptionalNamespacePrefix()
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) {
            mark.rollbackTo()
            return false
        }
        builder.advanceLexer()
        if (builder.tokenType == ShardTokenTypes.LESS && !skipBalancedAngles(allowColon = false)) {
            mark.rollbackTo()
            return false
        }
        val ok = builder.tokenType == ShardTokenTypes.LBRACE && !hasNewlineBeforeCurrent()
        mark.rollbackTo()
        return ok
    }

    private fun looksLikeFunctionTypeAfterParen(): Boolean {
        if (builder.tokenType != ShardTokenTypes.LPAREN) return false
        val mark = builder.mark()
        var depth = 0
        while (!builder.eof()) {
            when (builder.tokenType) {
                ShardTokenTypes.LPAREN -> depth++
                ShardTokenTypes.RPAREN -> {
                    depth--
                    if (depth == 0) {
                        builder.advanceLexer()
                        val isFn = builder.tokenType == ShardTokenTypes.ARROW
                        mark.rollbackTo()
                        return isFn
                    }
                }
                ShardTokenTypes.LBRACE, ShardTokenTypes.RBRACE, ShardTokenTypes.SEMICOLON -> {
                    mark.rollbackTo()
                    return false
                }
            }
            builder.advanceLexer()
        }
        mark.rollbackTo()
        return false
    }

    private fun tryConsumeTypeRefForLookahead(): Boolean {
        if (!tryConsumePrimaryTypeRefForLookahead()) return false
        while (builder.tokenType == ShardTokenTypes.KW_OR) {
            builder.advanceLexer()
            if (!tryConsumePrimaryTypeRefForLookahead()) return false
        }
        return true
    }

    private fun tryConsumePrimaryTypeRefForLookahead(): Boolean {
        if (builder.tokenType == ShardTokenTypes.LPAREN) {
            if (looksLikeFunctionTypeAfterParen()) {
                builder.advanceLexer()
                while (!builder.eof() && builder.tokenType != ShardTokenTypes.RPAREN) {
                    if (!tryConsumeTypeRefForLookahead()) return false
                    if (builder.tokenType == ShardTokenTypes.COMMA) {
                        builder.advanceLexer()
                    } else if (builder.tokenType != ShardTokenTypes.RPAREN) {
                        return false
                    }
                }
                if (builder.tokenType != ShardTokenTypes.RPAREN) return false
                builder.advanceLexer()
                if (builder.tokenType != ShardTokenTypes.ARROW) return false
                builder.advanceLexer()
                if (!tryConsumeTypeRefForLookahead()) return false
            } else {
                builder.advanceLexer()
                if (!tryConsumeTypeRefForLookahead()) return false
                if (builder.tokenType != ShardTokenTypes.RPAREN) return false
                builder.advanceLexer()
            }
            if (builder.tokenType == ShardTokenTypes.QUESTION) {
                builder.advanceLexer()
            }
            return true
        }
        if (builder.tokenType == ShardTokenTypes.KW_MUT) {
            builder.advanceLexer()
        }
        trySkipOptionalNamespacePrefix()
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) return false
        builder.advanceLexer()
        if (builder.tokenType == ShardTokenTypes.LESS) {
            if (!skipBalancedAngles(allowColon = false)) return false
        }
        if (builder.tokenType == ShardTokenTypes.QUESTION) {
            builder.advanceLexer()
        }
        return true
    }

    private fun skipBalancedAngles(allowColon: Boolean): Boolean {
        if (builder.tokenType != ShardTokenTypes.LESS) return false
        val mark = builder.mark()
        var depth = 0
        while (!builder.eof()) {
            when (builder.tokenType) {
                ShardTokenTypes.LESS -> depth++
                ShardTokenTypes.GREATER -> {
                    depth--
                    if (depth == 0) {
                        builder.advanceLexer()
                        mark.drop()
                        return true
                    }
                }
                ShardTokenTypes.COLON -> {
                    if (!allowColon) {
                        mark.rollbackTo()
                        return false
                    }
                }
                ShardTokenTypes.IDENTIFIER,
                ShardTokenTypes.SLASH,
                ShardTokenTypes.HASH,
                ShardTokenTypes.COMMA,
                ShardTokenTypes.QUESTION,
                ShardTokenTypes.KW_MUT,
                ShardTokenTypes.KW_OR,
                ShardTokenTypes.LPAREN,
                ShardTokenTypes.RPAREN,
                ShardTokenTypes.ARROW -> Unit
                else -> {
                    mark.rollbackTo()
                    return false
                }
            }
            builder.advanceLexer()
        }
        mark.rollbackTo()
        return false
    }

    private fun looksLikeTypeArgListForExpr(): Boolean {
        if (builder.tokenType != ShardTokenTypes.LESS) return false
        val mark = builder.mark()
        val closed = skipBalancedAngles(allowColon = false)
        val next = builder.tokenType
        val ok = closed && (
            next == ShardTokenTypes.COLON ||
                next == ShardTokenTypes.LPAREN ||
                next == ShardTokenTypes.DOUBLE_COLON ||
                next == ShardTokenTypes.DOT ||
                next == ShardTokenTypes.LBRACE
            )
        mark.rollbackTo()
        return ok
    }

    private fun hasLambdaParamsArrow(): Boolean {
        val mark = builder.mark()
        val hasParen = builder.tokenType == ShardTokenTypes.LPAREN
        if (hasParen) {
            builder.advanceLexer()
        }
        var ok = false
        if (builder.tokenType == ShardTokenTypes.ARROW && !hasParen) {
            ok = true
        } else if (hasParen && builder.tokenType == ShardTokenTypes.RPAREN) {
            builder.advanceLexer()
            ok = builder.tokenType == ShardTokenTypes.ARROW
        } else {
            var valid = true
            while (!builder.eof()) {
                val before = builder.currentOffset
                if (hasTypeBeforeVarName()) {
                    tryConsumeTypeRefForLookahead()
                }
                if (builder.tokenType != ShardTokenTypes.IDENTIFIER) {
                    valid = false
                    break
                }
                builder.advanceLexer()
                if (builder.tokenType == ShardTokenTypes.COMMA) {
                    builder.advanceLexer()
                } else {
                    break
                }
                if (builder.currentOffset == before) {
                    valid = false
                    break
                }
            }
            if (valid && hasParen) {
                if (builder.tokenType == ShardTokenTypes.RPAREN) {
                    builder.advanceLexer()
                } else {
                    valid = false
                }
            }
            ok = valid && builder.tokenType == ShardTokenTypes.ARROW
        }
        mark.rollbackTo()
        return ok
    }

    private enum class ForHeaderKind {
        C_STYLE,
        FOR_IN,
        RANGE,
        OTHER,
    }

    private fun detectForHeaderKind(): ForHeaderKind {
        val mark = builder.mark()
        var parenDepth = 0
        var hasIn = false
        var isRange = false
        var first = true
        while (!builder.eof()) {
            val tt = builder.tokenType
            if (parenDepth == 0) {
                if (tt == ShardTokenTypes.RPAREN) break
                if (tt == ShardTokenTypes.SEMICOLON) {
                    mark.rollbackTo()
                    return ForHeaderKind.C_STYLE
                }
                if (tt == ShardTokenTypes.KW_IN) {
                    hasIn = true
                }
                if (first && tt == ShardTokenTypes.IDENTIFIER && builder.lookAhead(1) == ShardTokenTypes.EQUALS) {
                    isRange = true
                }
                first = false
            }
            if (tt == ShardTokenTypes.LPAREN) parenDepth++
            if (tt == ShardTokenTypes.RPAREN) parenDepth--
            if (tt == ShardTokenTypes.LBRACE && parenDepth == 0) break
            builder.advanceLexer()
        }
        mark.rollbackTo()
        return when {
            hasIn -> ForHeaderKind.FOR_IN
            isRange -> ForHeaderKind.RANGE
            else -> ForHeaderKind.OTHER
        }
    }

    private fun hasNewlineBeforeCurrent(): Boolean {
        if (builder.eof()) return true
        var step = -1
        while (true) {
            val raw = builder.rawLookup(step) ?: return false
            if (raw == TokenType.WHITE_SPACE) {
                val start = builder.rawTokenTypeStart(step)
                val end = if (step == -1) builder.currentOffset else builder.rawTokenTypeStart(step + 1)
                val text = builder.originalText
                val limit = end.coerceAtMost(text.length)
                for (i in start until limit) {
                    if (text[i] == '\n' || text[i] == '\r') return true
                }
                step--
            } else if (raw in ShardTokenTypes.COMMENTS) {
                step--
            } else {
                return false
            }
        }
    }

    private fun looksLikeNamespacePrefix(): Boolean {
        if (builder.tokenType != ShardTokenTypes.IDENTIFIER) return false
        var offset = 1
        while (builder.lookAhead(offset) == ShardTokenTypes.SLASH &&
            builder.lookAhead(offset + 1) == ShardTokenTypes.IDENTIFIER
        ) {
            offset += 2
        }
        return builder.lookAhead(offset) == ShardTokenTypes.HASH
    }

    private fun consumeOptionalNamespacePrefix() {
        if (!looksLikeNamespacePrefix()) return
        builder.advanceLexer()
        while (builder.tokenType == ShardTokenTypes.SLASH) {
            builder.advanceLexer()
            expect(ShardTokenTypes.IDENTIFIER, "Expected namespace segment")
        }
        expect(ShardTokenTypes.HASH, "Expected '#'")
    }

    private fun trySkipOptionalNamespacePrefix(): Boolean {
        if (!looksLikeNamespacePrefix()) return false
        builder.advanceLexer()
        while (builder.tokenType == ShardTokenTypes.SLASH) {
            builder.advanceLexer()
            builder.advanceLexer()
        }
        if (builder.tokenType == ShardTokenTypes.HASH) {
            builder.advanceLexer()
        }
        return true
    }

    private fun expect(tokenType: IElementType, message: String): Boolean {
        return if (builder.tokenType == tokenType) {
            builder.advanceLexer()
            true
        } else {
            builder.error(message)
            false
        }
    }
}
