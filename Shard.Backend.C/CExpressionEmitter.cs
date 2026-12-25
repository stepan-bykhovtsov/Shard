using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Expressions;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C;

/// <summary>
/// Core C11 expression emission dispatcher delegating accesses/initializers to
/// <see cref="CAccessAndInitEmitter"/> and operators/control flow to <see cref="COperatorAndControlEmitter"/>.
/// </summary>
internal sealed class CExpressionEmitter
{
    private readonly CEmissionState _state;
    private readonly CTypeEmitter _types;
    private readonly CAmbientEmitter _ambients;
    private readonly CCallEmitter _calls;
    private readonly CAccessAndInitEmitter _access;
    private readonly COperatorAndControlEmitter _ops;

    public CExpressionEmitter(CEmissionState state, CTypeEmitter types, CAmbientEmitter ambients, CCallEmitter calls)
    {
        _state = state;
        _types = types;
        _ambients = ambients;
        _calls = calls;
        _access = new CAccessAndInitEmitter(state, types, ambients, calls, this);
        _ops = new COperatorAndControlEmitter(state, types, ambients, calls, this, _access);
    }

    public CStatementEmitter StmtEmitter { get; set; } = null!;
    public CImplAndLambdaEmitter ImplEmitter { get; set; } = null!;
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    public CMatchEmitter MatchEmitter { get; set; } = null!;
    public Concurrency.CSelectEmitter SelectEmitter { get; set; } = null!;

    private IrProgram Ir => _state.Ir;
    private ISymbolTable Symbols => _state.Symbols;

    public CExprResult EmitExpr(
        Expr expr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType = null,
        bool allowScopedLambda = false) => expr switch
    {
        IntLiteralExpr i => EmitIntLiteral(i, expectedType, scope),
        DoubleLiteralExpr d => new CExprResult(CEmissionState.FormatDoubleLiteral(d.Value), IrType.Double, false),
        BoolLiteralExpr b => new CExprResult(b.Value ? "true" : "false", IrType.Bool, false),
        CharLiteralExpr c => new CExprResult(CEmissionState.FormatCharLiteral(c.Value), IrType.Char, false),
        StringLiteralExpr s => new CExprResult(_state.InternString(s.Value), IrType.String, false),
        NullLiteralExpr => expectedType is not null && expectedType.IsNullable
            ? new CExprResult(_types.NullExpr(expectedType), expectedType, false)
            : new CExprResult("NULL", IrType.Null, false),
        ThisExpr => scope.EnclosingThisCExpr is not null && scope.EnclosingThisType is not null
            ? new CExprResult(scope.EnclosingThisCExpr, scope.EnclosingThisType, false)
            : new CExprResult("NULL", IrType.Null, false),
        ErrorVarExpr => scope.TryLookupLocal("error") is { } errLocal
            ? new CExprResult(errLocal.IsByRef ? $"(*{errLocal.CName})" : errLocal.CName, errLocal.Type, false)
            : new CExprResult("/* missing error var */ 0", IrType.Void, false),
        InterpolatedStringExpr interp => EmitInterpolatedString(interp, preamble, scope, fnState, indent),
        IdentifierExpr id => _access.EmitIdentifier(id, preamble, scope, fnState, indent, expectedType),
        QualifiedRefExpr qr => _access.EmitQualifiedRef(qr, scope),
        StaticAccessExpr sa => _access.EmitStaticAccess(sa, scope),
        MemberAccessExpr ma => _access.EmitMemberAccess(ma, preamble, scope, fnState, indent),
        IndexExpr idx => _access.EmitIndexExpr(idx, preamble, scope, fnState, indent),
        UnaryExpr un => _ops.EmitUnary(un, preamble, scope, fnState, indent, expectedType),
        PostfixUnaryExpr post => _ops.EmitPostfixUnary(post, preamble, scope, fnState, indent),
        BinaryExpr bin => _ops.EmitBinary(bin, preamble, scope, fnState, indent, expectedType),
        IsExpr { MatchPattern: not null } isPat => MatchEmitter.EmitIsPatternExpr(isPat, preamble, scope, fnState, indent),
        IsExpr isExpr => _ops.EmitIsExpr(isExpr, preamble, scope, fnState, indent),
        MatchExpr matchExpr => MatchEmitter.EmitMatchExpr(matchExpr, preamble, scope, fnState, indent, expectedType),
        SelectExpr selectExpr => SelectEmitter.EmitSelectExpr(selectExpr, preamble, scope, fnState, indent, expectedType),
        ContextualVariantExpr cv => AdtEmitter.EmitContextualVariant(cv, preamble, scope, fnState, indent),
        AsExpr asExpr => _ops.EmitAsExpr(asExpr, preamble, scope, fnState, indent),
        OrElseExpr oe => _ops.EmitOrElse(oe, preamble, scope, fnState, indent),
        CallExpr call => _calls.EmitCall(call, preamble, scope, fnState, indent, expectedType),
        BlockExpr be => _ops.EmitBlockExpr(be, preamble, scope, fnState, indent, expectedType),
        IfExpr ie => _ops.EmitIfExpr(ie, preamble, scope, fnState, indent, expectedType),
        ReturnExpr ret => EmitReturnExpr(ret, preamble, scope, fnState, indent, expectedType),
        ArrayLiteralExpr arr => _access.EmitArrayLiteral(arr, preamble, scope, fnState, indent, expectedType),
        TypedObjectInitExpr init => _access.EmitTypedObjectInit(init, preamble, scope, fnState, indent, expectedType),
        AnonImplExpr anon => ImplEmitter.EmitAnonImplExpr(anon, preamble, scope, fnState, indent),
        LambdaExpr lam => ImplEmitter.EmitLambdaExpr(lam, preamble, scope, fnState, indent, expectedType, allowScopedLambda),
        _ => new CExprResult("", IrType.Void, false)
    };

