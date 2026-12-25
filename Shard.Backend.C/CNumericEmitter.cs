using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

/// <summary>
/// Emits C11 code for explicit-width integer arithmetic, postfix <c>++</c>/<c>--</c>,
/// numeric instance conversion methods (<c>toInt*</c>, <c>toUInt*</c>, <c>toByte</c>,
/// <c>toDouble</c>, <c>*Wrapping</c>), and <c>std/math</c> intrinsics.
/// </summary>
internal static class CNumericEmitter
{
    public static bool IsInteger(IrType type) => type is IrPrimitiveType { Kind: IrPrimitiveKind.Int8 or IrPrimitiveKind.Int16 or IrPrimitiveKind.Int32 or IrPrimitiveKind.Int64 or IrPrimitiveKind.UInt8 or IrPrimitiveKind.UInt16 or IrPrimitiveKind.UInt32 or IrPrimitiveKind.UInt64 };

    public static bool IsSignedInteger(IrType type) => type is IrPrimitiveType { Kind: IrPrimitiveKind.Int8 or IrPrimitiveKind.Int16 or IrPrimitiveKind.Int32 or IrPrimitiveKind.Int64 };

    public static bool IsUnsignedInteger(IrType type) => type is IrPrimitiveType { Kind: IrPrimitiveKind.UInt8 or IrPrimitiveKind.UInt16 or IrPrimitiveKind.UInt32 or IrPrimitiveKind.UInt64 };

    public static string? IntegerHelperPrefix(IrPrimitiveKind kind) => kind switch
    {
        IrPrimitiveKind.Int8 => "shard_i8",
        IrPrimitiveKind.Int16 => "shard_i16",
        IrPrimitiveKind.Int32 => "shard_i32",
        IrPrimitiveKind.Int64 => "shard_i64",
        IrPrimitiveKind.UInt8 => "shard_u8",
        IrPrimitiveKind.UInt16 => "shard_u16",
        IrPrimitiveKind.UInt32 => "shard_u32",
        IrPrimitiveKind.UInt64 => "shard_u64",
        _ => null
    };

    public static string OneLiteral(IrPrimitiveKind kind) => kind switch
    {
        IrPrimitiveKind.Int8 => "((int8_t)1)",
        IrPrimitiveKind.Int16 => "((int16_t)1)",
        IrPrimitiveKind.Int32 => "INT32_C(1)",
        IrPrimitiveKind.Int64 => "INT64_C(1)",
        IrPrimitiveKind.UInt8 => "((uint8_t)1u)",
        IrPrimitiveKind.UInt16 => "((uint16_t)1u)",
        IrPrimitiveKind.UInt32 => "UINT32_C(1)",
        IrPrimitiveKind.UInt64 => "UINT64_C(1)",
        IrPrimitiveKind.Double => "1.0",
        _ => "1"
    };

