using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.Monomorphization;

/// <summary>
/// Monomorphizes named and anonymous implementations, impl methods, delegates, and
/// whole-program generic interface vtable slots.
/// </summary>
internal sealed class ImplAndSlotMonomorphizer(MonomorphizerState state)
{
    private ISymbolTable Symbols => state.Symbols;
    private IrProgram Program => state.Program;

    public IrImplDecl? EnqueueNamedImpl(string implKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!Symbols.Implementations.TryGetValue(implKey, out var implDecl))
            return null;
        if (typeArgs.Count != (implDecl.TypeParams?.Count ?? 0))
            return null;

        var implType = IrTypeConverter.MakeImpl(implKey, typeArgs);
        if (Program.ImplsByKey.TryGetValue(implType.CanonicalKey, out var existing))
            return existing;
        if (!state.CheckDepth($"impl:{implKey}", depth, out var nextDepth))
            return null;

        var typeMap = MonomorphizerState.BuildIrTypeMap(implDecl.TypeParams, typeArgs);
        if (IrTypeConverter.FromTypeRef(implDecl.InterfaceType, typeMap, Symbols) is not IrInterfaceType ifaceType)
            return null;

        var irImpl = new IrImplDecl
        {
            MangledName = implType.MangledName,
            ImplKey = implKey,
            TypeArgs = typeArgs,
            CanonicalKey = implType.CanonicalKey,
            DisplayName = implType.DisplayName,
            InterfaceKey = ifaceType.CanonicalKey,
            InterfaceType = ifaceType,
            SourceDecl = implDecl,
            Members = implDecl.Members,
            IsAnonymous = false,
            IsUseStmtImpl = false,
            TypeMap = typeMap
        };

