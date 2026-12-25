using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Types;

internal static class StringBuiltins
{
    private static readonly TypeRef IntType = Type("int");
    private static readonly TypeRef IntNullableType = Type("int", isNullable: true);
    private static readonly TypeRef BoolType = Type("bool");
    private static readonly TypeRef CharType = Type("char");
    private static readonly TypeRef CharNullableType = Type("char", isNullable: true);
    private static readonly TypeRef StringType = Type("string");

    private static readonly IReadOnlyDictionary<string, FunctionDecl> RootInstanceMethods = BuildMethods(listNamespace: null);
    private static readonly IReadOnlyDictionary<string, FunctionDecl> StlInstanceMethods = BuildMethods(listNamespace: "std/collections");

    public static IReadOnlyDictionary<string, FunctionDecl> GetInstanceMethods(ISymbolTable symbols) =>
        symbols.FindBuiltinInterfaceKey("List") == "std/collections#List"
            ? StlInstanceMethods
            : RootInstanceMethods;

    public static IReadOnlyDictionary<string, FunctionDecl> GetCursorInstanceMethods { get; } =
        new Dictionary<string, FunctionDecl>(StringComparer.Ordinal)
        {
            ["hasNext"] = Method("hasNext", BoolType),
            ["peek"] = Method("peek", CharNullableType),
            ["next"] = Method("next", CharNullableType, isMutable: true),
            ["prev"] = Method("prev", CharNullableType, isMutable: true),
            ["bytePos"] = Method("bytePos", IntType),
            ["charPos"] = Method("charPos", IntType),
        };

    private static IReadOnlyDictionary<string, FunctionDecl> BuildMethods(string? listNamespace)
    {
        var listCharType = ListOf(CharType, listNamespace);
        var listStringType = ListOf(StringType, listNamespace);
        var cursorType = new TypeRef("StringCursor", [], IsMutable: true);

        return new Dictionary<string, FunctionDecl>
        {
            ["length"] = Method("length", IntType),
            ["byteLength"] = Method("byteLength", IntType),
            ["sliceBytes"] = Method("sliceBytes", StringType, Param("startByte", IntType), Param("endByte", IntType)),
            ["cursor"] = Method("cursor", cursorType),
            ["isEmpty"] = Method("isEmpty", BoolType),
            ["isBlank"] = Method("isBlank", BoolType),

            ["get"] = Method("get", CharType, Param("index", IntType)),
            ["charAt"] = Method("charAt", CharType, Param("index", IntType)),
            ["charAtOrNull"] = Method("charAtOrNull", CharNullableType, Param("index", IntType)),
            ["toChars"] = Method("toChars", listCharType),

            ["contains"] = Method("contains", BoolType, Param("value", StringType)),
            ["startsWith"] = Method("startsWith", BoolType, Param("prefix", StringType)),
            ["endsWith"] = Method("endsWith", BoolType, Param("suffix", StringType)),
            ["indexOf"] = Method("indexOf", IntNullableType, Param("value", StringType)),
            ["indexOfFrom"] = Method("indexOfFrom", IntNullableType, Param("value", StringType), Param("startIndex", IntType)),
            ["lastIndexOf"] = Method("lastIndexOf", IntNullableType, Param("value", StringType)),

            ["substringFrom"] = Method("substringFrom", StringType, Param("startIndex", IntType)),
            ["substring"] = Method("substring", StringType, Param("startIndex", IntType), Param("length", IntType)),

            ["toLower"] = Method("toLower", StringType),
            ["toUpper"] = Method("toUpper", StringType),
            ["trim"] = Method("trim", StringType),
            ["trimStart"] = Method("trimStart", StringType),
            ["trimEnd"] = Method("trimEnd", StringType),
            ["padLeft"] = Method("padLeft", StringType, Param("totalWidth", IntType), Param("paddingChar", CharType)),
            ["padRight"] = Method("padRight", StringType, Param("totalWidth", IntType), Param("paddingChar", CharType)),
            ["replace"] = Method("replace", StringType, Param("oldValue", StringType), Param("newValue", StringType)),
            ["remove"] = Method("remove", StringType, Param("startIndex", IntType), Param("count", IntType)),
            ["insert"] = Method("insert", StringType, Param("startIndex", IntType), Param("value", StringType)),

            ["split"] = Method("split", listStringType, Param("separator", StringType)),
            ["splitChar"] = Method("splitChar", listStringType, Param("separator", CharType)),
            ["splitLines"] = Method("splitLines", listStringType),
        };
    }

    private static TypeRef Type(string name, bool isNullable = false) =>
        new(name, [], IsNullable: isNullable);

    private static TypeRef ListOf(TypeRef elementType, string? listNamespace) =>
        new("List", [new TypeRefArg(elementType)], IsMutable: true, Namespace: listNamespace);

    private static Parameter Param(string name, TypeRef type) =>
        new(type, name);

    private static FunctionDecl Method(string name, TypeRef returnType, params Parameter[] parameters) =>
        new(returnType, name, [.. parameters], [], Body: null);

    private static FunctionDecl Method(string name, TypeRef returnType, bool isMutable, params Parameter[] parameters) =>
        new(returnType, name, [.. parameters], [], Body: null, IsMutable: isMutable);
}
