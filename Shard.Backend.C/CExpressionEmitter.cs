using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

internal sealed class CExpressionEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CAmbientEmitter ambients,
    CCallEmitter calls)
{
    public CStatementEmitter StmtEmitter { get; set; } = null!;
    public CImplAndLambdaEmitter ImplEmitter { get; set; } = null!;
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    public CMatchEmitter MatchEmitter { get; set; } = null!;
    public Concurrency.CSelectEmitter SelectEmitter { get; set; } = null!;

    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitExpr(
        Expr expr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType = null,
        bool allowScopedLambda = false)
    {
        switch (expr)
        {
            case IntLiteralExpr i:
            {
                var litType = ResolveIntLiteralIrType(i, expectedType, scope);
                return new CExprResult(CNumericEmitter.FormatIntLiteral(i, litType), litType, false);
            }

            case DoubleLiteralExpr d:
                return new CExprResult(CEmissionState.FormatDoubleLiteral(d.Value), IrType.Double, false);

            case BoolLiteralExpr b:
                return new CExprResult(b.Value ? "true" : "false", IrType.Bool, false);

            case CharLiteralExpr c:
                return new CExprResult(CEmissionState.FormatCharLiteral(c.Value), IrType.Char, false);

            case StringLiteralExpr s:
                return new CExprResult(state.InternString(s.Value), IrType.String, false);

            case NullLiteralExpr:
                if (expectedType is not null && expectedType.IsNullable)
                    return new CExprResult(types.NullExpr(expectedType), expectedType, false);
                return new CExprResult("NULL", IrType.Null, false);

            case ThisExpr:
                if (scope.EnclosingThisCExpr is not null && scope.EnclosingThisType is not null)
                    return new CExprResult(scope.EnclosingThisCExpr, scope.EnclosingThisType, false);
                return new CExprResult("NULL", IrType.Null, false);

            case ErrorVarExpr:
                if (scope.TryLookupLocal("error") is { } errLocal)
                    return new CExprResult(errLocal.IsByRef ? $"(*{errLocal.CName})" : errLocal.CName, errLocal.Type, false);
                return new CExprResult("/* missing error var */ 0", IrType.Void, false);

            case InterpolatedStringExpr interp:
                return EmitInterpolatedString(interp, preamble, scope, fnState, indent);

            case IdentifierExpr id:
                return EmitIdentifier(id, preamble, scope, fnState, indent, expectedType);

            case QualifiedRefExpr qr:
                return EmitQualifiedRef(qr, scope);

            case StaticAccessExpr sa:
                return EmitStaticAccess(sa, scope, preamble, fnState, indent);

            case MemberAccessExpr ma:
                return EmitMemberAccess(ma, preamble, scope, fnState, indent);

            case IndexExpr idx:
                return EmitIndexExpr(idx, preamble, scope, fnState, indent);

            case UnaryExpr un:
                return EmitUnary(un, preamble, scope, fnState, indent, expectedType);

            case PostfixUnaryExpr post:
                return EmitPostfixUnary(post, preamble, scope, fnState, indent);

            case BinaryExpr bin:
                return EmitBinary(bin, preamble, scope, fnState, indent, expectedType);

            case IsExpr isExpr when isExpr.MatchPattern is not null:
                return MatchEmitter.EmitIsPatternExpr(isExpr, preamble, scope, fnState, indent);

            case IsExpr isExpr:
                return EmitIsExpr(isExpr, preamble, scope, fnState, indent);

            case MatchExpr matchExpr:
                return MatchEmitter.EmitMatchExpr(matchExpr, preamble, scope, fnState, indent, expectedType);

            case SelectExpr selectExpr:
                return SelectEmitter.EmitSelectExpr(selectExpr, preamble, scope, fnState, indent, expectedType);

            case ContextualVariantExpr cv:
                return AdtEmitter.EmitContextualVariant(cv, preamble, scope, fnState, indent);

            case AsExpr asExpr:
                return EmitAsExpr(asExpr, preamble, scope, fnState, indent);

            case OrElseExpr oe:
                return EmitOrElse(oe, preamble, scope, fnState, indent, expectedType);

            case CallExpr call:
                return calls.EmitCall(call, preamble, scope, fnState, indent, expectedType);

            case BlockExpr be:
                return EmitBlockExpr(be, preamble, scope, fnState, indent, expectedType);

            case IfExpr ie:
                return EmitIfExpr(ie, preamble, scope, fnState, indent, expectedType);

            case ReturnExpr ret:
                StmtEmitter.EmitReturnStmt(preamble, ret.Value, scope, fnState, indent);
                if (expectedType is not null && expectedType is not IrVoidType)
                    return new CExprResult(types.ZeroExpr(expectedType), expectedType, false);
                return new CExprResult("", IrType.Void, false);

            case ArrayLiteralExpr arr:
                return EmitArrayLiteral(arr, preamble, scope, fnState, indent, expectedType);

            case TypedObjectInitExpr init:
                return EmitTypedObjectInit(init, preamble, scope, fnState, indent, expectedType);

            case AnonImplExpr anon:
                return ImplEmitter.EmitAnonImplExpr(anon, preamble, scope, fnState, indent);

            case LambdaExpr lam:
                return ImplEmitter.EmitLambdaExpr(lam, preamble, scope, fnState, indent, expectedType, allowScopedLambda);

            default:
                return new CExprResult("", IrType.Void, false);
        }
    }

    private CExprResult EmitInterpolatedString(
        InterpolatedStringExpr interp,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string sbVar = fnState.NextTemp("sb");
        CEmissionState.AppendLine(preamble, indent, $"ShardStringBuilder {sbVar};");
        CEmissionState.AppendLine(preamble, indent, $"shard_sb_init(&{sbVar});");

        foreach (var part in interp.Parts)
        {
            switch (part)
            {
                case TextPart tp when tp.Text.Length > 0:
                    CEmissionState.AppendLine(preamble, indent, $"shard_sb_append_cstr(&{sbVar}, {state.FormatCStringLiteral(tp.Text)});");
                    break;
                case ExprPart ep:
                {
                    var val = EmitExpr(ep.Expression, preamble, scope, fnState, indent);
                    string tmp = types.HoistToTemp(preamble, fnState, val, indent);
                    if (val.Type is IrInterfaceType or IrDataType && HasDisplayCapabilityInScope(val.Type, scope))
                    {
                        string dispKey = Symbols.FindBuiltinInterfaceKey("Display")!;
                        string capKey = $"{dispKey}<{val.Type.CanonicalKey}>";
                        var dispIface = IrTypeConverter.MakeInterface(dispKey, [val.Type]);
                        string dispExpr = calls.ResolveCapabilityExpr(capKey, dispIface, scope, preamble, fnState, indent);
                        var dispDecl = Ir.FindInterface(dispIface.CanonicalKey);
                        var dispM = dispDecl?.Methods.FirstOrDefault(m => m.MethodName == "display");
                        if (dispDecl is not null && dispM is not null)
                        {
                            string dsVar = fnState.NextTemp("ds");
                            CEmissionState.AppendLine(preamble, indent, $"ShardString* {dsVar} = ({dispExpr}).vtable->{dispM.MangledSlotName}(({dispExpr}).data, {tmp});");
                            CEmissionState.AppendLine(preamble, indent, $"shard_sb_append_str(&{sbVar}, {dsVar});");
                            CEmissionState.AppendLine(preamble, indent, $"shard_str_release({dsVar});");
                            if (val.IsOwned) types.EmitReleaseStmt(preamble, tmp, val.Type, indent);
                            break;
                        }
                    }
                    ambients.EmitAppendInterpValue(preamble, sbVar, tmp, val.Type, indent, nullWhenMissing: false);
                    if (val.IsOwned)
                        types.EmitReleaseStmt(preamble, tmp, val.Type, indent);
                    break;
                }
            }
        }

        string outVar = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {outVar} = shard_sb_finish(&{sbVar});");
        return new CExprResult(outVar, IrType.String, true);
    }

    private bool HasDisplayCapabilityInScope(IrType type, CEmitterScope scope)
    {
        string? dispKey = Symbols.FindBuiltinInterfaceKey("Display");
        if (dispKey is null) return false;
        string capKey = $"{dispKey}<{type.CanonicalKey}>";
        return scope.TryLookupCapability(capKey) is not null || Ir.FindAmbient(capKey) is not null;
    }

    private CExprResult EmitIdentifier(
        IdentifierExpr id,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        // 1. Bare error variant name (e.g. `return Boom` or `MyErr.Boom`)
        if (expectedType is IrErrorFamilyType expErr)
        {
            var errDecl = Ir.FindError(expErr.BaseCanonicalKey);
            if (errDecl?.Variants.FirstOrDefault(v => v.Name == id.Name) is { } variant)
                return new CExprResult($"(({expErr.MangledName}){{ .tag = {variant.Tag} }})", expErr, false);
        }

        // 2. Local variable / parameter / captured var
        if (scope.TryLookupLocal(id.Name) is { } local)
        {
            string cExpr = local.IsByRef ? $"(*{local.CName})" : local.CName;
            var resType = local.Type;

            // Check flow narrowing!
            var narrowedShard = Symbols.GetNarrowedType(id);
            IrType? narrowed = narrowedShard is not null
                ? calls.ResolveIrType(narrowedShard, scope)
                : scope.TryLookupNarrowedType(id.Name);

            if (narrowed is not null && !narrowed.Equals(resType))
            {
                if (resType is IrOptionType)
                {
                    string unwrappedExpr = cExpr;
                    IrType curType = resType;
                    bool matched = false;
                    while (curType is IrOptionType opt)
                    {
                        if (!opt.IsBareNullableRef)
                            unwrappedExpr = types.FormatUnwrapOption(unwrappedExpr, opt);
                        curType = opt.InnerType;
                        if (curType.CanonicalKey == narrowed.CanonicalKey)
                        {
                            matched = true;
                            break;
                        }
                    }
                    if (matched)
                        return new CExprResult(unwrappedExpr, curType, false);
                }
            }

            return new CExprResult(cExpr, resType, false);
        }

        // 3. Enclosing Impl field / cap / capture (including chained whole-`this` captures!)
        if (TryResolveEnclosingImplMember(id.Name, scope.EnclosingImpl, scope.EnclosingThisCExpr) is { } encMember)
            return encMember;

        // 4. Enclosing Library static field
        if (scope.EnclosingLibrary is { } encLib)
        {
            var sf = encLib.StaticFields.FirstOrDefault(f => f.Name == id.Name);
            if (sf is not null)
                return new CExprResult(state.GetStaticFieldCName(encLib, sf), sf.Type, false);
        }

        // 5. Capability alias or interface name in scope (including transitive base interfaces!)
        if (scope.TryLookupCapability(id.Name) is { } capEntry && capEntry.CExpr != "__REVOKED__")
            return new CExprResult(capEntry.CExpr, capEntry.InterfaceType, false);

        string? resolvedSym = Symbols.GetResolvedExprSymbol(id);
        if (resolvedSym is not null && scope.TryLookupCapability(resolvedSym) is { } capBySym && capBySym.CExpr != "__REVOKED__")
            return new CExprResult(capBySym.CExpr, capBySym.InterfaceType, false);

        string? ifaceSym = resolvedSym is not null && Symbols.Interfaces.ContainsKey(resolvedSym)
            ? resolvedSym
            : (Symbols.Interfaces.ContainsKey(id.Name) ? id.Name : Symbols.FindBuiltinInterfaceKey(id.Name));
        if (ifaceSym is not null)
        {
            var ifaceIr = IrTypeConverter.MakeInterface(ifaceSym, []);
            string capExpr = calls.ResolveCapabilityExpr(ifaceSym, ifaceIr, scope, preamble, fnState, indent);
            if (capExpr != types.ZeroExpr(ifaceIr))
                return new CExprResult(capExpr, ifaceIr, false);
        }

        // 6. Bare error variant from semantic type
        var semType = Symbols.GetExprType(id);
        if (semType is ShardType.ErrorVariantType ev)
        {
            var errIr = IrTypeConverter.MakeError(ev.ErrorName, Symbols);
            var errDecl = Ir.FindError(errIr.BaseCanonicalKey);
            if (errDecl?.Variants.FirstOrDefault(v => v.Name == ev.VariantName) is { } variant)
                return new CExprResult($"(({errIr.MangledName}){{ .tag = {variant.Tag} }})", errIr, false);
        }

        // 7. Ambient capability referenced directly as a value (e.g. `use Eq<int>`)
        if (resolvedSym is not null && Ir.FindAmbient(resolvedSym) is { } amb)
            return new CExprResult(ambients.GetSingletonExpr(amb), amb.InterfaceType, false);

        _ = preamble; _ = fnState; _ = indent;
        var fallbackT = calls.ResolveIrType(semType, scope);
        return new CExprResult(types.ZeroExpr(fallbackT), fallbackT, false);
    }

    internal CExprResult? TryResolveEnclosingImplMember(string name, IrImplDecl? encImpl, string? selfExpr)
    {
        var curImpl = encImpl;
        var curSelf = selfExpr;
        int guard = 0;
        while (curImpl is not null && curSelf is not null && guard++ < 16)
        {
            var field = curImpl.Fields.FirstOrDefault(f => f.Name == name);
            if (field is not null)
                return new CExprResult($"({curSelf})->{field.MangledName}", field.Type, false);
            var cap = curImpl.UsesCaps.FirstOrDefault(c => c.Alias == name || c.CapabilityKey == name);
            if (cap is not null)
                return new CExprResult($"({curSelf})->{cap.MangledName}", cap.InterfaceType, false);
            var cv = curImpl.CapturedVars.FirstOrDefault(c => !c.IsThisCapture && c.SourceName == name);
            if (cv is not null)
                return new CExprResult(cv.ByRef ? $"(*({curSelf})->{cv.FieldName})" : $"({curSelf})->{cv.FieldName}", cv.Type, false);

            var thisCap = curImpl.CapturedVars.FirstOrDefault(c => c.IsThisCapture);
            if (thisCap is null)
                break;

            curSelf = $"({curSelf})->{thisCap.FieldName}";
            curImpl = Ir.FindImplByMangled(thisCap.Type.MangledName) ?? Ir.FindImpl(thisCap.Type.CanonicalKey);
        }
        return null;
    }

    private CExprResult EmitQualifiedRef(QualifiedRefExpr qr, CEmitterScope scope)
    {
        string? resolved = Symbols.GetResolvedExprSymbol(qr);
        if (resolved is not null && scope.TryLookupCapability(resolved) is { } cap && cap.CExpr != "__REVOKED__")
            return new CExprResult(cap.CExpr, cap.InterfaceType, false);
        if (resolved is not null && Ir.FindAmbient(resolved) is { } amb)
            return new CExprResult(ambients.GetSingletonExpr(amb), amb.InterfaceType, false);
        var t = calls.ResolveIrType(Symbols.GetExprType(qr), scope);
        return new CExprResult(types.ZeroExpr(t), t, false);
    }

    private CExprResult EmitStaticAccess(StaticAccessExpr sa, CEmitterScope scope, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string targetKey = Symbols.GetResolvedExprSymbol(sa.Target)
            ?? (sa.Target is IdentifierExpr id ? id.Name : "");

        // Error variant: MyError::Variant
        if (Symbols.Errors.ContainsKey(targetKey) || Ir.FindError(targetKey) is not null)
        {
            var errDecl = Ir.FindError(targetKey);
            var variant = errDecl?.Variants.FirstOrDefault(v => v.Name == sa.MemberName);
            if (errDecl is not null && variant is not null)
            {
                var errIr = IrTypeConverter.MakeError(errDecl.CanonicalKey, Symbols);
                return new CExprResult($"(({errIr.MangledName}){{ .tag = {variant.Tag} }})", errIr, false);
            }
        }

        // Library static field access: Lib::FIELD or SelectedIface::FIELD
        string libKey = targetKey;
        if (!Symbols.Libraries.ContainsKey(libKey))
        {
            if (scope.TryLookupSelectedLibrary(targetKey) is { } sel)
                libKey = sel;
        }
        if (Ir.FindLibrary(libKey) is { } irLib)
        {
            var sf = irLib.StaticFields.FirstOrDefault(f => f.Name == sa.MemberName);
            if (sf is not null)
                return new CExprResult(state.GetStaticFieldCName(irLib, sf), sf.Type, false);
        }

        // Check semantic type for error variant
        var semType = Symbols.GetExprType(sa);
        if (semType is ShardType.ErrorVariantType ev)
        {
            var errIr = IrTypeConverter.MakeError(ev.ErrorName, Symbols);
            var errDecl = Ir.FindError(errIr.BaseCanonicalKey);
            if (errDecl?.Variants.FirstOrDefault(v => v.Name == ev.VariantName) is { } variant)
                return new CExprResult($"(({errIr.MangledName}){{ .tag = {variant.Tag} }})", errIr, false);
        }

        _ = preamble; _ = fnState; _ = indent;
        var t = calls.ResolveIrType(semType, scope);
        return new CExprResult(types.ZeroExpr(t), t, false);
    }

    private CExprResult EmitMemberAccess(MemberAccessExpr ma, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (AdtEmitter.TryEmitEnumOrUnionMemberAccess(ma, preamble, scope, fnState, indent) is { } adtMemberRes)
            return adtMemberRes;

        // Error family variant access: MyError.Variant
        string? targetSym = Symbols.GetResolvedExprSymbol(ma.Target);
        if (targetSym is not null && (Ir.FindError(targetSym) is { } errDecl))
        {
            var variant = errDecl.Variants.FirstOrDefault(v => v.Name == ma.MemberName);
            if (variant is not null)
            {
                var errIr = IrTypeConverter.MakeError(errDecl.CanonicalKey, Symbols);
                return new CExprResult($"(({errIr.MangledName}){{ .tag = {variant.Tag} }})", errIr, false);
            }
        }

        // Check if this is actually an interface name whose base is in scope (e.g. ConsoleOutput inside `use sys.console`)
        if (ma.Target is IdentifierExpr modId && scope.TryLookupLocal(modId.Name) is null && Symbols.FindBuiltinInterfaceKey(modId.Name) is { } bKey)
        {
            var ifaceIr = IrTypeConverter.MakeInterface(bKey, []);
            string capExpr = calls.ResolveCapabilityExpr(bKey, ifaceIr, scope, preamble, fnState, indent);
            var bDecl = Ir.FindInterface(bKey);
            var fSlot = bDecl?.Fields.FirstOrDefault(f => f.Name == ma.MemberName);
            if (bDecl is not null && fSlot is not null)
            {
                string tmp = fnState.NextTemp("fld");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(fSlot.Type)} {tmp} = ({capExpr}).vtable->{fSlot.GetterSlotName}(({capExpr}).data);");
                return new CExprResult(tmp, fSlot.Type, fSlot.Type.ContainsRef);
            }
        }

        var targetVal = EmitExpr(ma.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, targetVal, indent);
        if (targetVal.IsOwned && targetVal.Type.ContainsRef)
            fnState.PushCleanup(targetTmp, targetVal.Type, isTemp: true);

        // Unwrap bare nullable ref if narrowed
        var effType = targetVal.Type;
        if (effType is IrOptionType { IsBareNullableRef: true } optBare)
            effType = optBare.InnerType;

        if (effType is IrEnumType enIr && ma.MemberName == "value" && Ir.FindEnum(enIr.BaseCanonicalKey) is { ValueType: not null } enDecl)
        {
            if (enIr.IsStringEnum)
                return new CExprResult($"{enDecl.MangledName}_value({targetTmp})", IrType.String, false);
            return new CExprResult(targetTmp, enDecl.ValueType, false);
        }

        // Data field
        if (effType is IrDataType dataType)
        {
            var dataDecl = Ir.FindData(dataType.CanonicalKey);
            var field = dataDecl?.Fields.FirstOrDefault(f => f.Name == ma.MemberName);
            if (field is not null)
                return new CExprResult($"({targetTmp})->{field.MangledName}", field.Type, false);
        }

        // Impl field
        if (effType is IrImplType implType)
        {
            var irImpl = Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey);
            var field = irImpl?.Fields.FirstOrDefault(f => f.Name == ma.MemberName);
            if (field is not null)
                return new CExprResult($"({targetTmp})->{field.MangledName}", field.Type, false);
        }

        // Interface field getter slot
        if (effType is IrInterfaceType ifaceType)
        {
            var ifaceDecl = Ir.FindInterface(ifaceType.CanonicalKey);
            var fSlot = ifaceDecl?.Fields.FirstOrDefault(f => f.Name == ma.MemberName);
            if (ifaceDecl is not null && fSlot is not null)
            {
                string tmp = fnState.NextTemp("fld");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(fSlot.Type)} {tmp} = ({targetTmp}).vtable->{fSlot.GetterSlotName}(({targetTmp}).data);");
                return new CExprResult(tmp, fSlot.Type, fSlot.Type.ContainsRef);
            }
        }

        // Union variant field access (when narrowed via `is Union.Variant` or bound via `as c`!)
        if (effType is IrUnionType uType && Ir.FindUnion(uType.CanonicalKey) is { } uDecl)
        {
            var narrowedTarget = Symbols.GetExprType(ma.Target);
            IrErrorVariant? variant = narrowedTarget is ShardType.UnionVariantType uv
                ? uDecl.Variants.FirstOrDefault(v => v.Name == uv.VariantName)
                : uDecl.Variants.FirstOrDefault(v => v.Fields.Any(f => f.Name == ma.MemberName));
            var f = variant?.Fields.FirstOrDefault(x => x.Name == ma.MemberName);
            if (variant is not null && f is not null)
            {
                string acc = uType.IsHeap ? $"({targetTmp})->u.{variant.MangledName}" : $"({targetTmp}).u.{variant.MangledName}";
                return new CExprResult($"{acc}.{f.MangledName}", f.Type, false);
            }
        }

        // Error variant field access (when narrowed to a specific variant!)
        if (effType is IrErrorFamilyType errType)
        {
            var eDecl = Ir.FindError(errType.BaseCanonicalKey);
            var narrowedTarget = Symbols.GetExprType(ma.Target);
            if (eDecl is not null)
            {
                IrErrorVariant? variant = narrowedTarget is ShardType.ErrorVariantType ev
                    ? eDecl.Variants.FirstOrDefault(v => v.Name == ev.VariantName)
                    : eDecl.Variants.FirstOrDefault(v => v.Fields.Any(f => f.Name == ma.MemberName));
                var f = variant?.Fields.FirstOrDefault(x => x.Name == ma.MemberName);
                if (variant is not null && f is not null)
                    return new CExprResult($"({targetTmp}).u.{variant.MangledName}.{f.MangledName}", f.Type, false);
            }
        }

        // RawArray length property if accessed as field
        if (effType is IrRawArrayType && ma.MemberName == "length")
            return new CExprResult($"({targetTmp})->length", IrType.Int64, false);

        var semT = calls.ResolveIrType(Symbols.GetExprType(ma), scope);
        return new CExprResult(types.ZeroExpr(semT), semT, false);
    }

    private CExprResult EmitIndexExpr(IndexExpr idx, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var target = EmitExpr(idx.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef)
            fnState.PushCleanup(targetTmp, target.Type, isTemp: true);

        var index = EmitExpr(idx.Index, preamble, scope, fnState, indent);
        string idxTmp = types.HoistToTemp(preamble, fnState, index, indent);
        if (index.IsOwned && index.Type.ContainsRef)
            fnState.PushCleanup(idxTmp, index.Type, isTemp: true);

        if (target.Type is IrRawArrayType arrType)
        {
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled)
                calls.EmitUnwindReturn(preamble, fnState, indent);
            string elTmp = fnState.NextTemp("ae");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {elTmp} = ({targetTmp})->data[{idxTmp}];");
            return new CExprResult(elTmp, arrType.ElementType, false);
        }

        if (target.Type is IrStringType)
        {
            string chTmp = fnState.NextTemp("ch");
            CEmissionState.AppendLine(preamble, indent, $"uint32_t {chTmp} = shard_str_char_at({targetTmp}, {idxTmp});");
            if (fnState.UnwindEnabled)
                calls.EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult(chTmp, IrType.Char, false);
        }

        IrInterfaceType? idxIface = target.Type as IrInterfaceType;
        string idxRecv = targetTmp;
        if (idxIface is null && target.Type is IrImplType idxImplT)
        {
            var idxImpl = Ir.FindImplByMangled(idxImplT.MangledName) ?? Ir.FindImpl(idxImplT.CanonicalKey);
            if (idxImpl is not null)
            {
                idxIface = idxImpl.InterfaceType;
                string vtExpr = types.GetImplVTableCastExpr(idxImplT, idxIface);
                idxRecv = fnState.NextTemp("fat");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(idxIface)} {idxRecv} = ({types.CType(idxIface)}){{ (void*){targetTmp}, {vtExpr} }};");
            }
        }
        if (idxIface is not null)
        {
            return calls.EmitInterfaceMethodCall(
                call: null,
                new CExprResult(idxRecv, idxIface, false),
                idxIface,
                "get",
                preamble,
                scope,
                fnState,
                indent,
                null,
                preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, index.IsOwned)]);
        }

        var retT = calls.ResolveIrType(Symbols.GetExprType(idx), scope);
        return new CExprResult(types.ZeroExpr(retT), retT, false);
    }

    private IrType ResolveIntLiteralIrType(IntLiteralExpr lit, IrType? expectedType, CEmitterScope scope)
    {
        if (Symbols.GetExprType(lit) is { } semType && calls.ResolveIrType(semType, scope) is IrPrimitiveType semPrim && CNumericEmitter.IsInteger(semPrim))
            return semPrim;
        if (expectedType is IrPrimitiveType expPrim && CNumericEmitter.IsInteger(expPrim))
            return expPrim;
        return lit.RawText is not null ? IrType.UInt64 : IrType.Int64;
    }

    private CExprResult EmitUnary(UnaryExpr un, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        if (un.Operator == "-" && un.Operand is IntLiteralExpr negLit)
        {
            var litType = ResolveIntLiteralIrType(negLit, expectedType, scope);
            if (Symbols.GetExprType(un) is { } semUn && calls.ResolveIrType(semUn, scope) is IrPrimitiveType unPrim && CNumericEmitter.IsSignedInteger(unPrim))
                litType = unPrim;
            return new CExprResult(CNumericEmitter.FormatNegatedIntLiteral(negLit, litType), litType, false);
        }

        var operand = EmitExpr(un.Operand, preamble, scope, fnState, indent);
        if (un.Operator == "-" && operand.Type is IrPrimitiveType p && CNumericEmitter.IsSignedInteger(p) && CNumericEmitter.IntegerHelperPrefix(p.Kind) is { } prefix)
            return new CExprResult($"{prefix}_neg({operand.Code})", operand.Type, false);

        return un.Operator switch
        {
            "!" => new CExprResult($"(!({operand.Code}))", IrType.Bool, false),
            "-" => new CExprResult($"(-({operand.Code}))", operand.Type, false),
            "+" => operand,
            _ => operand
        };
    }

    private CExprResult EmitPostfixUnary(PostfixUnaryExpr post, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (post.Operator is "++" or "--")
        {
            bool isInc = post.Operator == "++";
            // Handle indexed postfix: list[i]++ or arr[i]++ hoisting target & index ONCE!
            if (post.Operand is IndexExpr idx)
            {
                var target = EmitExpr(idx.Target, preamble, scope, fnState, indent);
                string targetTmp = types.HoistToTemp(preamble, fnState, target, indent);
                if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(targetTmp, target.Type, isTemp: true);
                var index = EmitExpr(idx.Index, preamble, scope, fnState, indent);
                string idxTmp = types.HoistToTemp(preamble, fnState, index, indent);
                if (index.IsOwned && index.Type.ContainsRef) fnState.PushCleanup(idxTmp, index.Type, isTemp: true);

                if (target.Type is IrRawArrayType arrType)
                {
                    CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
                    if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
                    string oldVar = fnState.NextTemp("old");
                    CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {oldVar} = ({targetTmp})->data[{idxTmp}];");
                    CEmissionState.AppendLine(preamble, indent, $"(void){oldVar};");
                    string updated = CNumericEmitter.EmitIncrementExpr(oldVar, arrType.ElementType, isInc);
                    CEmissionState.AppendLine(preamble, indent, $"({targetTmp})->data[{idxTmp}] = {updated};");
                    return new CExprResult(oldVar, arrType.ElementType, false);
                }

                IrInterfaceType? idxIface = target.Type as IrInterfaceType;
                string idxRecv = targetTmp;
                if (idxIface is null && target.Type is IrImplType idxImplT)
                {
                    var idxImpl = Ir.FindImplByMangled(idxImplT.MangledName) ?? Ir.FindImpl(idxImplT.CanonicalKey);
                    if (idxImpl is not null)
                    {
                        idxIface = idxImpl.InterfaceType;
                        string vtExpr = types.GetImplVTableCastExpr(idxImplT, idxIface);
                        idxRecv = fnState.NextTemp("fat");
                        CEmissionState.AppendLine(preamble, indent, $"{types.CType(idxIface)} {idxRecv} = ({types.CType(idxIface)}){{ (void*){targetTmp}, {vtExpr} }};");
                    }
                }
                if (idxIface is not null)
                {
                    var oldVal = calls.EmitInterfaceMethodCall(null, new CExprResult(idxRecv, idxIface, false), idxIface, "get", preamble, scope, fnState, indent, null, preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, false)]);
                    string nextVar = fnState.NextTemp("nxt");
                    string nextExpr = CNumericEmitter.EmitIncrementExpr(oldVal.Code, oldVal.Type, isInc);
                    CEmissionState.AppendLine(preamble, indent, $"{types.CType(oldVal.Type)} {nextVar} = {nextExpr};");
                    calls.EmitInterfaceMethodCall(null, new CExprResult(idxRecv, idxIface, false), idxIface, "set", preamble, scope, fnState, indent, IrType.Void, preEvaluatedArgs: [new CExprResult(idxTmp, index.Type, false), new CExprResult(nextVar, oldVal.Type, false)]);
                    return oldVal;
                }
            }

            // Handle identifier or member postfix
            var cur = EmitExpr(post.Operand, preamble, scope, fnState, indent);
            string oldTmp = fnState.NextTemp("old");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(cur.Type)} {oldTmp} = {cur.Code};");
            CEmissionState.AppendLine(preamble, indent, $"(void){oldTmp};");
            string newVal = CNumericEmitter.EmitIncrementExpr(oldTmp, cur.Type, isInc);
            StmtEmitter.EmitLValueAssign(preamble, post.Operand, new CExprResult(newVal, cur.Type, false), scope, fnState, indent);
            return new CExprResult(oldTmp, cur.Type, false);
        }

        // Non-null assertion postfix `!` (if AST uses it)
        var inner = EmitExpr(post.Operand, preamble, scope, fnState, indent);
        if (post.Operator == "!" && inner.Type is IrOptionType opt)
        {
            string tmp = types.HoistToTemp(preamble, fnState, inner, indent);
            CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNullExpr(tmp, opt)}) {{ shard_panic_cstr(\"unexpected null\"); }}");
            if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult(types.FormatUnwrapOption(tmp, opt), opt.InnerType, inner.IsOwned);
        }
        return inner;
    }

    private CExprResult EmitBinary(BinaryExpr bin, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        // Short-circuit && and || (MUST lower RHS strictly inside `if` branch!)
        if (bin.Operator is "&&" or "||")
        {
            var left = EmitExpr(bin.Left, preamble, scope, fnState, indent, IrType.Bool);
            string resVar = fnState.NextTemp("sc");
            CEmissionState.AppendLine(preamble, indent, $"bool {resVar} = {left.Code};");
            CEmissionState.AppendLine(preamble, indent, bin.Operator == "&&" ? $"if ({resVar}) {{" : $"if (!{resVar}) {{");
            // Create temp cleanup scope inside branch
            int branchDepth = fnState.Cleanups.Count;
            var right = EmitExpr(bin.Right, preamble, scope, fnState, indent + 1, IrType.Bool);
            CEmissionState.AppendLine(preamble, indent + 1, $"{resVar} = {right.Code};");
            types.PopAndEmitCleanupReleases(preamble, fnState, branchDepth, indent + 1);
            CEmissionState.AppendLine(preamble, indent, "}");
            return new CExprResult(resVar, IrType.Bool, false);
        }

        // Elvis ?: (short-circuiting!)
        if (bin.Operator == "?:")
            return EmitElvis(bin, preamble, scope, fnState, indent, expectedType);

        // Evaluate left then right left-to-right!
        var lVal = EmitExpr(bin.Left, preamble, scope, fnState, indent);
        string lTmp = types.HoistToTemp(preamble, fnState, lVal, indent);
        if (lVal.IsOwned && lVal.Type.ContainsRef) fnState.PushCleanup(lTmp, lVal.Type, isTemp: true);
        lVal = new CExprResult(lTmp, lVal.Type, lVal.IsOwned);

        var rVal = EmitExpr(bin.Right, preamble, scope, fnState, indent);
        string rTmp = types.HoistToTemp(preamble, fnState, rVal, indent);
        if (rVal.IsOwned && rVal.Type.ContainsRef) fnState.PushCleanup(rTmp, rVal.Type, isTemp: true);
        rVal = new CExprResult(rTmp, rVal.Type, rVal.IsOwned);

        // Reference equality === / !== (compares ONLY data pointer for interfaces; value types are never reference-identical)
        if (bin.Operator is "===" or "!==")
        {
            if ((lVal.Type.IsValueType && lVal.Type is not IrFunctionType { IsScoped: true })
                || (rVal.Type.IsValueType && rVal.Type is not IrFunctionType { IsScoped: true }))
            {
                bool isNullPair = lVal.Type is IrNullType && rVal.Type is IrNullType;
                bool eqResult = isNullPair;
                if (bin.Operator == "!==")
                    eqResult = !eqResult;
                return new CExprResult(eqResult ? "true" : "false", IrType.Bool, false);
            }
            string lPtr = ExtractRefPointer(lVal);
            string rPtr = ExtractRefPointer(rVal);
            string op = bin.Operator == "===" ? "==" : "!=";
            return new CExprResult($"(({lPtr}) {op} ({rPtr}))", IrType.Bool, false);
        }

        // Structural / capability equality == / !=
        if (bin.Operator is "==" or "!=")
            return EmitEquality(bin, lVal, rVal, preamble, scope, fnState, indent);

        // String concatenation +
        if (bin.Operator == "+" && (lVal.Type is IrStringType || rVal.Type is IrStringType))
        {
            if (lVal.Type is IrStringType && rVal.Type is IrStringType)
            {
                string sVar = fnState.NextTemp("cat");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_concat2({lVal.Code}, {rVal.Code});");
                return new CExprResult(sVar, IrType.String, true);
            }
            string sbVar = fnState.NextTemp("sb");
            string sOut = fnState.NextTemp("cat");
            CEmissionState.AppendLine(preamble, indent, $"ShardStringBuilder {sbVar};");
            CEmissionState.AppendLine(preamble, indent, $"shard_sb_init(&{sbVar});");
            ambients.EmitAppendInterpValue(preamble, sbVar, lVal.Code, lVal.Type, indent);
            ambients.EmitAppendInterpValue(preamble, sbVar, rVal.Code, rVal.Type, indent);
            CEmissionState.AppendLine(preamble, indent, $"ShardString* {sOut} = shard_sb_finish(&{sbVar});");
            return new CExprResult(sOut, IrType.String, true);
        }

        // Wrapping fixed-width integer arithmetic (zero UB via unsigned casts)
        if (CNumericEmitter.TryEmitIntegerBinary(bin.Operator, lVal, rVal, preamble, fnState, calls, types, indent) is { } intBinResult)
            return intBinResult;

        // Numeric comparisons and double arithmetic
        if (bin.Operator is "<" or "<=" or ">" or ">=")
        {
            if (lVal.Type is IrStringType && rVal.Type is IrStringType)
                return new CExprResult($"(shard_str_compare({lVal.Code}, {rVal.Code}) {bin.Operator} 0)", IrType.Bool, false);
            return new CExprResult($"(({lVal.Code}) {bin.Operator} ({rVal.Code}))", IrType.Bool, false);
        }

        if (bin.Operator is "+" or "-" or "*" or "/" or "%")
        {
            var resT = (lVal.Type is IrPrimitiveType { Kind: IrPrimitiveKind.Double } || rVal.Type is IrPrimitiveType { Kind: IrPrimitiveKind.Double })
                ? IrType.Double
                : lVal.Type;
            return new CExprResult($"(({lVal.Code}) {bin.Operator} ({rVal.Code}))", resT, false);
        }

        var fallbackT = calls.ResolveIrType(Symbols.GetExprType(bin), scope);
        return new CExprResult($"(({lVal.Code}) {bin.Operator} ({rVal.Code}))", fallbackT, false);
    }

    private string ExtractRefPointer(CExprResult val) => val.Type switch
    {
        IrNullType => "NULL",
        IrInterfaceType => $"(void*)(({val.Code}).data)",
        IrOptionType { IsBareNullableRef: true } opt => ExtractRefPointer(val with { Type = opt.InnerType }),
        IrFunctionType { IsScoped: true } => $"(void*)(({val.Code}).env)",
        _ => $"(void*)({val.Code})"
    };

    private CExprResult EmitEquality(BinaryExpr bin, CExprResult lVal, CExprResult rVal, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        bool negated = bin.Operator == "!=";

        // Null comparison fast path
        if (rVal.Type is IrNullType)
            return new CExprResult(negated ? types.IsNotNullExpr(lVal.Code, lVal.Type) : types.IsNullExpr(lVal.Code, lVal.Type), IrType.Bool, false);
        if (lVal.Type is IrNullType)
            return new CExprResult(negated ? types.IsNotNullExpr(rVal.Code, rVal.Type) : types.IsNullExpr(rVal.Code, rVal.Type), IrType.Bool, false);

        // Nested non-bare Option<Option<T>> (e.g. string??): preserve Some(null) != None!
        if (lVal.Type is IrOptionType { IsBareNullableRef: false } optL
            && rVal.Type is IrOptionType { IsBareNullableRef: false } optR
            && optL.CanonicalKey == optR.CanonicalKey)
        {
            string lOptTmp = types.HoistToTemp(preamble, fnState, lVal, indent);
            string rOptTmp = types.HoistToTemp(preamble, fnState, rVal, indent);
            string eqOptVar = fnState.NextTemp("eq");
            CEmissionState.AppendLine(preamble, indent, $"bool {eqOptVar} = false;");
            CEmissionState.AppendLine(preamble, indent, $"if (!({lOptTmp}).has_value && !({rOptTmp}).has_value) {{ {eqOptVar} = true; }}");
            CEmissionState.AppendLine(preamble, indent, $"else if (({lOptTmp}).has_value && ({rOptTmp}).has_value) {{");
            if (Symbols.GetEqualityResolution(bin) is { } nestedEqRes)
            {
                var capTarget = calls.ResolveIrType(nestedEqRes.OperandType, scope, defaultFunctionScoped: false);
                var eqKey = Symbols.FindBuiltinInterfaceKey("Eq") ?? "Eq";
                var eqIface = IrTypeConverter.MakeInterface(eqKey, [capTarget]);
                string eqExpr = calls.ResolveCapabilityExpr(eqIface.CanonicalKey, eqIface, scope, preamble, fnState, indent + 1);
                var eqDecl = Ir.FindInterface(eqIface.CanonicalKey);
                var eqM = eqDecl?.Methods.FirstOrDefault(m => m.MethodName == "eq");
                if (eqDecl is not null && eqM is not null && eqM.Parameters[0].Type.CanonicalKey == optL.InnerType.CanonicalKey)
                {
                    CEmissionState.AppendLine(preamble, indent + 1, $"{eqOptVar} = ({eqExpr}).vtable->{eqM.MangledSlotName}(({eqExpr}).data, ({lOptTmp}).value, ({rOptTmp}).value);");
                }
                else
                {
                    ambients.EmitEqBody(preamble, optL.InnerType, $"({lOptTmp}).value", $"({rOptTmp}).value", $"{eqOptVar}_i", indent + 1);
                    CEmissionState.AppendLine(preamble, indent + 1, $"{eqOptVar} = {eqOptVar}_i;");
                }
            }
            else
            {
                ambients.EmitEqBody(preamble, optL.InnerType, $"({lOptTmp}).value", $"({rOptTmp}).value", $"{eqOptVar}_i", indent + 1);
                CEmissionState.AppendLine(preamble, indent + 1, $"{eqOptVar} = {eqOptVar}_i;");
            }
            CEmissionState.AppendLine(preamble, indent, "}");
            return new CExprResult(negated ? $"(!{eqOptVar})" : eqOptVar, IrType.Bool, false);
        }

        // Check active Eq<T> capability resolution!
        if (Symbols.GetEqualityResolution(bin) is { } eqRes)
        {
            var capTarget = calls.ResolveIrType(eqRes.OperandType, scope, defaultFunctionScoped: false);
            var eqKey = Symbols.FindBuiltinInterfaceKey("Eq") ?? "Eq";
            var eqIface = IrTypeConverter.MakeInterface(eqKey, [capTarget]);
            string capKey = eqIface.CanonicalKey;
            string eqExpr = calls.ResolveCapabilityExpr(capKey, eqIface, scope, preamble, fnState, indent);
            var eqDecl = Ir.FindInterface(eqIface.CanonicalKey);
            var eqM = eqDecl?.Methods.FirstOrDefault(m => m.MethodName == "eq");
            if (eqDecl is not null && eqM is not null)
            {
                var lConv = types.EmitConvert(preamble, fnState, lVal, eqM.Parameters[0].Type, indent, consumeOwnership: false);
                var rConv = types.EmitConvert(preamble, fnState, rVal, eqM.Parameters[1].Type, indent, consumeOwnership: false);
                string eqTmp = fnState.NextTemp("eq");
                CEmissionState.AppendLine(preamble, indent, $"bool {eqTmp} = ({eqExpr}).vtable->{eqM.MangledSlotName}(({eqExpr}).data, {lConv.Code}, {rConv.Code});");
                return new CExprResult(negated ? $"(!{eqTmp})" : eqTmp, IrType.Bool, false);
            }
        }

        // String equality
        if (lVal.Type is IrStringType && rVal.Type is IrStringType)
        {
            string e = $"shard_str_eq({lVal.Code}, {rVal.Code})";
            return new CExprResult(negated ? $"(!{e})" : e, IrType.Bool, false);
        }

        // Primitive equality
        if (lVal.Type is IrPrimitiveType && rVal.Type is IrPrimitiveType)
        {
            string e = $"(({lVal.Code}) == ({rVal.Code}))";
            return new CExprResult(negated ? $"(!{e})" : e, IrType.Bool, false);
        }

        // Structural fallback (Option, Data, Error, Interface)
        string outVar = fnState.NextTemp("eq");
        ambients.EmitEqBody(preamble, lVal.Type, lVal.Code, rVal.Code, outVar, indent);
        return new CExprResult(negated ? $"(!{outVar})" : outVar, IrType.Bool, false);
    }

    private CExprResult EmitElvis(BinaryExpr bin, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var lVal = EmitExpr(bin.Left, preamble, scope, fnState, indent);
        string lTmp = types.HoistToTemp(preamble, fnState, lVal, indent);
        if (lVal.IsOwned && lVal.Type.ContainsRef) fnState.PushCleanup(lTmp, lVal.Type, isTemp: true);

        IrType resultType = expectedType is not null && expectedType is not IrVoidType && expectedType is not IrNullType
            ? expectedType
            : calls.ResolveIrType(Symbols.GetExprType(bin), scope);
        if (resultType is IrVoidType && lVal.Type is IrOptionType optL)
            resultType = optL.InnerType;

        bool rhsExits = bin.Right is ReturnExpr || (bin.Right is CallExpr pc && calls.IsBuiltinPanicCall(pc, scope));
        if (rhsExits)
        {
            CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNullExpr(lTmp, lVal.Type)}) {{");
            int brDepth = fnState.Cleanups.Count;
            _ = EmitExpr(bin.Right, preamble, scope, fnState, indent + 1, resultType);
            types.PopAndEmitCleanupReleases(preamble, fnState, brDepth, indent + 1);
            CEmissionState.AppendLine(preamble, indent, "}");
            if (lVal.Type is IrOptionType opt)
            {
                var innerVal = new CExprResult(types.FormatUnwrapOption(lTmp, opt), opt.InnerType, false);
                return types.EmitConvert(preamble, fnState, innerVal, resultType, indent, consumeOwnership: false);
            }
            return new CExprResult(lTmp, resultType, false);
        }

        string outVar = fnState.NextTemp("elv");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(resultType)} {outVar} = {types.ZeroExpr(resultType)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNotNullExpr(lTmp, lVal.Type)}) {{");
        CExprResult unwrapped = lVal.Type is IrOptionType opt2
            ? new CExprResult(types.FormatUnwrapOption(lTmp, opt2), opt2.InnerType, false)
            : new CExprResult(lTmp, lVal.Type, false);
        var convL = types.EmitConvert(preamble, fnState, unwrapped, resultType, indent + 1, consumeOwnership: false);
        convL = types.EnsureOwned(preamble, fnState, convL, indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {convL.Code};");
        CEmissionState.AppendLine(preamble, indent, "} else {");
        int elseDepth = fnState.Cleanups.Count;
        var rVal = EmitExpr(bin.Right, preamble, scope, fnState, indent + 1, resultType);
        rVal = types.EmitConvert(preamble, fnState, rVal, resultType, indent + 1);
        rVal = types.EnsureOwned(preamble, fnState, rVal, indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {rVal.Code};");
        types.PopAndEmitCleanupReleases(preamble, fnState, elseDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(outVar, resultType, resultType.ContainsRef);
    }

    private CExprResult EmitIsExpr(IsExpr isExpr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var target = EmitExpr(isExpr.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(targetTmp, target.Type, isTemp: true);

        if (isExpr.TypeOrNull is NullLiteralExpr)
        {
            string check = isExpr.IsNegated
                ? types.IsNotNullExpr(targetTmp, target.Type)
                : types.IsNullExpr(targetTmp, target.Type);
            return new CExprResult(check, IrType.Bool, false);
        }

        // Error/Union/Enum variant check: x is Type.Variant / x is not Type.Variant
        string variantName = isExpr.TypeOrNull switch
        {
            MemberAccessExpr ma => ma.MemberName,
            StaticAccessExpr sa => sa.MemberName,
            IdentifierExpr id => id.Name,
            QualifiedRefExpr qr => qr.Name,
            _ => ""
        };
        if (variantName.Length > 0)
        {
            string valExpr = targetTmp;
            IrType effT = target.Type;
            IrOptionType? optT = effT as IrOptionType;
            if (optT is not null)
            {
                valExpr = types.FormatUnwrapOption(targetTmp, optT);
                effT = optT.InnerType;
            }
            string? matchCheck = null;
            if (effT is IrErrorFamilyType errType
                && Ir.FindError(errType.BaseCanonicalKey)?.Variants.FirstOrDefault(v => v.Name == variantName) is { } errV)
            {
                matchCheck = $"(({valExpr}).tag == {errV.Tag})";
            }
            else if (effT is IrUnionType uType
                && Ir.FindUnion(uType.CanonicalKey)?.Variants.FirstOrDefault(v => v.Name == variantName) is { } uV)
            {
                matchCheck = uType.IsHeap
                    ? $"(({valExpr}) != NULL && ({valExpr})->tag == {uV.Tag})"
                    : $"(({valExpr}).tag == {uV.Tag})";
            }
            else if (effT is IrEnumType enType
                && Ir.FindEnum(enType.BaseCanonicalKey) is { } enDecl
                && enDecl.Variants.FirstOrDefault(v => v.Name == variantName) is { Name: not null } enV)
            {
                string lit = !enDecl.EnumType.IsStringEnum && enDecl.ValueType is not null
                    ? AdtEmitter.FormatEnumConst(enDecl, enV.ValueExpr!)
                    : enV.Ordinal.ToString();
                matchCheck = $"(({valExpr}) == {lit})";
            }
            if (matchCheck is not null)
            {
                string fullCheck = optT is not null
                    ? $"({types.IsNotNullExpr(targetTmp, optT)} && {matchCheck})"
                    : matchCheck;
                return new CExprResult(isExpr.IsNegated ? $"(!({fullCheck}))" : fullCheck, IrType.Bool, false);
            }
        }

        return new CExprResult(isExpr.IsNegated ? "true" : "false", IrType.Bool, false);
    }

    private CExprResult EmitAsExpr(AsExpr asExpr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var dstType = calls.ResolveIrType(ShardType.FromTypeRef(asExpr.TargetType, Symbols), scope);
        var src = EmitExpr(asExpr.Target, preamble, scope, fnState, indent, dstType);
        return types.EmitConvert(preamble, fnState, src, dstType, indent, consumeOwnership: src.IsOwned);
    }

    private CExprResult EmitOrElse(OrElseExpr oe, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var res = Symbols.GetOrElseResolution(oe)
            ?? throw new InvalidOperationException("Missing OrElseResolution metadata from semantic analyzer.");
        var target = EmitExpr(oe.Target, preamble, scope, fnState, indent);
        string resTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(resTmp, target.Type, isTemp: true);

        var valueIr = calls.ResolveIrType(res.ValueType, scope);
        var errIr = IrTypeConverter.MakeError(res.SourceErrorTypeName, Symbols);

        if (res.Kind == OrElseResolutionKind.ToNull)
        {
            var optType = valueIr is IrOptionType o ? o : IrTypeConverter.MakeOption(valueIr);
            string outVar = fnState.NextTemp("orn");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(optType)} {outVar} = {types.NullExpr(optType)};");
            CEmissionState.AppendLine(preamble, indent, $"if ({resTmp}.is_ok) {{");
            var convOk = types.EmitConvert(preamble, fnState, new CExprResult($"{resTmp}.value", ((IrResultType)target.Type).ValueType, false), optType, indent + 1, consumeOwnership: false);
            convOk = types.EnsureOwned(preamble, fnState, convOk, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {convOk.Code};");
            CEmissionState.AppendLine(preamble, indent, "}");
            return new CExprResult(outVar, optType, optType.ContainsRef);
        }

        if (res.Kind == OrElseResolutionKind.Fallback)
        {
            bool isVoid = valueIr is IrVoidType;
            string? outVar = isVoid ? null : fnState.NextTemp("orv");
            if (!isVoid)
            {
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(valueIr)} {outVar} = {types.ZeroExpr(valueIr)};");
                CEmissionState.AppendLine(preamble, indent, $"(void){outVar};");
            }
            CEmissionState.AppendLine(preamble, indent, $"if (!{resTmp}.is_ok) {{");
            var hScope = new CEmitterScope(scope, fnState.Cleanups.Count);
            if (ErrorVarUsageExists(oe.Handler))
            {
                string errVar = fnState.NextTemp("err");
                CEmissionState.AppendLine(preamble, indent + 1, $"{types.CType(errIr)} {errVar} = {resTmp}.error;");
                CEmissionState.AppendLine(preamble, indent + 1, $"(void){errVar};");
                hScope.Locals["error"] = new CLocalVar("error", errVar, errIr, false, false, false);
            }
            int brDepth = fnState.Cleanups.Count;
            var hVal = EmitExpr(oe.Handler, preamble, hScope, fnState, indent + 1, isVoid ? IrType.Void : valueIr);
            if (!isVoid && outVar is not null && hVal.Type is not IrVoidType && !string.IsNullOrEmpty(hVal.Code))
            {
                hVal = types.EmitConvert(preamble, fnState, hVal, valueIr, indent + 1);
                hVal = types.EnsureOwned(preamble, fnState, hVal, indent + 1);
                CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {hVal.Code};");
            }
            types.PopAndEmitCleanupReleases(preamble, fnState, brDepth, indent + 1);
            CEmissionState.AppendLine(preamble, indent, "}");
            if (!isVoid && outVar is not null)
            {
                CEmissionState.AppendLine(preamble, indent, "else {");
                var okVal = types.EmitConvert(preamble, fnState, new CExprResult($"{resTmp}.value", ((IrResultType)target.Type).ValueType, false), valueIr, indent + 1, consumeOwnership: false);
                okVal = types.EnsureOwned(preamble, fnState, okVal, indent + 1);
                CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {okVal.Code};");
                CEmissionState.AppendLine(preamble, indent, "}");
                return new CExprResult(outVar, valueIr, valueIr.ContainsRef);
            }
            return new CExprResult("", IrType.Void, false);
        }

        // Exiting handlers: PropagateError, WrapVariant, EarlyReturn, Panic
        CEmissionState.AppendLine(preamble, indent, $"if (!{resTmp}.is_ok) {{");
        var ehScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        string? boundErrVar = null;
        if (ErrorVarUsageExists(oe.Handler))
        {
            boundErrVar = fnState.NextTemp("err");
            CEmissionState.AppendLine(preamble, indent + 1, $"{types.CType(errIr)} {boundErrVar} = {resTmp}.error;");
            CEmissionState.AppendLine(preamble, indent + 1, $"(void){boundErrVar};");
            ehScope.Locals["error"] = new CLocalVar("error", boundErrVar, errIr, false, false, false);
        }
        int exitBrDepth = fnState.Cleanups.Count;
        switch (res.Kind)
        {
            case OrElseResolutionKind.EarlyReturn when oe.Handler is ReturnExpr ret:
                StmtEmitter.EmitReturnStmt(preamble, ret.Value, ehScope, fnState, indent + 1);
                break;
            case OrElseResolutionKind.Panic when oe.Handler is CallExpr panicCall:
                _ = calls.EmitPanicCall(panicCall, preamble, ehScope, fnState, indent + 1);
                break;
            case OrElseResolutionKind.PropagateError when oe.Handler is ErrorVarExpr:
            {
                var retResType = (IrResultType)fnState.CurrentReturnType;
                string errCode = boundErrVar ?? $"{resTmp}.error";
                types.EmitRetainStmt(preamble, errCode, errIr, indent + 1);
                string wrap = fnState.NextTemp("rer");
                CEmissionState.AppendLine(preamble, indent + 1, $"{types.CType(retResType)} {wrap} = ({types.CType(retResType)}){{ .is_ok = false, .error = {errCode} }};");
                types.EmitCleanupReleases(preamble, fnState, 0, indent + 1);
                CEmissionState.AppendLine(preamble, indent + 1, $"return {wrap};");
                break;
            }
            default:
            {
                var retResType = (IrResultType)fnState.CurrentReturnType;
                var hErr = EmitExpr(oe.Handler, preamble, ehScope, fnState, indent + 1, retResType.ErrorType);
                hErr = types.EmitConvert(preamble, fnState, hErr, retResType.ErrorType, indent + 1);
                hErr = types.EnsureOwned(preamble, fnState, hErr, indent + 1);
                fnState.MarkCleanupMoved(hErr.Code);
                string wrap = fnState.NextTemp("rer");
                CEmissionState.AppendLine(preamble, indent + 1, $"{types.CType(retResType)} {wrap} = ({types.CType(retResType)}){{ .is_ok = false, .error = {hErr.Code} }};");
                types.EmitCleanupReleases(preamble, fnState, 0, indent + 1);
                CEmissionState.AppendLine(preamble, indent + 1, $"return {wrap};");
                break;
            }
        }
        types.PopAndEmitCleanupReleases(preamble, fnState, exitBrDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");

        _ = expectedType;
        if (valueIr is IrVoidType || valueIr is IrUnitType)
            return new CExprResult("", IrType.Void, false);
        return new CExprResult($"{resTmp}.value", ((IrResultType)target.Type).ValueType, false);
    }

    private CExprResult EmitBlockExpr(BlockExpr be, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var semType = calls.ResolveIrType(Symbols.GetExprType(be), scope);
        var outType = expectedType is not null && expectedType is not IrVoidType ? expectedType : semType;
        bool hasResult = be.ResultExpr is not null && outType is not IrVoidType;
        string? outVar = hasResult ? fnState.NextTemp("blk") : null;
        if (hasResult)
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(outType)} {outVar} = {types.ZeroExpr(outType)};");

        CEmissionState.AppendLine(preamble, indent, "{");
        var blockScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        foreach (var s in be.Statements)
            StmtEmitter.EmitStmt(preamble, s, blockScope, fnState, indent + 1);
        if (be.ResultExpr is not null)
        {
            var rVal = EmitExpr(be.ResultExpr, preamble, blockScope, fnState, indent + 1, hasResult ? outType : IrType.Void);
            if (hasResult && outVar is not null && rVal.Type is not IrVoidType && !string.IsNullOrEmpty(rVal.Code))
            {
                rVal = types.EmitConvert(preamble, fnState, rVal, outType, indent + 1);
                rVal = types.EnsureOwned(preamble, fnState, rVal, indent + 1);
                CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {rVal.Code};");
            }
        }
        types.PopAndEmitCleanupReleases(preamble, fnState, blockScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");
        return hasResult && outVar is not null
            ? new CExprResult(outVar, outType, outType.ContainsRef)
            : new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitIfExpr(IfExpr ie, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var semType = calls.ResolveIrType(Symbols.GetExprType(ie), scope);
        var outType = expectedType is not null && expectedType is not IrVoidType ? expectedType : semType;
        bool isVoid = outType is IrVoidType;
        var cond = EmitExpr(ie.Condition, preamble, scope, fnState, indent, IrType.Bool);
        string? outVar = isVoid ? null : fnState.NextTemp("ife");
        if (!isVoid)
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(outType)} {outVar} = {types.ZeroExpr(outType)};");

        CEmissionState.AppendLine(preamble, indent, $"if ({cond.Code}) {{");
        int thenDepth = fnState.Cleanups.Count;
        var thenScope = new CEmitterScope(scope, thenDepth);
        StmtEmitter.ApplyConditionNarrowing(ie.Condition, thenScope, positive: true, scope);
        var tv = EmitExpr(ie.ThenBranch, preamble, thenScope, fnState, indent + 1, outType);
        if (!isVoid && outVar is not null)
        {
            tv = types.EmitConvert(preamble, fnState, tv, outType, indent + 1);
            tv = types.EnsureOwned(preamble, fnState, tv, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {tv.Code};");
        }
        types.PopAndEmitCleanupReleases(preamble, fnState, thenDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "} else {");
        int elseDepth = fnState.Cleanups.Count;
        var elseScope = new CEmitterScope(scope, elseDepth);
        StmtEmitter.ApplyConditionNarrowing(ie.Condition, elseScope, positive: false, scope);
        var ev = EmitExpr(ie.ElseBranch, preamble, elseScope, fnState, indent + 1, outType);
        if (!isVoid && outVar is not null)
        {
            ev = types.EmitConvert(preamble, fnState, ev, outType, indent + 1);
            ev = types.EnsureOwned(preamble, fnState, ev, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{outVar} = {ev.Code};");
        }
        types.PopAndEmitCleanupReleases(preamble, fnState, elseDepth, indent + 1);
        CEmissionState.AppendLine(preamble, indent, "}");

        return !isVoid && outVar is not null
            ? new CExprResult(outVar, outType, outType.ContainsRef)
            : new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitArrayLiteral(ArrayLiteralExpr arr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var semType = expectedType is not null && expectedType is not IrVoidType
            ? expectedType
            : calls.ResolveIrType(Symbols.GetExprType(arr), scope);

        if (semType is IrRawArrayType rawArr)
        {
            string arrVar = fnState.NextTemp("arr");
            CEmissionState.AppendLine(preamble, indent, $"{rawArr.MangledName}* {arrVar} = ({rawArr.MangledName}*)shard_alloc(sizeof({rawArr.MangledName}) + (size_t){arr.Elements.Count}u * sizeof({types.CType(rawArr.ElementType)}), &{types.TypeInfoName(rawArr.MangledName)});");
            CEmissionState.AppendLine(preamble, indent, $"{arrVar}->length = INT64_C({arr.Elements.Count});");
            for (int i = 0; i < arr.Elements.Count; i++)
            {
                var el = EmitExpr(arr.Elements[i], preamble, scope, fnState, indent, rawArr.ElementType);
                el = types.EmitConvert(preamble, fnState, el, rawArr.ElementType, indent);
                el = types.EnsureOwned(preamble, fnState, el, indent);
                CEmissionState.AppendLine(preamble, indent, $"{arrVar}->data[{i}] = {el.Code};");
            }
            return new CExprResult(arrVar, rawArr, true);
        }

        // List<T> literal
        IrType elemType = semType is IrInterfaceType { TypeArgs: [var ea] } ? ea : IrType.Int64;
        var listRes = calls.EmitCreateEmptyList(elemType, preamble, scope, fnState, indent);
        if (listRes.Type is IrInterfaceType listIface)
        {
            var listDecl = Ir.FindInterface(listIface.CanonicalKey);
            var addM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "add");
            if (listDecl is not null && addM is not null)
            {
                foreach (var elemExpr in arr.Elements)
                {
                    var el = EmitExpr(elemExpr, preamble, scope, fnState, indent, elemType);
                    el = types.EmitConvert(preamble, fnState, el, elemType, indent);
                    string elTmp = types.HoistToTemp(preamble, fnState, el, indent);
                    CEmissionState.AppendLine(preamble, indent, $"({listRes.Code}).vtable->{addM.MangledSlotName}(({listRes.Code}).data, {elTmp});");
                    if (el.IsOwned) types.EmitReleaseStmt(preamble, elTmp, el.Type, indent);
                }
            }
        }
        return listRes;
    }

    private CExprResult EmitTypedObjectInit(TypedObjectInitExpr init, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var semType = calls.ResolveIrType(Symbols.GetExprType(init), scope);
        if (semType is IrVoidType && expectedType is not null)
            semType = expectedType;

        if (semType is IrDataType dataType)
        {
            var dataDecl = Ir.FindData(dataType.CanonicalKey);
            if (dataDecl is not null)
            {
                // Evaluate field expressions left-to-right BEFORE allocating!
                var evaluated = new Dictionary<string, (string Tmp, IrType Type, bool IsOwned)>(StringComparer.Ordinal);
                foreach (var (fName, fExpr) in init.Fields)
                {
                    var fDecl = dataDecl.Fields.FirstOrDefault(f => f.Name == fName);
                    var val = EmitExpr(fExpr, preamble, scope, fnState, indent, fDecl?.Type);
                    if (fDecl is not null)
                        val = types.EmitConvert(preamble, fnState, val, fDecl.Type, indent);
                    val = types.EnsureOwned(preamble, fnState, val, indent);
                    string tmp = types.HoistToTemp(preamble, fnState, val, indent);
                    if (val.IsOwned && val.Type.ContainsRef)
                        fnState.PushCleanup(tmp, val.Type, isTemp: true);
                    evaluated[fName] = (tmp, val.Type, val.IsOwned);
                }

                string objVar = fnState.NextTemp("data");
                CEmissionState.AppendLine(preamble, indent, $"{dataDecl.MangledName}* {objVar} = SHARD_ALLOC({dataDecl.MangledName}, &{types.TypeInfoName(dataDecl.MangledName)});");
                foreach (var f in dataDecl.Fields)
                {
                    if (evaluated.TryGetValue(f.Name, out var ev))
                    {
                        CEmissionState.AppendLine(preamble, indent, $"{objVar}->{f.MangledName} = {ev.Tmp};");
                        fnState.MarkCleanupMoved(ev.Tmp);
                    }
                    else if (f.Initializer is not null)
                    {
                        var initVal = EmitExpr(f.Initializer, preamble, scope, fnState, indent, f.Type);
                        initVal = types.EmitConvert(preamble, fnState, initVal, f.Type, indent);
                        initVal = types.EnsureOwned(preamble, fnState, initVal, indent);
                        CEmissionState.AppendLine(preamble, indent, $"{objVar}->{f.MangledName} = {initVal.Code};");
                    }
                }
                return new CExprResult(objVar, dataType, true);
            }
        }

        if (semType is IrErrorFamilyType errType)
        {
            var errDecl = Ir.FindError(errType.BaseCanonicalKey);
            string variantName = init.TypeTarget switch
            {
                MemberAccessExpr ma => ma.MemberName,
                StaticAccessExpr sa => sa.MemberName,
                IdentifierExpr id => id.Name,
                QualifiedRefExpr qr => qr.Name,
                _ => ""
            };
            if (Symbols.GetExprType(init) is ShardType.ErrorVariantType ev)
                variantName = ev.VariantName;
            var variant = errDecl?.Variants.FirstOrDefault(v => v.Name == variantName);
            if (errDecl is not null && variant is not null)
            {
                string errVar = fnState.NextTemp("ev");
                CEmissionState.AppendLine(preamble, indent, $"{errType.MangledName} {errVar} = {types.ZeroExpr(errType)};");
                CEmissionState.AppendLine(preamble, indent, $"{errVar}.tag = {variant.Tag};");
                foreach (var (fName, fExpr) in init.Fields)
                {
                    var f = variant.Fields.FirstOrDefault(x => x.Name == fName);
                    if (f is null) continue;
                    var val = EmitExpr(fExpr, preamble, scope, fnState, indent, f.Type);
                    val = types.EmitConvert(preamble, fnState, val, f.Type, indent);
                    val = types.EnsureOwned(preamble, fnState, val, indent);
                    CEmissionState.AppendLine(preamble, indent, $"{errVar}.u.{variant.MangledName}.{f.MangledName} = {val.Code};");
                }
                return new CExprResult(errVar, errType, errType.ContainsRef);
            }
        }

        return new CExprResult(types.ZeroExpr(semType), semType, false);
    }

    private static bool ErrorVarUsageExists(Expr expr) => ErrorVarUsageAnalyzer.UsesErrorVar(expr);
}