        RegisterImpl(irImpl, depth);
        state.Worklist.Enqueue(() => PopulateImpl(irImpl, outerCtx: null, nextDepth));
        return irImpl;
    }

    public IrImplDecl CreateAnonymousImpl(
        AnonImplExpr? anonExpr,
        UseStmt? useStmt,
        IrInterfaceType ifaceType,
        IReadOnlyList<MemberDecl> members,
        BodyContext outerCtx)
    {
        bool isUseStmt = useStmt is not null;
        string rawId = $"anon_{state.NextAnonImplId()}";
        string canonical = $"{rawId}:{ifaceType.CanonicalKey}";

        var irImpl = new IrImplDecl
        {
            MangledName = IrMangler.MangleTypeName(isUseStmt ? "uimpl" : "aimpl", canonical),
            ImplKey = rawId,
            TypeArgs = [],
            CanonicalKey = canonical,
            DisplayName = $"{rawId}:{ifaceType.DisplayName}",
            InterfaceKey = ifaceType.CanonicalKey,
            InterfaceType = ifaceType,
            SourceDecl = null,
            Members = members,
            IsAnonymous = true,
            IsUseStmtImpl = isUseStmt,
            SourceAnonExpr = anonExpr,
            SourceUseStmt = useStmt,
            TypeMap = outerCtx.TypeMap,
            EnclosingLibraryKey = outerCtx.EnclosingLibraryKey,
            EnclosingImplKey = outerCtx.EnclosingImplKey,
            EnclosingThisType = outerCtx.EnclosingThisType,
            IsScoped = isUseStmt
        };

        Program.EnclosingLocals[irImpl] = new Dictionary<string, IrScopeLocal>(outerCtx.Locals, StringComparer.Ordinal);
        Program.EnclosingImplMembers[irImpl] = new HashSet<string>(outerCtx.ImplMembers, StringComparer.Ordinal);
        Program.EnclosingCapabilities[irImpl] = outerCtx.Capabilities.ToList();

        if (anonExpr is not null)
            AddToListMap(Program.AnonImplsByExpr, anonExpr, irImpl);
        if (useStmt is not null)
            AddToListMap(Program.UseStmtImplsByStmt, useStmt, irImpl);

        RegisterImpl(irImpl, outerCtx.Depth);
        state.Worklist.Enqueue(() => PopulateImpl(irImpl, outerCtx, outerCtx.Depth));
        return irImpl;
    }

    private void RegisterImpl(IrImplDecl irImpl, DepthNode depth)
    {
        Program.ImplsByKey[irImpl.CanonicalKey] = irImpl;
        Program.ImplsByMangled[irImpl.MangledName] = irImpl;
        Program.Implementations.Add(irImpl);
        Program.TypeNamesMap[irImpl.MangledName] = irImpl.DisplayName;

        state.Types.EnqueueInterface(irImpl.InterfaceType.BaseCanonicalKey, irImpl.InterfaceType.TypeArgs, depth);
        foreach (var closureIfaceKey in state.GetInterfaceInstantiationClosure(irImpl.InterfaceType))
            AddToListMap(Program.ImplsByInterfaceKey, closureIfaceKey, irImpl);
    }

    private void PopulateImpl(IrImplDecl irImpl, BodyContext? outerCtx, DepthNode depth)
    {
        var implMembersSet = new HashSet<string>(StringComparer.Ordinal);
        var implLocals = new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
        var implCaps = new List<IrCapParam>();

        PopulateImplCtorAndUses(irImpl, implMembersSet, implLocals, implCaps, depth);
        var explicitFieldNames = irImpl.Members.OfType<MemberFieldDecl>().Select(m => m.Field.Name).ToHashSet(StringComparer.Ordinal);
        PopulateImplInterfaceFields(irImpl, explicitFieldNames, implMembersSet, implLocals, depth);

        var localFns = outerCtx is not null
            ? new Dictionary<string, FunctionDecl>(outerCtx.LocalFunctions, StringComparer.Ordinal)
            : new Dictionary<string, FunctionDecl>(StringComparer.Ordinal);
        var ctorCtx = new BodyContext(
            irImpl, irImpl.TypeMap, depth, irImpl.CanonicalKey,
            IrTypeConverter.MakeImpl(irImpl.ImplKey, irImpl.TypeArgs),
            irImpl.EnclosingLibraryKey, null, implLocals, implMembersSet, implCaps, localFns);

        PopulateImplMembers(irImpl, explicitFieldNames, implMembersSet, implLocals, ctorCtx, depth);
        PopulateImplMethodsAndDelegates(irImpl, depth);
        AttachExistingSlotsToImpl(irImpl, depth);
    }

    private void PopulateImplCtorAndUses(
        IrImplDecl irImpl,
        HashSet<string> implMembersSet,
        Dictionary<string, IrScopeLocal> implLocals,
        List<IrCapParam> implCaps,
        DepthNode depth)
    {
        if (irImpl.SourceDecl is not { } srcDecl)
            return;

        bool isActionExpectation = IrMonomorphizer.IsDefaultActionExpectation(irImpl);
        var explicitMemberFieldNames = irImpl.Members
            .Select(m => m switch
            {
                MemberFieldDecl mf => mf.Field.Name,
                MemberVarDecl mv => mv.VarDecl.Name,
                _ => null
            })
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal!);

        for (int i = 0; i < srcDecl.ConstructorParams.Count; i++)
        {
            var p = srcDecl.ConstructorParams[i];
            string pName = p.Name ?? $"arg{i}";
            bool isScopedParam = isActionExpectation && pName == "action";
            var pType = IrTypeConverter.FromTypeRef(p.Type, irImpl.TypeMap, Symbols, defaultFunctionScoped: isScopedParam);
            state.RecordType(pType, depth);
            irImpl.CtorParams.Add(new IrParam(pName, pType, p.Type.IsMutable));
            implMembersSet.Add(pName);
            implLocals[pName] = new IrScopeLocal(pName, pType, IsVar: false, p.Type.IsMutable, IsInner: false, IsParam: true);
            if (!explicitMemberFieldNames.Contains(pName))
            {
                irImpl.Fields.Add(new IrField
                {
                    Name = pName,
                    Type = pType,
                    MangledName = IrMangler.MangleFieldName(pName),
                    IsVar = false,
                    IsInner = false,
                    Initializer = null,
                    TypeMap = irImpl.TypeMap,
                    IsScopedField = isScopedParam
                });
            }
        }

        foreach (var dep in srcDecl.UsesDependencies)
        {
            if (IrTypeConverter.FromTypeRef(dep.Type, irImpl.TypeMap, Symbols) is not IrInterfaceType depIface)
                continue;
            state.RecordType(depIface, depth);
            string capName = dep.Alias ?? $"uses_{IrMangler.MangleSegment(depIface.CanonicalKey)}";
            var capParam = new IrCapParam(depIface.CanonicalKey, depIface, dep.Alias, capName, dep.Type.IsMutable, dep.IsInner);
            irImpl.UsesCaps.Add(capParam);
            implCaps.Add(capParam);
            if (dep.Alias is not null)
            {
                implMembersSet.Add(dep.Alias);
                implLocals[dep.Alias] = new IrScopeLocal(dep.Alias, depIface, IsVar: false, dep.Type.IsMutable, dep.IsInner, IsParam: true);
            }
        }
    }

    private void PopulateImplInterfaceFields(
        IrImplDecl irImpl,
        HashSet<string> explicitFieldNames,
        HashSet<string> implMembersSet,
        Dictionary<string, IrScopeLocal> implLocals,
        DepthNode depth)
    {
        var ifaceStart = new ShardType.NamedType(irImpl.InterfaceType.BaseCanonicalKey, TypeArgs: MonomorphizerState.IrTypesToShardTypes(irImpl.InterfaceType.TypeArgs));
        foreach (var ifaceField in Symbols.GetAllInterfaceFields(irImpl.InterfaceType.BaseCanonicalKey))
        {
            var fMap = state.BuildInterfaceOwnerTypeMap(ifaceStart, fieldDecl: ifaceField) ?? irImpl.TypeMap;
            var fType = IrTypeConverter.FromTypeRef(ifaceField.Type, fMap, Symbols, defaultFunctionScoped: false);
            state.RecordType(fType, depth);
            implMembersSet.Add(ifaceField.Name);
            implLocals[ifaceField.Name] = new IrScopeLocal(ifaceField.Name, fType, ifaceField.IsVar, ifaceField.Type.IsMutable, ifaceField.IsInner, IsParam: false);
            if (!explicitFieldNames.Contains(ifaceField.Name) && irImpl.Fields.All(x => x.Name != ifaceField.Name))
            {
                irImpl.Fields.Add(new IrField
                {
                    Name = ifaceField.Name,
                    Type = fType,
                    MangledName = IrMangler.MangleFieldName(ifaceField.Name),
                    IsVar = ifaceField.IsVar,
                    IsInner = ifaceField.IsInner,
                    SourceDecl = ifaceField,
                    TypeMap = fMap,
                    IsInterfaceField = true
                });
            }
        }
    }

    private void PopulateImplMembers(
        IrImplDecl irImpl,
        HashSet<string> explicitFieldNames,
        HashSet<string> implMembersSet,
        Dictionary<string, IrScopeLocal> implLocals,
        BodyContext ctorCtx,
        DepthNode depth)
    {
        var ifaceFieldNames = Symbols.GetAllInterfaceFields(irImpl.InterfaceType.BaseCanonicalKey).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var member in irImpl.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                {
                    var f = mf.Field;
                    var fType = IrTypeConverter.FromTypeRef(f.Type, irImpl.TypeMap, Symbols, defaultFunctionScoped: false);
                    AddImplField(irImpl, implMembersSet, implLocals, f.Name, fType, f.IsVar, f.Type.IsMutable, f.IsInner, f.Initializer, f, null, explicitFieldNames.Contains(f.Name) && ifaceFieldNames.Contains(f.Name), ctorCtx, depth);
                    break;
                }
                case MemberVarDecl mv:
                {
                    var vd = mv.VarDecl;
                    var vType = state.InferVarDeclType(vd, ctorCtx);
                    AddImplField(irImpl, implMembersSet, implLocals, vd.Name, vType, vd.IsVar, vd.IsMutable, vd.IsInner, vd.Initializer, null, vd, false, ctorCtx, depth);
                    break;
                }
                case MemberAssignDecl ma:
                    state.Body.WalkExpr(ma.Value, ctorCtx);
                    break;
                case DelegateAllDecl da:
                    irImpl.Delegates.Add(new IrDelegateSpec(null, irImpl.InterfaceType, da.Target, IsDelegateAll: true));
                    state.Body.WalkExpr(da.Target, ctorCtx);
                    break;
                case DelegateMemberDecl dm:
                    var delIface = IrTypeConverter.FromTypeRef(dm.InterfaceType, irImpl.TypeMap, Symbols) as IrInterfaceType;
                    if (delIface is not null)
                        state.RecordType(delIface, depth);
                    irImpl.Delegates.Add(new IrDelegateSpec(dm.InterfaceType, delIface, dm.Target, IsDelegateAll: false));
                    state.Body.WalkExpr(dm.Target, ctorCtx);
                    break;
                case MemberMethodDecl mm:
                    implMembersSet.Add(mm.Method.Name);
                    break;
            }
        }
    }

    private void AddImplField(
        IrImplDecl irImpl,
        HashSet<string> implMembersSet,
        Dictionary<string, IrScopeLocal> implLocals,
        string name,
        IrType type,
        bool isVar,
        bool isMutable,
        bool isInner,
        Expr? initializer,
        FieldDecl? sourceDecl,
        VarDeclStmt? sourceVarDecl,
        bool isInterfaceField,
        BodyContext ctorCtx,
        DepthNode depth)
    {
        state.RecordType(type, depth);
        implMembersSet.Add(name);
        implLocals[name] = new IrScopeLocal(name, type, isVar, isMutable, isInner, IsParam: false);
        irImpl.Fields.Add(new IrField
        {
            Name = name,
            Type = type,
            MangledName = IrMangler.MangleFieldName(name),
            IsVar = isVar,
            IsInner = isInner,
            Initializer = initializer,
            SourceDecl = sourceDecl,
            SourceVarDecl = sourceVarDecl,
            TypeMap = irImpl.TypeMap,
            IsInterfaceField = isInterfaceField
        });
        if (initializer is not null)
            state.Body.WalkExpr(initializer, ctorCtx);
    }

    private void PopulateImplMethodsAndDelegates(IrImplDecl irImpl, DepthNode depth)
    {
        var ifaceMethods = Symbols.GetAllInterfaceMethods(irImpl.InterfaceType.BaseCanonicalKey).ToList();
        var ifaceShardTarget = new ShardType.NamedType(irImpl.InterfaceType.BaseCanonicalKey, TypeArgs: MonomorphizerState.IrTypesToShardTypes(irImpl.InterfaceType.TypeArgs));
        var explicitContracts = new HashSet<FunctionDecl>(ReferenceEqualityComparer.Instance);
        var explicitMethodNamesAndArity = new HashSet<(string Name, int ParamCount)>();

        foreach (var mm in irImpl.Members.OfType<MemberMethodDecl>())
        {
            var reqMethod = ifaceMethods.FirstOrDefault(m =>
                OverloadResolver.MatchesInterfaceContractForTarget(mm.Method, m, ifaceShardTarget, Symbols));
            if (reqMethod is not null)
                explicitContracts.Add(reqMethod);
            explicitMethodNamesAndArity.Add((mm.Method.Name, mm.Method.Parameters.Count));

            if (mm.Method.TypeParams is not { Count: > 0 })
                EnqueueImplMethod(irImpl, mm.Method, reqMethod, [], irImpl.TypeMap, isDelegated: false, delegateFieldName: null, slotId: null, depth);
        }

        foreach (var del in irImpl.Delegates)
            PopulateDelegatedMethods(irImpl, del, explicitContracts, explicitMethodNamesAndArity, depth);
    }

    private void PopulateDelegatedMethods(
        IrImplDecl irImpl,
        IrDelegateSpec del,
        HashSet<FunctionDecl> explicitContracts,
        HashSet<(string Name, int ParamCount)> explicitMethodNamesAndArity,
        DepthNode depth)
    {
        string? delIfaceBase = del.InterfaceType?.BaseCanonicalKey;
        if (delIfaceBase is null)
            return;

        string delField = GetDelegateFieldName(del);
        var delStart = new ShardType.NamedType(delIfaceBase, TypeArgs: MonomorphizerState.IrTypesToShardTypes(del.InterfaceType!.TypeArgs));
        foreach (var ifaceMethod in Symbols.GetAllInterfaceMethods(delIfaceBase))
        {
            if (ifaceMethod.TypeParams is { Count: > 0 } || !explicitContracts.Add(ifaceMethod))
                continue;
            if (irImpl.Members.OfType<MemberMethodDecl>().Any(mm =>
                OverloadResolver.MatchesInterfaceContractForTarget(mm.Method, ifaceMethod, delStart, Symbols)))
            {
                continue;
            }
            if (explicitMethodNamesAndArity.Contains((ifaceMethod.Name, ifaceMethod.Parameters.Count))
                && !Symbols.GetMethodOverloads(delIfaceBase, ifaceMethod.Name).Skip(1).Any())
            {
                continue;
            }

            var mMap = state.BuildInterfaceOwnerTypeMap(delStart, methodDecl: ifaceMethod) ?? irImpl.TypeMap;
            EnqueueImplMethod(irImpl, ifaceMethod, ifaceMethod, [], mMap, isDelegated: true, delField, slotId: null, depth);
        }
    }

    public static string GetDelegateFieldName(IrDelegateSpec del) =>
        del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType!.CanonicalKey)}";

    public IrImplMethodDecl? EnqueueImplMethod(
        IrImplDecl irImpl,
        FunctionDecl methodDecl,
        FunctionDecl? ifaceMethodDecl,
        IReadOnlyList<IrType> methodTypeArgs,
        IReadOnlyDictionary<string, ShardType> methodTypeMap,
        bool isDelegated,
        string? delegateFieldName,
        string? slotId,
        DepthNode depth)
    {
        string argsKey = IrProgram.FormatTypeArgsKey(methodTypeArgs);
        string dedupKey = $"{irImpl.CanonicalKey}::{methodDecl.Name}::{MonomorphizerState.GetDeclKey(methodDecl)}::{argsKey}";
        if (!state.EnqueuedImplMethods.Add(dedupKey))
            return irImpl.Methods.FirstOrDefault(m => ReferenceEquals(m.Decl, methodDecl) && IrProgram.FormatTypeArgsKey(m.MethodTypeArgs) == argsKey);

        var parameters = state.BuildParams(methodDecl.Parameters, methodTypeMap, depth, defaultFunctionScoped: true);
        var caps = state.BuildCapParams(methodDecl.WithCapabilities, methodTypeMap, depth);
        var retType = IrTypeConverter.FromTypeRef(methodDecl.ReturnType, methodTypeMap, Symbols, defaultFunctionScoped: false);
        state.RecordType(retType, depth);

        string baseMangled = IrMangler.MangleFunctionName(methodDecl.Name, Symbols.GetFunctionMangleInfo(methodDecl), methodTypeArgs, irImpl.MangledName);
        string mangled = baseMangled;
        int ovIdx = 1;
        while (irImpl.Methods.Any(m => m.MangledName == mangled))
            mangled = $"{baseMangled}_ov{ovIdx++}";

        var irMethod = new IrImplMethodDecl
        {
            Decl = methodDecl,
            InterfaceMethodDecl = ifaceMethodDecl,
            MethodName = methodDecl.Name,
            MangledName = mangled,
            MethodTypeArgs = methodTypeArgs,
            TypeMap = methodTypeMap,
            Parameters = parameters,
            CapParams = caps,
            ReturnType = retType,
            IsMutable = methodDecl.IsMutable,
            IsGenericInstance = methodTypeArgs.Count > 0,
            GenericSlotId = slotId,
            IsDelegated = isDelegated,
            DelegateFieldName = delegateFieldName
        };
        irImpl.Methods.Add(irMethod);

        if (methodDecl.WithCapabilities.Any(c => state.IsCompilerTypeRef(c.Type)))
            Program.MarkDirectCompilerUse(irMethod);

        if (!isDelegated && methodDecl.Body is not null)
        {
            var ctx = BuildImplMethodContext(irImpl, irMethod, parameters, caps, methodTypeMap, depth);
            state.Worklist.Enqueue(() => state.Body.WalkFunctionBody(methodDecl.Body, ctx));
        }

        return irMethod;
    }

    private BodyContext BuildImplMethodContext(
        IrImplDecl irImpl,
        IrImplMethodDecl irMethod,
        List<IrParam> parameters,
        List<IrCapParam> caps,
        IReadOnlyDictionary<string, ShardType> methodTypeMap,
        DepthNode depth)
    {
        var locals = new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
        foreach (var f in irImpl.Fields)
            locals[f.Name] = new IrScopeLocal(f.Name, f.Type, f.IsVar, f.Type is IrImplType or IrInterfaceType or IrDataType, f.IsInner, IsParam: false);
        foreach (var p in irImpl.CtorParams)
            locals[p.Name] = new IrScopeLocal(p.Name, p.Type, IsVar: false, p.IsMutable, IsInner: false, IsParam: true);
        foreach (var p in parameters)
            locals[p.Name] = new IrScopeLocal(p.Name, p.Type, IsVar: false, p.IsMutable, IsInner: false, IsParam: true);

        var allCaps = irImpl.UsesCaps.Concat(caps).ToList();
        if (irImpl.IsAnonymous && Program.EnclosingCapabilities.TryGetValue(irImpl, out var encCaps))
            allCaps.AddRange(encCaps);

        var implMembers = new HashSet<string>(irImpl.Fields.Select(f => f.Name)
            .Concat(irImpl.CtorParams.Select(p => p.Name))
            .Concat(irImpl.SourceDecl?.ConstructorParams.Select(p => p.Name).Where(n => n is not null).Cast<string>() ?? [])
            .Concat(irImpl.Members.Select(m => m switch
            {
                MemberFieldDecl mf => mf.Field.Name,
                MemberVarDecl mv => mv.VarDecl.Name,
                MemberMethodDecl mm => mm.Method.Name,
                _ => null
            }).Where(n => n is not null).Cast<string>()), StringComparer.Ordinal);
        if (irImpl.IsAnonymous && Program.EnclosingImplMembers.TryGetValue(irImpl, out var outerMembers))
            implMembers.UnionWith(outerMembers);

        Program.EnclosingLocals[irMethod] = irImpl.IsAnonymous && Program.EnclosingLocals.TryGetValue(irImpl, out var encLocals)
            ? encLocals
            : new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);

        return new BodyContext(
            irMethod, methodTypeMap, depth, irImpl.CanonicalKey,
            new IrImplType(irImpl.ImplKey, irImpl.TypeArgs, irImpl.MangledName),
            irImpl.EnclosingLibraryKey, null, locals, implMembers, allCaps,
            new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));
    }

    public IrGenericSlot? AddGenericInterfaceSlot(
        string ifaceCanonicalKey,
        FunctionDecl methodDecl,
        IReadOnlyList<IrType> methodTypeArgs,
        DepthNode depth)
    {
        if (methodDecl.TypeParams is not { Count: > 0 } tps || methodTypeArgs.Count != tps.Count)
            return null;
        if (!Program.InterfacesByKey.TryGetValue(ifaceCanonicalKey, out var irIface))
            return null;

        string slotId = state.BuildMethodSlotId(methodDecl, methodTypeArgs);
        if (!state.SlotsByInterfaceKey.TryGetValue(ifaceCanonicalKey, out var slotList))
        {
            slotList = [];
            state.SlotsByInterfaceKey[ifaceCanonicalKey] = slotList;
        }

        if (slotList.FirstOrDefault(s => s.SlotId == slotId) is { } existing)
            return existing;
        if (!state.CheckDepth($"slot:{ifaceCanonicalKey}.{methodDecl.Name}", depth, out var nextDepth))
            return null;

        var startNamed = new ShardType.NamedType(irIface.BaseCanonicalKey, TypeArgs: MonomorphizerState.IrTypesToShardTypes(irIface.TypeArgs));
        var ownerMap = state.BuildInterfaceOwnerTypeMap(startNamed, methodDecl: methodDecl) ?? irIface.TypeMap;
        var slotMap = MonomorphizerState.ExtendTypeMap(ownerMap, tps, methodTypeArgs);

        bool isCapturingSpawnSlot = IrMonomorphizer.IsStdConcurrencyKey(irIface.BaseCanonicalKey)
            && methodDecl.Name == "spawn"
            && ModulePathHelper.ShortName(irIface.BaseCanonicalKey) is "TaskScope" or "Threads";
        var parameters = state.BuildParams(methodDecl.Parameters, slotMap, nextDepth, defaultFunctionScoped: !isCapturingSpawnSlot);
        var caps = state.BuildCapParams(methodDecl.WithCapabilities, slotMap, nextDepth);
        var retType = IrTypeConverter.FromTypeRef(methodDecl.ReturnType, slotMap, Symbols, defaultFunctionScoped: false);
        state.RecordType(retType, nextDepth);

        var slot = new IrGenericSlot
        {
            SlotId = slotId,
            InterfaceCanonicalKey = ifaceCanonicalKey,
            MethodName = methodDecl.Name,
            MethodDecl = methodDecl,
            MethodTypeArgs = methodTypeArgs,
            TypeMap = slotMap,
            Parameters = parameters,
            CapParams = caps,
            ReturnType = retType,
            IsMutable = methodDecl.IsMutable,
            MangledSlotName = IrMangler.MangleSlotName(slotId)
        };

        slotList.Add(slot);
        if (irIface.GenericSlots.All(s => s.SlotId != slotId))
            irIface.GenericSlots.Add(slot);

        PropagateGenericSlot(irIface, slot, nextDepth);
        return slot;
    }

    private void PropagateGenericSlot(IrInterfaceDecl irIface, IrGenericSlot slot, DepthNode nextDepth)
    {
        if (MonomorphizerState.IsCompilerInterface(irIface.BaseCanonicalKey)
            && slot.MethodName == "getTypeName"
            && slot.MethodTypeArgs is [var tnArg])
        {
            Program.TypeNamesMap[tnArg.MangledName] = tnArg.DisplayName;
            state.RecordType(tnArg, nextDepth);
        }

        if (Program.ImplsByInterfaceKey.TryGetValue(slot.InterfaceCanonicalKey, out var impls))
        {
            foreach (var impl in impls.ToList())
                AttachSlotToImpl(impl, slot, nextDepth);
        }

        foreach (var otherIface in Program.Interfaces.ToList())
        {
            if (otherIface.CanonicalKey == slot.InterfaceCanonicalKey)
                continue;
            var otherType = new IrInterfaceType(otherIface.BaseCanonicalKey, otherIface.TypeArgs, otherIface.MangledName);
            if (state.GetInterfaceInstantiationClosure(otherType).Contains(slot.InterfaceCanonicalKey)
                && otherIface.GenericSlots.All(s => s.SlotId != slot.SlotId))
            {
                otherIface.GenericSlots.Add(slot);
            }
        }
    }

    public void AttachExistingSlotsToImpl(IrImplDecl irImpl, DepthNode depth)
    {
        foreach (var ifaceKey in state.GetInterfaceInstantiationClosure(irImpl.InterfaceType))
        {
            if (!state.SlotsByInterfaceKey.TryGetValue(ifaceKey, out var slots))
                continue;
            foreach (var slot in slots.ToList())
                AttachSlotToImpl(irImpl, slot, depth);
        }
    }

    private void AttachSlotToImpl(IrImplDecl irImpl, IrGenericSlot slot, DepthNode depth)
    {
        var ifaceStart = new ShardType.NamedType(irImpl.InterfaceType.BaseCanonicalKey, TypeArgs: MonomorphizerState.IrTypesToShardTypes(irImpl.InterfaceType.TypeArgs));
        var implMember = irImpl.Members.OfType<MemberMethodDecl>()
            .Select(m => m.Method)
            .FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForTarget(m, slot.MethodDecl, ifaceStart, Symbols));

        if (implMember is not null)
        {
            var mMap = MonomorphizerState.ExtendTypeMap(irImpl.TypeMap, implMember.TypeParams, slot.MethodTypeArgs);
            EnqueueImplMethod(irImpl, implMember, slot.MethodDecl, slot.MethodTypeArgs, mMap, isDelegated: false, delegateFieldName: null, slotId: slot.SlotId, depth);
            return;
        }

        foreach (var del in irImpl.Delegates)
        {
            if (del.InterfaceType is null || !state.GetInterfaceInstantiationClosure(del.InterfaceType).Contains(slot.InterfaceCanonicalKey))
                continue;
            EnqueueImplMethod(irImpl, slot.MethodDecl, slot.MethodDecl, slot.MethodTypeArgs, slot.TypeMap, isDelegated: true, GetDelegateFieldName(del), slotId: slot.SlotId, depth);
            return;
        }
    }

    private static void AddToListMap<TKey, TVal>(Dictionary<TKey, List<TVal>> map, TKey key, TVal value) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(value);
    }
}
