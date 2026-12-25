using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics.Types;

/// <summary>
/// Built-in conversion instance methods (<c>toInt</c>, <c>toInt8..64</c>, <c>toUInt8..64</c>,
/// <c>toByte</c>, <c>toDouble</c>, and explicit <c>to*Wrapping</c> variants) on numeric primitives.
/// </summary>
public static class NumericBuiltins
{
    public sealed record NumericConversionSpec(
        string MethodName,
        string TargetType,
        bool IsWrapping,
        bool IsFallible);

    private static readonly (string MethodSuffix, string TargetType)[] IntegerTargets =
    [
        ("Int", "int"),
        ("Int8", "int8"),
        ("Int16", "int16"),
        ("Int32", "int32"),
        ("Int64", "int"),
        ("UInt8", "uint8"),
        ("Byte", "uint8"),
        ("UInt16", "uint16"),
        ("UInt32", "uint32"),
        ("UInt64", "uint64")
    ];

    private static readonly Dictionary<string, IReadOnlyDictionary<string, FunctionDecl>> MethodsByType = BuildAllMethods();
    private static readonly Dictionary<string, NumericConversionSpec> SpecsByMethodAndSource = BuildAllSpecs();

    public static bool TryGetInstanceMethods(string typeName, out IReadOnlyDictionary<string, FunctionDecl> methods) =>
        MethodsByType.TryGetValue(NumericTypes.Canonicalize(typeName), out methods!);

    public static bool TryResolveConversion(string sourceTypeName, string methodName, out NumericConversionSpec spec) =>
        SpecsByMethodAndSource.TryGetValue(MakeKey(NumericTypes.Canonicalize(sourceTypeName), methodName), out spec!);

    private static string MakeKey(string sourceType, string methodName) => $"{sourceType}.{methodName}";

    private static Dictionary<string, IReadOnlyDictionary<string, FunctionDecl>> BuildAllMethods()
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, FunctionDecl>>(StringComparer.Ordinal);
        foreach (string src in NumericTypes.CanonicalNumericTypes)
        {
            var dict = new Dictionary<string, FunctionDecl>(StringComparer.Ordinal);

            // toDouble() is infallible for every numeric type.
            dict["toDouble"] = Method("toDouble", new TypeRef("double", []));

            foreach (var (suffix, target) in IntegerTargets)
            {
                bool isFallible = !NumericTypes.IsLosslessConversion(src, target);
                string checkedName = $"to{suffix}";
                dict[checkedName] = Method(checkedName, new TypeRef(target, [], IsNullable: isFallible));

                string wrapName = $"to{suffix}Wrapping";
                dict[wrapName] = Method(wrapName, new TypeRef(target, []));
            }

            result[src] = dict;
        }
        return result;
    }

    private static Dictionary<string, NumericConversionSpec> BuildAllSpecs()
    {
        var result = new Dictionary<string, NumericConversionSpec>(StringComparer.Ordinal);
        foreach (string src in NumericTypes.CanonicalNumericTypes)
        {
            result[MakeKey(src, "toDouble")] = new("toDouble", "double", IsWrapping: false, IsFallible: false);
            foreach (var (suffix, target) in IntegerTargets)
            {
                bool isFallible = !NumericTypes.IsLosslessConversion(src, target);
                string checkedName = $"to{suffix}";
                result[MakeKey(src, checkedName)] = new(checkedName, target, IsWrapping: false, IsFallible: isFallible);

                string wrapName = $"to{suffix}Wrapping";
                result[MakeKey(src, wrapName)] = new(wrapName, target, IsWrapping: true, IsFallible: false);
            }
        }
        return result;
    }

    private static FunctionDecl Method(string name, TypeRef returnType) =>
        new(returnType, name, [], [], Body: null);
}
