package dev.shard.intellij.lexer

import com.intellij.psi.tree.IElementType
import com.intellij.psi.tree.TokenSet
import dev.shard.intellij.ShardLanguage

class ShardTokenType(debugName: String) : IElementType(debugName, ShardLanguage) {
    override fun toString(): String = "ShardTokenType.${super.toString()}"
}

object ShardTokenTypes {
    @JvmField val LINE_COMMENT = ShardTokenType("LINE_COMMENT")
    @JvmField val BLOCK_COMMENT = ShardTokenType("BLOCK_COMMENT")
    @JvmField val IDENTIFIER = ShardTokenType("IDENTIFIER")
    @JvmField val PRIMITIVE_TYPE = ShardTokenType("PRIMITIVE_TYPE")
    @JvmField val INT_LITERAL = ShardTokenType("INT_LITERAL")
    @JvmField val DOUBLE_LITERAL = ShardTokenType("DOUBLE_LITERAL")
    @JvmField val CHAR_LITERAL = ShardTokenType("CHAR_LITERAL")

    @JvmField val STRING_START = ShardTokenType("STRING_START")
    @JvmField val STRING_TEXT = ShardTokenType("STRING_TEXT")
    @JvmField val VALID_STRING_ESCAPE = ShardTokenType("VALID_STRING_ESCAPE")
    @JvmField val INTERPOLATION_START = ShardTokenType("INTERPOLATION_START")
    @JvmField val INTERPOLATION_END = ShardTokenType("INTERPOLATION_END")
    @JvmField val STRING_END = ShardTokenType("STRING_END")

    @JvmField val KW_AS = ShardTokenType("KW_AS")
    @JvmField val KW_IMPORT = ShardTokenType("KW_IMPORT")
    @JvmField val KW_INTERFACE = ShardTokenType("KW_INTERFACE")
    @JvmField val KW_LIBRARY = ShardTokenType("KW_LIBRARY")
    @JvmField val KW_DATA = ShardTokenType("KW_DATA")
    @JvmField val KW_FUN = ShardTokenType("KW_FUN")
    @JvmField val KW_USES = ShardTokenType("KW_USES")
    @JvmField val KW_WITH = ShardTokenType("KW_WITH")
    @JvmField val KW_USE = ShardTokenType("KW_USE")
    @JvmField val KW_REVOKE = ShardTokenType("KW_REVOKE")
    @JvmField val KW_USELIB = ShardTokenType("KW_USELIB")
    @JvmField val KW_BY = ShardTokenType("KW_BY")
    @JvmField val KW_VAL = ShardTokenType("KW_VAL")
    @JvmField val KW_VAR = ShardTokenType("KW_VAR")
    @JvmField val KW_MUT = ShardTokenType("KW_MUT")
    @JvmField val KW_FOR = ShardTokenType("KW_FOR")
    @JvmField val KW_WHILE = ShardTokenType("KW_WHILE")
    @JvmField val KW_IN = ShardTokenType("KW_IN")
    @JvmField val KW_IF = ShardTokenType("KW_IF")
    @JvmField val KW_ELSE = ShardTokenType("KW_ELSE")
    @JvmField val KW_RETURN = ShardTokenType("KW_RETURN")
    @JvmField val KW_BREAK = ShardTokenType("KW_BREAK")
    @JvmField val KW_CONTINUE = ShardTokenType("KW_CONTINUE")
    @JvmField val KW_IS = ShardTokenType("KW_IS")
    @JvmField val KW_NOT = ShardTokenType("KW_NOT")
    @JvmField val KW_NULL = ShardTokenType("KW_NULL")
    @JvmField val KW_TRUE = ShardTokenType("KW_TRUE")
    @JvmField val KW_FALSE = ShardTokenType("KW_FALSE")
    @JvmField val KW_THIS = ShardTokenType("KW_THIS")
    @JvmField val KW_ERROR = ShardTokenType("KW_ERROR")
    @JvmField val KW_OR = ShardTokenType("KW_OR")
    @JvmField val KW_TEST = ShardTokenType("KW_TEST")
    @JvmField val KW_ENUM = ShardTokenType("KW_ENUM")
    @JvmField val KW_UNION = ShardTokenType("KW_UNION")
    @JvmField val KW_TYPEALIAS = ShardTokenType("KW_TYPEALIAS")
    @JvmField val KW_MATCH = ShardTokenType("KW_MATCH")
    @JvmField val KW_SELECT = ShardTokenType("KW_SELECT")

