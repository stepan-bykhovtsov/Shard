using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics.Types;

/// <summary>
/// Single source of truth for Shard primitive numeric types, canonical aliases
/// (<c>int64</c> -&gt; <c>int</c>, <c>byte</c> -&gt; <c>uint8</c>), integer ranges, and literal checks.
/// </summary>
public static class NumericTypes
{
    public static readonly string[] CanonicalIntegerTypes =
        ["int8", "int16", "int32", "int", "uint8", "uint16", "uint32", "uint64"];

    public static readonly string[] CanonicalNumericTypes =
        ["int8", "int16", "int32", "int", "uint8", "uint16", "uint32", "uint64", "double"];

    public static readonly string[] CanonicalNonVoidPrimitives =
        ["int", "int8", "int16", "int32", "uint8", "uint16", "uint32", "uint64", "double", "string", "bool", "char"];

    public static readonly HashSet<string> AllPrimitiveNames = new(StringComparer.Ordinal)
    {
        "int", "int8", "int16", "int32", "int64",
        "uint8", "uint16", "uint32", "uint64", "byte",
        "double", "string", "bool", "char", "void"
    };

    public static readonly HashSet<string> ValuePrimitiveNames = new(StringComparer.Ordinal)
    {
        "int", "int8", "int16", "int32", "int64",
        "uint8", "uint16", "uint32", "uint64", "byte",
        "double", "bool", "char"
    };

    public static string Canonicalize(string typeName) => typeName switch
    {
        "int64" => "int",
        "byte" => "uint8",
        _ => typeName
    };

    public static bool IsPrimitive(string typeName) => AllPrimitiveNames.Contains(typeName);

    public static bool IsValuePrimitive(string typeName) => ValuePrimitiveNames.Contains(typeName);

    public static bool IsInteger(string typeName) => Canonicalize(typeName) is
        "int8" or "int16" or "int32" or "int" or "uint8" or "uint16" or "uint32" or "uint64";

    public static bool IsSignedInteger(string typeName) => Canonicalize(typeName) is
        "int8" or "int16" or "int32" or "int";

    public static bool IsUnsignedInteger(string typeName) => Canonicalize(typeName) is
        "uint8" or "uint16" or "uint32" or "uint64";

    public static bool IsNumeric(string typeName) =>
        Canonicalize(typeName) == "double" || IsInteger(typeName);

    public static int GetBitWidth(string typeName) => Canonicalize(typeName) switch
    {
        "int8" or "uint8" => 8,
        "int16" or "uint16" => 16,
        "int32" or "uint32" => 32,
        "int" or "uint64" => 64,
        _ => 0
    };

    public static bool IsLosslessConversion(string sourceName, string targetName)
    {
        string src = Canonicalize(sourceName);
        string dst = Canonicalize(targetName);
        if (src == dst)
            return true;
        if (dst == "double")
            return IsInteger(src);
        if (src == "double" || !IsInteger(src) || !IsInteger(dst))
            return false;

        bool srcSigned = IsSignedInteger(src);
        bool dstSigned = IsSignedInteger(dst);
        int srcBits = GetBitWidth(src);
        int dstBits = GetBitWidth(dst);

        if (srcSigned && dstSigned)
            return dstBits >= srcBits;
        if (!srcSigned && !dstSigned)
            return dstBits >= srcBits;
        if (!srcSigned && dstSigned)
            return dstBits > srcBits;
        return false; // signed -> unsigned is never lossless
    }

    public static (long Min, long Max) GetSignedRange(string typeName) => Canonicalize(typeName) switch
    {
        "int8" => (sbyte.MinValue, sbyte.MaxValue),
        "int16" => (short.MinValue, short.MaxValue),
        "int32" => (int.MinValue, int.MaxValue),
        "int" => (long.MinValue, long.MaxValue),
        _ => throw new ArgumentOutOfRangeException(nameof(typeName), typeName, "Not a signed integer type.")
    };

    public static ulong GetUnsignedMax(string typeName) => Canonicalize(typeName) switch
    {
        "uint8" => byte.MaxValue,
        "uint16" => ushort.MaxValue,
        "uint32" => uint.MaxValue,
        "uint64" => ulong.MaxValue,
        _ => throw new ArgumentOutOfRangeException(nameof(typeName), typeName, "Not an unsigned integer type.")
    };

    public static bool FitsInIntegerType(IntLiteralExpr literal, bool isNegated, string targetTypeName)
    {
        string target = Canonicalize(targetTypeName);
        if (!IsInteger(target))
            return false;

        if (literal.RawText is { } raw)
        {
            if (IsUnsignedInteger(target))
                return !isNegated && ulong.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ulong u) && u <= GetUnsignedMax(target);

            // Only "-9223372036854775808" fits in signed int64 when RawText exceeds long.MaxValue.
            return isNegated && target == "int" && raw == "9223372036854775808";
        }

        if (isNegated)
        {
            if (IsUnsignedInteger(target))
                return literal.Value == 0;
            var (min, _) = GetSignedRange(target);
            long negated = -literal.Value;
            return negated >= min;
        }

        if (IsUnsignedInteger(target))
            return literal.Value >= 0 && (ulong)literal.Value <= GetUnsignedMax(target);

        var (sMin, sMax) = GetSignedRange(target);
        return literal.Value >= sMin && literal.Value <= sMax;
    }

    public static ShardType? InferContextualIntLiteralType(
        IntLiteralExpr literal,
        bool isNegated,
        ShardType? expectedType)
    {
        if (expectedType?.AsNonNullable() is ShardType.NamedType named
            && named.TypeArgs is null or { Count: 0 }
            && IsInteger(named.Name)
            && FitsInIntegerType(literal, isNegated, named.Name))
        {
            return ShardType.Named(NumericTypes.Canonicalize(named.Name));
        }

        if (literal.RawText is not null && !isNegated)
            return ShardType.Named("uint64");

        if (literal.RawText == "9223372036854775808" && isNegated && expectedType is null)
            return ShardType.Named("int");

        return null;
    }
}
