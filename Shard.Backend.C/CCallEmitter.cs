using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.C.Adt;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

internal sealed class CCallEmitter(CEmissionState state, CTypeEmitter types, CAmbientEmitter ambients)
{
    public CExpressionEmitter ExprEmitter { get; set; } = null!;
    public CImplAndLambdaEmitter ImplEmitter { get; set; } = null!;
    public CAdtEmitter AdtEmitter { get; set; } = null!;
    public Concurrency.CConcurrencyEmitter ConcurrencyEmitter { get; set; } = null!;

    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitCall(
        CallExpr call,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType = null)
    {
        // 1. Built-in panic(...)
        if (IsBuiltinPanicCall(call, scope))
            return EmitPanicCall(call, preamble, scope, fnState, indent, expectedType);

        // 1b. Error variant constructor call: Variant(args...) / Err.Variant(args...) / Err::Variant(args...)
        if (TryEmitErrorVariantCall(call, preamble, scope, fnState, indent) is { } errVariantRes)
            return errVariantRes;

        // 2. Named Impl constructor call: Impl<T>:Iface<T>(args...)
        if (call.Callee is ImplRefExpr implRef)
            return EmitImplCtorCall(call, implRef, preamble, scope, fnState, indent);

        // 3. Static call: Lib::method(...) or SelectedInterface::method(...) or Type::method(...)
        if (call.Callee is StaticAccessExpr sa)
            return EmitStaticCall(call, sa, preamble, scope, fnState, indent, expectedType);

        if (call.Callee is GenericRefExpr genRef)
        {
            var resolved = Symbols.GetResolvedCallTarget(call);
            if (resolved is not null)
            {
                var typeArgs = genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ResolveIrType(ShardType.FromTypeRef(a.Type, Symbols), scope)).ToList();
                if (typeArgs.Count == 0)
                    typeArgs = ResolveCallTypeArgs(call, resolved, scope).ToList();
                var irFn = Ir.FindFunction(resolved, typeArgs);
                if (irFn is not null)
                    return EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
            }
        }

        // 4. Member call: target.method(...)
        if (call.Callee is MemberAccessExpr ma)
            return EmitMemberCall(call, ma, preamble, scope, fnState, indent, expectedType);

        // 5. Direct identifier call: fn(...) / localFn(...) / lambdaVar(...)
        if (call.Callee is IdentifierExpr id)
            return EmitIdentifierCall(call, id, preamble, scope, fnState, indent, expectedType);

        // 6. Qualified function call: mod/fn(...)
        if (call.Callee is QualifiedRefExpr qr)
            return EmitQualifiedCall(call, qr, preamble, scope, fnState, indent, expectedType);

        // 7. Indirect callable expression: getFn()(args...)
        var calleeRes = ExprEmitter.EmitExpr(call.Callee, preamble, scope, fnState, indent);
        if (calleeRes.Type is IrFunctionType ft)
            return EmitFunctionValueCall(call, calleeRes, ft, preamble, scope, fnState, indent, expectedType);

        return new CExprResult("", IrType.Void, false);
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
        var errDecl = Ir.FindError(errIr.BaseCanonicalKey);
        var variant = errDecl?.Variants.FirstOrDefault(v => v.Name == ev.VariantName);
        if (errDecl is null || variant is null)
            return null;

