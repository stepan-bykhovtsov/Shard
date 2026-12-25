using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.Monomorphization;

/// <summary>
/// Walks static, member, direct, ambient, and concurrency call expressions during monomorphization,
/// registering call graph edges, generic slots, and direct compiler/panic effects.
/// </summary>
internal sealed class CallWalker(MonomorphizerState state)
{
    private ISymbolTable Symbols => state.Symbols;
    private IrProgram Program => state.Program;

    public void WalkCallExpr(CallExpr call, BodyContext ctx)
    {
        var resolvedTarget = Symbols.GetResolvedCallTarget(call);
        if (call.Callee is IdentifierExpr { Name: "panic" })
            Program.MarkDirectPanic(ctx.Owner);

        switch (call.Callee)
        {
            case StaticAccessExpr sa:
                HandleStaticCall(call, sa, resolvedTarget, ctx);
                break;
            case MemberAccessExpr ma:
                HandleMemberCall(call, ma, resolvedTarget, ctx);
                break;
            case ImplRefExpr implRef:
                state.Body.WalkExpr(implRef, ctx);
                break;
            case IdentifierExpr id:
                HandleDirectCall(call, id.Name, null, resolvedTarget, ctx);
                break;
            case GenericRefExpr gen:
                HandleDirectCall(call, gen.Name, gen.TypeArgs, resolvedTarget, ctx);
                break;
            case QualifiedRefExpr qr when resolvedTarget is not null:
                RegisterDirectFn(ctx, resolvedTarget, state.ResolveCallTypeArgs(call, null, ctx.TypeMap));
                break;
            default:
                state.Body.WalkExpr(call.Callee, ctx);
                break;
        }

        foreach (var arg in call.Arguments)
            state.Body.WalkExpr(arg, ctx);
    }

    private void HandleStaticCall(CallExpr call, StaticAccessExpr sa, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        state.Body.WalkExpr(sa.Target, ctx);

        if (TryHandleEnumValuesCall(sa, ctx)
            || TryHandleRawArrayStaticCall(call, sa, ctx)
            || TryHandleConcurrencyStaticCall(call, sa, ctx)
            || TryHandleBytesStaticCall(call, sa, ctx))
        {
            return;
        }

        RecordExpectActionLambda(call, sa);

        if (CheckAmbientStaticAccess(sa, ctx))
        {
            HandleCompilerStaticEffect(call, sa, ctx);
            return;
        }

        HandleStaticLibraryCall(call, sa, resolvedTarget, ctx);
    }

    private bool TryHandleEnumValuesCall(StaticAccessExpr sa, BodyContext ctx)
    {
        if (sa.MemberName != "values"
            || Symbols.GetResolvedExprSymbol(sa.Target) is not { } enumSym
            || !Symbols.Enums.ContainsKey(enumSym))
        {
            return false;
        }
        state.EnqueueEnumValuesList(enumSym, ctx.Depth);
        return true;
    }

