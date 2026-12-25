using System.Text;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Calls;
using Shard.Backend.C.Ir;
using Shard.Backend.C.StdIntrinsics;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

internal sealed class CCallEmitter
{
    private readonly CEmissionState _state;
    private readonly CTypeEmitter _types;
    private readonly CAmbientEmitter _ambients;
    private readonly InvocationEmitter _invocations;
    private readonly BuiltinCallEmitter _builtins;

    public CCallEmitter(CEmissionState state, CTypeEmitter types, CAmbientEmitter ambients)
    {
        _state = state;
        _types = types;
        _ambients = ambients;
        _invocations = new InvocationEmitter(state, types, this);
        _builtins = new BuiltinCallEmitter(state, types, this);
    }

    public CExpressionEmitter ExprEmitter { get; set; } = null!;
    public CImplAndLambdaEmitter ImplEmitter { get; set; } = null!;
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    public Concurrency.CConcurrencyEmitter ConcurrencyEmitter { get; set; } = null!;
    public CBytesEmitter BytesEmitter { get; set; } = null!;

    private IrProgram Ir => _state.Ir;
    private ISymbolTable Symbols => _state.Symbols;

    public CExprResult EmitCall(
        CallExpr call,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType = null)
    {
        if (IsBuiltinPanicCall(call, scope))
            return EmitPanicCall(call, preamble, scope, fnState, indent, expectedType);

        if (TryEmitErrorVariantCall(call, preamble, scope, fnState, indent) is { } errVariantRes)
            return errVariantRes;

        if (call.Callee is ImplRefExpr implRef)
            return EmitImplCtorCall(call, implRef, preamble, scope, fnState, indent);

        if (call.Callee is StaticAccessExpr sa)
            return EmitStaticCall(call, sa, preamble, scope, fnState, indent, expectedType);

        if (call.Callee is GenericRefExpr genRef && TryEmitGenericDirectCall(call, genRef, preamble, scope, fnState, indent) is { } genRes)
            return genRes;

        if (call.Callee is MemberAccessExpr ma)
            return EmitMemberCall(call, ma, preamble, scope, fnState, indent, expectedType);

        if (call.Callee is IdentifierExpr id)
            return EmitIdentifierCall(call, id, preamble, scope, fnState, indent, expectedType);

        if (call.Callee is QualifiedRefExpr qr)
            return EmitQualifiedCall(call, qr, preamble, scope, fnState, indent);

        var calleeRes = ExprEmitter.EmitExpr(call.Callee, preamble, scope, fnState, indent);
        return calleeRes.Type is IrFunctionType ft
            ? _invocations.EmitFunctionValueCall(call, calleeRes, ft, preamble, scope, fnState, indent)
            : new CExprResult("", IrType.Void, false);
    }