        string errVar = fnState.NextTemp("ev");
        CEmissionState.AppendLine(preamble, indent, $"{errIr.MangledName} {errVar} = {types.ZeroExpr(errIr)};");
        CEmissionState.AppendLine(preamble, indent, $"{errVar}.tag = {variant.Tag};");
        int count = Math.Min(call.Arguments.Count, variant.Fields.Count);
        for (int i = 0; i < count; i++)
        {
            var f = variant.Fields[i];
            var val = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, f.Type);
            val = types.EmitConvert(preamble, fnState, val, f.Type, indent);
            val = types.EnsureOwned(preamble, fnState, val, indent);
            fnState.MarkCleanupMoved(val.Code);
            CEmissionState.AppendLine(preamble, indent, $"{errVar}.u.{variant.MangledName}.{f.MangledName} = {val.Code};");
        }
        return new CExprResult(errVar, errIr, errIr.ContainsRef);
    }

    public bool IsBuiltinPanicCall(CallExpr call, CEmitterScope scope) =>
        call.Callee is IdentifierExpr { Name: "panic" } id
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
            string msgTmp = types.HoistToTemp(preamble, fnState, msg, indent);
            if (msg.Type is IrStringType)
            {
                CEmissionState.AppendLine(preamble, indent, $"shard_panic_str({msgTmp});");
                if (msg.IsOwned)
                    types.EmitReleaseStmt(preamble, msgTmp, IrType.String, indent);
            }
            else
            {
                CEmissionState.AppendLine(preamble, indent, "ShardStringBuilder sh_psb;");
                CEmissionState.AppendLine(preamble, indent, "shard_sb_init(&sh_psb);");
                ambients.EmitAppendInterpValue(preamble, "sh_psb", msgTmp, msg.Type, indent);
                CEmissionState.AppendLine(preamble, indent, "ShardString* sh_pmsg = shard_sb_finish(&sh_psb);");
                CEmissionState.AppendLine(preamble, indent, "shard_panic_str(sh_pmsg);");
                CEmissionState.AppendLine(preamble, indent, "shard_str_release(sh_pmsg);");
                if (msg.IsOwned)
                    types.EmitReleaseStmt(preamble, msgTmp, msg.Type, indent);
            }
        }
        else
        {
            CEmissionState.AppendLine(preamble, indent, "shard_panic_cstr(\"panic\");");
        }

        EmitUnwindReturn(preamble, fnState, indent, unconditional: true);
        if (expectedType is not null && expectedType is not IrVoidType)
            return new CExprResult(types.ZeroExpr(expectedType), expectedType, false);
        var callType = ResolveIrType(Symbols.GetExprType(call), scope);
        if (callType is not IrVoidType)
            return new CExprResult(types.ZeroExpr(callType), callType, false);
        return new CExprResult("", IrType.Void, false);
    }

    public void EmitUnwindReturn(StringBuilder preamble, CFunctionState fnState, int indent, bool unconditional = false)
    {
        if (!fnState.UnwindEnabled)
            return;
        if (!unconditional)
            CEmissionState.AppendLine(preamble, indent, "if (shard_panic_is_pending()) {");
        int inner = unconditional ? indent : indent + 1;
        types.EmitCleanupReleases(preamble, fnState, 0, inner);
        if (fnState.CurrentReturnType is IrVoidType)
            CEmissionState.AppendLine(preamble, inner, "return;");
        else
            CEmissionState.AppendLine(preamble, inner, $"return {types.ZeroExpr(fnState.CurrentReturnType)};");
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
        string implName = Symbols.GetResolvedExprSymbol(implRef) ?? implRef.ImplName;
        string ifaceName = Symbols.ResolveTypeRefName(implRef.InterfaceType);
        string implKey;
        if (Symbols.Implementations.ContainsKey(implName))
        {
            implKey = implName;
        }
        else if (implName.Contains(':'))
        {
            implKey = implName;
        }
        else
        {
            implKey = SymbolTable.ImplKey(implName, ifaceName);
        }
        if (!Symbols.Implementations.ContainsKey(implKey))
        {
            string? found = Symbols.Implementations.Keys.FirstOrDefault(k =>
                SymbolTable.TryParseImplKey(k, out var p)
                && ModulePathHelper.ShortName(p.ImplName) == ModulePathHelper.ShortName(implName)
                && ModulePathHelper.ShortName(p.IfaceName) == ModulePathHelper.ShortName(ifaceName));
            if (found is not null)
                implKey = found;
        }

        var implTypeArgs = ResolveImplCtorTypeArgs(call, implRef, implKey, scope);
        var implIrType = IrTypeConverter.MakeImpl(implKey, implTypeArgs);
        var irImpl = Ir.FindImplByMangled(implIrType.MangledName) ?? Ir.FindImpl(implIrType.CanonicalKey);

        var hoistedArgs = new List<(string Expr, IrType Type, bool IsOwned)>();
        var argTypes = irImpl is not null
            ? irImpl.CtorParams.Select(p => p.Type).ToList()
            : [];

        // Left-to-right hoisting of ctor arguments
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            IrType? targetT = i < argTypes.Count ? argTypes[i] : null;
            // Special handling for ActionExpectation scoped lambda arg!
            bool isActionArg = irImpl is not null && irImpl.HasScopedFields && i < irImpl.CtorParams.Count && irImpl.CtorParams[i].Type is IrFunctionType { IsScoped: true };
            var argVal = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, targetT, allowScopedLambda: isActionArg);
            if (targetT is not null)
                argVal = types.EmitConvert(preamble, fnState, argVal, targetT, indent);
            string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
            if (argVal.IsOwned && argVal.Type.ContainsRef)
                fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
            hoistedArgs.Add((tmp, argVal.Type, argVal.IsOwned));
        }

        var callArgList = hoistedArgs.Select(a => a.Expr).ToList();
        if (irImpl is not null)
        {
            foreach (var cap in irImpl.UsesCaps)
            {
                string capExpr = ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent);
                callArgList.Add(capExpr);
            }
        }

        string retVar = fnState.NextTemp("impl");
        if (irImpl is not null)
        {
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(implIrType)} {retVar} = {irImpl.MangledName}_new({string.Join(", ", callArgList)});");
            if (fnState.UnwindEnabled && irImpl.MayPanic)
                EmitUnwindReturn(preamble, fnState, indent);
        }
        else
        {
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(implIrType)} {retVar} = NULL;");
        }

        return new CExprResult(retVar, implIrType, true);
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

        // RawArray::alloc / filled / copy
        if (shortTarget == "RawArray" || Symbols.IsRawArrayName(targetKey) || Symbols.IsRawArraysName(targetKey))
            return EmitRawArrayStaticCall(call, sa.MemberName, preamble, scope, fnState, indent, expectedType);

        // Enum::* static methods
        if (AdtEmitter.TryEmitEnumStaticCall(call, sa, preamble, scope, fnState, indent) is { } adtRes)
            return adtRes;

        // String::*
        if (shortTarget == "String" && (Ir.FindLibrary(targetKey)?.IsIntrinsicOnly == true || !Symbols.Libraries.ContainsKey(targetKey) || IsStringIntrinsicLib(targetKey)))
            return EmitStringStaticCall(call, sa.MemberName, preamble, scope, fnState, indent);

        // Math::*
        if (shortTarget == "Math" && (Ir.FindLibrary(targetKey)?.IsIntrinsicOnly == true || !Symbols.Libraries.ContainsKey(targetKey) || IsMathIntrinsicLib(targetKey)))
            return CNumericEmitter.EmitMathStaticCall(call, sa.MemberName, preamble, scope, fnState, this, types, indent);

        // Concurrency static intrinsics (Channel::*, Shared::*, Cancellation::*)
        if (ConcurrencyEmitter.TryEmitStaticCall(call, sa, targetKey, preamble, scope, fnState, this, ExprEmitter, indent) is { } concRes)
            return concRes;

        // Check selected library if target is a library interface
        string effectiveLibKey = targetKey;
        if (!Symbols.Libraries.ContainsKey(effectiveLibKey))
        {
            if (scope.TryLookupSelectedLibrary(targetKey) is { } selLib)
                effectiveLibKey = selLib;
            else if (Symbols.Libraries.Values.FirstOrDefault(l =>
                l.InterfaceType is not null
                && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(l.InterfaceType)) == shortTarget) is { } fallbackLib)
                effectiveLibKey = Symbols.GetCanonicalKey(fallbackLib);
        }

        var fnDecl = Symbols.GetResolvedCallTarget(call)
            ?? (Symbols.Libraries.TryGetValue(effectiveLibKey, out var effLibDecl) ? Symbols.FindLibraryMethod(effLibDecl, sa.MemberName) : null);
        if (fnDecl is not null)
        {
            var typeArgs = ResolveCallTypeArgs(call, fnDecl, scope);
            var irFn = Ir.FindFunction(fnDecl, typeArgs);
            if (irFn is not null)
            {
                if (irFn.IsIntrinsic)
                {
                    if (ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? targetKey) == "String")
                        return EmitStringStaticCall(call, sa.MemberName, preamble, scope, fnState, indent);
                    if (ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? targetKey) == "Math")
                        return CNumericEmitter.EmitMathStaticCall(call, sa.MemberName, preamble, scope, fnState, this, types, indent);
                    if (ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? targetKey) == "RawArray")
                        return EmitRawArrayStaticCall(call, sa.MemberName, preamble, scope, fnState, indent, expectedType);
                }
                return EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
            }
        }

        // Check library delegate fallback (interface delegate OR `by BaseLib` library delegate)
        if (Ir.FindLibrary(effectiveLibKey) is { } irLib && irLib.Delegates.Count > 0)
        {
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
                if (!string.IsNullOrEmpty(delLibKey) && Symbols.Libraries.TryGetValue(delLibKey, out var delLibDecl))
                {
                    var delMethod = Symbols.FindLibraryMethod(delLibDecl, sa.MemberName);
                    if (delMethod is not null)
                    {
                        var delTypeArgs = ResolveCallTypeArgs(call, delMethod, scope);
                        var delIrFn = Ir.FindFunction(delMethod, delTypeArgs);
                        if (delIrFn is not null)
                            return EmitIrFunctionCall(call, delIrFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
                    }
                }
            }
        }

        // Fallback: evaluate args for side effects and return zero
        foreach (var arg in call.Arguments)
            _ = ExprEmitter.EmitExpr(arg, preamble, scope, fnState, indent);
        var retT = ResolveIrType(Symbols.GetExprType(call), scope);
        return new CExprResult(types.ZeroExpr(retT), retT, false);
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
        // Union.Variant(...) constructor call (dot syntax, including generic `Tree<int>.Leaf(10)`)
        if (AdtEmitter.TryEmitUnionVariantCall(call, ma, preamble, scope, fnState, indent) is { } uvRes)
            return uvRes;

        // Check if target is actually a library/type name referenced via dot (e.g. Compiler.getTypeName<T>() or Display<T>.display(x) or TestRunner.assert(...))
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
            string capKey = $"{baseName}<{string.Join(", ", args.Select(a => a.CanonicalKey))}>";
            return EmitCapabilityCall(call, capKey, args, ma.MemberName, preamble, scope, fnState, indent);
        }

        // StringCursor.* mutating/read instance calls (MUST NOT hoist cursor by value!)
        if (AdtEmitter.TryEmitStringCursorMemberCall(call, ma, preamble, scope, fnState, indent) is { } curRes)
            return curRes;

        // Normal receiver expression
        var targetRes = ExprEmitter.EmitExpr(ma.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, targetRes, indent);
        if (targetRes.IsOwned && targetRes.Type.ContainsRef)
            fnState.PushCleanup(targetTmp, targetRes.Type, isTemp: true);
        var targetVal = new CExprResult(targetTmp, targetRes.Type, targetRes.IsOwned);

        // Unwrap bare nullable ref / check non-null if narrowed?
        if (targetVal.Type is IrOptionType { IsBareNullableRef: true } optBare)
            targetVal = new CExprResult(targetTmp, optBare.InnerType, targetVal.IsOwned);

        // 1. string.* intrinsic instance calls
        if (targetVal.Type is IrStringType)
            return EmitStringInstanceCall(call, targetVal, ma.MemberName, preamble, scope, fnState, indent);

        // 1b. numeric.* intrinsic conversion calls (toInt*, toUInt*, toByte, toDouble, *Wrapping)
        if (targetVal.Type is IrPrimitiveType && NumericBuiltins.TryResolveConversion(targetVal.Type.CanonicalKey, ma.MemberName, out _))
            return CNumericEmitter.EmitNumericConversionCall(targetVal, ma.MemberName, preamble, fnState, types, indent);

        // 1c. enum.ordinal()
        if (targetVal.Type is IrEnumType enIr && ma.MemberName == "ordinal" && Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl)
            return new CExprResult($"{enDecl.MangledName}_ordinal({targetVal.Code})", IrType.Int64, false);

        // 2. RawArray.* intrinsic instance calls
        if (targetVal.Type is IrRawArrayType arrType)
            return EmitRawArrayInstanceCall(call, targetVal, arrType, ma.MemberName, preamble, scope, fnState, indent);

        // 3. TestRunner special calls? (Dispatched through interface slot OR direct runtime!)
        if (targetVal.Type is IrInterfaceType ifaceType)
        {
            if (ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey) == "Compiler")
                return EmitCompilerInterfaceCall(call, targetVal, ifaceType, ma.MemberName, preamble, scope, fnState, indent);
            return EmitInterfaceMethodCall(call, targetVal, ifaceType, ma.MemberName, preamble, scope, fnState, indent, expectedType);
        }

        // 4. Concrete Impl* instance call
        if (targetVal.Type is IrImplType implType)
            return EmitImplInstanceCall(call, targetVal, implType, ma.MemberName, preamble, scope, fnState, indent, expectedType);

        // 5. Function value held in a field or member (e.g. `fmt.format(9)` or `fn.invoke(...)`)
        if (targetVal.Type is IrFunctionType ft && ma.MemberName == "invoke")
            return EmitFunctionValueCall(call, targetVal, ft, preamble, scope, fnState, indent, expectedType);
        if (targetVal.Type is IrDataType fnDataType
            && Ir.FindData(fnDataType.CanonicalKey)?.Fields.FirstOrDefault(f => f.Name == ma.MemberName) is { } fnDataField)
        {
            var effFt = fnDataField.Type is IrOptionType { IsBareNullableRef: true, InnerType: IrFunctionType optFt } ? optFt : fnDataField.Type as IrFunctionType;
            if (effFt is not null)
                return EmitFunctionValueCall(call, new CExprResult($"({targetTmp})->{fnDataField.MangledName}", effFt, false), effFt, preamble, scope, fnState, indent, expectedType);
        }

        var retT = ResolveIrType(Symbols.GetExprType(call), scope);
        return new CExprResult(types.ZeroExpr(retT), retT, false);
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
        // Fast path: Compiler.getTypeName<T>() when Compiler is NOT overridden by `use Compiler { ... }`
        if (ModulePathHelper.ShortName(capKeyOrName) == "Compiler" && methodName == "getTypeName")
        {
            string compKey = Symbols.FindBuiltinInterfaceKey("Compiler") ?? capKeyOrName;
            var activeComp = scope.TryLookupCapability(compKey) ?? scope.TryLookupCapability("Compiler");
            if (activeComp is null || activeComp.CExpr == ambients.GetSingletonExprByKey(compKey))
            {
                var tArg = ResolveGetTypeNameArg(call, scope);
                if (tArg is not null)
                    return new CExprResult(state.InternString(tArg.DisplayName), IrType.String, false);
            }
        }

        string resolvedBase = capKeyOrName;
        if (!capKeyOrName.Contains('<') && Symbols.FindBuiltinInterfaceKey(capKeyOrName) is { } builtin)
            resolvedBase = builtin;
        var capIfaceType = explicitTypeArgs is { Count: > 0 }
            ? IrTypeConverter.MakeInterface(Symbols.Interfaces.ContainsKey(capKeyOrName.Split('<')[0]) ? capKeyOrName.Split('<')[0] : resolvedBase, explicitTypeArgs)
            : IrTypeConverter.MakeInterface(resolvedBase, []);

        string capExpr = ResolveCapabilityExpr(capIfaceType.CanonicalKey, capIfaceType, scope, preamble, fnState, indent);
        string capTmp = fnState.NextTemp("cap");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(capIfaceType)} {capTmp} = {capExpr};");
        var capVal = new CExprResult(capTmp, capIfaceType, false);

        if (ModulePathHelper.ShortName(capIfaceType.BaseCanonicalKey) == "Compiler")
            return EmitCompilerInterfaceCall(call, capVal, capIfaceType, methodName, preamble, scope, fnState, indent);

        return EmitInterfaceMethodCall(call, capVal, capIfaceType, methodName, preamble, scope, fnState, indent, null);
    }

    private CExprResult EmitCompilerInterfaceCall(
        CallExpr call,
        CExprResult targetVal,
        IrInterfaceType ifaceType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (methodName == "getTypeName")
        {
            string compKey = ifaceType.CanonicalKey;
            if (targetVal.Code == ambients.GetSingletonExprByKey(compKey))
            {
                var tArg = ResolveGetTypeNameArg(call, scope);
                if (tArg is not null)
                    return new CExprResult(state.InternString(tArg.DisplayName), IrType.String, false);
            }
            return EmitInterfaceMethodCall(call, targetVal, ifaceType, methodName, preamble, scope, fnState, indent, IrType.String);
        }

        // getMyArgumentName / getMyArgumentExpression MUST forward the CALLER's hidden Compiler params!
        bool forwardCallerCompilerArgs = methodName is "getMyArgumentName" or "getMyArgumentExpression";
        return EmitInterfaceMethodCall(call, targetVal, ifaceType, methodName, preamble, scope, fnState, indent, IrType.String, forwardCallerCompilerArgs);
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
        var ifaceDecl = Ir.FindInterface(ifaceType.CanonicalKey);
        if (ifaceDecl is null)
            return new CExprResult("", IrType.Void, false);

        var resolvedDecl = call is not null ? Symbols.GetResolvedCallTarget(call) : null;
        var methodTypeArgs = call is not null && resolvedDecl is not null ? ResolveCallTypeArgs(call, resolvedDecl, scope) : [];

        // Check generic slot first when method has type args
        IrGenericSlot? slot = null;
        if (methodTypeArgs.Count > 0 && resolvedDecl is not null)
        {
            slot = Ir.FindGenericSlot(ifaceType.CanonicalKey, resolvedDecl, methodTypeArgs)
                ?? ifaceDecl.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == methodName
                    && s.MethodTypeArgs.Count == methodTypeArgs.Count
                    && s.MethodTypeArgs.Zip(methodTypeArgs).All(p => p.First.Equals(p.Second)));
        }
        if (slot is null && call is not null)
        {
            slot = ifaceDecl.GenericSlots.FirstOrDefault(s => s.MethodName == methodName && s.Parameters.Count == call.Arguments.Count && methodTypeArgs.Count > 0 && s.MethodTypeArgs.SequenceEqual(methodTypeArgs));
        }

        if (slot is not null)
        {
            return EmitSlotOrMethodInvoke(
                call,
                targetVal,
                slot.MangledSlotName,
                slot.Parameters,
                slot.CapParams,
                slot.ReturnType,
                slot.UsesCompiler,
                slot.MayPanic,
                preamble,
                scope,
                fnState,
                indent,
                forwardCallerCompilerArgs,
                preEvaluatedArgs);
        }

        // Non-generic method slot
        var method = (resolvedDecl is not null ? ifaceDecl.Methods.FirstOrDefault(m => ReferenceEquals(m.Decl, resolvedDecl)) : null)
            ?? ifaceDecl.Methods.FirstOrDefault(m => m.MethodName == methodName && m.Parameters.Count == (preEvaluatedArgs?.Count ?? call?.Arguments.Count ?? 0))
            ?? ifaceDecl.Methods.FirstOrDefault(m => m.MethodName == methodName);

        if (method is not null)
        {
            return EmitSlotOrMethodInvoke(
                call,
                targetVal,
                method.MangledSlotName,
                method.Parameters,
                method.CapParams,
                method.ReturnType,
                method.UsesCompiler,
                method.MayPanic,
                preamble,
                scope,
                fnState,
                indent,
                forwardCallerCompilerArgs,
                preEvaluatedArgs);
        }

        _ = expectedType;
        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitSlotOrMethodInvoke(
        CallExpr? call,
        CExprResult targetVal,
        string slotName,
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> capParams,
        IrType returnType,
        bool usesCompiler,
        bool mayPanic,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        bool forwardCallerCompilerArgs,
        IReadOnlyList<CExprResult>? preEvaluatedArgs)
    {
        var callArgs = new List<string> { $"({targetVal.Code}).data" };
        var rawArgCount = preEvaluatedArgs?.Count ?? call?.Arguments.Count ?? 0;

        for (int i = 0; i < rawArgCount; i++)
        {
            IrType? paramT = i < parameters.Count ? parameters[i].Type : null;
            bool allowScoped = paramT is IrFunctionType { IsScoped: true };
            var argVal = preEvaluatedArgs is not null
                ? preEvaluatedArgs[i]
                : ExprEmitter.EmitExpr(call!.Arguments[i], preamble, scope, fnState, indent, paramT, allowScopedLambda: allowScoped);
            if (paramT is not null)
                argVal = types.EmitConvert(preamble, fnState, argVal, paramT, indent);
            string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
            if (argVal.IsOwned && argVal.Type.ContainsRef)
                fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
            callArgs.Add(tmp);
        }

        foreach (var cap in capParams)
            callArgs.Add(ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent));

        if (usesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerCompilerArgs);

        string invoke = $"({targetVal.Code}).vtable->{slotName}({string.Join(", ", callArgs)})";
        if (returnType is IrVoidType)
        {
            CEmissionState.AppendLine(preamble, indent, $"{invoke};");
            if (fnState.UnwindEnabled && (mayPanic || true))
                EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult("", IrType.Void, false);
        }

        string retTmp = fnState.NextTemp("ret");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(returnType)} {retTmp} = {invoke};");
        CEmissionState.AppendLine(preamble, indent, $"(void){retTmp};");
        if (fnState.UnwindEnabled && (mayPanic || true))
            EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult(retTmp, returnType, returnType.ContainsRef);
    }

    private CExprResult EmitImplInstanceCall(
        CallExpr call,
        CExprResult targetVal,
        IrImplType implType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var irImpl = Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey);
        if (irImpl is not null)
        {
            var resolvedDecl = Symbols.GetResolvedCallTarget(call);
            var mTypeArgs = resolvedDecl is not null ? ResolveCallTypeArgs(call, resolvedDecl, scope) : [];
            var m = (resolvedDecl is not null
                    ? irImpl.Methods.FirstOrDefault(x =>
                        (ReferenceEquals(x.Decl, resolvedDecl) || (x.InterfaceMethodDecl is not null && ReferenceEquals(x.InterfaceMethodDecl, resolvedDecl)))
                        && IrProgram.FormatTypeArgsKey(x.MethodTypeArgs) == IrProgram.FormatTypeArgsKey(mTypeArgs))
                    : null)
                ?? irImpl.Methods.FirstOrDefault(x =>
                    x.MethodName == methodName
                    && x.Parameters.Count == call.Arguments.Count
                    && IrProgram.FormatTypeArgsKey(x.MethodTypeArgs) == IrProgram.FormatTypeArgsKey(mTypeArgs))
                ?? irImpl.Methods.FirstOrDefault(x => x.MethodName == methodName && x.Parameters.Count == call.Arguments.Count);

            if (m is not null)
            {
                var callArgs = new List<string> { $"(void*){targetVal.Code}" };
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    IrType? paramT = i < m.Parameters.Count ? m.Parameters[i].Type : null;
                    bool allowScoped = paramT is IrFunctionType { IsScoped: true };
                    var argVal = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, paramT, allowScopedLambda: allowScoped);
                    if (paramT is not null)
                        argVal = types.EmitConvert(preamble, fnState, argVal, paramT, indent);
                    string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
                    if (argVal.IsOwned && argVal.Type.ContainsRef)
                        fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
                    callArgs.Add(tmp);
                }
                foreach (var cap in m.CapParams)
                    callArgs.Add(ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent));
                if (m.UsesCompiler)
                    AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerArgs: false);

                string invoke = $"{m.MangledName}({string.Join(", ", callArgs)})";
                if (m.ReturnType is IrVoidType)
                {
                    CEmissionState.AppendLine(preamble, indent, $"{invoke};");
                    if (fnState.UnwindEnabled && m.MayPanic)
                        EmitUnwindReturn(preamble, fnState, indent);
                    return new CExprResult("", IrType.Void, false);
                }
                string retTmp = fnState.NextTemp("ret");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(m.ReturnType)} {retTmp} = {invoke};");
                CEmissionState.AppendLine(preamble, indent, $"(void){retTmp};");
                if (fnState.UnwindEnabled && m.MayPanic)
                    EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(retTmp, m.ReturnType, m.ReturnType.ContainsRef);
            }

            // Upcast to interface fat ptr and dispatch via vtable!
            var ifaceVal = types.EmitConvert(preamble, fnState, targetVal, irImpl.InterfaceType, indent, consumeOwnership: false);
            return EmitInterfaceMethodCall(call, ifaceVal, irImpl.InterfaceType, methodName, preamble, scope, fnState, indent, expectedType);
        }

        return new CExprResult("", IrType.Void, false);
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
        // 1. Local variable holding a function value (including bare nullable `(T) -> R?`)
        if (scope.TryLookupLocal(id.Name) is { } local)
        {
            var effFt = local.Type is IrOptionType { IsBareNullableRef: true, InnerType: IrFunctionType optFt } ? optFt : local.Type as IrFunctionType;
            if (effFt is not null)
            {
                string expr = local.IsByRef ? $"(*{local.CName})" : local.CName;
                return EmitFunctionValueCall(call, new CExprResult(expr, effFt, false), effFt, preamble, scope, fnState, indent, expectedType);
            }
        }

        // 2. Local function (match exact overload decl first!)
        if (scope.TryLookupLocalFunctionByDecl(Symbols.GetResolvedCallTarget(call)) is { } localFnByDecl)
            return EmitLocalFunctionCall(call, localFnByDecl, preamble, scope, fnState, indent);
        if (scope.TryLookupLocalFunction(id.Name) is { } localFn)
            return EmitLocalFunctionCall(call, localFn, preamble, scope, fnState, indent);

        // 3. Implicit `this` method call inside an Impl
        if (scope.EnclosingImpl is { } encImpl && scope.EnclosingThisCExpr is not null)
        {
            var resolved = Symbols.GetResolvedCallTarget(call);
            var mTypeArgs = resolved is not null ? ResolveCallTypeArgs(call, resolved, scope) : [];
            var m = (resolved is not null ? encImpl.Methods.FirstOrDefault(x => ReferenceEquals(x.Decl, resolved)) : null)
                ?? encImpl.Methods.FirstOrDefault(x => x.MethodName == id.Name && x.Parameters.Count == call.Arguments.Count);
            if (m is not null && (resolved is null || ReferenceEquals(resolved, m.Decl) || m.MethodName == id.Name))
            {
                bool isActualImplMethod = encImpl.Methods.Any(x => ReferenceEquals(x.Decl, resolved))
                    || (resolved is null && scope.EnclosingLibrary is null);
                if (isActualImplMethod)
                {
                    var thisVal = new CExprResult(scope.EnclosingThisCExpr, scope.EnclosingThisType ?? IrTypeConverter.MakeImpl(encImpl.ImplKey, encImpl.TypeArgs), false);
                    return EmitImplInstanceCall(call, thisVal, (IrImplType)thisVal.Type, id.Name, preamble, scope, fnState, indent, expectedType);
                }
            }
            _ = mTypeArgs;
        }

        // 4. Implicit library method call inside a Library
        if (scope.EnclosingLibrary is { } encLib)
        {
            var resolved = Symbols.GetResolvedCallTarget(call);
            if (resolved is not null && encLib.Methods.FirstOrDefault(f => ReferenceEquals(f.Decl, resolved)) is { } libFn)
            {
                var typeArgs = ResolveCallTypeArgs(call, resolved, scope);
                var irFn = Ir.FindFunction(resolved, typeArgs) ?? libFn;
                return EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
            }
        }

        // 5. Top-level function
        var targetDecl = Symbols.GetResolvedCallTarget(call);
        if (targetDecl is null)
            targetDecl = Symbols.Functions.GetValueOrDefault(id.Name);
        if (targetDecl is not null)
        {
            var typeArgs = ResolveCallTypeArgs(call, targetDecl, scope);
            var irFn = Ir.FindFunction(targetDecl, typeArgs);
            if (irFn is not null)
            {
                if (irFn.IsIntrinsic)
                {
                    if (ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? "") == "String")
                        return EmitStringStaticCall(call, id.Name, preamble, scope, fnState, indent);
                    if (ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? "") == "Math")
                        return CNumericEmitter.EmitMathStaticCall(call, id.Name, preamble, scope, fnState, this, types, indent);
                    if (ModulePathHelper.ShortName(irFn.OwnerLibraryKey ?? "") == "RawArray")
                        return EmitRawArrayStaticCall(call, id.Name, preamble, scope, fnState, indent, expectedType);
                }
                return EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
            }
            if (Symbols.Libraries.Any(kv => ModulePathHelper.ShortName(kv.Key) == "String"
                && kv.Value.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, targetDecl))))
            {
                return EmitStringStaticCall(call, id.Name, preamble, scope, fnState, indent);
            }
        }

        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitQualifiedCall(
        CallExpr call,
        QualifiedRefExpr qr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var targetDecl = Symbols.GetResolvedCallTarget(call);
        if (targetDecl is not null)
        {
            var typeArgs = ResolveCallTypeArgs(call, targetDecl, scope);
            var irFn = Ir.FindFunction(targetDecl, typeArgs);
            if (irFn is not null)
                return EmitIrFunctionCall(call, irFn, preamble, scope, fnState, indent, isCompilerArgPassthrough: false);
        }
        _ = qr;
        _ = expectedType;
        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitLocalFunctionCall(
        CallExpr call,
        CLocalFnEntry localFn,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var irFn = localFn.IrFn;
        var callArgs = new List<string>();
        if (localFn.EnvCName is not null)
        {
            callArgs.Add(localFn.EnvCName.StartsWith("__RAW__", StringComparison.Ordinal)
                ? localFn.EnvCName["__RAW__".Length..]
                : $"&{localFn.EnvCName}");
        }

        for (int i = 0; i < call.Arguments.Count; i++)
        {
            IrType? paramT = i < irFn.Parameters.Count ? irFn.Parameters[i].Type : null;
            bool allowScoped = paramT is IrFunctionType { IsScoped: true };
            var argVal = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, paramT, allowScopedLambda: allowScoped);
            if (paramT is not null)
                argVal = types.EmitConvert(preamble, fnState, argVal, paramT, indent);
            string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
            if (argVal.IsOwned && argVal.Type.ContainsRef)
                fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
            callArgs.Add(tmp);
        }
        foreach (var cap in irFn.CapParams)
            callArgs.Add(ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent));
        if (irFn.UsesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerArgs: false);

        string invoke = $"{localFn.CName}({string.Join(", ", callArgs)})";
        if (irFn.ReturnType is IrVoidType)
        {
            CEmissionState.AppendLine(preamble, indent, $"{invoke};");
            if (fnState.UnwindEnabled && irFn.MayPanic)
                EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult("", IrType.Void, false);
        }
        string retTmp = fnState.NextTemp("ret");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(irFn.ReturnType)} {retTmp} = {invoke};");
        CEmissionState.AppendLine(preamble, indent, $"(void){retTmp};");
        if (fnState.UnwindEnabled && irFn.MayPanic)
            EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult(retTmp, irFn.ReturnType, irFn.ReturnType.ContainsRef);
    }

    private CExprResult EmitIrFunctionCall(
        CallExpr call,
        IrFunctionDecl irFn,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        bool isCompilerArgPassthrough)
    {
        var callArgs = new List<string>();
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            IrType? paramT = i < irFn.Parameters.Count ? irFn.Parameters[i].Type : null;
            bool allowScoped = paramT is IrFunctionType { IsScoped: true };
            var argVal = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, paramT, allowScopedLambda: allowScoped);
            if (paramT is not null)
                argVal = types.EmitConvert(preamble, fnState, argVal, paramT, indent);
            string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
            if (argVal.IsOwned && argVal.Type.ContainsRef)
                fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
            callArgs.Add(tmp);
        }

        foreach (var cap in irFn.CapParams)
            callArgs.Add(ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent));

        if (irFn.UsesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, isCompilerArgPassthrough);

        string invoke = $"{irFn.MangledName}({string.Join(", ", callArgs)})";
        if (irFn.ReturnType is IrVoidType)
        {
            CEmissionState.AppendLine(preamble, indent, $"{invoke};");
            if (fnState.UnwindEnabled && irFn.MayPanic)
                EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult("", IrType.Void, false);
        }

        string retTmp = fnState.NextTemp("ret");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(irFn.ReturnType)} {retTmp} = {invoke};");
        CEmissionState.AppendLine(preamble, indent, $"(void){retTmp};");
        if (fnState.UnwindEnabled && irFn.MayPanic)
            EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult(retTmp, irFn.ReturnType, irFn.ReturnType.ContainsRef);
    }

    private CExprResult EmitFunctionValueCall(
        CallExpr call,
        CExprResult callee,
        IrFunctionType ft,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        string fnTmp = types.HoistToTemp(preamble, fnState, callee, indent);
        var callArgs = new List<string> { ft.IsScoped ? $"{fnTmp}.env" : $"(void*){fnTmp}" };
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            IrType? paramT = i < ft.ParamTypes.Count ? ft.ParamTypes[i] : null;
            var argVal = ExprEmitter.EmitExpr(call.Arguments[i], preamble, scope, fnState, indent, paramT);
            if (paramT is not null)
                argVal = types.EmitConvert(preamble, fnState, argVal, paramT, indent);
            string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
            if (argVal.IsOwned && argVal.Type.ContainsRef)
                fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
            callArgs.Add(tmp);
        }

        string invoke = ft.IsScoped
            ? $"{fnTmp}.fn({string.Join(", ", callArgs)})"
            : $"{fnTmp}->fn({string.Join(", ", callArgs)})";

        if (ft.ReturnType is IrVoidType)
        {
            CEmissionState.AppendLine(preamble, indent, $"{invoke};");
            if (fnState.UnwindEnabled)
                EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult("", IrType.Void, false);
        }

        string retTmp = fnState.NextTemp("ret");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(ft.ReturnType)} {retTmp} = {invoke};");
        CEmissionState.AppendLine(preamble, indent, $"(void){retTmp};");
        if (fnState.UnwindEnabled)
            EmitUnwindReturn(preamble, fnState, indent);
        _ = expectedType;
        return new CExprResult(retTmp, ft.ReturnType, ft.ReturnType.ContainsRef);
    }

    private CExprResult EmitRawArrayStaticCall(
        CallExpr call,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var callType = ResolveIrType(Symbols.GetExprType(call), scope);
        if (methodName == "alloc")
        {
            var sizeVal = ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.Int64);
            string sizeTmp = types.HoistToTemp(preamble, fnState, sizeVal, indent);
            var arrType = (callType as IrRawArrayType) ?? (expectedType as IrRawArrayType) ?? IrTypeConverter.MakeRawArray(IrTypeConverter.MakeOption(IrType.Int64));
            string arrTmp = fnState.NextTemp("arr");
            CEmissionState.AppendLine(preamble, indent, $"if ({sizeTmp} < 0) {{ shard_panic_cstr(\"RawArray::alloc negative size\"); }}");
            if (fnState.UnwindEnabled)
                EmitUnwindReturn(preamble, fnState, indent);
            CEmissionState.AppendLine(preamble, indent, $"{arrType.MangledName}* {arrTmp} = ({arrType.MangledName}*)shard_alloc(sizeof({arrType.MangledName}) + (size_t){sizeTmp} * sizeof({types.CType(arrType.ElementType)}), &{types.TypeInfoName(arrType.MangledName)});");
            CEmissionState.AppendLine(preamble, indent, $"{arrTmp}->length = {sizeTmp};");
            // calloc already zero-initializes all elements to NULL / {false, ...} / 0!
            return new CExprResult(arrTmp, arrType, true);
        }

        if (methodName == "filled")
        {
            var sizeVal = ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.Int64);
            string sizeTmp = types.HoistToTemp(preamble, fnState, sizeVal, indent);
            var arrType = (callType as IrRawArrayType) ?? (expectedType as IrRawArrayType) ?? IrTypeConverter.MakeRawArray(IrType.Int64);
            var elemVal = ExprEmitter.EmitExpr(call.Arguments[1], preamble, scope, fnState, indent, arrType.ElementType);
            elemVal = types.EmitConvert(preamble, fnState, elemVal, arrType.ElementType, indent);
            string elemTmp = types.HoistToTemp(preamble, fnState, elemVal, indent);
            if (elemVal.IsOwned && elemVal.Type.ContainsRef)
                fnState.PushCleanup(elemTmp, elemVal.Type, isTemp: true);
            string arrTmp = fnState.NextTemp("arr");
            CEmissionState.AppendLine(preamble, indent, $"if ({sizeTmp} < 0) {{ shard_panic_cstr(\"RawArray::filled negative size\"); }}");
            if (fnState.UnwindEnabled)
                EmitUnwindReturn(preamble, fnState, indent);
            CEmissionState.AppendLine(preamble, indent, $"{arrType.MangledName}* {arrTmp} = ({arrType.MangledName}*)shard_alloc(sizeof({arrType.MangledName}) + (size_t){sizeTmp} * sizeof({types.CType(arrType.ElementType)}), &{types.TypeInfoName(arrType.MangledName)});");
            CEmissionState.AppendLine(preamble, indent, $"{arrTmp}->length = {sizeTmp};");
            CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {sizeTmp}; sh_i++) {{");
            types.EmitRetainStmt(preamble, elemTmp, arrType.ElementType, indent + 1);
            CEmissionState.AppendLine(preamble, indent + 1, $"{arrTmp}->data[sh_i] = {elemTmp};");
            CEmissionState.AppendLine(preamble, indent, "}");
            return new CExprResult(arrTmp, arrType, true);
        }

        if (methodName == "copy")
        {
            var src = ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent);
            string srcTmp = types.HoistToTemp(preamble, fnState, src, indent);
            if (src.IsOwned && src.Type.ContainsRef) fnState.PushCleanup(srcTmp, src.Type, isTemp: true);
            var srcIdx = types.HoistToTemp(preamble, fnState, ExprEmitter.EmitExpr(call.Arguments[1], preamble, scope, fnState, indent, IrType.Int64), indent);
            var dst = ExprEmitter.EmitExpr(call.Arguments[2], preamble, scope, fnState, indent);
            string dstTmp = types.HoistToTemp(preamble, fnState, dst, indent);
            if (dst.IsOwned && dst.Type.ContainsRef) fnState.PushCleanup(dstTmp, dst.Type, isTemp: true);
            var dstIdx = types.HoistToTemp(preamble, fnState, ExprEmitter.EmitExpr(call.Arguments[3], preamble, scope, fnState, indent, IrType.Int64), indent);
            var count = types.HoistToTemp(preamble, fnState, ExprEmitter.EmitExpr(call.Arguments[4], preamble, scope, fnState, indent, IrType.Int64), indent);

            var elemType = (src.Type as IrRawArrayType)?.ElementType ?? (dst.Type as IrRawArrayType)?.ElementType ?? IrType.Int64;
            CEmissionState.AppendLine(preamble, indent, $"if (shard_raw_array_check_copy({srcTmp}->length, {srcIdx}, {dstTmp}->length, {dstIdx}, {count}) && {count} > 0) {{");
            if (elemType.ContainsRef)
            {
                // Retain source range into temp or direction-safe loop so overlapping copy preserves RC invariants!
                CEmissionState.AppendLine(preamble, indent + 1, $"for (int64_t sh_i = 0; sh_i < {count}; sh_i++) {{");
                types.EmitRetainStmt(preamble, $"{srcTmp}->data[{srcIdx} + sh_i]", elemType, indent + 2);
                CEmissionState.AppendLine(preamble, indent + 1, "}");
                CEmissionState.AppendLine(preamble, indent + 1, $"for (int64_t sh_i = 0; sh_i < {count}; sh_i++) {{");
                types.EmitReleaseStmt(preamble, $"{dstTmp}->data[{dstIdx} + sh_i]", elemType, indent + 2);
                CEmissionState.AppendLine(preamble, indent + 1, "}");
            }
            CEmissionState.AppendLine(preamble, indent + 1, $"memmove(&{dstTmp}->data[{dstIdx}], &{srcTmp}->data[{srcIdx}], (size_t){count} * sizeof({types.CType(elemType)}));");
            CEmissionState.AppendLine(preamble, indent, "}");
            if (fnState.UnwindEnabled)
                EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult("", IrType.Void, false);
        }

        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitRawArrayInstanceCall(
        CallExpr call,
        CExprResult targetVal,
        IrRawArrayType arrType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        if (methodName == "length")
        {
            return new CExprResult($"({targetVal.Code})->length", IrType.Int64, false);
        }
        if (methodName == "get")
        {
            var idx = types.HoistToTemp(preamble, fnState, ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.Int64), indent);
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idx}, ({targetVal.Code})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled)
                EmitUnwindReturn(preamble, fnState, indent);
            string retTmp = fnState.NextTemp("ae");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {retTmp} = ({targetVal.Code})->data[{idx}];");
            return new CExprResult(retTmp, arrType.ElementType, false);
        }
        if (methodName == "set")
        {
            var idx = types.HoistToTemp(preamble, fnState, ExprEmitter.EmitExpr(call.Arguments[0], preamble, scope, fnState, indent, IrType.Int64), indent);
            var valRes = ExprEmitter.EmitExpr(call.Arguments[1], preamble, scope, fnState, indent, arrType.ElementType);
            valRes = types.EmitConvert(preamble, fnState, valRes, arrType.ElementType, indent);
            valRes = types.EnsureOwned(preamble, fnState, valRes, indent);
            CEmissionState.AppendLine(preamble, indent, $"shard_check_bounds({idx}, ({targetVal.Code})->length, \"RawArray index out of bounds\");");
            if (fnState.UnwindEnabled)
                EmitUnwindReturn(preamble, fnState, indent);
            if (arrType.ElementType.ContainsRef)
            {
                string oldTmp = fnState.NextTemp("old");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(arrType.ElementType)} {oldTmp} = ({targetVal.Code})->data[{idx}];");
                CEmissionState.AppendLine(preamble, indent, $"({targetVal.Code})->data[{idx}] = {valRes.Code};");
                types.EmitReleaseStmt(preamble, oldTmp, arrType.ElementType, indent);
            }
            else
            {
                CEmissionState.AppendLine(preamble, indent, $"({targetVal.Code})->data[{idx}] = {valRes.Code};");
            }
            return new CExprResult("", IrType.Void, false);
        }
        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitStringStaticCall(
        CallExpr call,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var args = new List<CExprResult>();
        foreach (var a in call.Arguments)
        {
            var res = ExprEmitter.EmitExpr(a, preamble, scope, fnState, indent);
            string tmp = types.HoistToTemp(preamble, fnState, res, indent);
            if (res.IsOwned && res.Type.ContainsRef)
                fnState.PushCleanup(tmp, res.Type, isTemp: true);
            args.Add(new CExprResult(tmp, res.Type, res.IsOwned));
        }

        switch (methodName)
        {
            case "empty":
                return new CExprResult("shard_str_empty()", IrType.String, false);
            case "charRepeated":
                return new CExprResult($"shard_str_char_repeated({args[0].Code}, {args[1].Code})", IrType.String, true);
            case "fromChar":
                return new CExprResult($"shard_str_from_char({args[0].Code})", IrType.String, true);
            case "fromInt":
                return new CExprResult($"shard_str_from_int({args[0].Code})", IrType.String, true);
            case "fromDouble":
                return new CExprResult($"shard_str_from_double({args[0].Code})", IrType.String, true);
            case "fromBool":
                return new CExprResult($"shard_str_from_bool({args[0].Code})", IrType.String, true);
            case "isNullOrEmpty":
                return new CExprResult($"shard_str_is_null_or_empty({args[0].Code})", IrType.Bool, false);
            case "isNullOrBlank":
                return new CExprResult($"shard_str_is_null_or_blank({args[0].Code})", IrType.Bool, false);
            case "compare":
                return new CExprResult($"shard_str_compare({args[0].Code}, {args[1].Code})", IrType.Int64, false);
            case "equalsIgnoreCase":
                return new CExprResult($"shard_str_equals_ignore_case({args[0].Code}, {args[1].Code})", IrType.Bool, false);
            case "parseInt":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Int64);
                string outVar = fnState.NextTemp("pi");
                string resVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"int64_t {outVar} = INT64_C(0);");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {resVar} = shard_str_parse_int({args[0].Code}, &{outVar}) ? {types.FormatWrapOption(outVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(resVar, opt, false);
            }
            case "parseDouble":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Double);
                string outVar = fnState.NextTemp("pd");
                string resVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"double {outVar} = 0.0;");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {resVar} = shard_str_parse_double({args[0].Code}, &{outVar}) ? {types.FormatWrapOption(outVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(resVar, opt, false);
            }
            case "parseBool":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Bool);
                string outVar = fnState.NextTemp("pb");
                string resVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"bool {outVar} = false;");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {resVar} = shard_str_parse_bool({args[0].Code}, &{outVar}) ? {types.FormatWrapOption(outVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(resVar, opt, false);
            }
            case "fromChars":
                return EmitStringFromCharsList(args[0], preamble, fnState, indent);
            case "join":
                return EmitStringJoinOrConcat(args[0].Code, args[1], preamble, fnState, indent);
            case "concat":
                return EmitStringJoinOrConcat(null, args[0], preamble, fnState, indent);
        }

        return new CExprResult("shard_str_empty()", IrType.String, false);
    }

    private CExprResult EmitStringInstanceCall(
        CallExpr call,
        CExprResult target,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var args = new List<CExprResult>();
        foreach (var a in call.Arguments)
        {
            var res = ExprEmitter.EmitExpr(a, preamble, scope, fnState, indent);
            string tmp = types.HoistToTemp(preamble, fnState, res, indent);
            if (res.IsOwned && res.Type.ContainsRef)
                fnState.PushCleanup(tmp, res.Type, isTemp: true);
            args.Add(new CExprResult(tmp, res.Type, res.IsOwned));
        }

        switch (methodName)
        {
            case "length":
                return new CExprResult($"shard_str_length({target.Code})", IrType.Int64, false);
            case "byteLength":
                return new CExprResult($"((int64_t)shard_str_byte_len({target.Code}))", IrType.Int64, false);
            case "cursor":
            {
                string curVar = fnState.NextTemp("cur");
                CEmissionState.AppendLine(preamble, indent, $"ShardStrCursor {curVar} = shard_str_cursor_new({target.Code});");
                return new CExprResult(curVar, IrType.StringCursor, false);
            }
            case "sliceBytes":
            {
                string sVar = fnState.NextTemp("sb");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_slice_bytes({target.Code}, {args[0].Code}, {args[1].Code});");
                if (fnState.UnwindEnabled)
                    EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(sVar, IrType.String, true);
            }
            case "isEmpty":
                return new CExprResult($"shard_str_is_empty({target.Code})", IrType.Bool, false);
            case "isBlank":
                return new CExprResult($"shard_str_is_blank({target.Code})", IrType.Bool, false);
            case "get" or "charAt":
            {
                string cTmp = fnState.NextTemp("ch");
                CEmissionState.AppendLine(preamble, indent, $"uint32_t {cTmp} = shard_str_char_at({target.Code}, {args[0].Code});");
                if (fnState.UnwindEnabled)
                    EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(cTmp, IrType.Char, false);
            }
            case "charAtOrNull":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Char);
                string cVar = fnState.NextTemp("ch");
                string oVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"uint32_t {cVar} = 0u;");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {oVar} = shard_str_char_at_or_null({target.Code}, {args[0].Code}, &{cVar}) ? {types.FormatWrapOption(cVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(oVar, opt, false);
            }
            case "contains":
                return new CExprResult($"shard_str_contains({target.Code}, {args[0].Code})", IrType.Bool, false);
            case "startsWith":
                return new CExprResult($"shard_str_starts_with({target.Code}, {args[0].Code})", IrType.Bool, false);
            case "endsWith":
                return new CExprResult($"shard_str_ends_with({target.Code}, {args[0].Code})", IrType.Bool, false);
            case "indexOf":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Int64);
                string iVar = fnState.NextTemp("idx");
                string oVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"int64_t {iVar} = INT64_C(0);");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {oVar} = shard_str_index_of({target.Code}, {args[0].Code}, &{iVar}) ? {types.FormatWrapOption(iVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(oVar, opt, false);
            }
            case "indexOfFrom":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Int64);
                string iVar = fnState.NextTemp("idx");
                string oVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"int64_t {iVar} = INT64_C(0);");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {oVar} = shard_str_index_of_from({target.Code}, {args[0].Code}, {args[1].Code}, &{iVar}) ? {types.FormatWrapOption(iVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(oVar, opt, false);
            }
            case "lastIndexOf":
            {
                var opt = IrTypeConverter.MakeOption(IrType.Int64);
                string iVar = fnState.NextTemp("idx");
                string oVar = fnState.NextTemp("opt");
                CEmissionState.AppendLine(preamble, indent, $"int64_t {iVar} = INT64_C(0);");
                CEmissionState.AppendLine(preamble, indent, $"{types.CType(opt)} {oVar} = shard_str_last_index_of({target.Code}, {args[0].Code}, &{iVar}) ? {types.FormatWrapOption(iVar, opt)} : {types.NullExpr(opt)};");
                return new CExprResult(oVar, opt, false);
            }
            case "substringFrom":
            {
                string sVar = fnState.NextTemp("sub");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_substring_from({target.Code}, {args[0].Code});");
                if (fnState.UnwindEnabled) EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(sVar, IrType.String, true);
            }
            case "substring":
            {
                string sVar = fnState.NextTemp("sub");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_substring({target.Code}, {args[0].Code}, {args[1].Code});");
                if (fnState.UnwindEnabled) EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(sVar, IrType.String, true);
            }
            case "toLower":
                return EmitOwnedStrCall($"shard_str_to_lower({target.Code})", preamble, fnState, indent);
            case "toUpper":
                return EmitOwnedStrCall($"shard_str_to_upper({target.Code})", preamble, fnState, indent);
            case "trim":
                return EmitOwnedStrCall($"shard_str_trim({target.Code})", preamble, fnState, indent);
            case "trimStart":
                return EmitOwnedStrCall($"shard_str_trim_start({target.Code})", preamble, fnState, indent);
            case "trimEnd":
                return EmitOwnedStrCall($"shard_str_trim_end({target.Code})", preamble, fnState, indent);
            case "padLeft":
                return EmitOwnedStrCall($"shard_str_pad_left({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent);
            case "padRight":
                return EmitOwnedStrCall($"shard_str_pad_right({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent);
            case "replace":
                return EmitOwnedStrCall($"shard_str_replace({target.Code}, {args[0].Code}, {args[1].Code})", preamble, fnState, indent);
            case "remove":
            {
                string sVar = fnState.NextTemp("rem");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_remove({target.Code}, {args[0].Code}, {args[1].Code});");
                if (fnState.UnwindEnabled) EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(sVar, IrType.String, true);
            }
            case "insert":
            {
                string sVar = fnState.NextTemp("ins");
                CEmissionState.AppendLine(preamble, indent, $"ShardString* {sVar} = shard_str_insert({target.Code}, {args[0].Code}, {args[1].Code});");
                if (fnState.UnwindEnabled) EmitUnwindReturn(preamble, fnState, indent);
                return new CExprResult(sVar, IrType.String, true);
            }
            case "toChars":
                return EmitCharsToList(target.Code, preamble, scope, fnState, indent);
            case "split":
                return EmitStringSplitToList($"shard_str_split({target.Code}, {args[0].Code}, &sh_sc", preamble, scope, fnState, indent);
            case "splitChar":
                return EmitStringSplitToList($"shard_str_split_char({target.Code}, {args[0].Code}, &sh_sc", preamble, scope, fnState, indent);
            case "splitLines":
                return EmitStringSplitToList($"shard_str_split_lines({target.Code}, &sh_sc", preamble, scope, fnState, indent);
        }

        return new CExprResult("shard_str_empty()", IrType.String, false);
    }

    private CExprResult EmitOwnedStrCall(string expr, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string tmp = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {tmp} = {expr};");
        return new CExprResult(tmp, IrType.String, true);
    }

    private CExprResult EmitStringFromCharsList(CExprResult listVal, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        string? listKey = Symbols.FindBuiltinInterfaceKey("List");
        if (listKey is null || listVal.Type is not IrInterfaceType listIface)
            return new CExprResult("shard_str_empty()", IrType.String, false);
        var listDecl = Ir.FindInterface(listIface.CanonicalKey);
        var sizeM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "size");
        var getM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "get");
        if (listDecl is null || sizeM is null || getM is null)
            return new CExprResult("shard_str_empty()", IrType.String, false);

        string nVar = fnState.NextTemp("n");
        string bufVar = fnState.NextTemp("cb");
        string resVar = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"int64_t {nVar} = ({listVal.Code}).vtable->{sizeM.MangledSlotName}(({listVal.Code}).data);");
        CEmissionState.AppendLine(preamble, indent, $"shard_char* {bufVar} = {nVar} > 0 ? (shard_char*)malloc((size_t){nVar} * sizeof(shard_char)) : NULL;");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ {bufVar}[sh_i] = ({listVal.Code}).vtable->{getM.MangledSlotName}(({listVal.Code}).data, sh_i); }}");
        CEmissionState.AppendLine(preamble, indent, $"ShardString* {resVar} = shard_str_from_chars({bufVar}, {nVar});");
        CEmissionState.AppendLine(preamble, indent, $"free({bufVar});");
        return new CExprResult(resVar, IrType.String, true);
    }

    private CExprResult EmitStringJoinOrConcat(string? sepExpr, CExprResult listVal, StringBuilder preamble, CFunctionState fnState, int indent)
    {
        if (listVal.Type is not IrInterfaceType listIface)
            return new CExprResult("shard_str_empty()", IrType.String, false);
        var listDecl = Ir.FindInterface(listIface.CanonicalKey);
        var sizeM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "size");
        var getM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "get");
        if (listDecl is null || sizeM is null || getM is null)
            return new CExprResult("shard_str_empty()", IrType.String, false);

        string nVar = fnState.NextTemp("n");
        string bufVar = fnState.NextTemp("ps");
        string resVar = fnState.NextTemp("str");
        CEmissionState.AppendLine(preamble, indent, $"int64_t {nVar} = ({listVal.Code}).vtable->{sizeM.MangledSlotName}(({listVal.Code}).data);");
        CEmissionState.AppendLine(preamble, indent, $"ShardString** {bufVar} = {nVar} > 0 ? (ShardString**)malloc((size_t){nVar} * sizeof(ShardString*)) : NULL;");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ {bufVar}[sh_i] = ({listVal.Code}).vtable->{getM.MangledSlotName}(({listVal.Code}).data, sh_i); }}");
        if (sepExpr is not null)
            CEmissionState.AppendLine(preamble, indent, $"ShardString* {resVar} = shard_str_join({sepExpr}, {bufVar}, {nVar});");
        else
            CEmissionState.AppendLine(preamble, indent, $"ShardString* {resVar} = shard_str_concat_many({bufVar}, {nVar});");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ shard_str_release({bufVar}[sh_i]); }}");
        CEmissionState.AppendLine(preamble, indent, $"free({bufVar});");
        return new CExprResult(resVar, IrType.String, true);
    }

    private CExprResult EmitCharsToList(string strExpr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var listRes = EmitCreateEmptyList(IrType.Char, preamble, scope, fnState, indent);
        if (listRes.Type is not IrInterfaceType listIface)
            return listRes;
        var listDecl = Ir.FindInterface(listIface.CanonicalKey);
        var addM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "add");
        if (listDecl is null || addM is null)
            return listRes;

        string nVar = fnState.NextTemp("cn");
        string arrVar = fnState.NextTemp("ca");
        CEmissionState.AppendLine(preamble, indent, $"int64_t {nVar} = INT64_C(0);");
        CEmissionState.AppendLine(preamble, indent, $"shard_char* {arrVar} = shard_str_to_chars({strExpr}, &{nVar});");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {nVar}; sh_i++) {{ ({listRes.Code}).vtable->{addM.MangledSlotName}(({listRes.Code}).data, {arrVar}[sh_i]); }}");
        CEmissionState.AppendLine(preamble, indent, $"free({arrVar});");
        return listRes;
    }

    private CExprResult EmitStringSplitToList(string callPrefix, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var listRes = EmitCreateEmptyList(IrType.String, preamble, scope, fnState, indent);
        if (listRes.Type is not IrInterfaceType listIface)
            return listRes;
        var listDecl = Ir.FindInterface(listIface.CanonicalKey);
        var addM = listDecl?.Methods.FirstOrDefault(m => m.MethodName == "add");
        if (listDecl is null || addM is null)
            return listRes;

        string scVar = fnState.NextTemp("sc");
        string arrVar = fnState.NextTemp("sp");
        string patchedCall = callPrefix.Replace("&sh_sc", $"&{scVar}") + ")";
        CEmissionState.AppendLine(preamble, indent, $"int64_t {scVar} = INT64_C(0);");
        CEmissionState.AppendLine(preamble, indent, $"ShardString** {arrVar} = {patchedCall};");
        CEmissionState.AppendLine(preamble, indent, $"for (int64_t sh_i = 0; sh_i < {scVar}; sh_i++) {{");
        CEmissionState.AppendLine(preamble, indent + 1, $"({listRes.Code}).vtable->{addM.MangledSlotName}(({listRes.Code}).data, {arrVar}[sh_i]);");
        CEmissionState.AppendLine(preamble, indent + 1, $"shard_str_release({arrVar}[sh_i]);");
        CEmissionState.AppendLine(preamble, indent, "}");
        CEmissionState.AppendLine(preamble, indent, $"free({arrVar});");
        return listRes;
    }

    public CExprResult EmitCreateEmptyList(IrType elemType, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        string? listKey = Symbols.FindBuiltinInterfaceKey("List");
        if (listKey is null)
            return new CExprResult("", IrType.Void, false);
        var listIface = IrTypeConverter.MakeInterface(listKey, [elemType]);
        string? libKey = scope.TryLookupSelectedLibrary(listKey)
            ?? Symbols.Libraries.Keys.FirstOrDefault(k =>
                Symbols.Libraries[k].InterfaceType is { } it
                && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "List");
        var emptyFnDecl = libKey is not null && Symbols.Libraries.TryGetValue(libKey, out var listLibDecl)
            ? Symbols.FindLibraryMethod(listLibDecl, "empty")
            : null;
        var emptyIr = emptyFnDecl is not null ? Ir.FindFunction(emptyFnDecl, [elemType]) : null;
        if (emptyIr is not null)
        {
            string tmp = fnState.NextTemp("lst");
            var caps = emptyIr.CapParams.Select(c => ResolveCapabilityExpr(c.CapabilityKey, c.InterfaceType, scope, preamble, fnState, indent)).ToList();
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(emptyIr.ReturnType)} {tmp} = {emptyIr.MangledName}({string.Join(", ", caps)});");
            return new CExprResult(tmp, emptyIr.ReturnType, true);
        }

        // Fallback: default Array<T>:List<T> ctor
        var arrImpl = Ir.FindImplsForInterface(listIface.CanonicalKey).FirstOrDefault(i => !i.IsAnonymous);
        if (arrImpl is not null)
        {
            string tmp = fnState.NextTemp("lst");
            var caps = arrImpl.UsesCaps.Select(c => ResolveCapabilityExpr(c.CapabilityKey, c.InterfaceType, scope, preamble, fnState, indent)).ToList();
            string objTmp = fnState.NextTemp("lobj");
            CEmissionState.AppendLine(preamble, indent, $"{arrImpl.MangledName}* {objTmp} = {arrImpl.MangledName}_new({string.Join(", ", caps)});");
            string vtExpr = types.GetImplVTableCastExpr(new IrImplType(arrImpl.ImplKey, arrImpl.TypeArgs, arrImpl.MangledName), listIface);
            return EmitListCastFallback(preamble, fnState, arrImpl, listIface, objTmp, vtExpr, tmp, indent);
        }

        return new CExprResult(types.ZeroExpr(listIface), listIface, false);
    }

    private CExprResult EmitListCastFallback(
        StringBuilder preamble,
        CFunctionState fnState,
        IrImplDecl arrImpl,
        IrInterfaceType listIface,
        string objTmp,
        string vtExpr,
        string tmp,
        int indent)
    {
        _ = fnState; _ = arrImpl;
        CEmissionState.AppendLine(preamble, indent, $"{listIface.MangledName} {tmp} = ({listIface.MangledName}){{ (void*){objTmp}, {vtExpr} }};");
        return new CExprResult(tmp, listIface, true);
    }

    public string? TryResolveCapabilityExpr(
        string capKey,
        IrInterfaceType ifaceType,
        CEmitterScope scope,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        string expr = ResolveCapabilityExpr(capKey, ifaceType, scope, preamble, fnState, indent);
        return expr == types.ZeroExpr(ifaceType) ? null : expr;
    }

    public string ResolveCapabilityExpr(
        string capKey,
        IrInterfaceType ifaceType,
        CEmitterScope scope,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        _ = preamble; _ = fnState; _ = indent;
        if (scope.TryLookupCapability(capKey) is { } direct && direct.CExpr != "__REVOKED__")
        {
            if (direct.InterfaceType.CanonicalKey == ifaceType.CanonicalKey)
                return direct.CExpr;
            string upVt = types.GetInterfaceUpcastVTableExpr(direct.InterfaceType, ifaceType, $"({direct.CExpr}).vtable");
            return $"(({ifaceType.MangledName}){{ ({direct.CExpr}).data, (({direct.CExpr}).vtable != NULL ? {upVt} : NULL) }})";
        }
        if (capKey != ifaceType.CanonicalKey && scope.TryLookupCapability(ifaceType.CanonicalKey) is { } directSubst && directSubst.CExpr != "__REVOKED__")
        {
            if (directSubst.InterfaceType.CanonicalKey == ifaceType.CanonicalKey)
                return directSubst.CExpr;
            string upVt = types.GetInterfaceUpcastVTableExpr(directSubst.InterfaceType, ifaceType, $"({directSubst.CExpr}).vtable");
            return $"(({ifaceType.MangledName}){{ ({directSubst.CExpr}).data, (({directSubst.CExpr}).vtable != NULL ? {upVt} : NULL) }})";
        }

        // Check by base name for non-generic capabilities (e.g. TestRunner, Console, System, Compiler)
        if (ifaceType.TypeArgs.Count == 0 && scope.TryLookupCapability(ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey)) is { } byShort && byShort.CExpr != "__REVOKED__")
        {
            if (byShort.InterfaceType.CanonicalKey == ifaceType.CanonicalKey)
                return byShort.CExpr;
            string upVt = types.GetInterfaceUpcastVTableExpr(byShort.InterfaceType, ifaceType, $"({byShort.CExpr}).vtable");
            return $"(({ifaceType.MangledName}){{ ({byShort.CExpr}).data, (({byShort.CExpr}).vtable != NULL ? {upVt} : NULL) }})";
        }

        // Sub-capability derivation: e.g. ConsoleOutput from Console, ConsoleInput from Console!
        for (var s = scope; s is not null; s = s.Parent)
        {
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var c = s.Capabilities[i];
                if (c.CExpr == "__REVOKED__") continue;
                if (types.FindBaseInterfacePath(c.InterfaceType.CanonicalKey, ifaceType.CanonicalKey) is { Count: >= 2 })
                {
                    string upVt = types.GetInterfaceUpcastVTableExpr(c.InterfaceType, ifaceType, $"({c.CExpr}).vtable");
                    return $"(({ifaceType.MangledName}){{ ({c.CExpr}).data, (({c.CExpr}).vtable != NULL ? {upVt} : NULL) }})";
                }
            }
        }

        // Ambient default singleton
        if (Ir.FindAmbient(capKey) is { } amb)
            return ambients.GetSingletonExpr(amb);
        if (capKey != ifaceType.CanonicalKey && Ir.FindAmbient(ifaceType.CanonicalKey) is { } ambSubst)
            return ambients.GetSingletonExpr(ambSubst);

        return types.ZeroExpr(ifaceType);
    }

    private void AppendCompilerHiddenArgs(
        CallExpr? call,
        List<string> callArgs,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent,
        bool forwardCallerArgs)
    {
        if (forwardCallerArgs && fnState.UsesCompiler && fnState.HiddenArgNamesVar is not null)
        {
            callArgs.Add(fnState.HiddenArgNamesVar);
            callArgs.Add(fnState.HiddenArgExprsVar!);
            callArgs.Add(fnState.HiddenArgCountVar!);
            return;
        }

        if (call is null || call.Arguments.Count == 0)
        {
            callArgs.Add("NULL");
            callArgs.Add("NULL");
            callArgs.Add("INT64_C(0)");
            return;
        }

        int arrId = state.NextArrayId();
        var names = call.Arguments.Select(a => state.FormatCStringLiteral(ExtractArgumentName(a)));
        var exprs = (call.ArgumentExpressions ?? call.Arguments.Select(_ => "").ToList())
            .Select(state.FormatCStringLiteral);
        string namesVar = $"sh_an_{arrId}";
        string exprsVar = $"sh_ae_{arrId}";
        CEmissionState.AppendLine(preamble, indent, $"static const char* const {namesVar}[] = {{ {string.Join(", ", names)} }};");
        CEmissionState.AppendLine(preamble, indent, $"static const char* const {exprsVar}[] = {{ {string.Join(", ", exprs)} }};");
        callArgs.Add(namesVar);
        callArgs.Add(exprsVar);
        callArgs.Add($"INT64_C({call.Arguments.Count})");
    }

    private static string ExtractArgumentName(Expr arg) => arg switch
    {
        IdentifierExpr id => id.Name,
        ThisExpr => "this",
        QualifiedRefExpr qr => qr.Name,
        MemberAccessExpr ma => ma.MemberName,
        StaticAccessExpr sa => sa.MemberName,
        _ => ""
    };

    private string ResolveStaticTargetKey(StaticAccessExpr sa, CEmitterScope scope)
    {
        string? resolved = Symbols.GetResolvedExprSymbol(sa.Target);
        if (resolved is not null)
            return resolved;
        if (sa.Target is IdentifierExpr id)
        {
            if (scope.TryLookupSelectedLibrary(id.Name) is { } sel)
                return sel;
            return id.Name;
        }
        if (sa.Target is QualifiedRefExpr qr)
            return Symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
        return "";
    }

    private bool IsStringIntrinsicLib(string libKey) =>
        ModulePathHelper.ShortName(libKey) == "String" && (!Symbols.Libraries.TryGetValue(libKey, out var lib) || lib.Members.OfType<MemberMethodDecl>().All(m => m.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } }));

    private bool IsMathIntrinsicLib(string libKey) =>
        ModulePathHelper.ShortName(libKey) == "Math" && (!Symbols.Libraries.TryGetValue(libKey, out var lib) || lib.Members.OfType<MemberMethodDecl>().All(m => m.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } }));

    private IReadOnlyList<IrType> ResolveCallTypeArgs(CallExpr call, FunctionDecl fnDecl, CEmitterScope scope)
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

    private IReadOnlyList<IrType> ResolveImplCtorTypeArgs(CallExpr call, ImplRefExpr implRef, string implKey, CEmitterScope scope)
    {
        if (implRef.TypeArgs is { Count: > 0 })
            return implRef.TypeArgs.OfType<TypeRefArg>().Select(t => ResolveIrType(ShardType.FromTypeRef(t.Type, Symbols), scope, defaultFunctionScoped: false)).ToList();
        var rawArgs = Symbols.GetCallTypeArgs(call);
        if (rawArgs is { Count: > 0 })
            return rawArgs.Select(a => ResolveIrType(a, scope, defaultFunctionScoped: false)).ToList();
        if (Symbols.Implementations.TryGetValue(implKey, out var decl) && decl.TypeParams is { Count: > 0 })
            return [];
        return [];
    }

    private IrType? ResolveGetTypeNameArg(CallExpr call, CEmitterScope scope)
    {
        var rawArgs = Symbols.GetCallTypeArgs(call);
        if (rawArgs is [var one])
            return ResolveIrType(one, scope);
        if (call.Callee is MemberAccessExpr ma && ma.TypeArgs is [TypeRefArg tRefArg])
            return ResolveIrType(ShardType.FromTypeRef(tRefArg.Type, Symbols), scope);
        if (call.Callee is MemberAccessExpr ma2 && ma2.Target is GenericRefExpr gen && gen.TypeArgs is [TypeRefArg tRef])
            return ResolveIrType(ShardType.FromTypeRef(tRef.Type, Symbols), scope);
        return null;
    }

    public IrType ResolveIrType(ShardType? shardType, CEmitterScope scope, bool defaultFunctionScoped = true)
    {
        if (shardType is null)
            return IrType.Void;
        return IrTypeConverter.FromShardType(shardType, scope.TypeMap, Symbols, defaultFunctionScoped);
    }
}