    @JvmField val LBRACE = ShardTokenType("LBRACE")
    @JvmField val RBRACE = ShardTokenType("RBRACE")
    @JvmField val LPAREN = ShardTokenType("LPAREN")
    @JvmField val RPAREN = ShardTokenType("RPAREN")
    @JvmField val LBRACKET = ShardTokenType("LBRACKET")
    @JvmField val RBRACKET = ShardTokenType("RBRACKET")

    @JvmField val COLON = ShardTokenType("COLON")
    @JvmField val DOUBLE_COLON = ShardTokenType("DOUBLE_COLON")
    @JvmField val HASH = ShardTokenType("HASH")
    @JvmField val SEMICOLON = ShardTokenType("SEMICOLON")
    @JvmField val COMMA = ShardTokenType("COMMA")
    @JvmField val DOT = ShardTokenType("DOT")
    @JvmField val RANGE = ShardTokenType("RANGE")
    @JvmField val ELLIPSIS = ShardTokenType("ELLIPSIS")
    @JvmField val QUESTION = ShardTokenType("QUESTION")
    @JvmField val ELVIS = ShardTokenType("ELVIS")
    @JvmField val ARROW = ShardTokenType("ARROW")

    @JvmField val EQUALS = ShardTokenType("EQUALS")
    @JvmField val PLUS_EQUALS = ShardTokenType("PLUS_EQUALS")
    @JvmField val MINUS_EQUALS = ShardTokenType("MINUS_EQUALS")
    @JvmField val EQUALS_EQUALS = ShardTokenType("EQUALS_EQUALS")
    @JvmField val BANG_EQUALS = ShardTokenType("BANG_EQUALS")
    @JvmField val EQUALS_EQUALS_EQUALS = ShardTokenType("EQUALS_EQUALS_EQUALS")
    @JvmField val BANG_EQUALS_EQUALS = ShardTokenType("BANG_EQUALS_EQUALS")
    @JvmField val LESS = ShardTokenType("LESS")
    @JvmField val LESS_EQUALS = ShardTokenType("LESS_EQUALS")
    @JvmField val GREATER = ShardTokenType("GREATER")
    @JvmField val GREATER_EQUALS = ShardTokenType("GREATER_EQUALS")
    @JvmField val PLUS = ShardTokenType("PLUS")
    @JvmField val MINUS = ShardTokenType("MINUS")
    @JvmField val PLUS_PLUS = ShardTokenType("PLUS_PLUS")
    @JvmField val MINUS_MINUS = ShardTokenType("MINUS_MINUS")
    @JvmField val STAR = ShardTokenType("STAR")
    @JvmField val SLASH = ShardTokenType("SLASH")
    @JvmField val PERCENT = ShardTokenType("PERCENT")
    @JvmField val BANG = ShardTokenType("BANG")
    @JvmField val AND_AND = ShardTokenType("AND_AND")
    @JvmField val OR_OR = ShardTokenType("OR_OR")
    @JvmField val PIPE = ShardTokenType("PIPE")