    public static string FormatIntLiteral(IntLiteralExpr lit, IrType targetType)
    {
        if (lit.RawText is { } raw)
            return $"UINT64_C({raw})";

        long v = lit.Value;
        return targetType switch
        {
            IrPrimitiveType { Kind: IrPrimitiveKind.Int8 } => $"((int8_t){v})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int16 } => $"((int16_t){v})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int32 } => v == int.MinValue ? "INT32_MIN" : $"INT32_C({v})",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt8 } => $"((uint8_t){v}u)",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt16 } => $"((uint16_t){v}u)",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt32 } => $"UINT32_C({v})",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt64 } => $"UINT64_C({v})",
            _ => CEmissionState.FormatInt64Literal(v)
        };
    }

    public static string FormatNegatedIntLiteral(IntLiteralExpr lit, IrType targetType)
    {
        if (lit.RawText == "9223372036854775808")
            return "INT64_MIN";

        long neg = -lit.Value;
        return targetType switch
        {
            IrPrimitiveType { Kind: IrPrimitiveKind.Int8 } => $"((int8_t){neg})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int16 } => $"((int16_t){neg})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int32 } => neg == int.MinValue ? "INT32_MIN" : $"INT32_C({neg})",
            _ => CEmissionState.FormatInt64Literal(neg)
        };
    }

    public static string EmitIncrementExpr(string valueExpr, IrType type, bool isIncrement)
    {
        if (type is IrPrimitiveType p && IntegerHelperPrefix(p.Kind) is { } prefix)
            return $"{prefix}_{(isIncrement ? "add" : "sub")}({valueExpr}, {OneLiteral(p.Kind)})";
        return $"({valueExpr} {(isIncrement ? "+" : "-")} 1.0)";
    }

    public static CExprResult? TryEmitIntegerBinary(
        string op,
        CExprResult lVal,
        CExprResult rVal,
        StringBuilder preamble,
        CFunctionState fnState,
        CCallEmitter calls,
        CTypeEmitter types,
        int indent)
    {
        if (lVal.Type is not IrPrimitiveType lp || rVal.Type is not IrPrimitiveType rp || lp.Kind != rp.Kind)
            return null;
        if (IntegerHelperPrefix(lp.Kind) is not { } prefix)
            return null;

        switch (op)
        {
            case "+": return new CExprResult($"{prefix}_add({lVal.Code}, {rVal.Code})", lp, false);
            case "-": return new CExprResult($"{prefix}_sub({lVal.Code}, {rVal.Code})", lp, false);
            case "*": return new CExprResult($"{prefix}_mul({lVal.Code}, {rVal.Code})", lp, false);
            case "/":
            {
                string q = fnState.NextTemp("div");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(lp)} {q} = {prefix}_div({lVal.Code}, {rVal.Code});");
                if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(q, lp, false);
            }
            case "%":
            {
                string r = fnState.NextTemp("mod");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(lp)} {r} = {prefix}_mod({lVal.Code}, {rVal.Code});");
                if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(r, lp, false);
            }
            default:
                return null;
        }
    }

    public static CExprResult EmitNumericConversionCall(
        CExprResult target,
        string methodName,
        StringBuilder preamble,
        CFunctionState fnState,
        CTypeEmitter types,
        int indent)
    {
        string srcName = target.Type.CanonicalKey;
        if (!NumericBuiltins.TryResolveConversion(srcName, methodName, out var spec))
            return new CExprResult(target.Code, target.Type, false);

        var targetIr = TargetIrType(spec.TargetType);

        if (spec.TargetType == "double")
        {
            if (target.Type is IrPrimitiveType { Kind: IrPrimitiveKind.Double })
                return new CExprResult(target.Code, IrType.Double, false);
            return new CExprResult($"((double)({target.Code}))", IrType.Double, false);
        }

        if (spec.IsWrapping)
            return EmitWrappingConversion(target, targetIr);

        if (!spec.IsFallible)
        {
            if (target.Type.Equals(targetIr))
                return new CExprResult(target.Code, targetIr, false);
            return new CExprResult($"(({types.CType(targetIr)})({target.Code}))", targetIr, false);
        }

        return EmitCheckedConversion(target, spec.TargetType, targetIr, preamble, fnState, types, indent);
    }

    private static CExprResult EmitWrappingConversion(CExprResult target, IrType targetIr)
    {
        if (target.Type.Equals(targetIr))
            return new CExprResult(target.Code, targetIr, false);

        string u64Expr = target.Type switch
        {
            IrPrimitiveType { Kind: IrPrimitiveKind.Double } => $"shard_double_to_u64_wrap({target.Code})",
            IrPrimitiveType p when IsSignedInteger(p) => $"(uint64_t)((int64_t)({target.Code}))",
            _ => $"(uint64_t)({target.Code})"
        };

        string expr = targetIr switch
        {
            IrPrimitiveType { Kind: IrPrimitiveKind.Int8 } => $"shard_wrap_u64_to_i8({u64Expr})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int16 } => $"shard_wrap_u64_to_i16({u64Expr})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int32 } => $"shard_wrap_u64_to_i32({u64Expr})",
            IrPrimitiveType { Kind: IrPrimitiveKind.Int64 } => $"shard_wrap_u64_to_i64({u64Expr})",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt8 } => $"((uint8_t)({u64Expr}))",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt16 } => $"((uint16_t)({u64Expr}))",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt32 } => $"((uint32_t)({u64Expr}))",
            IrPrimitiveType { Kind: IrPrimitiveKind.UInt64 } => u64Expr,
            _ => u64Expr
        };
        return new CExprResult(expr, targetIr, false);
    }

    private static CExprResult EmitCheckedConversion(
        CExprResult target,
        string targetName,
        IrType targetIr,
        StringBuilder preamble,
        CFunctionState fnState,
        CTypeEmitter types,
        int indent)
    {
        var opt = IrTypeConverter.MakeOption(targetIr);
        string helper = GetCheckedConversionHelper(target.Type, targetName);
        string widenedArg = FormatWidenedArg(target);

        string outVar = fnState.NextTemp("nv");
        string optVar = fnState.NextTemp("opt");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(targetIr)} {outVar} = {types.ZeroExpr(targetIr)};");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {optVar} = {helper}({widenedArg}, &{outVar}) ? {types.FormatWrapOption(outVar, opt)} : {types.NullExpr(opt)};");
        return new CExprResult(optVar, opt, false);
    }

    private static string GetCheckedConversionHelper(IrType sourceType, string targetName)
    {
        if (sourceType is IrPrimitiveType { Kind: IrPrimitiveKind.Double })
            return DoubleCheckedHelpers.GetValueOrDefault(targetName, "shard_double_to_i64_trunc_checked");
        if (IsSignedInteger(sourceType))
            return SignedCheckedHelpers.GetValueOrDefault(targetName, "shard_i64_to_i32");
        return UnsignedCheckedHelpers.GetValueOrDefault(targetName, "shard_u64_to_i64");
    }

    private static string FormatWidenedArg(CExprResult target)
    {
        if (target.Type is IrPrimitiveType { Kind: IrPrimitiveKind.Double })
            return target.Code;
        return IsSignedInteger(target.Type) ? $"(int64_t)({target.Code})" : $"(uint64_t)({target.Code})";
    }

    private static readonly Dictionary<string, string> DoubleCheckedHelpers = new(StringComparer.Ordinal)
    {
        ["int8"] = "shard_double_to_i8_checked",
        ["int16"] = "shard_double_to_i16_checked",
        ["int32"] = "shard_double_to_i32_checked",
        ["int"] = "shard_double_to_i64_trunc_checked",
        ["uint8"] = "shard_double_to_u8_checked",
        ["uint16"] = "shard_double_to_u16_checked",
        ["uint32"] = "shard_double_to_u32_checked",
        ["uint64"] = "shard_double_to_u64_checked"
    };

    private static readonly Dictionary<string, string> SignedCheckedHelpers = new(StringComparer.Ordinal)
    {
        ["int8"] = "shard_i64_to_i8",
        ["int16"] = "shard_i64_to_i16",
        ["int32"] = "shard_i64_to_i32",
        ["uint8"] = "shard_i64_to_u8",
        ["uint16"] = "shard_i64_to_u16",
        ["uint32"] = "shard_i64_to_u32",
        ["uint64"] = "shard_i64_to_u64"
    };

    private static readonly Dictionary<string, string> UnsignedCheckedHelpers = new(StringComparer.Ordinal)
    {
        ["int8"] = "shard_u64_to_i8",
        ["int16"] = "shard_u64_to_i16",
        ["int32"] = "shard_u64_to_i32",
        ["int"] = "shard_u64_to_i64",
        ["uint8"] = "shard_u64_to_u8",
        ["uint16"] = "shard_u64_to_u16",
        ["uint32"] = "shard_u64_to_u32"
    };

    public static CExprResult EmitMathStaticCall(
        CallExpr call,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        CCallEmitter calls,
        CTypeEmitter types,
        int indent)
    {
        var args = new List<CExprResult>(call.Arguments.Count);
        foreach (var a in call.Arguments)
        {
            var res = calls.ExprEmitter.EmitExpr(a, preamble, scope, fnState, indent);
            string tmp = types.HoistToTemp(preamble, fnState, res, indent);
            args.Add(new CExprResult(tmp, res.Type, false));
        }

        bool isInt = args.Count > 0 && args[0].Type is IrPrimitiveType { Kind: IrPrimitiveKind.Int64 };

        switch (methodName)
        {
            case "floor": return new CExprResult($"shard_math_floor({args[0].Code})", IrType.Double, false);
            case "ceil": return new CExprResult($"shard_math_ceil({args[0].Code})", IrType.Double, false);
            case "round": return new CExprResult($"shard_math_round({args[0].Code})", IrType.Double, false);
            case "trunc": return new CExprResult($"shard_math_trunc({args[0].Code})", IrType.Double, false);
            case "pow": return new CExprResult($"shard_math_pow({args[0].Code}, {args[1].Code})", IrType.Double, false);
            case "sqrt": return new CExprResult($"shard_math_sqrt({args[0].Code})", IrType.Double, false);

            case "floorToInt": return EmitMathToInt("shard_math_floor_to_int", args[0].Code, preamble, fnState, types, indent);
            case "ceilToInt": return EmitMathToInt("shard_math_ceil_to_int", args[0].Code, preamble, fnState, types, indent);
            case "roundToInt": return EmitMathToInt("shard_math_round_to_int", args[0].Code, preamble, fnState, types, indent);
            case "truncToInt": return EmitMathToInt("shard_math_trunc_to_int", args[0].Code, preamble, fnState, types, indent);

            case "min":
                return isInt
                    ? new CExprResult($"shard_math_min_i64({args[0].Code}, {args[1].Code})", IrType.Int64, false)
                    : new CExprResult($"shard_math_min_double({args[0].Code}, {args[1].Code})", IrType.Double, false);
            case "max":
                return isInt
                    ? new CExprResult($"shard_math_max_i64({args[0].Code}, {args[1].Code})", IrType.Int64, false)
                    : new CExprResult($"shard_math_max_double({args[0].Code}, {args[1].Code})", IrType.Double, false);
            case "abs":
                return isInt
                    ? new CExprResult($"shard_math_abs_i64({args[0].Code})", IrType.Int64, false)
                    : new CExprResult($"shard_math_abs_double({args[0].Code})", IrType.Double, false);
            case "clamp":
            {
                var resType = isInt ? IrType.Int64 : IrType.Double;
                string fn = isInt ? "shard_math_clamp_i64" : "shard_math_clamp_double";
                string tmp = fnState.NextTemp("clp");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(resType)} {tmp} = {fn}({args[0].Code}, {args[1].Code}, {args[2].Code});");
                if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(tmp, resType, false);
            }
        }

        return new CExprResult("0.0", IrType.Double, false);
    }

    private static CExprResult EmitMathToInt(
        string helper,
        string argCode,
        StringBuilder preamble,
        CFunctionState fnState,
        CTypeEmitter types,
        int indent)
    {
        var opt = IrTypeConverter.MakeOption(IrType.Int64);
        string outVar = fnState.NextTemp("mi");
        string optVar = fnState.NextTemp("opt");
        CEmissionState.AppendLine(preamble, indent, $"int64_t {outVar} = INT64_C(0);");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {optVar} = {helper}({argCode}, &{outVar}) ? {types.FormatWrapOption(outVar, opt)} : {types.NullExpr(opt)};");
        return new CExprResult(optVar, opt, false);
    }

    public static IrType TargetIrType(string canonicalName) => canonicalName switch
    {
        "int8" => IrType.Int8,
        "int16" => IrType.Int16,
        "int32" => IrType.Int32,
        "int" or "int64" => IrType.Int64,
        "uint8" or "byte" => IrType.UInt8,
        "uint16" => IrType.UInt16,
        "uint32" => IrType.UInt32,
        "uint64" => IrType.UInt64,
        "double" => IrType.Double,
        _ => IrType.Int64
    };
}
