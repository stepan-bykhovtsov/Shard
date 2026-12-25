using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Calls;

/// <summary>
/// Emits lowered C11 invocations for functions, local functions, closures, impl methods,
/// interface vtable slots, and hidden <c>Compiler</c> argument metadata with shared argument
/// hoisting, cleanup registration, and unwind handling.
/// </summary>
internal sealed class InvocationEmitter(CEmissionState state, CTypeEmitter types, CCallEmitter calls)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitIrFunctionCall(
        CallExpr call,
        IrFunctionDecl irFn,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        bool isCompilerArgPassthrough)
    {
        var callArgs = new List<string>();
        EmitHoistedArgs(call, irFn.Parameters, preamble, scope, fnState, indent, callArgs);
        AppendCapabilities(irFn.CapParams, callArgs, preamble, scope, fnState, indent);
        if (irFn.UsesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, isCompilerArgPassthrough);
        return EmitInvoke(irFn.MangledName, callArgs, irFn.ReturnType, irFn.MayPanic, preamble, fnState, indent);
    }

    public CExprResult EmitLocalFunctionCall(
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
        EmitHoistedArgs(call, irFn.Parameters, preamble, scope, fnState, indent, callArgs);
        AppendCapabilities(irFn.CapParams, callArgs, preamble, scope, fnState, indent);
        if (irFn.UsesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerArgs: false);
        return EmitInvoke(localFn.CName, callArgs, irFn.ReturnType, irFn.MayPanic, preamble, fnState, indent);
    }

    public CExprResult EmitFunctionValueCall(
        CallExpr call,
        CExprResult callee,
        IrFunctionType ft,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string fnTmp = types.HoistToTemp(preamble, fnState, callee, indent);
        var callArgs = new List<string> { ft.IsScoped ? $"{fnTmp}.env" : $"(void*){fnTmp}" };
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            IrType? paramT = i < ft.ParamTypes.Count ? ft.ParamTypes[i] : null;
            AppendHoistedArg(call.Arguments[i], paramT, allowScoped: false, preamble, scope, fnState, indent, callArgs);
        }
        string calleeExpr = ft.IsScoped ? $"{fnTmp}.fn" : $"{fnTmp}->fn";
        return EmitInvoke(calleeExpr, callArgs, ft.ReturnType, checkUnwind: true, preamble, fnState, indent);
    }

    public CExprResult EmitCompilerInterfaceCall(
        CallExpr call,
        CExprResult targetVal,
        IrInterfaceType ifaceType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        CAmbientEmitter ambients)
    {
        if (methodName == "getTypeName")
        {
            if (targetVal.Code == ambients.GetSingletonExprByKey(ifaceType.CanonicalKey)
                && calls.ResolveGetTypeNameArg(call, scope) is { } tArg)
            {
                return new CExprResult(state.InternString(tArg.DisplayName), IrType.String, false);
            }
            return EmitInterfaceMethodCall(call, targetVal, ifaceType, methodName, preamble, scope, fnState, indent);
        }

        bool forwardCallerCompilerArgs = methodName is "getMyArgumentName" or "getMyArgumentExpression";
        return EmitInterfaceMethodCall(call, targetVal, ifaceType, methodName, preamble, scope, fnState, indent, forwardCallerCompilerArgs);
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
        bool forwardCallerCompilerArgs = false,
        IReadOnlyList<CExprResult>? preEvaluatedArgs = null)
    {
        var ifaceDecl = Ir.FindInterface(ifaceType.CanonicalKey);
        if (ifaceDecl is null)
            return new CExprResult("", IrType.Void, false);

        var resolvedDecl = call is not null ? Symbols.GetResolvedCallTarget(call) : null;
        var methodTypeArgs = call is not null && resolvedDecl is not null ? calls.ResolveCallTypeArgs(call, resolvedDecl, scope) : [];

        var slot = FindMatchingGenericSlot(ifaceType, ifaceDecl, methodName, resolvedDecl, methodTypeArgs, call);
        if (slot is not null)
        {
            if (state.Modular?.IsModule == true)
            {
                return EmitModularGenericVcall(call, targetVal, ifaceDecl, slot,
                    preamble, scope, fnState, indent, forwardCallerCompilerArgs, preEvaluatedArgs);
            }
            return EmitSlotInvoke(call, targetVal, slot.MangledSlotName, slot.Parameters, slot.CapParams,
                slot.ReturnType, slot.UsesCompiler, preamble, scope, fnState, indent, forwardCallerCompilerArgs, preEvaluatedArgs);
        }

        int argCount = preEvaluatedArgs?.Count ?? call?.Arguments.Count ?? 0;
        var method = (resolvedDecl is not null ? ifaceDecl.Methods.FirstOrDefault(m => ReferenceEquals(m.Decl, resolvedDecl)) : null)
            ?? ifaceDecl.Methods.FirstOrDefault(m => m.MethodName == methodName && m.Parameters.Count == argCount)
            ?? ifaceDecl.Methods.FirstOrDefault(m => m.MethodName == methodName);

        return method is not null
            ? EmitSlotInvoke(call, targetVal, method.MangledSlotName, method.Parameters, method.CapParams,
                method.ReturnType, method.UsesCompiler, preamble, scope, fnState, indent, forwardCallerCompilerArgs, preEvaluatedArgs)
            : new CExprResult("", IrType.Void, false);
    }

    private IrGenericSlot? FindMatchingGenericSlot(
        IrInterfaceType ifaceType,
        IrInterfaceDecl ifaceDecl,
        string methodName,
        FunctionDecl? resolvedDecl,
        IReadOnlyList<IrType> methodTypeArgs,
        CallExpr? call)
    {
        if (methodTypeArgs.Count == 0)
            return null;

        if (resolvedDecl is not null)
        {
            var found = Ir.FindGenericSlot(ifaceType.CanonicalKey, resolvedDecl, methodTypeArgs)
                ?? ifaceDecl.GenericSlots.FirstOrDefault(s =>
                    s.MethodName == methodName
                    && s.MethodTypeArgs.Count == methodTypeArgs.Count
                    && s.MethodTypeArgs.Zip(methodTypeArgs).All(p => p.First.Equals(p.Second)));
            if (found is not null)
                return found;
        }

        return call is not null
            ? ifaceDecl.GenericSlots.FirstOrDefault(s =>
                s.MethodName == methodName
                && s.Parameters.Count == call.Arguments.Count
                && s.MethodTypeArgs.SequenceEqual(methodTypeArgs))
            : null;
    }

    private CExprResult EmitSlotInvoke(
        CallExpr? call,
        CExprResult targetVal,
        string slotName,
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> capParams,
        IrType returnType,
        bool usesCompiler,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        bool forwardCallerCompilerArgs,
        IReadOnlyList<CExprResult>? preEvaluatedArgs)
    {
        var callArgs = new List<string> { $"({targetVal.Code}).data" };
        if (preEvaluatedArgs is not null)
        {
            for (int i = 0; i < preEvaluatedArgs.Count; i++)
            {
                IrType? paramT = i < parameters.Count ? parameters[i].Type : null;
                var argVal = paramT is not null ? types.EmitConvert(preamble, fnState, preEvaluatedArgs[i], paramT, indent) : preEvaluatedArgs[i];
                string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
                if (argVal.IsOwned && argVal.Type.ContainsRef)
                    fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
                callArgs.Add(tmp);
            }
        }
        else if (call is not null)
        {
            EmitHoistedArgs(call, parameters, preamble, scope, fnState, indent, callArgs);
        }

        AppendCapabilities(capParams, callArgs, preamble, scope, fnState, indent);
        if (usesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerCompilerArgs);

        return EmitInvoke($"({targetVal.Code}).vtable->{slotName}", callArgs, returnType, checkUnwind: true, preamble, fnState, indent);
    }

    private CExprResult EmitModularGenericVcall(
        CallExpr? call,
        CExprResult targetVal,
        IrInterfaceDecl ifaceDecl,
        IrGenericSlot slot,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        bool forwardCallerCompilerArgs,
        IReadOnlyList<CExprResult>? preEvaluatedArgs)
    {
        string trampolineName = $"sh_vcall_{ifaceDecl.MangledName}_{slot.MangledSlotName}";
        state.Modular!.GenericVcalls.TryAdd(
            trampolineName,
            new Shard.Backend.C.Modular.GenericVcallTrampoline(
                trampolineName,
                ifaceDecl.MangledName,
                slot.MangledSlotName,
                slot.ReturnType,
                slot.Parameters,
                slot.CapParams,
                slot.UsesCompiler));

        var callArgs = new List<string> { targetVal.Code };
        if (preEvaluatedArgs is not null)
        {
            for (int i = 0; i < preEvaluatedArgs.Count; i++)
            {
                IrType? paramT = i < slot.Parameters.Count ? slot.Parameters[i].Type : null;
                var argVal = paramT is not null ? types.EmitConvert(preamble, fnState, preEvaluatedArgs[i], paramT, indent) : preEvaluatedArgs[i];
                string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
                if (argVal.IsOwned && argVal.Type.ContainsRef)
                    fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
                callArgs.Add(tmp);
            }
        }
        else if (call is not null)
        {
            EmitHoistedArgs(call, slot.Parameters, preamble, scope, fnState, indent, callArgs);
        }

        AppendCapabilities(slot.CapParams, callArgs, preamble, scope, fnState, indent);
        if (slot.UsesCompiler)
            AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerCompilerArgs);

        return EmitInvoke(trampolineName, callArgs, slot.ReturnType, checkUnwind: true, preamble, fnState, indent);
    }

    public CExprResult EmitImplInstanceCall(
        CallExpr call,
        CExprResult targetVal,
        IrImplType implType,
        string methodName,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var irImpl = Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey);
        if (irImpl is null)
            return new CExprResult("", IrType.Void, false);

        var m = FindImplMethod(irImpl, call, methodName, scope);
        if (m is not null)
        {
            var callArgs = new List<string> { $"(void*){targetVal.Code}" };
            EmitHoistedArgs(call, m.Parameters, preamble, scope, fnState, indent, callArgs);
            AppendCapabilities(m.CapParams, callArgs, preamble, scope, fnState, indent);
            if (m.UsesCompiler)
                AppendCompilerHiddenArgs(call, callArgs, preamble, fnState, indent, forwardCallerArgs: false);
            return EmitInvoke(m.MangledName, callArgs, m.ReturnType, m.MayPanic, preamble, fnState, indent);
        }

        var ifaceVal = types.EmitConvert(preamble, fnState, targetVal, irImpl.InterfaceType, indent, consumeOwnership: false);
        return EmitInterfaceMethodCall(call, ifaceVal, irImpl.InterfaceType, methodName, preamble, scope, fnState, indent);
    }

    private IrImplMethodDecl? FindImplMethod(IrImplDecl irImpl, CallExpr call, string methodName, CEmitterScope scope)
    {
        var resolvedDecl = Symbols.GetResolvedCallTarget(call);
        var mTypeArgs = resolvedDecl is not null ? calls.ResolveCallTypeArgs(call, resolvedDecl, scope) : [];
        string argsKey = IrProgram.FormatTypeArgsKey(mTypeArgs);

        return (resolvedDecl is not null
                ? irImpl.Methods.FirstOrDefault(x =>
                    (ReferenceEquals(x.Decl, resolvedDecl) || (x.InterfaceMethodDecl is not null && ReferenceEquals(x.InterfaceMethodDecl, resolvedDecl)))
                    && IrProgram.FormatTypeArgsKey(x.MethodTypeArgs) == argsKey)
                : null)
            ?? irImpl.Methods.FirstOrDefault(x =>
                x.MethodName == methodName
                && x.Parameters.Count == call.Arguments.Count
                && IrProgram.FormatTypeArgsKey(x.MethodTypeArgs) == argsKey)
            ?? irImpl.Methods.FirstOrDefault(x => x.MethodName == methodName && x.Parameters.Count == call.Arguments.Count);
    }

    public void EmitHoistedArgs(
        CallExpr call,
        IReadOnlyList<IrParam> parameters,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        List<string> callArgs,
        Func<int, IrParam, bool>? allowScopedOverride = null)
    {
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            var param = i < parameters.Count ? parameters[i] : null;
            bool allowScoped = param is not null
                && (allowScopedOverride?.Invoke(i, param) ?? param.Type is IrFunctionType { IsScoped: true });
            AppendHoistedArg(call.Arguments[i], param?.Type, allowScoped, preamble, scope, fnState, indent, callArgs);
        }
    }

    private void AppendHoistedArg(
        Expr argExpr,
        IrType? paramT,
        bool allowScoped,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        List<string> callArgs)
    {
        var argVal = calls.ExprEmitter.EmitExpr(argExpr, preamble, scope, fnState, indent, paramT, allowScopedLambda: allowScoped);
        if (paramT is not null)
            argVal = types.EmitConvert(preamble, fnState, argVal, paramT, indent);
        string tmp = types.HoistToTemp(preamble, fnState, argVal, indent);
        if (argVal.IsOwned && argVal.Type.ContainsRef)
            fnState.PushCleanup(tmp, argVal.Type, isTemp: true);
        callArgs.Add(tmp);
    }

    private void AppendCapabilities(
        IReadOnlyList<IrCapParam> capParams,
        List<string> callArgs,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        foreach (var cap in capParams)
            callArgs.Add(calls.ResolveCapabilityExpr(cap.CapabilityKey, cap.InterfaceType, scope, preamble, fnState, indent));
    }

    private CExprResult EmitInvoke(
        string calleeExpr,
        List<string> callArgs,
        IrType returnType,
        bool checkUnwind,
        StringBuilder preamble,
        CFunctionState fnState,
        int indent)
    {
        string invoke = $"{calleeExpr}({string.Join(", ", callArgs)})";
        if (returnType is IrVoidType)
        {
            CEmissionState.AppendLine(preamble, indent, $"{invoke};");
            if (fnState.UnwindEnabled && checkUnwind)
                calls.EmitUnwindReturn(preamble, fnState, indent);
            return new CExprResult("", IrType.Void, false);
        }

        string retTmp = fnState.NextTemp("ret");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(returnType)} {retTmp} = {invoke};");
        CEmissionState.AppendLine(preamble, indent, $"(void){retTmp};");
        if (fnState.UnwindEnabled && checkUnwind)
            calls.EmitUnwindReturn(preamble, fnState, indent);
        return new CExprResult(retTmp, returnType, returnType.ContainsRef);
    }

    public void AppendCompilerHiddenArgs(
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
}
