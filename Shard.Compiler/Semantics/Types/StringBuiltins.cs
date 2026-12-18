using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics.Types;

internal static class StringBuiltins
{
    private static readonly TypeRef IntType = Type("int");
    private static readonly TypeRef IntNullableType = Type("int", isNullable: true);
    private static readonly TypeRef BoolType = Type("bool");
    private static readonly TypeRef CharType = Type("char");
    private static readonly TypeRef CharNullableType = Type("char", isNullable: true);
    private static readonly TypeRef StringType = Type("string");
    private static readonly TypeRef ListCharType = RawArrayOf(CharType);
    private static readonly TypeRef ListStringType = RawArrayOf(StringType);

    public static readonly IReadOnlyDictionary<string, FunctionDecl> InstanceMethods =
        new Dictionary<string, FunctionDecl>
        {
            ["length"] = Method("length", IntType),
            ["isEmpty"] = Method("isEmpty", BoolType),
            ["isBlank"] = Method("isBlank", BoolType),

            ["charAt"] = Method("charAt", CharType, Param("index", IntType)),
            ["charAtOrNull"] = Method("charAtOrNull", CharNullableType, Param("index", IntType)),
            ["toChars"] = Method("toChars", ListCharType),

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

            ["split"] = Method("split", ListStringType, Param("separator", StringType)),
            ["splitChar"] = Method("splitChar", ListStringType, Param("separator", CharType)),
            ["splitLines"] = Method("splitLines", ListStringType),
        };

    private static TypeRef Type(string name, bool isNullable = false) =>
        new(name, [], IsNullable: isNullable);

    private static TypeRef RawArrayOf(TypeRef elementType) =>
        new("RawArray", [new TypeRefArg(elementType)]);

    private static Parameter Param(string name, TypeRef type) =>
        new(type, name);

    private static FunctionDecl Method(string name, TypeRef returnType, params Parameter[] parameters) =>
        new(returnType, name, [.. parameters], [], Body: null);
}