    private CExprResult? TryEmitGenericDirectCall(
        CallExpr call,
        GenericRefExpr genRef,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var resolved = Symbols.GetResolvedCallTarget(call);
        if (resolved is null)
            return null;
        var typeArgs = genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ResolveIrType(ShardType.FromTypeRef(a.Type, Symbols), scope)).ToList();
        if (typeArgs.Count == 0)
            typeArgs = ResolveCallTypeArgs(call, resolved, scope).ToList();
        var irFn = Ir.FindFunction(resolved, typeArgs);
        return irFn is not null
            ? _invocations.EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false)
            : null;
    }

    private CExprResult? TryEmitErrorVariantCall(
        CallExpr call,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (Symbols.GetExprType(call) is not ShardType.ErrorVariantType ev)
            return null;

        var errIr = IrTypeConverter.MakeError(ev.ErrorName, Symbols);
        var variant = Ir.FindError(errIr.BaseCanonicalKey)?.Variants.FirstOrDefault(v => v.Name == ev.VariantName);
        if (variant is null)
            return null;

        string errVar = fnState.NextTemp("ev");
        CEmissionState.AppendLine(preamble, indent, $"{errIr.MangledName} {errVar} = {_types.ZeroExpr(errIr)};");
        CEmissionState.AppendLine(preamble, indent, $"{errVar}.tag = {variant.Tag};");
        int count = Math.Min(call.Arguments.Count, variant.Fields.Count);
        for (int i = 0; i < count; i++)
        {
            var f = variant.Fields[i];
            var val = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, f.Type);
            val = _types.EmitConvert(preamble, fnState, val, f.Type, indent);
            val = _types.EnsureOwned(preamble, fnState, val, indent);
            fnState.MarkCleanupMoved(val.Code);
            CEmissionState.AppendLine(preamble, indent, $"{errVar}.u.{variant.MangledName}.{f.MangledName} = {val.Code};");
        }
        return new CExprResult(errVar, errIr, errIr.ContainsRef);
    }

    public bool IsBuiltinPanicCall(CallExpr call, CEmitterScope scope) =>
        call.Callee is IdentifierExpr { Name: "panic" }
        && scope.TryLookupLocal("panic") is null
        && scope.TryLookupLocalFunction("panic") is null
        && Symbols.GetResolvedCallTarget(call) is null;

    public CExprResult EmitPanicCall(
        CallExpr call,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType = null)
    {
        if (call.Arguments.Count > 0)
        {
            var msg = ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.String);
            string msgTmp = _types.HoistToTemp(preamble, fnState, msg, indent);
            if (msg.Type is IrStringType)
            {
                CEmissionState.AppendLine(preamble, indent, $"shard_panic_str({msgTmp});");
            }
            else
            {
                CEmissionState.AppendLine(preamble, indent, "ShardStringBuilder sh_psb;");
                CEmissionState.AppendLine(preamble, indent, "shard_sb_init(&sh_psb);");
                _ambients.EmitAppendInterpValue(preamble, "sh_psb", msgTmp, msg.Type, indent);
                CEmissionState.AppendLine(preamble, indent, "ShardString* sh_pmsg = shard_sb_finish(&sh_psb);");
                CEmissionState.AppendLine(preamble, indent, "shard_panic_str(sh_pmsg);");
                CEmissionState.AppendLine(preamble, indent, "shard_str_release(sh_pmsg);");
            }
            if (msg.IsOwned)
                _types.EmitReleaseStmt(preamble, msgTmp, msg.Type, indent);
        }
        else
        {
            CEmissionState.AppendLine(preamble, indent, "shard_panic_cstr(\"panic\");");
        }

        EmitUnwindReturn(preamble, fnState, indent, unconditional: true);
        if (expectedType is not null and not IrVoidType)
            return new CExprResult(_types.ZeroExpr(expectedType), expectedType, false);
        var callType = ResolveIrType(Symbols.GetExprType(call), scope);
        return callType is not IrVoidType
            ? new CExprResult(_types.ZeroExpr(callType), callType, false)
            : new CExprResult("", IrType.Void, false);
    }

    public void EmitUnwindReturn(StringBuilder preamble, CFunctionState fnState, int indent, bool unconditional = false)
    {
        if (!fnState.UnwindEnabled)
            return;
        if (!unconditional)
            CEmissionState.AppendLine(preamble, indent, "if (shard_panic_is_pending()) {");
        int inner = unconditional ? indent : indent + 1;
        _types.EmitCleanupReleases(preamble, fnState, 0, inner);
        string retStmt = fnState.CurrentReturnType is IrVoidType ? "return;" : $"return {_types.ZeroExpr(fnState.CurrentReturnType)};";
        CEmissionState.AppendLine(preamble, inner, retStmt);
        if (!unconditional)
            CEmissionState.AppendLine(preamble, indent, "}");
    }

    private CExprResult EmitImplCtorCall(
        CallExpr call,
        ImplRefExpr implRef,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string implKey = ResolveImplCtorKey(implRef);
        var implIrType = IrTypeConverter.MakeImpl(implKey, ResolveImplCtorTypeArgs(call, implRef, scope));
        var irImpl = Ir.FindImplByMangled(implIrType.MangledName) ?? Ir.FindImpl(implIrType.CanonicalKey);

        var callArgList = new List<string>();
        var ctorParams = irImpl?.CtorParams ?? [];
        _invocations.EmitHoistedArgs(call, ctorParams, preamble, scope, fnState, indent, callArgList,
            (i, p) => irImpl is not null && irImpl.HasScopedFields && p.Type is IrFunctionType { IsScoped: true });

        if (irImpl is not null)
        {
            foreach (var cap in irImpl.UsesCaps)
                callArgList.Add(ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent));
        }

        string retVar = fnState.NextTemp("impl");
        if (irImpl is not null)
        {
            CEmissionState.AppendLine(preamble, indent, $"{_types.CType(implIrType)} {retVar} = {irImpl.MangledName}_new({string.Join(", ", callArgList)});");
            if (fnState.UnwindEnabled && irImpl.MayPanic)
                EmitUnwindReturn(preamble, fnState, indent);
        }
        else
        {
            CEmissionState.AppendLine(preamble, indent, $"{_types.CType(implIrType)} {retVar} = NULL;");
        }
        return new CExprResult(retVar, implIrType, true);
    }

    private string ResolveImplCtorKey(ImplRefExpr implRef)
    {
        string implName = Symbols.GetResolvedExprSymbol(implRef) ?? implRef.ImplName;
        string ifaceName = Symbols.ResolveTypeRefName(implRef.InterfaceType);
        string implKey = Symbols.Implementations.ContainsKey(implName) || implName.Contains(':')
            ? implName
            : SymbolTable.ImplKey(implName, ifaceName);
        if (Symbols.Implementations.ContainsKey(implKey))
            return implKey;

        return Symbols.Implementations.Keys.FirstOrDefault(k =>
            SymbolTable.TryParseImplKey(k, out var p)
            && ModulePathHelper.ShortName(p.ImplName) == ModulePathHelper.ShortName(implName)
            && ModulePathHelper.ShortName(p.IfaceName) == ModulePathHelper.ShortName(ifaceName))
            ?? implKey;
    }

    private CExprResult EmitStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        string targetKey = ResolveStaticTargetKey(sa, scope);
        string shortTarget = ModulePathHelper.ShortName(targetKey);

        if (TryEmitIntrinsicStaticCall(call, sa, targetKey, shortTarget, preamble, scope, fnState, indent, expectedType) is { } intrinsicRes)
            return intrinsicRes;

        string effectiveLibKey = ResolveEffectiveLibraryKey(targetKey, shortTarget, scope);
        if (TryEmitLibraryStaticCall(call, sa, targetKey, effectiveLibKey, preamble, scope, fnState, indent, expectedType) is { } libRes)
            return libRes;

        if (TryEmitLibraryDelegateStaticCall(call, sa, effectiveLibKey, preamble, scope, fnState, indent, expectedType) is { } delRes)
            return delRes;

        foreach (var arg in call.Arguments)
            _ = ExprEmitter.EmitExpr(arg, preamble, scope, fnState, indent);
        var retT = ResolveIrType(Symbols.GetExprType(call), scope);
        return new CExprResult(_types.ZeroExpr(retT), retT, false);
    }

    private CExprResult? TryEmitIntrinsicStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        string targetKey,
        string shortTarget,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        if (shortTarget == "RawArray" || Symbols.IsRawArrayName(targetKey) || Symbols.IsRawArraysName(targetKey))
            return _builtins.EmitRawArrayStaticCall(call, sa.MemberName, preamble, scope, fnState, indent, expectedType);

        if (AdtEmitter.TryEmitEnumStaticCall(call, sa, preamble, scope, fnState, indent) is { } adtRes)
            return adtRes;

        if (shortTarget == "String" && IsIntrinsicStaticTarget(targetKey, "String"))
            return _builtins.EmitStringStaticCall(call, sa.MemberName, preamble, scope, fnState, indent);

        if (shortTarget == "Math" && IsIntrinsicStaticTarget(targetKey, "Math"))
            return CNumericEmitter.EmitMathStaticCall(call, sa.MemberName, preamble, scope, fnState, this, _types, indent);

        if (BytesEmitter.TryEmitStaticCall(call, sa, targetKey, preamble, scope, fnState, this, ExprEmitter, indent) is { } bytesRes)
            return bytesRes;

        return ConcurrencyEmitter.TryEmitStaticCall(call, sa, targetKey, preamble, scope, fnState, this, ExprEmitter, indent);
    }

    private string ResolveEffectiveLibraryKey(string targetKey, string shortTarget, CEmitterScope scope)
    {
        if (Symbols.Libraries.ContainsKey(targetKey))
            return targetKey;
        if (scope.TryLookupSelectedLibrary(targetKey) is { } selLib)
            return selLib;
        var fallback = Symbols.Libraries.Values.FirstOrDefault(l =>
            l.InterfaceType is not null
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(l.InterfaceType)) == shortTarget);
        return fallback is not null ? Symbols.GetCanonicalKey(fallback) : targetKey;
    }

    private CExprResult? TryEmitLibraryStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        string targetKey,
        string effectiveLibKey,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var fnDecl = Symbols.GetResolvedCallTarget(call)
            ?? (Symbols.Libraries.TryGetValue(effectiveLibKey, out var effLibDecl) ? Symbols.FindLibraryMethod(effLibDecl, sa.MemberName) : null);
        if (fnDecl is null)
            return null;

        var irFn = Ir.FindFunction(fnDecl, ResolveCallTypeArgs(call, fnDecl, scope));
        if (irFn is null)
            return null;

        if (irFn.IsIntrinsic && TryEmitIntrinsicFunction(call, irFn, sa.MemberName, targetKey, preamble, scope, fnState, indent, expectedType) is { } intrRes)
            return intrRes;

        return _invocations.EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
    }

    private CExprResult? TryEmitIntrinsicFunction(
        CallExpr call,
        IrFunctionDecl irFn,
        string memberName,
        string fallbackLibKey,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType) => ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? fallbackLibKey) switch
    {
        "String" => _builtins.EmitStringStaticCall(call, memberName, preamble, scope, fnState, indent),
        "Math" => CNumericEmitter.EmitMathStaticCall(call, memberName, preamble, scope, fnState, this, _types, indent),
        "RawArray" => _builtins.EmitRawArrayStaticCall(call, memberName, preamble, scope, fnState, indent, expectedType),
        "Bytes" or "ByteBuffer" => BytesEmitter.TryEmitStaticCall(
            call,
            (StaticAccessExpr)call.Callee,
            irFn.OwnerLibraryKey ?? fallbackLibKey,
            preamble, scope, fnState, this, ExprEmitter, indent),
        _ => null
    };

    private CExprResult? TryEmitLibraryDelegateStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        string effectiveLibKey,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        if (Ir.FindLibrary(effectiveLibKey) is not { Delegates.Count: > 0 } irLib)
            return null;

        foreach (var del in irLib.Delegates)
        {
            if (del.InterfaceType is not null)
            {
                var delVal = ExprEmitter.EmitExpr(del.TargetExpr, preamble, scope, fnState, indent, del.InterfaceType);
                return EmitInterfaceMethodCall(call, delVal, del.InterfaceType, sa.MemberName, preamble, scope, fnState, indent, expectedType);
            }

            string delLibKey = Symbols.GetResolvedExprSymbol(del.TargetExpr)
                ?? del.TargetExpr switch
                {
                    IdentifierExpr did => did.Name,
                    QualifiedRefExpr dqr => ModulePathHelper.CanonicalName(dqr.Namespace, dqr.Name),
                    ImplRefExpr dir => SymbolTable.ImplKey(dir.ImplName, Symbols.ResolveTypeRefName(dir.InterfaceType)),
                    _ => ""
                };
            if (!string.IsNullOrEmpty(delLibKey)
                && Symbols.Libraries.TryGetValue(delLibKey, out var delLibDecl)
                && Symbols.FindLibraryMethod(delLibDecl, sa.MemberName) is { } delMethod
                && Ir.FindFunction(delMethod, ResolveCallTypeArgs(call, delMethod, scope)) is { } delIrFn)
            {
                return _invocations.EmitIrFunctionCall(call, delIrFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
            }
        }
        return null;
    }

    private CExprResult EmitMemberCall(
        CallExpr call,
        MemberAccessExpr ma,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        if (AdtEmitter.TryEmitUnionVariantCall(call, ma, preamble, scope, fnState, indent) is { } uvRes)
            return uvRes;

        if (TryEmitStaticLikeMemberCall(call, ma, preamble, scope, fnState, indent) is { } capRes)
            return capRes;

        if (AdtEmitter.TryEmitStringCursorMemberCall(call, ma, preamble, scope, fnState, indent) is { } curRes)
            return curRes;

        var targetRes = ExprEmitter.EmitExpr(ma.Target, preamble, scope, fnState, indent);
        string targetTmp = _types.HoistToTemp(preamble, fnState, targetRes, indent);
        if (targetRes.IsOwned && targetRes.Type.ContainsRef)
            fnState.PushCleanup(targetTmp, targetRes.Type, isTemp: true);
        var targetVal = new CExprResult(targetTmp, targetRes.Type, targetRes.IsOwned);
        if (targetVal.Type is IrOptionType { IsBareNullableRef: true } optBare)
            targetVal = new CExprResult(targetTmp, optBare.InnerType, targetVal.IsOwned);

        return DispatchReceiverMemberCall(call, ma.MemberName, targetVal, preamble, scope, fnState, indent, expectedType);
    }

    private CExprResult? TryEmitStaticLikeMemberCall(
        CallExpr call,
        MemberAccessExpr ma,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (ma.Target is IdentifierExpr capId
            && scope.TryLookupLocal(capId.Name) is null
            && ExprEmitter.TryResolveEnclosingImplMember(capId.Name, scope.EnclosingImpl, scope.EnclosingThisCExpr) is null
            && (scope.EnclosingLibrary?.StaticFields.All(f => f.Name != capId.Name) ?? true)
            && !Symbols.Errors.ContainsKey(capId.Name)
            && (capId.Name is "Compiler" or "Display" or "Eq" or "Hash" or "Ord" or "Encode" or "Decode"
                || scope.TryLookupCapability(capId.Name) is { CExpr: not "__REVOKED__" }
                || Symbols.Interfaces.ContainsKey(capId.Name)
                || Symbols.FindBuiltinInterfaceKey(capId.Name) is not null))
        {
            string resolvedCapKey = Symbols.GetResolvedExprSymbol(capId)
                ?? (scope.TryLookupCapability(capId.Name) is { CExpr: not "__REVOKED__" } capE ? capE.InterfaceType.CanonicalKey : null)
                ?? (Symbols.Interfaces.ContainsKey(capId.Name) ? capId.Name : null)
                ?? Symbols.FindBuiltinInterfaceKey(capId.Name)
                ?? capId.Name;
            return EmitCapabilityCall(call, resolvedCapKey, null, ma.MemberName, preamble, scope, fnState, indent);
        }

        if (ma.Target is GenericRefExpr genCap)
        {
            string baseName = Symbols.GetResolvedExprSymbol(genCap) ?? (genCap.Namespace is not null ? ModulePathHelper.CanonicalName(genCap.Namespace, genCap.Name) : genCap.Name);
            var args = genCap.TypeArgs.OfType<TypeRefArg>().Select(a => ResolveIrType(ShardType.FromTypeRef(a.Type, Symbols), scope, defaultFunctionScoped: false)).ToList();
            return EmitCapabilityCall(call, $"{baseName}<{string.Join(", ", args.Select(a => a.CanonicalKey))}>", args, ma.MemberName, preamble, scope, fnState, indent);
        }
        return null;
    }

    private CExprResult DispatchReceiverMemberCall(
        CallExpr call,
        string memberName,
        CExprResult targetVal,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        if (targetVal.Type is IrStringType)
            return _builtins.EmitStringInstanceCall(call, targetVal, memberName, preamble, scope, fnState, indent);

        if (targetVal.Type is IrPrimitiveType && NumericBuiltins.TryResolveConversion(targetVal.Type.CanonicalKey, memberName, out _))
            return CNumericEmitter.EmitNumericConversionCall(targetVal, memberName, preamble, fnState, _types, indent);

        if (targetVal.Type is IrEnumType enIr && memberName == "ordinal" && Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl)
            return new CExprResult($"{enDecl.MangledName}_ordinal({targetVal.Code})", IrType.Int64, false);

        if (targetVal.Type is IrRawArrayType arrType)
            return _builtins.EmitRawArrayInstanceCall(call, targetVal, arrType, memberName, preamble, scope, fnState, indent);

        if (targetVal.Type is IrInterfaceType ifaceType)
        {
            return ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey) == "Compiler"
                ? _invocations.EmitCompilerInterfaceCall(call, targetVal, ifaceType, memberName, preamble, scope, fnState, indent, _ambients)
                : EmitInterfaceMethodCall(call, targetVal, ifaceType, memberName, preamble, scope, fnState, indent, expectedType);
        }

        if (targetVal.Type is IrImplType implType)
            return _invocations.EmitImplInstanceCall(call, targetVal, implType, memberName, preamble, scope, fnState, indent);

        if (targetVal.Type is IrFunctionType ft && memberName == "invoke")
            return _invocations.EmitFunctionValueCall(call, targetVal, ft, preamble, scope, fnState, indent);

        if (targetVal.Type is IrDataType fnDataType
            && Ir.FindData(fnDataType.CanonicalKey)?.Fields.FirstOrDefault(f => f.Name == memberName) is { } fnDataField
            && UnwrapCallableType(fnDataField.Type) is { } effFt)
        {
            return _invocations.EmitFunctionValueCall(call, new CExprResult($"({targetVal.Code})->{fnDataField.MangledName}", effFt, false), effFt, preamble, scope, fnState, indent);
        }

        var retT = ResolveIrType(Symbols.GetExprType(call), scope);
        return new CExprResult(_types.ZeroExpr(retT), retT, false);
    }

    private CExprResult EmitCapabilityCall(
        CallExpr call,
        string capKeyOrName,
        IReadOnlyList<IrType>? explicitTypeArgs,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (ModulePathHelper.ShortName(capKeyOrName) == "Compiler" && methodName == "getTypeName")
        {
            string compKey = Symbols.FindBuiltinInterfaceKey("Compiler") ?? capKeyOrName;
            var activeComp = scope.TryLookupCapability(compKey) ?? scope.TryLookupCapability("Compiler");
            if ((activeComp is null || activeComp.CExpr == _ambients.GetSingletonExprByKey(compKey))
                && ResolveGetTypeNameArg(call, scope) is { } tArg)
            {
                return new CExprResult(_state.InternString(tArg.DisplayName), IrType.String, false);
            }
        }

        string resolvedBase = !capKeyOrName.Contains('<') && Symbols.FindBuiltinInterfaceKey(capKeyOrName) is { } builtin
            ? builtin
            : capKeyOrName;
        var capIfaceType = explicitTypeArgs is { Count: > 0 }
            ? IrTypeConverter.MakeInterface(Symbols.Interfaces.ContainsKey(capKeyOrName.Split('<')[0]) ? capKeyOrName.Split('<')[0] : resolvedBase, explicitTypeArgs)
            : IrTypeConverter.MakeInterface(resolvedBase, []);

        string capTmp = fnState.NextTemp("cap");
        CEmissionState.AppendLine(preamble, indent, $"{_types.CType(capIfaceType)} {capTmp} = {ResolveCapabilityExpr(capIfaceType.CanonicalKey, capIfaceType, scope, preamble, fnState, indent)};");
        var capVal = new CExprResult(capTmp, capIfaceType, false);

        return ModulePathHelper.ShortName(capIfaceType.BaseCanonicalKey) == "Compiler"
            ? _invocations.EmitCompilerInterfaceCall(call, capVal, capIfaceType, methodName, preamble, scope, fnState, indent, _ambients)
            : EmitInterfaceMethodCall(call, capVal, capIfaceType, methodName, preamble, scope, fnState, indent, null);
    }

    public CExprResult EmitInterfaceMethodCall(
        CallExpr? call,
        CExprResult targetVal,
        IrInterfaceType ifaceType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType,
        bool forwardCallerCompilerArgs = false,
        IReadOnlyList<CExprResult>? preEvaluatedArgs = null)
    {
        _ = expectedType;
        return _invocations.EmitInterfaceMethodCall(call, targetVal, ifaceType, methodName, preamble, scope, fnState, indent, forwardCallerCompilerArgs, preEvaluatedArgs);
    }

    private CExprResult EmitIdentifierCall(
        CallExpr call,
        IdentifierExpr id,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        if (scope.TryLookupLocal(id.Name) is { } local && UnwrapCallableType(local.Type) is { } effFt)
        {
            string expr = local.IsByRef ? $"(*{local.CName})" : local.CName;
            return _invocations.EmitFunctionValueCall(call, new CExprResult(expr, effFt, false), effFt, preamble, scope, fnState, indent);
        }

        var resolved = Symbols.GetResolvedCallTarget(call);
        if ((scope.TryLookupLocalFunctionByDecl(resolved) ?? scope.TryLookupLocalFunction(id.Name)) is { } localFn)
            return _invocations.EmitLocalFunctionCall(call, localFn, preamble, scope, fnState, indent);

        if (TryEmitEnclosingImplIdentifierCall(call, id.Name, resolved, preamble, scope, fnState, indent) is { } implRes)
            return implRes;

        if (scope.EnclosingLibrary is { } encLib
            && resolved is not null
            && encLib.Methods.FirstOrDefault(f => ReferenceEquals(f.Decl, resolved)) is { } libFn)
        {
            var irFn = Ir.FindFunction(resolved, ResolveCallTypeArgs(call, resolved, scope)) ?? libFn;
            return _invocations.EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
        }

        return EmitTopLevelIdentifierCall(call, id.Name, resolved, preamble, scope, fnState, indent, expectedType);
    }

    private CExprResult? TryEmitEnclosingImplIdentifierCall(
        CallExpr call,
        string name,
        FunctionDecl? resolved,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (scope.EnclosingImpl is not { } encImpl || scope.EnclosingThisCExpr is null)
            return null;
        var m = (resolved is not null ? encImpl.Methods.FirstOrDefault(x => ReferenceEquals(x.Decl, resolved)) : null)
            ?? encImpl.Methods.FirstOrDefault(x => x.MethodName == name && x.Parameters.Count == call.Arguments.Count);
        if (m is null || !(resolved is null || ReferenceEquals(resolved, m.Decl) || m.MethodName == name))
            return null;
        bool isActualImplMethod = encImpl.Methods.Any(x => ReferenceEquals(x.Decl, resolved))
            || (resolved is null && scope.EnclosingLibrary is null);
        if (!isActualImplMethod)
            return null;

        var thisType = scope.EnclosingThisType ?? IrTypeConverter.MakeImpl(encImpl.ImplKey, encImpl.TypeArgs);
        return _invocations.EmitImplInstanceCall(call, new CExprResult(scope.EnclosingThisCExpr, thisType, false), (IrImplType)thisType, name, preamble, scope, fnState, indent);
    }

    private CExprResult EmitTopLevelIdentifierCall(
        CallExpr call,
        string name,
        FunctionDecl? targetDecl,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        targetDecl ??= Symbols.Functions.GetValueOrDefault(name);
        if (targetDecl is null)
            return new CExprResult("", IrType.Void, false);

        var irFn = Ir.FindFunction(targetDecl, ResolveCallTypeArgs(call, targetDecl, scope));
        if (irFn is not null)
        {
            if (irFn.IsIntrinsic && TryEmitIntrinsicFunction(call, irFn, name, "", preamble, scope, fnState, indent, expectedType) is { } intrRes)
                return intrRes;
            return _invocations.EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
        }

        if (Symbols.Libraries.Any(kv => ModulePathHelper.ShortName(kv.Key) == "String"
            && kv.Value.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, targetDecl))))
        {
            return _builtins.EmitStringStaticCall(call, name, preamble, scope, fnState, indent);
        }
        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitQualifiedCall(
        CallExpr call,
        QualifiedRefExpr qr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        _ = qr;
        var targetDecl = Symbols.GetResolvedCallTarget(call);
        if (targetDecl is not null && Ir.FindFunction(targetDecl, ResolveCallTypeArgs(call, targetDecl, scope)) is { } irFn)
            return _invocations.EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
        return new CExprResult("", IrType.Void, false);
    }

    public CExprResult EmitCreateEmptyList(IrType elemType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent) =>
        _builtins.EmitCreateEmptyList(elemType, preamble, scope, fnState, indent);

    public string? TryResolveCapabilityExpr(string capKey, IrInterfaceType ifaceType, CEmitterScope scope, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string expr = ResolveCapabilityExpr(capKey, ifaceType, scope, preamble, fnState, indent);
        return expr == _types.ZeroExpr(ifaceType) ? null : expr;
    }

    public string ResolveCapabilityExpr(string capKey, IrInterfaceType ifaceType, CEmitterScope scope, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        _ = preamble; _ = fnState; _ = indent;
        if (TryLookupAndUpcast(scope, capKey, ifaceType) is { } direct)
            return direct;
        if (capKey != ifaceType.CanonicalKey && TryLookupAndUpcast(scope, ifaceType.CanonicalKey, ifaceType) is { } subst)
            return subst;
        if (ifaceType.TypeArgs.Count == 0 && TryLookupAndUpcast(scope, ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey), ifaceType) is { } byShort)
            return byShort;

        for (var s = scope; s is not null; s = s.Parent)
        {
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var c = s.Capabilities[i];
                if (c.CExpr != "__REVOKED__" && _types.FindBaseInterfacePath(c.InterfaceType.CanonicalKey, ifaceType.CanonicalKey) is { Count: >= 2 })
                    return UpcastCapability(c, ifaceType);
            }
        }

        if ((Ir.FindAmbient(capKey) ?? (capKey != ifaceType.CanonicalKey ? Ir.FindAmbient(ifaceType.CanonicalKey) : null)) is { } amb)
            return _ambients.GetSingletonExpr(amb);

        return _types.ZeroExpr(ifaceType);
    }

    private string? TryLookupAndUpcast(CEmitterScope scope, string lookupKey, IrInterfaceType targetIface) =>
        scope.TryLookupCapability(lookupKey) is { CExpr: not "__REVOKED__" } entry
            ? UpcastCapability(entry, targetIface)
            : null;

    private string UpcastCapability(CCapEntry entry, IrInterfaceType targetIface)
    {
        if (entry.InterfaceType.CanonicalKey == targetIface.CanonicalKey)
            return entry.CExpr;
        string upVt = _types.GetInterfaceUpcastVTableExpr(entry.InterfaceType, targetIface, $"({entry.CExpr}).vtable");
        return $"(({targetIface.MangledName}){{ ({entry.CExpr}).data, (({entry.CExpr}).vtable != NULL ? {upVt} : NULL) }})";
    }

    private string ResolveStaticTargetKey(StaticAccessExpr sa, CEmitterScope scope)
    {
        if (Symbols.GetResolvedExprSymbol(sa.Target) is { } resolved)
            return resolved;
        if (sa.Target is IdentifierExpr id)
            return scope.TryLookupSelectedLibrary(id.Name) ?? id.Name;
        if (sa.Target is QualifiedRefExpr qr)
            return Symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
        return "";
    }

    private bool IsIntrinsicStaticTarget(string targetKey, string shortName) =>
        Ir.FindLibrary(targetKey)?.IsIntrinsicOnly == true
        || !Symbols.Libraries.ContainsKey(targetKey)
        || (ModulePathHelper.ShortName(targetKey) == shortName
            && (!Symbols.Libraries.TryGetValue(targetKey, out var lib)
                || lib.Members.OfType<MemberMethodDecl>().All(m => m.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } })));

    public IReadOnlyList<IrType> ResolveCallTypeArgs(CallExpr call, FunctionDecl fnDecl, CEmitterScope scope)
    {
        if (fnDecl.TypeParams is null or { Count: 0 })
            return [];
        var rawArgs = Symbols.GetCallTypeArgs(call);
        if (rawArgs is { Count: > 0 } && rawArgs.Count == fnDecl.TypeParams.Count)
            return rawArgs.Select(a => ResolveIrType(a, scope, defaultFunctionScoped: false)).ToList();
        if (call.Callee is MemberAccessExpr { TypeArgs: { Count: > 0 } mArgs } && mArgs.Count == fnDecl.TypeParams.Count)
            return mArgs.OfType<TypeRefArg>().Select(a => ResolveIrType(ShardType.FromTypeRef(a.Type, Symbols), scope, defaultFunctionScoped: false)).ToList();
        if (call.Callee is StaticAccessExpr { TypeArgs: { Count: > 0 } sArgs } && sArgs.Count == fnDecl.TypeParams.Count)
            return sArgs.OfType<TypeRefArg>().Select(a => ResolveIrType(ShardType.FromTypeRef(a.Type, Symbols), scope, defaultFunctionScoped: false)).ToList();
        if (call.Callee is StaticAccessExpr sa && Symbols.GetStaticCallTypeArgs(sa) is { Count: > 0 } sInferred && sInferred.Count == fnDecl.TypeParams.Count)
            return sInferred.Select(a => ResolveIrType(a, scope, defaultFunctionScoped: false)).ToList();
        return [];
    }

    private IReadOnlyList<IrType> ResolveImplCtorTypeArgs(CallExpr call, ImplRefExpr implRef, CEmitterScope scope)
    {
        if (implRef.TypeArgs is { Count: > 0 })
            return implRef.TypeArgs.OfType<TypeRefArg>().Select(t => ResolveIrType(ShardType.FromTypeRef(t.Type, Symbols), scope, defaultFunctionScoped: false)).ToList();
        if (Symbols.GetCallTypeArgs(call) is { Count: > 0 } rawArgs)
            return rawArgs.Select(a => ResolveIrType(a, scope, defaultFunctionScoped: false)).ToList();
        return [];
    }

    internal IrType? ResolveGetTypeNameArg(CallExpr call, CEmitterScope scope)
    {
        if (Symbols.GetCallTypeArgs(call) is [var one])
            return ResolveIrType(one, scope);
        if (call.Callee is MemberAccessExpr ma && ma.TypeArgs is [TypeRefArg tRefArg])
            return ResolveIrType(ShardType.FromTypeRef(tRefArg.Type, Symbols), scope);
        if (call.Callee is MemberAccessExpr ma2 && ma2.Target is GenericRefExpr gen && gen.TypeArgs is [TypeRefArg tRef])
            return ResolveIrType(ShardType.FromTypeRef(tRef.Type, Symbols), scope);
        return null;
    }

    private static IrFunctionType? UnwrapCallableType(IrType type) =>
        type is IrOptionType { IsBareNullableRef: true, InnerType: IrFunctionType optFt } ? optFt : type as IrFunctionType;

    public IrType ResolveIrType(ShardType? shardType, CEmitterScope scope, bool defaultFunctionScoped = true) =>
        shardType is null
            ? IrType.Void
            : IrTypeConverter.FromShardType(shardType, scope.TypeMap, Symbols, defaultFunctionScoped);
}