    val KEYWORD_MAP: Map<String, IElementType> = mapOf(
        "as" to KW_AS,
        "import" to KW_IMPORT,
        "interface" to KW_INTERFACE,
        "library" to KW_LIBRARY,
        "data" to KW_DATA,
        "fun" to KW_FUN,
        "uses" to KW_USES,
        "with" to KW_WITH,
        "use" to KW_USE,
        "revoke" to KW_REVOKE,
        "uselib" to KW_USELIB,
        "by" to KW_BY,
        "val" to KW_VAL,
        "var" to KW_VAR,
        "mut" to KW_MUT,
        "for" to KW_FOR,
        "while" to KW_WHILE,
        "in" to KW_IN,
        "if" to KW_IF,
        "else" to KW_ELSE,
        "return" to KW_RETURN,
        "break" to KW_BREAK,
        "continue" to KW_CONTINUE,
        "is" to KW_IS,
        "not" to KW_NOT,
        "null" to KW_NULL,
        "true" to KW_TRUE,
        "false" to KW_FALSE,
        "this" to KW_THIS,
        "error" to KW_ERROR,
        "or" to KW_OR,
        "test" to KW_TEST,
        "enum" to KW_ENUM,
        "union" to KW_UNION,
        "typealias" to KW_TYPEALIAS,
        "match" to KW_MATCH,
        "select" to KW_SELECT,
    )

    val PRIMITIVE_TYPES: Set<String> = setOf(
        "int", "int8", "int16", "int32", "int64",
        "uint8", "uint16", "uint32", "uint64", "byte",
        "double", "string", "bool", "char", "void",
    )

    val RECOGNIZED_STRING_ESCAPES: Set<Char> = setOf('n', 't', 'r', 'b', 'f', '"', '\\', '{')
    val RECOGNIZED_CHAR_ESCAPES: Set<Char> = setOf('n', 't', 'r', 'b', 'f', '\'', '"', '\\', '0')

    /**
     * Ordered longest-match-first table for fixed operators and non-brace punctuation.
     * Braces (`{`, `}`) are handled by [LexerState] because they drive string interpolation.
     */
    val OPERATORS: List<Pair<String, IElementType>> = listOf(
        "..." to ELLIPSIS,
        ".." to RANGE,
        "::" to DOUBLE_COLON,
        "?:" to ELVIS,
        "->" to ARROW,
        "--" to MINUS_MINUS,
        "-=" to MINUS_EQUALS,
        "++" to PLUS_PLUS,
        "+=" to PLUS_EQUALS,
        "===" to EQUALS_EQUALS_EQUALS,
        "!==" to BANG_EQUALS_EQUALS,
        "==" to EQUALS_EQUALS,
        "!=" to BANG_EQUALS,
        "<=" to LESS_EQUALS,
        ">=" to GREATER_EQUALS,
        "&&" to AND_AND,
        "||" to OR_OR,
        "|" to PIPE,
        "." to DOT,
        ":" to COLON,
        "#" to HASH,
        ";" to SEMICOLON,
        "," to COMMA,
        "?" to QUESTION,
        "(" to LPAREN,
        ")" to RPAREN,
        "[" to LBRACKET,
        "]" to RBRACKET,
        "=" to EQUALS,
        "+" to PLUS,
        "-" to MINUS,
        "*" to STAR,
        "/" to SLASH,
        "%" to PERCENT,
        "!" to BANG,
        "<" to LESS,
        ">" to GREATER,
    )

    private val NON_OPERATOR_PUNCTUATION: Set<IElementType> = setOf(
        DOT, COMMA, SEMICOLON, LPAREN, RPAREN, LBRACKET, RBRACKET,
    )

    val KEYWORDS: TokenSet = TokenSet.create(*KEYWORD_MAP.values.toTypedArray())
    val COMMENTS: TokenSet = TokenSet.create(LINE_COMMENT, BLOCK_COMMENT)
    val STRINGS: TokenSet = TokenSet.create(STRING_START, STRING_TEXT, STRING_END)
    val NUMBERS: TokenSet = TokenSet.create(INT_LITERAL, DOUBLE_LITERAL)
    val OPERATORS_SET: TokenSet = TokenSet.create(
        *OPERATORS.map { it.second }.filter { it !in NON_OPERATOR_PUNCTUATION }.toTypedArray(),
    )
}
