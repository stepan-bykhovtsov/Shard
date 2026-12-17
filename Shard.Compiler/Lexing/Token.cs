namespace Shard.Compiler;

public enum TokenKind
{
    EndOfFile,
    NewLine,
    Error,

    Identifier,
    IntLiteral,
    DoubleLiteral,

    StringStart,
    StringText,
    InterpolationStart,
    InterpolationEnd,
    StringEnd,

    KwAs,
    KwError,
    KwOr,
    KwInterface,
    KwLibrary,
    KwData,
    KwFun,
    KwTest,
    KwUses,
    KwWith,
    KwUse,
    KwRevoke,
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

    LBrace,
    RBrace,
    LParen,
    RParen,
    LBracket,
    RBracket,
    Colon,
    DoubleColon,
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
    EqualsEquals,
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
    AndAnd,
    OrOr
}

public readonly record struct SourceSpan(string File, int Line, int Column, int Length);

public sealed record Token(TokenKind Kind, string Lexeme, SourceSpan Span)
{
    public override string ToString() => Kind == TokenKind.NewLine
        ? $"NewLine ({Span.File}:{Span.Line}:{Span.Column})"
        : $"{Kind} '{Lexeme}' ({Span.File}:{Span.Line}:{Span.Column})";
}