    private CExprResult EmitIntLiteral(IntLiteralExpr i, IrType? expectedType, CEmitterScope scope)
    {
        var litType = ResolveIntLiteralIrType(i, expectedType, scope);
        return new CExprResult(CNumericEmitter.FormatIntLiteral(i, litType), litType, false);
    }

    internal IrType ResolveIntLiteralIrType(IntLiteralExpr lit, IrType? expectedType, CEmitterScope scope)
    {
        if (Symbols.GetExprType(lit) is { } semType && _calls.ResolveIrType(semType, scope) is IrPrimitiveType semPrim && CNumericEmitter.IsInteger(semPrim))
            return semPrim;
        if (expectedType is IrPrimitiveType expPrim && CNumericEmitter.IsInteger(expPrim))
            return expPrim;
        return lit.RawText is not null ? IrType.UInt64 : IrType.Int64;
    }

    private CExprResult EmitReturnExpr(ReturnExpr ret, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        StmtEmitter.EmitReturnStmt(preamble, ret.Value, scope, fnState, indent);
        return expectedType is not null and not IrVoidType
            ? new CExprResult(_types.ZeroExpr(expectedType), expectedType, false)
            : new CExprResult("", IrType.Void, false);
    }

    internal CExprResult? TryResolveEnclosingImplMember(string name, IrImplDecl? encImpl, string? selfExpr) =>
        _access.TryResolveEnclosingImplMember(name, encImpl, selfExpr);

    private CExprResult EmitInterpolatedString(InterpolatedStringExpr interp, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string sbVar = fnState.NextTemp("sb");
        CEmissionState.AppendLine(preamble, indent, $"ShardStringBuilder {sbVar};");
        CEmissionState.AppendLine(preamble, indent, $"shard_sb_init(&{sbVar});");

        foreach (var part in interp.Parts)
        {
            if (part is TextPart { Text.Length: > 0 } tp)
                CEmissionState.AppendLine(preamble, indent, $"shard_sb_append_cstr(&{sbVar}, {_state.FormatCStringLiteral(tp.Text)});");
            else if (part is ExprPart ep)
                EmitInterpolatedExprPart(ep, sbVar, preamble, scope, fnState, indent);
        }

        string outVar = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {outVar} = shard_sb_finish(&{sbVar});");
        return new CExprResult(outVar, IrType.String, true);
    }

    private void EmitInterpolatedExprPart(ExprPart ep, string sbVar, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var val = EmitExpr(ep.Expression, preamble, scope, fnState, indent);
        string tmp = _types.HoistToTemp(preamble, fnState, val, indent);
        bool emittedDisplay = false;

        if (val.Type is IrInterfaceType or IrDataType && HasDisplayCapabilityInScope(val.Type, scope))
        {
            string dispKey = Symbols.FindBuiltinInterfaceKey("Display")!;
            var dispIface = IrTypeConverter.MakeInterface(dispKey, [val.Type]);
            string dispExpr = _calls.ResolveCapabilityExpr($"{dispKey}<{val.Type.CanonicalKey}>", dispIface, scope, preamble, fnState, indent);
            if (Ir.FindInterface(dispIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "display") is { } dispM)
            {
                string dsVar = fnState.NextTemp("ds");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {dsVar} = ({dispExpr}).vtable->{dispM.MangledSlotName}(({dispExpr}).data, {tmp});");
                CEmissionState.AppendLine(preamble, indent, $"shard_sb_append_str(&{sbVar}, {dsVar});");
                CEmissionState.AppendLine(preamble, indent, $"shard_str_release({dsVar});");
                emittedDisplay = true;
            }
        }
        if (!emittedDisplay)
            _ambients.EmitAppendInterpValue(preamble, sbVar, tmp, val.Type, indent, nullWhenMissing: false);
        if (val.IsOwned)
            _types.EmitReleaseStmt(preamble, tmp, val.Type, indent);
    }

    private bool HasDisplayCapabilityInScope(IrType type, CEmitterScope scope)
    {
        string? dispKey = Symbols.FindBuiltinInterfaceKey("Display");
        if (dispKey is null) return false;
        string capKey = $"{dispKey}<{type.CanonicalKey}>";
        return scope.TryLookupCapability(capKey) is not null || Ir.FindAmbient(capKey) is not null;
    }
}
