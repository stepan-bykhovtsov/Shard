using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Expressions;

/// <summary>
/// Emits identifier, qualified, static, member, and index accesses as well as array literals
/// and typed object/error initializers.
/// </summary>
internal sealed class CAccessAndInitEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CAmbientEmitter ambients,
    CCallEmitter calls,
    CExpressionEmitter exprs)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitIdentifier(
        IdentifierExpr id,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        if (expectedType is IrErrorFamilyType expErr
            && TryMakeErrorVariantLiteral(expErr.BaseCanonicalKey, id.Name) is { } expLit)
        {
            return expLit;
        }

        if (scope.TryLookupLocal(id.Name) is { } local)
            return EmitLocalIdentifier(id, local, scope);

        if (TryResolveEnclosingImplMember(id.Name, scope.EnclosingImpl, scope.EnclosingThisCExpr) is { } encMember)
            return encMember;

        if (scope.EnclosingLibrary is { } encLib
            && encLib.StaticFields.FirstOrDefault(f => f.Name == id.Name) is { } sf)
        {
            return new CExprResult(state.GetStaticFieldCName(encLib, sf), sf.Type, false);
        }

        if (TryEmitCapabilityIdentifier(id, preamble, scope, fnState, indent) is { } capRes)
            return capRes;

        var semType = Symbols.GetExprType(id);
        if (semType is ShardType.ErrorVariantType ev
            && TryMakeErrorVariantLiteral(ev.ErrorName, ev.VariantName) is { } evLit)
        {
            return evLit;
        }

        string? resolvedSym = Symbols.GetResolvedExprSymbol(id);
        if (resolvedSym is not null && Ir.FindAmbient(resolvedSym) is { } amb)
            return new CExprResult(ambients.GetSingletonExpr(amb), amb.InterfaceType, false);

        var fallbackT = calls.ResolveIrType(semType, scope);
        return new CExprResult(types.ZeroExpr(fallbackT), fallbackT, false);
    }

    private CExprResult EmitLocalIdentifier(IdentifierExpr id, CLocalVar local, CEmitterScope scope)
    {
        string cExpr = local.IsByRef ? $"(*{local.CName})" : local.CName;
        var resType = local.Type;
        var narrowedShard = Symbols.GetNarrowedType(id);
        var narrowed = narrowedShard is not null
            ? calls.ResolveIrType(narrowedShard, scope)
            : scope.TryLookupNarrowedType(id.Name);

        if (narrowed is not null && !narrowed.Equals(resType) && resType is IrOptionType)
        {
            string unwrappedExpr = cExpr;
            IrType curType = resType;
            while (curType is IrOptionType opt)
            {
                if (!opt.IsBareNullableRef)
                    unwrappedExpr = types.FormatUnwrapOption(unwrappedExpr, opt);
                curType = opt.InnerType;
                if (curType.CanonicalKey == narrowed.CanonicalKey)
                    return new CExprResult(unwrappedExpr, curType, false);
            }
        }
        return new CExprResult(cExpr, resType, false);
    }

    private CExprResult? TryEmitCapabilityIdentifier(
        IdentifierExpr id,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (scope.TryLookupCapability(id.Name) is { CExpr: not "__REVOKED__" } capEntry)
            return new CExprResult(capEntry.CExpr, capEntry.InterfaceType, false);

        string? resolvedSym = Symbols.GetResolvedExprSymbol(id);
        if (resolvedSym is not null && scope.TryLookupCapability(resolvedSym) is { CExpr: not "__REVOKED__" } capBySym)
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
        return null;
    }

    public CExprResult? TryResolveEnclosingImplMember(string name, IrImplDecl? encImpl, string? selfExpr)
    {
        var curImpl = encImpl;
        var curSelf = selfExpr;
        int guard = 0;
        while (curImpl is not null && curSelf is not null && guard++ < 16)
        {
            if (curImpl.Fields.FirstOrDefault(f => f.Name == name) is { } field)
                return new CExprResult($"({curSelf})->{field.MangledName}", field.Type, false);
            if (curImpl.UsesCaps.FirstOrDefault(c => c.Alias == name || c.CapabilityKey == name) is { } cap)
                return new CExprResult($"({curSelf})->{cap.MangledName}", cap.InterfaceType, false);
            if (curImpl.CapturedVars.FirstOrDefault(c => !c.IsThisCapture && c.SourceName == name) is { } cv)
                return new CExprResult(cv.ByRef ? $"(*({curSelf})->{cv.FieldName})" : $"({curSelf})->{cv.FieldName}", cv.Type, false);

            var thisCap = curImpl.CapturedVars.FirstOrDefault(c => c.IsThisCapture);
            if (thisCap is null)
                break;

            curSelf = $"({curSelf})->{thisCap.FieldName}";
            curImpl = Ir.FindImplByMangled(thisCap.Type.MangledName) ?? Ir.FindImpl(thisCap.Type.CanonicalKey);
        }
        return null;
    }

    public CExprResult EmitQualifiedRef(QualifiedRefExpr qr, CEmitterScope scope)
    {
        string? resolved = Symbols.GetResolvedExprSymbol(qr);
        if (resolved is not null && scope.TryLookupCapability(resolved) is { CExpr: not "__REVOKED__" } cap)
            return new CExprResult(cap.CExpr, cap.InterfaceType, false);
        if (resolved is not null && Ir.FindAmbient(resolved) is { } amb)
            return new CExprResult(ambients.GetSingletonExpr(amb), amb.InterfaceType, false);
        var t = calls.ResolveIrType(Symbols.GetExprType(qr), scope);
        return new CExprResult(types.ZeroExpr(t), t, false);
    }

    public CExprResult EmitStaticAccess(StaticAccessExpr sa, CEmitterScope scope)
    {
        string targetKey = Symbols.GetResolvedExprSymbol(sa.Target) ?? (sa.Target is IdentifierExpr id ? id.Name : "");
        if ((Symbols.Errors.ContainsKey(targetKey) || Ir.FindError(targetKey) is not null)
            && TryMakeErrorVariantLiteral(targetKey, sa.MemberName) is { } errLit)
        {
            return errLit;
        }

        string libKey = Symbols.Libraries.ContainsKey(targetKey) ? targetKey : (scope.TryLookupSelectedLibrary(targetKey) ?? targetKey);
        if (Ir.FindLibrary(libKey) is { } irLib
            && irLib.StaticFields.FirstOrDefault(f => f.Name == sa.MemberName) is { } sf)
        {
            return new CExprResult(state.GetStaticFieldCName(irLib, sf), sf.Type, false);
        }

        var semType = Symbols.GetExprType(sa);
        if (semType is ShardType.ErrorVariantType ev && TryMakeErrorVariantLiteral(ev.ErrorName, ev.VariantName) is { } evLit)
            return evLit;

        var t = calls.ResolveIrType(semType, scope);
        return new CExprResult(types.ZeroExpr(t), t, false);
    }

    public CExprResult EmitMemberAccess(MemberAccessExpr ma, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (exprs.AdtEmitter.TryEmitEnumOrUnionMemberAccess(ma, preamble, scope, fnState, indent) is { } adtMemberRes)
            return adtMemberRes;

        if (Symbols.GetResolvedExprSymbol(ma.Target) is { } targetSym
            && TryMakeErrorVariantLiteral(targetSym, ma.MemberName) is { } errLit)
        {
            return errLit;
        }

        if (TryEmitCapabilityFieldAccess(ma, preamble, scope, fnState, indent) is { } capFieldRes)
            return capFieldRes;

        var targetVal = exprs.EmitExpr(ma.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, targetVal, indent);
        if (targetVal.IsOwned && targetVal.Type.ContainsRef)
            fnState.PushCleanup(targetTmp, targetVal.Type, isTemp: true);

        var effType = targetVal.Type is IrOptionType { IsBareNullableRef: true } optBare ? optBare.InnerType : targetVal.Type;
        return EmitMemberOnValue(ma, targetTmp, effType, preamble, scope, fnState, indent);
    }

    private CExprResult? TryEmitCapabilityFieldAccess(MemberAccessExpr ma, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (ma.Target is not IdentifierExpr modId
            || scope.TryLookupLocal(modId.Name) is not null
            || Symbols.FindBuiltinInterfaceKey(modId.Name) is not { } bKey)
        {
            return null;
        }
        var ifaceIr = IrTypeConverter.MakeInterface(bKey, []);
        string capExpr = calls.ResolveCapabilityExpr(bKey, ifaceIr, scope, preamble, fnState, indent);
        var fSlot = Ir.FindInterface(bKey)?.Fields.FirstOrDefault(f => f.Name == ma.MemberName);
        if (fSlot is null)
            return null;

        string tmp = fnState.NextTemp("fld");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(fSlot.Type)} {tmp} = ({capExpr}).vtable->{fSlot.GetterSlotName}(({capExpr}).data);");
        return new CExprResult(tmp, fSlot.Type, fSlot.Type.ContainsRef);
    }

    private CExprResult EmitMemberOnValue(MemberAccessExpr ma, string targetTmp, IrType effType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (effType is IrEnumType enIr && ma.MemberName == "value" && Ir.FindEnum(enIr.BaseCanonicalKey) is { ValueType: not null } enDecl)
            return enIr.IsStringEnum
                ? new CExprResult($"{enDecl.MangledName}_value({targetTmp})", IrType.String, false)
                : new CExprResult(targetTmp, enDecl.ValueType, false);

        if (effType is IrDataType dataType
            && Ir.FindData(dataType.CanonicalKey)?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { } df)
        {
            return new CExprResult($"({targetTmp})->{df.MangledName}", df.Type, false);
        }

        if (effType is IrImplType implType
            && (Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey))?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { } imf)
        {
            return new CExprResult($"({targetTmp})->{imf.MangledName}", imf.Type, false);
        }

        if (effType is IrInterfaceType ifaceType
            && Ir.FindInterface(ifaceType.CanonicalKey)?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { } fSlot)
        {
            string tmp = fnState.NextTemp("fld");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(fSlot.Type)} {tmp} = ({targetTmp}).vtable->{fSlot.GetterSlotName}(({targetTmp}).data);");
            return new CExprResult(tmp, fSlot.Type, fSlot.Type.ContainsRef);
        }

        if (TryEmitVariantFieldAccess(ma, targetTmp, effType) is { } varRes)
            return varRes;

        if (effType is IrRawArrayType && ma.MemberName == "length")
            return new CExprResult($"({targetTmp})->length", IrType.Int64, false);

        var semT = calls.ResolveIrType(Symbols.GetExprType(ma), scope);
        return new CExprResult(types.ZeroExpr(semT), semT, false);
    }

    private CExprResult? TryEmitVariantFieldAccess(MemberAccessExpr ma, string targetTmp, IrType effType)
    {
        var narrowedTarget = Symbols.GetExprType(ma.Target);
        if (effType is IrUnionType uType && Ir.FindUnion(uType.CanonicalKey) is { } uDecl)
        {
            var variant = narrowedTarget is ShardType.UnionVariantType uv
                ? uDecl.Variants.FirstOrDefault(v => v.Name == uv.VariantName)
                : uDecl.Variants.FirstOrDefault(v => v.Fields.Any(f => f.Name == ma.MemberName));
            if (variant?.Fields.FirstOrDefault(x => x.Name == ma.MemberName) is { } f)
            {
                string acc = uType.IsHeap ? $"({targetTmp})->u.{variant.MangledName}" : $"({targetTmp}).u.{variant.MangledName}";
                return new CExprResult($"{acc}.{f.MangledName}", f.Type, false);
            }
        }
        if (effType is IrErrorFamilyType errType && Ir.FindError(errType.BaseCanonicalKey) is { } eDecl)
        {
            var variant = narrowedTarget is ShardType.ErrorVariantType ev
                ? eDecl.Variants.FirstOrDefault(v => v.Name == ev.VariantName)
                : eDecl.Variants.FirstOrDefault(v => v.Fields.Any(f => f.Name == ma.MemberName));
            if (variant?.Fields.FirstOrDefault(x => x.Name == ma.MemberName) is { } f)
                return new CExprResult($"({targetTmp}).u.{variant.MangledName}.{f.MangledName}", f.Type, false);
        }
        return null;
    }

    public (string TargetTmp, IrType TargetType, string IdxTmp, IrType IdxType, bool IdxIsOwned) HoistIndexOperands(
        IndexExpr idx,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var target = exprs.EmitExpr(idx.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef) fnState.PushCleanup(targetTmp, target.Type, isTemp: true);
        var index = exprs.EmitExpr(idx.Index, preamble, scope, fnState, indent);
        string idxTmp = types.HoistToTemp(preamble, fnState, index, indent);
        if (index.IsOwned && index.Type.ContainsRef) fnState.PushCleanup(idxTmp, index.Type, isTemp: true);
        return (targetTmp, target.Type, idxTmp, index.Type, index.IsOwned);
    }

    public (string RecvExpr, IrInterfaceType IfaceType)? ResolveIndexedInterface(
        string targetTmp,
        IrType targetType,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        if (targetType is IrInterfaceType direct)
            return (targetTmp, direct);
        if (targetType is IrImplType idxImplT
            && (Ir.FindImplByMangled(idxImplT.MangledName) ?? Ir.FindImpl(idxImplT.CanonicalKey)) is { } idxImpl)
        {
            var iface = idxImpl.InterfaceType;
            string vtExpr = types.GetImplVTableCastExpr(idxImplT, iface);
            string fat = fnState.NextTemp("fat");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(iface)} {fat} = ({types.CType(iface)}){{ (void*){targetTmp}, {vtExpr} }};");
            return (fat, iface);
        }
        return null;
    }

    public CExprResult EmitIndexExpr(IndexExpr idx, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var (targetTmp, targetType, idxTmp, idxType, idxIsOwned) = HoistIndexOperands(idx, preamble, scope, fnState, indent);

        if (targetType is IrRawArrayType arrType)
        {
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idxTmp}, ({targetTmp})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
            string elTmp = fnState.NextTemp("ae");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {elTmp} = ({targetTmp})->data[{idxTmp}];");
            return new CExprResult(elTmp, arrType.ElementType, false);
        }
        if (targetType is IrStringType)
        {
            string chTmp = fnState.NextTemp("ch");
            CEmissionState.AppendLine(preamble, indent, $"uint32_t {chTmp} = shard_str_char_at({targetTmp}, {idxTmp});");
            if (fnState.UnwindEnabled) calls.EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult(chTmp, IrType.Char, false);
        }
        if (ResolveIndexedInterface(targetTmp, targetType, preamble, fnState, indent) is { } idxIf)
        {
            return calls.EmitInterfaceMethodCall(null, new CExprResult(idxIf.RecvExpr, idxIf.IfaceType, false), idxIf.IfaceType, "get",
                preamble, scope, fnState, indent, null, preEvaluatedArgs: [new CExprResult(idxTmp, idxType, idxIsOwned)]);
        }

        var retT = calls.ResolveIrType(Symbols.GetExprType(idx), scope);
        return new CExprResult(types.ZeroExpr(retT), retT, false);
    }

    public CExprResult EmitArrayLiteral(ArrayLiteralExpr arr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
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
                var el = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, exprs.EmitExpr(arr.Elements[i], preamble, scope, fnState, indent, rawArr.ElementType), rawArr.ElementType, indent), indent);
                CEmissionState.AppendLine(preamble, indent, $"{arrVar}->data[{i}] = {el.Code};");
            }
            return new CExprResult(arrVar, rawArr, true);
        }

        IrType elemType = semType is IrInterfaceType { TypeArgs: [var ea] } ? ea : IrType.Int64;
        var listRes = calls.EmitCreateEmptyList(elemType, preamble, scope, fnState, indent);
        if (listRes.Type is IrInterfaceType listIface
            && Ir.FindInterface(listIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "add") is { } addM)
        {
            foreach (var elemExpr in arr.Elements)
            {
                var el = types.EmitConvert(preamble, fnState, exprs.EmitExpr(elemExpr, preamble, scope, fnState, indent, elemType), elemType, indent);
                string elTmp = types.HoistToTemp(preamble, fnState, el, indent);
                CEmissionState.AppendLine(preamble, indent, $"({listRes.Code}).vtable->{addM.MangledSlotName}(({listRes.Code}).data, {elTmp});");
                if (el.IsOwned) types.EmitReleaseStmt(preamble, elTmp, el.Type, indent);
            }
        }
        return listRes;
    }

    public CExprResult EmitTypedObjectInit(TypedObjectInitExpr init, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType)
    {
        var semType = calls.ResolveIrType(Symbols.GetExprType(init), scope);
        if (semType is IrVoidType && expectedType is not null)
            semType = expectedType;

        if (semType is IrDataType dataType && Ir.FindData(dataType.CanonicalKey) is { } dataDecl)
            return EmitDataInit(init, dataType, dataDecl, preamble, scope, fnState, indent);
        if (semType is IrErrorFamilyType errType && TryEmitErrorInit(init, errType, preamble, scope, fnState, indent) is { } errRes)
            return errRes;

        return new CExprResult(types.ZeroExpr(semType), semType, false);
    }

    private CExprResult EmitDataInit(TypedObjectInitExpr init, IrDataType dataType, IrDataDecl dataDecl, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var evaluated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (fName, fExpr) in init.Fields)
        {
            var fDecl = dataDecl.Fields.FirstOrDefault(f => f.Name == fName);
            var val = exprs.EmitExpr(fExpr, preamble, scope, fnState, indent, fDecl?.Type);
            if (fDecl is not null) val = types.EmitConvert(preamble, fnState, val, fDecl.Type, indent);
            val = types.EnsureOwned(preamble, fnState, val, indent);
            string tmp = types.HoistToTemp(preamble, fnState, val, indent);
            if (val.IsOwned && val.Type.ContainsRef) fnState.PushCleanup(tmp, val.Type, isTemp: true);
            evaluated[fName] = tmp;
        }

        string objVar = fnState.NextTemp("data");
        CEmissionState.AppendLine(preamble, indent, $"{dataDecl.MangledName}* {objVar} = SHARD_ALLOC({dataDecl.MangledName}, &{types.TypeInfoName(dataDecl.MangledName)});");
        foreach (var f in dataDecl.Fields)
        {
            if (evaluated.TryGetValue(f.Name, out var tmp))
            {
                CEmissionState.AppendLine(preamble, indent, $"{objVar}->{f.MangledName} = {tmp};");
                fnState.MarkCleanupMoved(tmp);
            }
            else if (f.Initializer is not null)
            {
                var initVal = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, exprs.EmitExpr(f.Initializer, preamble, scope, fnState, indent, f.Type), f.Type, indent), indent);
                CEmissionState.AppendLine(preamble, indent, $"{objVar}->{f.MangledName} = {initVal.Code};");
            }
        }
        return new CExprResult(objVar, dataType, true);
    }

    private CExprResult? TryEmitErrorInit(TypedObjectInitExpr init, IrErrorFamilyType errType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var errDecl = Ir.FindError(errType.BaseCanonicalKey);
        string variantName = Symbols.GetExprType(init) is ShardType.ErrorVariantType ev ? ev.VariantName : ExtractTargetName(init.TypeTarget);
        var variant = errDecl?.Variants.FirstOrDefault(v => v.Name == variantName);
        if (errDecl is null || variant is null)
            return null;

        string errVar = fnState.NextTemp("ev");
        CEmissionState.AppendLine(preamble, indent, $"{errType.MangledName} {errVar} = {types.ZeroExpr(errType)};");
        CEmissionState.AppendLine(preamble, indent, $"{errVar}.tag = {variant.Tag};");
        foreach (var (fName, fExpr) in init.Fields)
        {
            var f = variant.Fields.FirstOrDefault(x => x.Name == fName);
            if (f is null) continue;
            var val = types.EnsureOwned(preamble, fnState, types.EmitConvert(preamble, fnState, exprs.EmitExpr(fExpr, preamble, scope, fnState, indent, f.Type), f.Type, indent), indent);
            CEmissionState.AppendLine(preamble, indent, $"{errVar}.u.{variant.MangledName}.{f.MangledName} = {val.Code};");
        }
        return new CExprResult(errVar, errType, errType.ContainsRef);
    }

    private CExprResult? TryMakeErrorVariantLiteral(string errorKey, string variantName)
    {
        var errDecl = Ir.FindError(errorKey);
        var variant = errDecl?.Variants.FirstOrDefault(v => v.Name == variantName);
        if (errDecl is null || variant is null)
            return null;
        var errIr = IrTypeConverter.MakeError(errDecl.CanonicalKey, Symbols);
        return new CExprResult($"(({errIr.MangledName}){{ .tag = {variant.Tag} }})", errIr, false);
    }

    public static string ExtractTargetName(Expr target) => target switch
    {
        MemberAccessExpr ma => ma.MemberName,
        StaticAccessExpr sa => sa.MemberName,
        IdentifierExpr id => id.Name,
        QualifiedRefExpr qr => qr.Name,
        _ => ""
    };
}
