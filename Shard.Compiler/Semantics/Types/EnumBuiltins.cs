using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Compiler.Semantics.Types;

internal static class EnumBuiltins
{
    public static bool IsAllowedValueType(TypeRef typeRef) =>
        typeRef.Namespace is null
        && !typeRef.IsNullable
        && !typeRef.IsMutable
        && !typeRef.IsFunctionType
        && typeRef.TypeArgs.Count == 0
        && (NumericTypes.IsInteger(typeRef.Name) || typeRef.Name is "char" or "string");

    public static FunctionDecl OrdinalMethod { get; } =
        new(new TypeRef("int", []), "ordinal", [], [], Body: null);

    public static FunctionDecl GetFromOrdinalMethod(string enumCanonicalKey, ISymbolTable symbols) =>
        new(MakeTypeRef(enumCanonicalKey, isNullable: true), "fromOrdinal", [new Parameter(new TypeRef("int", []), "ordinal")], [], Body: null);

    public static FunctionDecl GetFromValueMethod(EnumDecl enumDecl, string enumCanonicalKey) =>
        new(MakeTypeRef(enumCanonicalKey, isNullable: true), "fromValue", [new Parameter(enumDecl.ValueType!, "value")], [], Body: null);

    public static FunctionDecl GetValuesMethod(string enumCanonicalKey, ISymbolTable symbols)
    {
        string? listKey = symbols.FindBuiltinInterfaceKey("List");
        string? listNs = listKey is not null && listKey.Contains('#') ? listKey[..listKey.IndexOf('#')] : null;
        var listType = new TypeRef("List", [new TypeRefArg(MakeTypeRef(enumCanonicalKey))], Namespace: listNs);
        return new(listType, "values", [], [], Body: null);
    }

    public static IReadOnlyDictionary<string, FunctionDecl> InstanceMethods { get; } =
        new Dictionary<string, FunctionDecl>(StringComparer.Ordinal)
        {
            ["ordinal"] = OrdinalMethod
        };

    private static TypeRef MakeTypeRef(string canonicalKey, bool isNullable = false)
    {
        int hash = canonicalKey.IndexOf('#');
        if (hash > 0)
            return new TypeRef(canonicalKey[(hash + 1)..], [], IsNullable: isNullable, Namespace: canonicalKey[..hash]);
        return new TypeRef(canonicalKey, [], IsNullable: isNullable);
    }
}
