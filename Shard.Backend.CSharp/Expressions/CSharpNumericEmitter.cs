using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Expressions;

internal static class CSharpNumericEmitter
{
    public static string EmitStaticCall(string methodName, List<string> args, bool isIntOverload) => methodName switch
    {
        "floor" => $"global::System.Math.Floor({args[0]})",
        "ceil" => $"global::System.Math.Ceiling({args[0]})",
        "round" => $"global::System.Math.Round({args[0]}, global::System.MidpointRounding.AwayFromZero)",
        "trunc" => $"global::System.Math.Truncate({args[0]})",
        "pow" => $"global::System.Math.Pow({args[0]}, {args[1]})",
        "sqrt" => $"global::System.Math.Sqrt({args[0]})",
        "floorToInt" => $"({{ double __t = global::System.Math.Floor({args[0]}); (int?)(double.IsFinite(__t) && __t >= int.MinValue && __t <= int.MaxValue ? (int)__t : (int?)null); }})",
        "ceilToInt" => EmitToInt("Ceiling", args[0]),
        "roundToInt" => $"__ShardRuntime.__RoundToInt({args[0]})",
        "truncToInt" => EmitToInt("Truncate", args[0]),
        "min" => isIntOverload
            ? $"global::System.Math.Min({args[0]}, {args[1]})"
            : $"(double.IsNaN({args[0]}) || double.IsNaN({args[1]}) ? double.NaN : ({args[0]} <= {args[1]} ? {args[0]} : {args[1]}))",
        "max" => isIntOverload
            ? $"global::System.Math.Max({args[0]}, {args[1]})"
            : $"(double.IsNaN({args[0]}) || double.IsNaN({args[1]}) ? double.NaN : ({args[0]} >= {args[1]} ? {args[0]} : {args[1]}))",
        "clamp" => isIntOverload
            ? $"({args[1]} > {args[2]} ? {CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ShardPanic<int>(\"Math::clamp: minValue is greater than maxValue\") : global::System.Math.Clamp({args[0]}, {args[1]}, {args[2]}))"
            : $"({args[1]} > {args[2]} ? {CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ShardPanic<double>(\"Math::clamp: minValue is greater than maxValue\") : global::System.Math.Clamp({args[0]}, {args[1]}, {args[2]}))",
        "abs" => isIntOverload
            ? $"({args[0]} < 0 ? unchecked(-{args[0]}) : {args[0]})"
            : $"global::System.Math.Abs({args[0]})",
        _ => throw new NotSupportedException($"Unsupported Math::{methodName} method.")
    };

    private static string EmitToInt(string mathMethod, string arg) => mathMethod switch
    {
        "Floor" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__FloorToInt({arg})",
        "Ceiling" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__CeilToInt({arg})",
        "Truncate" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__TruncToInt({arg})",
        _ => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__RoundToInt({arg})"
    };

    public static string EmitStaticCallSafe(string methodName, List<string> args, bool isIntOverload) => methodName switch
    {
        "floorToInt" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__FloorToInt({args[0]})",
        "ceilToInt" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__CeilToInt({args[0]})",
        "roundToInt" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__RoundToInt({args[0]})",
        "truncToInt" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__TruncToInt({args[0]})",
        _ => EmitStaticCall(methodName, args, isIntOverload)
    };

    public static string EmitConversionCall(string targetType, string targetCs, string memberName)
    {
        if (!NumericBuiltins.TryResolveConversion(targetType, memberName, out var spec))
            return targetCs;

        if (spec.TargetType == "double")
            return $"((double)({targetCs}))";

        string csTarget = MapCsNumericType(spec.TargetType);
        if (spec.IsWrapping)
            return targetType == "double"
                ? $"unchecked(({csTarget}){CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__DoubleToUInt64Wrap({targetCs}))"
                : $"unchecked(({csTarget})({targetCs}))";

        if (!spec.IsFallible)
            return $"(({csTarget})({targetCs}))";

        return targetType == "double"
            ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__DoubleTo{spec.TargetType}({targetCs})"
            : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__IntTo{spec.TargetType}({targetCs})";
    }

    public static string? GetSubIntCsType(ShardType? type) => type switch
    {
        ShardType.NamedType { Depth: 0 } n => NumericTypes.Canonicalize(n.Name) switch
        {
            "int8" => "sbyte",
            "int16" => "short",
            "uint8" => "byte",
            "uint16" => "ushort",
            _ => null
        },
        _ => null
    };

    public static string WrapSubIntExpr(string exprCs, ShardType? resultType) =>
        GetSubIntCsType(resultType) is { } csType
            ? $"unchecked(({csType})({exprCs}))"
            : $"({exprCs})";

    public static string FormatUnary(string op, string operandCs, ShardType? resultType) =>
        op == "-" && GetSubIntCsType(resultType) is { } csType
            ? $"unchecked(({csType})(-({operandCs})))"
            : $"{op}{operandCs}";

    public static string MapCsNumericType(string canonicalName) => canonicalName switch
    {
        "int8" => "sbyte",
        "int16" => "short",
        "int32" => "int",
        "int" or "int64" => "int",
        "uint8" or "byte" => "byte",
        "uint16" => "ushort",
        "uint32" => "uint",
        "uint64" => "ulong",
        "double" => "double",
        _ => canonicalName
    };
}
