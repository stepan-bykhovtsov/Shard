namespace Shard.Compiler.Lexing;

internal static class KeywordTable
{
    private static readonly Dictionary<string, TokenKind> Keywords = new()
    {
        ["as"] = TokenKind.KwAs,
        ["import"] = TokenKind.KwImport,
        ["error"] = TokenKind.KwError,
        ["or"] = TokenKind.KwOr,
        ["interface"] = TokenKind.KwInterface,
        ["library"] = TokenKind.KwLibrary,
        ["data"] = TokenKind.KwData,
        ["enum"] = TokenKind.KwEnum,
        ["union"] = TokenKind.KwUnion,
        ["typealias"] = TokenKind.KwTypealias,
        ["match"] = TokenKind.KwMatch,
        ["select"] = TokenKind.KwSelect,
        ["fun"] = TokenKind.KwFun,
        ["uses"] = TokenKind.KwUses,
        ["with"] = TokenKind.KwWith,
        ["use"] = TokenKind.KwUse,
        ["revoke"] = TokenKind.KwRevoke,
        ["uselib"] = TokenKind.KwUselib,
        ["by"] = TokenKind.KwBy,
        ["val"] = TokenKind.KwVal,
        ["var"] = TokenKind.KwVar,
        ["mut"] = TokenKind.KwMut,
        ["for"] = TokenKind.KwFor,
        ["while"] = TokenKind.KwWhile,
        ["in"] = TokenKind.KwIn,
        ["if"] = TokenKind.KwIf,
        ["else"] = TokenKind.KwElse,
        ["return"] = TokenKind.KwReturn,
        ["break"] = TokenKind.KwBreak,
        ["continue"] = TokenKind.KwContinue,
        ["is"] = TokenKind.KwIs,
        ["not"] = TokenKind.KwNot,
        ["null"] = TokenKind.KwNull,
        ["true"] = TokenKind.KwTrue,
        ["false"] = TokenKind.KwFalse,
        ["this"] = TokenKind.KwThis,
        ["test"] = TokenKind.KwTest,
    };

    public static TokenKind Resolve(string lexeme) =>
        Keywords.GetValueOrDefault(lexeme, TokenKind.Identifier);
}
