namespace Shard.Compiler;

public enum TokenKind
{
    EndOfFile,
    NewLine,
    Error,

    Identifier,
    IntLiteral,
    DoubleLiteral,
    CharLiteral,

    StringStart,
    StringText,
    InterpolationStart,
    InterpolationEnd,
    StringEnd,

    KwAs,
    KwImport,
    KwError,
    KwOr,
    KwInterface,
    KwLibrary,
    KwData,
    KwFun,
    KwUses,
    KwWith,
    KwUse,
    KwRevoke,
    KwSelect,
    KwBy,
    KwVal,
    KwVar,
    KwMut,
    KwFor,
    KwWhile,
    KwIn,
    KwIf,
    KwElse,
    KwReturn,
    KwBreak,
    KwContinue,
    KwIs,
    KwNot,
    KwNull,
    KwTrue,
    KwFalse,
    KwTest,

    LBrace,
    RBrace,
    LParen,
    RParen,
    LBracket,
    RBracket,
    Colon,
    DoubleColon,
    Hash,
    Semicolon,
    Comma,
    Dot,
    Range,
    Ellipsis,
    Question,
    Elvis,
    Arrow,

    Equals,
    PlusEquals,
    MinusEquals,
    EqualsEqualsEquals,
    EqualsEquals,
    BangEqualsEquals,
    BangEquals,
    Less,
    LessEquals,
    Greater,
    GreaterEquals,
    Plus,
    Minus,
    PlusPlus,
    MinusMinus,
    Star,
    Slash,
    Percent,
    Bang,
    BangBang,
    AndAnd,
    OrOr
}

public readonly record struct SourceSpan(string File, int Line, int Column, int Length, int Offset = 0);

public sealed record Token(TokenKind Kind, string Lexeme, SourceSpan Span)
{
    public override string ToString() => Kind == TokenKind.NewLine
        ? $"NewLine ({Span.File}:{Span.Line}:{Span.Column})"
        : $"{Kind} '{Lexeme}' ({Span.File}:{Span.Line}:{Span.Column})";
}