    private bool TryHandleRawArrayStaticCall(CallExpr call, StaticAccessExpr sa, BodyContext ctx)
    {
        if (sa.Target is not IdentifierExpr rawId || !Symbols.IsRawArrayName(Symbols.GetResolvedExprSymbol(rawId) ?? rawId.Name))
            return false;
        Program.MarkDirectPanic(ctx.Owner);
        if (state.ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap) is [var elemIr])
        {
            var actualElem = sa.MemberName == "alloc" ? IrTypeConverter.MakeOption(elemIr) : elemIr;
            state.RecordType(IrTypeConverter.MakeRawArray(actualElem), ctx.Depth);
        }
        return true;
    }

    private bool TryHandleConcurrencyStaticCall(CallExpr call, StaticAccessExpr sa, BodyContext ctx)
    {
        string saTargetKey = Symbols.GetResolvedExprSymbol(sa.Target) ?? (sa.Target as IdentifierExpr)?.Name ?? "";
        string saShort = ModulePathHelper.ShortName(saTargetKey);
        if (saShort is not ("Channel" or "Shared" or "Cancellation") || !IrMonomorphizer.IsStdConcurrencyKey(saTargetKey))
            return false;
        HandleConcurrencyStaticCall(call, sa, saShort, ctx);
        return true;
    }

    private bool TryHandleBytesStaticCall(CallExpr call, StaticAccessExpr sa, BodyContext ctx)
    {
        string saTargetKey = Symbols.GetResolvedExprSymbol(sa.Target) ?? (sa.Target as IdentifierExpr)?.Name ?? "";
        string saShort = ModulePathHelper.ShortName(saTargetKey);
        if (saShort is not ("Bytes" or "ByteBuffer") || !IrMonomorphizer.IsStdBytesKey(saTargetKey))
            return false;

        if (Symbols.FindBuiltinInterfaceKey("Bytes") is { } bytesKey && IrMonomorphizer.IsStdBytesKey(bytesKey))
        {
            var bytesIr = IrTypeConverter.MakeInterface(bytesKey, []);
            state.Types.EnqueueInterface(bytesKey, [], ctx.Depth);
            if (saShort == "Bytes" && sa.MemberName == "fromHex")
                state.RecordType(IrTypeConverter.MakeOption(bytesIr), ctx.Depth);
        }
        if (saShort == "ByteBuffer" && Symbols.FindBuiltinInterfaceKey("ByteBuffer") is { } bbKey && IrMonomorphizer.IsStdBytesKey(bbKey))
        {
            state.Types.EnqueueInterface(bbKey, [], ctx.Depth);
            if (sa.MemberName == "withCapacity")
                Program.MarkDirectPanic(ctx.Owner);
        }
        _ = call;
        return true;
    }

    private void RecordExpectActionLambda(CallExpr call, StaticAccessExpr sa)
    {
        if (sa.MemberName == "expect"
            && call.Arguments is [LambdaExpr actionLambda]
            && sa.Target is IdentifierExpr expectId
            && ModulePathHelper.ShortName(Symbols.GetResolvedExprSymbol(expectId) ?? expectId.Name) == "Expect")
        {
            Program.ExpectActionLambdas.Add(actionLambda);
        }
    }

    private void HandleCompilerStaticEffect(CallExpr call, StaticAccessExpr sa, BodyContext ctx)
    {
        if (!state.IsCompilerTarget(sa.Target))
            return;
        if (sa.MemberName is "getMyArgumentName" or "getMyArgumentExpression")
        {
            Program.MarkDirectCompilerUse(ctx.Owner);
        }
        else if (sa.MemberName == "getTypeName" && state.ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap) is [var tnArg])
        {
            RecordTypeNameArg(tnArg, ctx.Depth);
        }
    }

    private void HandleStaticLibraryCall(CallExpr call, StaticAccessExpr sa, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        var lib = Symbols.ResolveStaticLibrary(sa.Target);
        if (lib is null)
            return;
        string libKey = Symbols.GetCanonicalKey(lib);
        var method = resolvedTarget ?? Symbols.FindLibraryMethod(lib, sa.MemberName);
        if (method is null)
            return;

        var typeArgs = state.ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap);
        var irFn = state.Types.EnqueueLibraryMethod(libKey, method, typeArgs, ctx.TypeMap, ctx.Depth);
        if (irFn is not null)
        {
            Program.RegisterDirectCall(ctx.Owner, irFn);
        }
        else if (MonomorphizerState.IsIntrinsicMethod(method)
            && (ModulePathHelper.ShortName(libKey) == "String"
                || (ModulePathHelper.ShortName(libKey) == "Math" && sa.MemberName == "clamp")))
        {
            Program.MarkDirectPanic(ctx.Owner);
        }
    }

    private void HandleMemberCall(CallExpr call, MemberAccessExpr ma, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        if (ma.Target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr
            && Symbols.GetResolvedExprSymbol(ma.Target) is { } maSym
            && Symbols.Unions.ContainsKey(maSym))
        {
            state.RecordType(IrTypeConverter.FromShardType(state.ResolveExprShardType(call, ctx), ctx.TypeMap, Symbols, defaultFunctionScoped: false), ctx.Depth);
            state.Body.WalkExpr(ma.Target, ctx);
            return;
        }

        state.Body.WalkExpr(ma.Target, ctx);
        var targetIr = IrTypeConverter.FromShardType(state.ResolveExprShardType(ma.Target, ctx), null, Symbols);
        if (targetIr is IrOptionType opt)
            targetIr = opt.InnerType;

        if (TryHandleIntrinsicMemberCall(ma.MemberName, targetIr, ctx))
            return;

        var methodTypeArgs = state.ResolveCallTypeArgs(call, ma.TypeArgs, ctx.TypeMap);
        if (targetIr is IrInterfaceType ifaceIr)
        {
            HandleInterfaceMemberEffects(call, ma.MemberName, ifaceIr, methodTypeArgs, ctx);
            RegisterInterfaceMemberCall(ma.MemberName, ifaceIr, methodTypeArgs, resolvedTarget, ctx);
            if (IrMonomorphizer.IsStdBytesKey(ifaceIr.BaseCanonicalKey)
                && ModulePathHelper.ShortName(ifaceIr.BaseCanonicalKey) is "Bytes" or "ByteBuffer"
                && ma.MemberName is "get" or "set" or "slice" or "sliceFrom" or "drainPrefix")
            {
                Program.MarkDirectPanic(ctx.Owner);
            }
            if (IrMonomorphizer.IsStdNetKey(ifaceIr.BaseCanonicalKey)
                && ModulePathHelper.ShortName(ifaceIr.BaseCanonicalKey) == "TcpStream"
                && ma.MemberName is "read" or "readExact")
            {
                Program.MarkDirectPanic(ctx.Owner);
            }
        }
        else if (targetIr is IrImplType implIr && Program.ImplsByKey.TryGetValue(implIr.CanonicalKey, out var irImplDecl))
        {
            HandleImplMemberCall(call, ma.MemberName, irImplDecl, methodTypeArgs, resolvedTarget, ctx);
        }
    }

    private bool TryHandleIntrinsicMemberCall(string memberName, IrType targetIr, BodyContext ctx)
    {
        if (targetIr is IrRawArrayType)
        {
            if (memberName is "get" or "set")
                Program.MarkDirectPanic(ctx.Owner);
            return true;
        }
        if (targetIr is IrStringType)
        {
            if (memberName is "get" or "charAt" or "substring" or "substringFrom" or "remove" or "insert")
                Program.MarkDirectPanic(ctx.Owner);
            else if (memberName is "split" or "splitChar" or "splitLines")
                state.Types.EnqueueListEmptyForElem(IrType.String, ctx.Depth);
            else if (memberName == "toChars")
                state.Types.EnqueueListEmptyForElem(IrType.Char, ctx.Depth);
            return true;
        }
        return false;
    }

    private void HandleInterfaceMemberEffects(
        CallExpr call,
        string memberName,
        IrInterfaceType targetIface,
        IReadOnlyList<IrType> methodTypeArgs,
        BodyContext ctx)
    {
        string shortKey = ModulePathHelper.ShortName(targetIface.BaseCanonicalKey);
        if (memberName == "runCatchingPanic" && shortKey == "TestRunner")
        {
            Program.UsesUnwind = true;
            if (call.Arguments is [LambdaExpr panicLambda])
                Program.RunCatchingPanicLambdas.Add(panicLambda);
        }

        if (IrMonomorphizer.IsStdConcurrencyKey(targetIface.BaseCanonicalKey))
            HandleConcurrencyMemberCall(call, memberName, shortKey, targetIface.TypeArgs, methodTypeArgs, ctx);

        if (MonomorphizerState.IsCompilerInterface(targetIface.BaseCanonicalKey))
        {
            if (memberName is "getMyArgumentName" or "getMyArgumentExpression")
                Program.MarkDirectCompilerUse(ctx.Owner);
            else if (memberName == "getTypeName" && methodTypeArgs is [var tnArg])
                RecordTypeNameArg(tnArg, ctx.Depth);
        }
    }

    private void HandleConcurrencyMemberCall(
        CallExpr call,
        string memberName,
        string concShort,
        IReadOnlyList<IrType> ifaceTypeArgs,
        IReadOnlyList<IrType> methodTypeArgs,
        BodyContext ctx)
    {
        Program.UsesConcurrency = true;
        switch (concShort)
        {
            case "Async" when memberName == "scope":
                Program.UsesUnwind = true;
                Program.MarkDirectPanic(ctx.Owner);
                state.SeedBuiltinIfPresent("TaskScope");
                if (call.Arguments is [LambdaExpr scopeLambda])
                    Program.AsyncScopeLambdas.Add(scopeLambda);
                break;
            case "Async" when memberName == "sleep":
                state.EnqueueConcurrencyError("CancelledError", ctx.Depth);
                break;
            case "TaskScope" when memberName == "spawn":
                RegisterSpawnCall(call, methodTypeArgs, "Task", isThread: false, ctx);
                break;
            case "Threads" when memberName == "spawn":
                state.EnqueueConcurrencyError("ThreadError", ctx.Depth);
                RegisterSpawnCall(call, methodTypeArgs, "ThreadHandle", isThread: true, ctx);
                break;
            case "ThreadHandle" when memberName == "join" && ifaceTypeArgs is [var joinElem]:
                state.RegisterThreadHandleSupport(joinElem, ctx.Depth);
                break;
            case "Channel":
                if (ifaceTypeArgs is [var chElem])
                    state.RegisterChannelSupport(chElem, ctx.Depth);
                else
                    state.EnqueueConcurrencyError("ChannelError", ctx.Depth);
                break;
            case "Shared" when ifaceTypeArgs is [var shElem]:
                state.RecordType(shElem, ctx.Depth);
                Program.RegisterDeepCopyType(shElem);
                break;
            case "Cancellation" when memberName == "check":
                state.EnqueueConcurrencyError("CancelledError", ctx.Depth);
                break;
        }
    }

    private void RegisterSpawnCall(
        CallExpr call,
        IReadOnlyList<IrType> methodTypeArgs,
        string handleIfaceShort,
        bool isThread,
        BodyContext ctx)
    {
        Program.UsesUnwind = true;
        Program.MarkDirectPanic(ctx.Owner);
        if (call.Arguments is [LambdaExpr lambda])
        {
            (isThread ? Program.ThreadSpawnLambdas : Program.SpawnLambdas).Add(lambda);
            Program.MarkEscaping(lambda);
        }
        if (methodTypeArgs is [var elem])
        {
            state.RecordType(elem, ctx.Depth);
            Program.RegisterDeepCopyType(elem);
            if (Symbols.FindBuiltinInterfaceKey(handleIfaceShort) is { } key)
                state.Types.EnqueueInterface(key, [elem], ctx.Depth);
        }
    }

    private void RegisterInterfaceMemberCall(
        string memberName,
        IrInterfaceType ifaceIr,
        IReadOnlyList<IrType> methodTypeArgs,
        FunctionDecl? resolvedTarget,
        BodyContext ctx)
    {
        state.Types.EnqueueInterface(ifaceIr.BaseCanonicalKey, ifaceIr.TypeArgs, ctx.Depth);
        var methodDecl = resolvedTarget ?? Symbols.FindMethod(ifaceIr.BaseCanonicalKey, memberName);
        if (methodDecl is null)
            return;

        if (methodDecl.TypeParams is { Count: > 0 } && methodTypeArgs.Count == methodDecl.TypeParams.Count)
        {
            if (state.Impls.AddGenericInterfaceSlot(ifaceIr.CanonicalKey, methodDecl, methodTypeArgs, ctx.Depth) is { } slot)
                Program.RegisterDirectCall(ctx.Owner, slot);
        }
        else if (Program.InterfacesByKey.TryGetValue(ifaceIr.CanonicalKey, out var irIfaceDecl))
        {
            var m = irIfaceDecl.Methods.FirstOrDefault(x => ReferenceEquals(x.Decl, methodDecl) || x.MethodName == memberName);
            if (m is not null)
                Program.RegisterDirectCall(ctx.Owner, m);
        }
    }

    private void HandleImplMemberCall(
        CallExpr call,
        string memberName,
        IrImplDecl irImplDecl,
        IReadOnlyList<IrType> methodTypeArgs,
        FunctionDecl? resolvedTarget,
        BodyContext ctx)
    {
        var ownMethod = irImplDecl.Members.OfType<MemberMethodDecl>()
            .Select(m => m.Method)
            .FirstOrDefault(m => (resolvedTarget is not null && ReferenceEquals(m, resolvedTarget))
                || (m.Name == memberName && m.Parameters.Count == call.Arguments.Count));
        if (ownMethod is not null)
        {
            var mMap = MonomorphizerState.ExtendTypeMap(irImplDecl.TypeMap, ownMethod.TypeParams, methodTypeArgs);
            if (state.Impls.EnqueueImplMethod(irImplDecl, ownMethod, null, methodTypeArgs, mMap, isDelegated: false, null, null, ctx.Depth) is { } irMethod)
                Program.RegisterDirectCall(ctx.Owner, irMethod);
            return;
        }

        if (resolvedTarget is null || irImplDecl.Delegates.Count == 0)
            return;
        foreach (var del in irImplDecl.Delegates)
        {
            if (del.InterfaceType is null)
                continue;
            var delMethods = Symbols.GetAllInterfaceMethods(del.InterfaceType.BaseCanonicalKey);
            if (!delMethods.Any(m => ReferenceEquals(m, resolvedTarget) || (m.Name == memberName && m.Parameters.Count == call.Arguments.Count)))
                continue;

            var delStart = new ShardType.NamedType(del.InterfaceType.BaseCanonicalKey, TypeArgs: MonomorphizerState.IrTypesToShardTypes(del.InterfaceType.TypeArgs));
            var mMap = state.BuildInterfaceOwnerTypeMap(delStart, methodDecl: resolvedTarget) ?? irImplDecl.TypeMap;
            if (state.Impls.EnqueueImplMethod(irImplDecl, resolvedTarget, resolvedTarget, methodTypeArgs, mMap, isDelegated: true, ImplAndSlotMonomorphizer.GetDelegateFieldName(del), null, ctx.Depth) is { } irMethod)
                Program.RegisterDirectCall(ctx.Owner, irMethod);
            break;
        }
    }

    private void HandleDirectCall(
        CallExpr call,
        string name,
        IReadOnlyList<TypeArg>? explicitTypeArgs,
        FunctionDecl? resolvedTarget,
        BodyContext ctx)
    {
        var callTypeArgs = state.ResolveCallTypeArgs(call, explicitTypeArgs, ctx.TypeMap);

        if (ctx.LocalFunctions.TryGetValue(name, out var localFn))
        {
            RegisterLocalFn(ctx, localFn, callTypeArgs);
            return;
        }
        if (TryHandleEnclosingImplCall(name, callTypeArgs, resolvedTarget, ctx)
            || TryHandleEnclosingLibraryCall(name, callTypeArgs, resolvedTarget, ctx))
        {
            return;
        }
        if (resolvedTarget is null)
            return;

        if (Symbols.GetLocalFunctionCsName(resolvedTarget) is not null)
        {
            RegisterLocalFn(ctx, resolvedTarget, callTypeArgs);
            return;
        }

        var ownerLib = Symbols.Libraries.FirstOrDefault(kv =>
            kv.Value.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, resolvedTarget))).Key;
        if (!string.IsNullOrEmpty(ownerLib))
        {
            if (state.Types.EnqueueLibraryMethod(ownerLib, resolvedTarget, callTypeArgs, ctx.TypeMap, ctx.Depth) is { } irLibFn)
                Program.RegisterDirectCall(ctx.Owner, irLibFn);
            return;
        }

        RegisterDirectFn(ctx, resolvedTarget, callTypeArgs);
    }

    private bool TryHandleEnclosingImplCall(string name, IReadOnlyList<IrType> callTypeArgs, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        if (ctx.EnclosingImplKey is null || !Program.ImplsByKey.TryGetValue(ctx.EnclosingImplKey, out var irImpl))
            return false;
        var ownMethod = irImpl.Members.OfType<MemberMethodDecl>()
            .Select(m => m.Method)
            .FirstOrDefault(m => (resolvedTarget is not null && ReferenceEquals(m, resolvedTarget)) || m.Name == name);
        if (ownMethod is null)
            return false;

        var mMap = MonomorphizerState.ExtendTypeMap(irImpl.TypeMap, ownMethod.TypeParams, callTypeArgs);
        if (state.Impls.EnqueueImplMethod(irImpl, ownMethod, null, callTypeArgs, mMap, isDelegated: false, null, null, ctx.Depth) is { } irMethod)
            Program.RegisterDirectCall(ctx.Owner, irMethod);
        return true;
    }

    private bool TryHandleEnclosingLibraryCall(string name, IReadOnlyList<IrType> callTypeArgs, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        if (ctx.EnclosingLibraryKey is null || !Symbols.Libraries.TryGetValue(ctx.EnclosingLibraryKey, out var lib))
            return false;
        var libMethod = lib.Members.OfType<MemberMethodDecl>()
            .Select(m => m.Method)
            .FirstOrDefault(m => (resolvedTarget is not null && ReferenceEquals(m, resolvedTarget)) || m.Name == name);
        if (libMethod is null)
            return false;

        if (state.Types.EnqueueLibraryMethod(ctx.EnclosingLibraryKey, libMethod, callTypeArgs, ctx.TypeMap, ctx.Depth) is { } irLibFn)
            Program.RegisterDirectCall(ctx.Owner, irLibFn);
        return true;
    }

    private void RegisterDirectFn(BodyContext ctx, FunctionDecl fnDecl, IReadOnlyList<IrType> callTypeArgs)
    {
        if (state.Types.EnqueueFunction(fnDecl, callTypeArgs, ctx.TypeMap, ctx.Depth) is { } fn)
            Program.RegisterDirectCall(ctx.Owner, fn);
    }

    private void RegisterLocalFn(BodyContext ctx, FunctionDecl fnDecl, IReadOnlyList<IrType> callTypeArgs)
    {
        if (state.Types.EnqueueFunction(fnDecl, callTypeArgs, ctx.TypeMap, ctx.Depth, isLocalFunction: true, enclosingLocalCtx: ctx) is { } fn)
            Program.RegisterDirectCall(ctx.Owner, fn);
    }

    public bool CheckAmbientStaticAccess(StaticAccessExpr sa, BodyContext ctx)
    {
        if (sa.Target is GenericRefExpr gen)
            return TryRegisterGenericAmbientAccess(gen, ctx);

        if (!state.IsCompilerTarget(sa.Target))
            return false;

        if (Symbols.FindBuiltinInterfaceKey("Compiler") is { } compKey)
        {
            Program.RegisterDirectAmbient(ctx.Owner, compKey);
            state.Ambients.EnqueueAmbient(compKey, ctx.Depth);
        }
        return true;
    }

    private bool TryRegisterGenericAmbientAccess(GenericRefExpr gen, BodyContext ctx)
    {
        string baseName = Symbols.GetResolvedExprSymbol(gen) ?? gen.Name;
        if (ModulePathHelper.ShortName(baseName) is not ("Eq" or "Hash" or "Ord" or "Display" or "Encode" or "Decode"))
            return false;

        var args = gen.TypeArgs.OfType<TypeRefArg>()
            .Select(a => MonomorphizerState.Substitute(ShardType.FromTypeRef(a.Type, Symbols), ctx.TypeMap))
            .ToList();
        if (args.Count != 1 || IrTypeConverter.ContainsUnboundTypeParam(args[0], Symbols))
            return false;

        string key = $"{baseName}<{args[0].AsReadOnly().ToCapabilityKeyWithNullability()}>";
        Program.RegisterDirectAmbient(ctx.Owner, key);
        state.Ambients.EnqueueAmbient(key, ctx.Depth);
        return true;
    }

    private void HandleConcurrencyStaticCall(CallExpr call, StaticAccessExpr sa, string libShort, BodyContext ctx)
    {
        Program.UsesConcurrency = true;
        var typeArgs = state.ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap);
        if (libShort == "Channel" && sa.MemberName is "bounded" or "unbounded")
        {
            if (typeArgs is [var elemIr])
            {
                state.RegisterChannelSupport(elemIr, ctx.Depth);
                if (Symbols.FindBuiltinInterfaceKey("Channel") is { } chKey)
                    state.Types.EnqueueInterface(chKey, [elemIr], ctx.Depth);
            }
            else
            {
                state.EnqueueConcurrencyError("ChannelError", ctx.Depth);
            }
        }
        else if (libShort == "Shared" && sa.MemberName == "of")
        {
            var elemIr = ResolveSharedOfElement(call, typeArgs, ctx);
            if (elemIr is not null)
            {
                state.RecordType(elemIr, ctx.Depth);
                Program.RegisterDeepCopyType(elemIr);
                if (Symbols.FindBuiltinInterfaceKey("Shared") is { } shKey)
                    state.Types.EnqueueInterface(shKey, [elemIr], ctx.Depth);
            }
        }
        else if (libShort == "Cancellation" && sa.MemberName is "create" or "withTimeout")
        {
            state.SeedBuiltinIfPresent("Cancellation");
            state.SeedBuiltinIfPresent(sa.MemberName == "create" ? "CancellationSource" : "Async");
            state.EnqueueConcurrencyError("CancelledError", ctx.Depth);
            state.EnqueueConcurrencyErrorResult(IrType.Void, "CancelledError", ctx.Depth);
        }
    }

    private IrType? ResolveSharedOfElement(CallExpr call, IReadOnlyList<IrType> typeArgs, BodyContext ctx)
    {
        if (typeArgs is [var explicitElem])
            return explicitElem;
        if (call.Arguments.Count == 1)
            return IrTypeConverter.FromShardType(state.ResolveExprShardType(call.Arguments[0], ctx), ctx.TypeMap, Symbols, defaultFunctionScoped: false);
        return null;
    }

    private void RecordTypeNameArg(IrType tnArg, DepthNode depth)
    {
        Program.TypeNamesMap[tnArg.MangledName] = tnArg.DisplayName;
        state.RecordType(tnArg, depth);
    }
}
