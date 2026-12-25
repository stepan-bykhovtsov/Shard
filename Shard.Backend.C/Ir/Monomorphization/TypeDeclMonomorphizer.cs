using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir.Monomorphization;

/// <summary>
/// Monomorphizes interfaces, data structs, enums, unions, errors, libraries, and functions.
/// </summary>
internal sealed class TypeDeclMonomorphizer(MonomorphizerState state)
{
    private ISymbolTable Symbols => state.Symbols;
    private IrProgram Program => state.Program;

    public IrInterfaceDecl? EnqueueInterface(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!Symbols.Interfaces.TryGetValue(baseKey, out var ifaceDecl))
            return null;
        if (Symbols.IsRawArrayName(baseKey) || Symbols.IsRawArraysName(baseKey))
            return null;
        if (typeArgs.Count != (ifaceDecl.TypeParams?.Count ?? 0))
            return null;

        var ifaceType = IrTypeConverter.MakeInterface(baseKey, typeArgs);
        if (Program.InterfacesByKey.TryGetValue(ifaceType.CanonicalKey, out var existing))
            return existing;
        if (!state.CheckDepth($"iface:{baseKey}", depth, out var nextDepth))
            return null;

        var irIface = new IrInterfaceDecl
        {
            BaseCanonicalKey = baseKey,
            TypeArgs = typeArgs,
            CanonicalKey = ifaceType.CanonicalKey,
            MangledName = ifaceType.MangledName,
            DisplayName = ifaceType.DisplayName,
            Decl = ifaceDecl,
            IsLibrary = ifaceDecl.IsLibrary,
            TypeMap = MonomorphizerState.BuildIrTypeMap(ifaceDecl.TypeParams, typeArgs)
        };

        Program.InterfacesByKey[irIface.CanonicalKey] = irIface;
        Program.InterfacesByMangled[irIface.MangledName] = irIface;
        Program.Interfaces.Add(irIface);
        Program.TypeNamesMap[irIface.MangledName] = irIface.DisplayName;

        RegisterConcurrencyInterfaceSupport(baseKey, typeArgs, nextDepth);
        RegisterStdIntrinsicInterfaceSupport(baseKey, typeArgs, nextDepth);
        state.Worklist.Enqueue(() => PopulateInterface(irIface, nextDepth));
        return irIface;
    }

    private void RegisterConcurrencyInterfaceSupport(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!IrMonomorphizer.IsStdConcurrencyKey(baseKey) || typeArgs is not [var concElem])
            return;
        string concShort = ModulePathHelper.ShortName(baseKey);
        if (concShort is not ("Channel" or "Shared" or "Task" or "ThreadHandle"))
            return;

        Program.UsesConcurrency = true;
        state.RecordType(concElem, depth);
        Program.RegisterDeepCopyType(concElem);
        if (concShort == "Channel")
            state.RegisterChannelSupport(concElem, depth);
        else if (concShort == "ThreadHandle")
            state.RegisterThreadHandleSupport(concElem, depth);
    }

    private void RegisterStdIntrinsicInterfaceSupport(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (typeArgs.Count != 0)
            return;
        string shortName = ModulePathHelper.ShortName(baseKey);

        if (IrMonomorphizer.IsStdBytesKey(baseKey) && shortName is "Bytes" or "ByteBuffer")
        {
            if (shortName == "Bytes")
            {
                state.RecordType(IrTypeConverter.MakeRawArray(IrType.UInt8), depth);
                state.RecordType(IrTypeConverter.MakeOption(IrType.UInt8), depth);
                state.RecordType(IrTypeConverter.MakeOption(IrType.Int64), depth);
                state.RecordType(IrTypeConverter.MakeOption(IrType.UInt16), depth);
                state.RecordType(IrTypeConverter.MakeOption(IrType.UInt32), depth);
                state.RecordType(IrTypeConverter.MakeOption(IrType.UInt64), depth);
                if (Symbols.Errors.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdBytesKey(k) && ModulePathHelper.ShortName(k) == "Utf8Error") is { } uErr)
                    EnqueueError(uErr, depth);
            }
            else if (Symbols.FindBuiltinInterfaceKey("Bytes") is { } bytesKey && IrMonomorphizer.IsStdBytesKey(bytesKey))
            {
                EnqueueInterface(bytesKey, [], depth);
            }
            return;
        }

        if (IrMonomorphizer.IsStdEnvKey(baseKey) && shortName == "Env")
        {
            EnqueueListEmptyForElem(IrType.String, depth);
            state.EnqueueMapEmptyFor(IrType.String, IrType.String, depth);
            if (Symbols.Enums.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdEnvKey(k) && ModulePathHelper.ShortName(k) == "OsKind") is { } osK)
                EnqueueEnum(osK, depth);
            if (Symbols.Enums.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdEnvKey(k) && ModulePathHelper.ShortName(k) == "ArchKind") is { } archK)
                EnqueueEnum(archK, depth);
            return;
        }

        if (IrMonomorphizer.IsStdNetKey(baseKey) && shortName is "Net" or "TcpListener" or "TcpStream")
        {
            if (Symbols.FindBuiltinInterfaceKey("Bytes") is { } bytesKey && IrMonomorphizer.IsStdBytesKey(bytesKey))
                EnqueueInterface(bytesKey, [], depth);
            if (Symbols.FindBuiltinInterfaceKey("Cancellation") is { } cancelKey)
                EnqueueInterface(cancelKey, [], depth);
            if (Symbols.Errors.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdNetKey(k) && ModulePathHelper.ShortName(k) == "NetError") is { } nErr)
                EnqueueError(nErr, depth);
            if (Symbols.DataTypes.Keys.FirstOrDefault(k => IrMonomorphizer.IsStdNetKey(k) && ModulePathHelper.ShortName(k) == "SocketAddr") is { } sAddr)
                EnqueueData(sAddr, [], depth);
            if (shortName == "Net")
            {
                EnqueueListEmptyForElem(IrType.String, depth);
                if (Symbols.FindBuiltinInterfaceKey("TcpListener") is { } lKey && IrMonomorphizer.IsStdNetKey(lKey))
                    EnqueueInterface(lKey, [], depth);
                if (Symbols.FindBuiltinInterfaceKey("TcpStream") is { } sKey && IrMonomorphizer.IsStdNetKey(sKey))
                    EnqueueInterface(sKey, [], depth);
            }
            else if (shortName == "TcpListener")
            {
                if (Symbols.FindBuiltinInterfaceKey("TcpStream") is { } sKey && IrMonomorphizer.IsStdNetKey(sKey))
                    EnqueueInterface(sKey, [], depth);
            }
        }
    }

    private void PopulateInterface(IrInterfaceDecl irIface, DepthNode depth)
    {
        foreach (var baseRef in irIface.Decl.BaseInterfaces)
        {
            if (IrTypeConverter.FromTypeRef(baseRef, irIface.TypeMap, Symbols) is IrInterfaceType baseIr)
            {
                irIface.BaseInterfaces.Add(baseIr);
                EnqueueInterface(baseIr.BaseCanonicalKey, baseIr.TypeArgs, depth);
            }
        }

        var startNamed = new ShardType.NamedType(irIface.BaseCanonicalKey, TypeArgs: MonomorphizerState.IrTypesToShardTypes(irIface.TypeArgs));
        PopulateInterfaceFields(irIface, startNamed, depth);
        PopulateInterfaceMethods(irIface, startNamed, depth);
        AttachPendingSlotsToInterface(irIface, depth);
    }

    private void PopulateInterfaceFields(IrInterfaceDecl irIface, ShardType.NamedType startNamed, DepthNode depth)
    {
        foreach (var field in Symbols.GetAllInterfaceFields(irIface.BaseCanonicalKey))
        {
            var fieldTypeMap = state.BuildInterfaceOwnerTypeMap(startNamed, fieldDecl: field) ?? irIface.TypeMap;
            var fieldType = IrTypeConverter.FromTypeRef(field.Type, fieldTypeMap, Symbols, defaultFunctionScoped: false);
            state.RecordType(fieldType, depth);

            irIface.Fields.Add(new IrInterfaceFieldSlot
            {
                Name = field.Name,
                Type = fieldType,
                IsVar = field.IsVar,
                GetterSlotName = IrMangler.MangleSlotName($"get_{field.Name}"),
                SetterSlotName = field.IsVar ? IrMangler.MangleSlotName($"set_{field.Name}") : null,
                Decl = field
            });
        }
    }

    private void PopulateInterfaceMethods(IrInterfaceDecl irIface, ShardType.NamedType startNamed, DepthNode depth)
    {
        var usedSlotNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in Symbols.GetAllInterfaceMethods(irIface.BaseCanonicalKey))
        {
            if (method.TypeParams is { Count: > 0 })
                continue;

            var methodTypeMap = state.BuildInterfaceOwnerTypeMap(startNamed, methodDecl: method) ?? irIface.TypeMap;
            var parameters = state.BuildParams(method.Parameters, methodTypeMap, depth, defaultFunctionScoped: true);
            var caps = state.BuildCapParams(method.WithCapabilities, methodTypeMap, depth);
            var retType = IrTypeConverter.FromTypeRef(method.ReturnType, methodTypeMap, Symbols, defaultFunctionScoped: false);
            state.RecordType(retType, depth);

            string baseSlotId = state.BuildMethodSlotId(method, []);
            string slotName = IrMangler.MangleSlotName(baseSlotId);
            int dupIdx = 1;
            while (!usedSlotNames.Add(slotName))
                slotName = IrMangler.MangleSlotName($"{baseSlotId}_d{dupIdx++}");

            var irMethod = new IrInterfaceMethodDecl
            {
                Decl = method,
                MethodName = method.Name,
                MangledSlotName = slotName,
                Parameters = parameters,
                CapParams = caps,
                ReturnType = retType,
                IsMutable = method.IsMutable,
                InterfaceTypeMap = methodTypeMap
            };
            irIface.Methods.Add(irMethod);

            if (MonomorphizerState.IsCompilerInterface(irIface.BaseCanonicalKey)
                && method.Name is "getMyArgumentName" or "getMyArgumentExpression")
            {
                Program.MarkDirectCompilerUse(irMethod);
            }
        }
    }

    private void AttachPendingSlotsToInterface(IrInterfaceDecl irIface, DepthNode depth)
    {
        var ifaceType = new IrInterfaceType(irIface.BaseCanonicalKey, irIface.TypeArgs, irIface.MangledName);
        foreach (var closureKey in state.GetInterfaceInstantiationClosure(ifaceType))
        {
            if (!state.SlotsByInterfaceKey.TryGetValue(closureKey, out var pendingSlots))
                continue;
            foreach (var slot in pendingSlots)
            {
                if (irIface.GenericSlots.All(s => s.SlotId != slot.SlotId))
                    irIface.GenericSlots.Add(slot);
            }
        }

        if (Program.ImplsByInterfaceKey.TryGetValue(irIface.CanonicalKey, out var impls))
        {
            foreach (var impl in impls.ToList())
                state.Impls.AttachExistingSlotsToImpl(impl, depth);
        }
    }

    public IrDataDecl? EnqueueData(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!Symbols.DataTypes.TryGetValue(baseKey, out var dataDecl))
            return null;
        if (typeArgs.Count != (dataDecl.TypeParams?.Count ?? 0))
            return null;

        var dataType = IrTypeConverter.MakeData(baseKey, typeArgs);
        if (Program.DataByKey.TryGetValue(dataType.CanonicalKey, out var existing))
            return existing;
        if (!state.CheckDepth($"data:{baseKey}", depth, out var nextDepth))
            return null;

        var irData = new IrDataDecl
        {
            BaseCanonicalKey = baseKey,
            TypeArgs = typeArgs,
            CanonicalKey = dataType.CanonicalKey,
            MangledName = dataType.MangledName,
            DisplayName = dataType.DisplayName,
            Decl = dataDecl,
            TypeMap = MonomorphizerState.BuildIrTypeMap(dataDecl.TypeParams, typeArgs)
        };

        Program.DataByKey[irData.CanonicalKey] = irData;
        Program.DataByMangled[irData.MangledName] = irData;
        Program.DataTypes.Add(irData);
        Program.TypeNamesMap[irData.MangledName] = irData.DisplayName;

        state.Worklist.Enqueue(() => PopulateData(irData, nextDepth));
        return irData;
    }

    private void PopulateData(IrDataDecl irData, DepthNode depth)
    {
        bool hasRef = false;
        var ctx = MonomorphizerState.CreateMinimalContext(irData, irData.TypeMap, depth);
        foreach (var field in irData.Decl.Fields)
        {
            var fieldType = IrTypeConverter.FromTypeRef(field.Type, irData.TypeMap, Symbols, defaultFunctionScoped: false);
            state.RecordType(fieldType, depth);
            if (fieldType.ContainsRef)
                hasRef = true;

            irData.Fields.Add(new IrField
            {
                Name = field.Name,
                Type = fieldType,
                MangledName = IrMangler.MangleFieldName(field.Name),
                IsVar = field.IsVar,
                IsInner = field.IsInner,
                Initializer = field.Initializer,
                SourceDecl = field,
                TypeMap = irData.TypeMap
            });

            if (field.Initializer is not null)
                state.Body.WalkExpr(field.Initializer, ctx);
        }
        irData.HasRefFields = hasRef;
    }

    public IrEnumDecl? EnqueueEnum(string enumKey, DepthNode depth)
    {
        if (!Symbols.Enums.TryGetValue(enumKey, out var enumDecl))
            return null;
        if (Program.EnumsByKey.TryGetValue(enumKey, out var existing))
            return existing;

        var enumType = IrTypeConverter.MakeEnum(enumKey, Symbols);
        IrType? valType = enumDecl.ValueType is not null
            ? IrTypeConverter.FromTypeRef(enumDecl.ValueType, null, Symbols, defaultFunctionScoped: false)
            : null;
        var irEnum = new IrEnumDecl
        {
            CanonicalKey = enumKey,
            MangledName = enumType.MangledName,
            DisplayName = enumType.DisplayName,
            Decl = enumDecl,
            EnumType = enumType,
            ValueType = valType
        };
        for (int i = 0; i < enumDecl.Variants.Count; i++)
            irEnum.Variants.Add((enumDecl.Variants[i].Name, i, enumDecl.Variants[i].Value));

        Program.EnumsByKey[enumKey] = irEnum;
        Program.Enums.Add(irEnum);
        Program.TypeNamesMap[irEnum.MangledName] = irEnum.DisplayName;
        state.RecordType(IrTypeConverter.MakeOption(enumType), depth);
        if (valType is not null)
            state.RecordType(valType, depth);
        return irEnum;
    }

    public IrUnionDecl? EnqueueUnion(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!Symbols.Unions.TryGetValue(baseKey, out var unionDecl))
            return null;
        if (typeArgs.Count != (unionDecl.TypeParams?.Count ?? 0))
            return null;

        var unionType = IrTypeConverter.MakeUnion(baseKey, typeArgs, Symbols);
        if (Program.UnionsByKey.TryGetValue(unionType.CanonicalKey, out var existing))
            return existing;
        if (!state.CheckDepth($"union:{baseKey}", depth, out var nextDepth))
            return null;

        var irUnion = new IrUnionDecl
        {
            BaseCanonicalKey = baseKey,
            TypeArgs = typeArgs,
            CanonicalKey = unionType.CanonicalKey,
            MangledName = unionType.MangledName,
            DisplayName = unionType.DisplayName,
            Decl = unionDecl,
            TypeMap = MonomorphizerState.BuildIrTypeMap(unionDecl.TypeParams, typeArgs),
            IsHeap = unionType.IsHeap,
            HasRefFields = unionType.HasRefFields
        };
        Program.UnionsByKey[irUnion.CanonicalKey] = irUnion;
        Program.UnionsByMangled[irUnion.MangledName] = irUnion;
        Program.Unions.Add(irUnion);
        Program.TypeNamesMap[irUnion.MangledName] = irUnion.DisplayName;

        state.Worklist.Enqueue(() => PopulateUnion(irUnion, nextDepth));
        return irUnion;
    }

    private void PopulateUnion(IrUnionDecl irUnion, DepthNode depth)
    {
        bool anyRef = PopulateVariants(irUnion.CanonicalKey, "unv", irUnion.Decl.Variants, irUnion.TypeMap, irUnion.Variants, _ => "value", depth);
        irUnion.HasRefFields = irUnion.IsHeap || anyRef;
    }

    private bool PopulateVariants(
        string ownerKey,
        string mangledPrefix,
        IReadOnlyList<ErrorVariantDecl> sourceVariants,
        IReadOnlyDictionary<string, ShardType> typeMap,
        List<IrErrorVariant> target,
        Func<int, string> defaultFieldName,
        DepthNode depth)
    {
        bool anyRef = false;
        int tag = 0;
        foreach (var variant in sourceVariants)
        {
            var fields = new List<IrField>(variant.Fields.Count);
            bool variantHasRef = false;
            for (int i = 0; i < variant.Fields.Count; i++)
            {
                var p = variant.Fields[i];
                string fName = string.IsNullOrEmpty(p.Name) ? defaultFieldName(i) : p.Name;
                var fType = IrTypeConverter.FromTypeRef(p.Type, typeMap, Symbols, defaultFunctionScoped: false);
                state.RecordType(fType, depth);
                if (fType.ContainsRef)
                    variantHasRef = true;
                fields.Add(new IrField
                {
                    Name = fName,
                    Type = fType,
                    MangledName = IrMangler.MangleFieldName(fName),
                    IsVar = false,
                    IsInner = false,
                    TypeMap = typeMap
                });
            }
            if (variantHasRef)
                anyRef = true;
            target.Add(new IrErrorVariant(
                variant.Name,
                IrMangler.MangleTypeName(mangledPrefix, $"{ownerKey}.{variant.Name}"),
                tag++,
                fields,
                variantHasRef));
        }
        return anyRef;
    }

    public IrErrorDecl? EnqueueError(string errKey, DepthNode depth)
    {
        if (!Symbols.Errors.TryGetValue(errKey, out var errDecl))
            return null;
        if (Program.ErrorsByKey.TryGetValue(errKey, out var existing))
            return existing;

        var errType = IrTypeConverter.MakeError(errKey, Symbols);
        var irErr = new IrErrorDecl
        {
            CanonicalKey = errKey,
            MangledName = errType.MangledName,
            DisplayName = errType.DisplayName,
            Decl = errDecl,
            HasRefFields = errType.HasRefFields
        };

        Program.ErrorsByKey[errKey] = irErr;
        Program.ErrorsByMangled[irErr.MangledName] = irErr;
        Program.Errors.Add(irErr);
        Program.TypeNamesMap[irErr.MangledName] = irErr.DisplayName;

        state.Worklist.Enqueue(() => PopulateError(irErr, depth));
        return irErr;
    }

    private void PopulateError(IrErrorDecl irErr, DepthNode depth) =>
        irErr.HasRefFields = PopulateVariants(
            irErr.CanonicalKey,
            "errv",
            irErr.Decl.Variants,
            new Dictionary<string, ShardType>(),
            irErr.Variants,
            i => $"arg{i}",
            depth);

    public IrLibraryDecl EnqueueLibrary(string libKey, DepthNode depth)
    {
        if (Program.LibrariesByKey.TryGetValue(libKey, out var existing))
            return existing;

        var libDecl = Symbols.Libraries[libKey];
        var methods = libDecl.Members.OfType<MemberMethodDecl>().Select(m => m.Method).ToList();
        bool hasFields = libDecl.Members.Any(m => m is MemberFieldDecl or MemberVarDecl);
        bool isIntrinsicOnly = !hasFields && methods.Count > 0 && methods.All(MonomorphizerState.IsIntrinsicMethod);

        var irLib = new IrLibraryDecl
        {
            CanonicalKey = libKey,
            MangledName = IrMangler.MangleTypeName("lib", libKey),
            Decl = libDecl,
            InterfaceKey = libDecl.InterfaceType is not null ? Symbols.ResolveTypeRefName(libDecl.InterfaceType) : null,
            IsIntrinsicOnly = isIntrinsicOnly
        };

        Program.LibrariesByKey[libKey] = irLib;
        Program.Libraries.Add(irLib);

        if (!isIntrinsicOnly)
            state.Worklist.Enqueue(() => PopulateLibrary(irLib, depth));

        return irLib;
    }

    private void PopulateLibrary(IrLibraryDecl irLib, DepthNode depth)
    {
        var emptyMap = new Dictionary<string, ShardType>();
        var libLocals = new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
        var ctx = new BodyContext(
            irLib, emptyMap, depth, null, null, irLib.CanonicalKey, null, libLocals,
            new HashSet<string>(StringComparer.Ordinal), [], new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

        foreach (var member in irLib.Decl.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    AddLibraryStaticField(irLib, libLocals, mf.Field.Name,
                        IrTypeConverter.FromTypeRef(mf.Field.Type, emptyMap, Symbols, defaultFunctionScoped: false),
                        mf.Field.Initializer, mf.Field, null, emptyMap, ctx);
                    break;
                case MemberVarDecl mv:
                    AddLibraryStaticField(irLib, libLocals, mv.VarDecl.Name,
                        state.InferVarDeclType(mv.VarDecl, ctx),
                        mv.VarDecl.Initializer, null, mv.VarDecl, emptyMap, ctx);
                    break;
                case DelegateAllDecl da:
                    irLib.Delegates.Add(new IrDelegateSpec(null, null, da.Target, IsDelegateAll: true));
                    state.Body.WalkExpr(da.Target, ctx);
                    break;
                case DelegateMemberDecl dm:
                    irLib.Delegates.Add(new IrDelegateSpec(dm.InterfaceType, null, dm.Target, IsDelegateAll: false));
                    state.Body.WalkExpr(dm.Target, ctx);
                    break;
            }
        }
    }

    private void AddLibraryStaticField(
        IrLibraryDecl irLib,
        Dictionary<string, IrScopeLocal> libLocals,
        string name,
        IrType type,
        Expr? initializer,
        FieldDecl? sourceDecl,
        VarDeclStmt? sourceVarDecl,
        IReadOnlyDictionary<string, ShardType> typeMap,
        BodyContext ctx)
    {
        state.RecordType(type, ctx.Depth);
        libLocals[name] = new IrScopeLocal(name, type, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
        irLib.StaticFields.Add(new IrField
        {
            Name = name,
            Type = type,
            MangledName = IrMangler.MangleFieldName(name),
            IsVar = false,
            IsInner = false,
            Initializer = initializer,
            SourceDecl = sourceDecl,
            SourceVarDecl = sourceVarDecl,
            TypeMap = typeMap
        });
        if (initializer is not null)
            state.Body.WalkExpr(initializer, ctx);
    }

    public IrFunctionDecl? EnqueueLibraryMethod(
        string libKey,
        FunctionDecl methodDecl,
        IReadOnlyList<IrType> typeArgs,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth)
    {
        if (MonomorphizerState.IsIntrinsicMethod(methodDecl))
            return null;

        var (effectiveLibKey, effectiveMethodDecl) = ResolveEffectiveLibraryMethod(libKey, methodDecl);
        var irLib = EnqueueLibrary(effectiveLibKey, depth);
        var fn = EnqueueFunction(effectiveMethodDecl, typeArgs, typeMap, depth, isLibraryMethod: true, ownerLibraryKey: effectiveLibKey);
        if (fn is not null && !irLib.Methods.Contains(fn))
            irLib.Methods.Add(fn);
        return fn;
    }

    private (string LibKey, FunctionDecl Method) ResolveEffectiveLibraryMethod(string libKey, FunctionDecl methodDecl)
    {
        if (!Symbols.Libraries.TryGetValue(libKey, out var reqLib)
            || reqLib.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, methodDecl)))
        {
            return (libKey, methodDecl);
        }

        var ownerLib = Symbols.Libraries.FirstOrDefault(kv =>
            kv.Value.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, methodDecl))).Key;
        if (!string.IsNullOrEmpty(ownerLib))
            return (ownerLib, methodDecl);

        return TryResolveConcreteLibraryMethod(libKey, methodDecl) ?? (libKey, methodDecl);
    }

    private (string LibKey, FunctionDecl Method)? TryResolveConcreteLibraryMethod(string libKey, FunctionDecl methodDecl)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(libKey);
        while (queue.Count > 0)
        {
            string curKey = queue.Dequeue();
            if (!visited.Add(curKey) || !Symbols.Libraries.TryGetValue(curKey, out var curLib))
                continue;

            var own = FindOwnConcreteMethod(curLib, methodDecl);
            if (own is not null)
                return (curKey, own);

            EnqueueDelegateLibraryTargets(curLib, queue);
        }
        return null;
    }

    private static FunctionDecl? FindOwnConcreteMethod(LibraryDecl lib, FunctionDecl methodDecl) =>
        lib.Members.OfType<MemberMethodDecl>()
            .Select(m => m.Method)
            .FirstOrDefault(m => m.Name == methodDecl.Name
                && m.Parameters.Count == methodDecl.Parameters.Count
                && m.Body is not null);

    private void EnqueueDelegateLibraryTargets(LibraryDecl lib, Queue<string> queue)
    {
        foreach (var member in lib.Members)
        {
            Expr? target = member switch
            {
                DelegateAllDecl da => da.Target,
                DelegateMemberDecl dm => dm.Target,
                _ => null
            };
            if (target is null)
                continue;
            string delKey = ResolveDelegateTargetKey(target);
            if (!string.IsNullOrEmpty(delKey))
                queue.Enqueue(delKey);
        }
    }

    private string ResolveDelegateTargetKey(Expr target) =>
        Symbols.GetResolvedExprSymbol(target)
        ?? target switch
        {
            IdentifierExpr id => id.Name,
            QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            ImplRefExpr ir => SymbolTable.ImplKey(ir.ImplName, Symbols.ResolveTypeRefName(ir.InterfaceType)),
            _ => ""
        };

    public void EnqueueListEmptyForElem(IrType elemType, DepthNode depth)
    {
        string? listKey = Symbols.FindBuiltinInterfaceKey("List");
        if (listKey is null)
            return;

        EnqueueInterface(listKey, [elemType], depth);

        string? libKey = Symbols.Libraries.Keys.FirstOrDefault(k =>
            Symbols.Libraries[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "List");
        if (libKey is not null && Symbols.Libraries.TryGetValue(libKey, out var listLibDecl))
        {
            if (Symbols.FindLibraryMethod(listLibDecl, "empty") is { } emptyFnDecl)
            {
                EnqueueLibraryMethod(libKey, emptyFnDecl, [elemType], new Dictionary<string, ShardType>(), depth);
                return;
            }
        }

        string? arrImplKey = Symbols.Implementations.Keys.FirstOrDefault(k =>
            Symbols.Implementations[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "List"
            && (Symbols.Implementations[k].TypeParams?.Count ?? 0) == 1);
        if (arrImplKey is not null)
            state.Impls.EnqueueNamedImpl(arrImplKey, [elemType], depth);
    }

    public IrFunctionDecl? EnqueueFunction(
        FunctionDecl decl,
        IReadOnlyList<IrType> typeArgs,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth,
        bool isEntryPoint = false,
        bool isLibraryMethod = false,
        string? ownerLibraryKey = null,
        bool isLocalFunction = false,
        BodyContext? enclosingLocalCtx = null)
    {
        string argsKey = IrProgram.FormatTypeArgsKey(typeArgs);
        if (Program.FunctionsByDecl.TryGetValue((decl, argsKey), out var existing))
            return existing;

        string canonicalKey = ownerLibraryKey is not null ? $"{ownerLibraryKey}::{decl.Name}" : Symbols.GetCanonicalKey(decl);
        if (string.IsNullOrEmpty(canonicalKey))
            canonicalKey = decl.Name;

        if (!state.CheckDepth($"fn:{canonicalKey}", depth, out var nextDepth))
            return null;

        var fnTypeMap = MonomorphizerState.ExtendTypeMap(typeMap, decl.TypeParams, typeArgs);
        var parameters = state.BuildParams(decl.Parameters, fnTypeMap, nextDepth, defaultFunctionScoped: true);
        var caps = state.BuildCapParams(decl.WithCapabilities, fnTypeMap, nextDepth);
        var retType = IrTypeConverter.FromTypeRef(decl.ReturnType, fnTypeMap, Symbols, defaultFunctionScoped: false);
        state.RecordType(retType, nextDepth);

        bool isIntrinsic = MonomorphizerState.IsIntrinsicMethod(decl);
        var irFn = new IrFunctionDecl
        {
            CanonicalKey = canonicalKey,
            MangledName = IrMangler.MangleFunctionName(canonicalKey, Symbols.GetFunctionMangleInfo(decl), typeArgs, isLocalFunction ? "local" : null),
            Decl = decl,
            TypeArgs = typeArgs,
            TypeMap = fnTypeMap,
            Parameters = parameters,
            CapParams = caps,
            ReturnType = retType,
            IsMutable = decl.IsMutable,
            IsEntryPoint = isEntryPoint,
            IsLibraryMethod = isLibraryMethod,
            OwnerLibraryKey = ownerLibraryKey,
            IsLocalFunction = isLocalFunction,
            IsIntrinsic = isIntrinsic
        };

        Program.FunctionsByDecl[(decl, argsKey)] = irFn;
        Program.FunctionsByMangled[irFn.MangledName] = irFn;
        Program.Functions.Add(irFn);

        if (decl.WithCapabilities.Any(c => state.IsCompilerTypeRef(c.Type)))
            Program.MarkDirectCompilerUse(irFn);

        if (!isIntrinsic && decl.Body is not null)
        {
            var ctx = BuildFunctionBodyContext(irFn, parameters, caps, fnTypeMap, canonicalKey, ownerLibraryKey, enclosingLocalCtx, nextDepth);
            state.Worklist.Enqueue(() => state.Body.WalkFunctionBody(decl.Body, ctx));
        }

        return irFn;
    }

    private static BodyContext BuildFunctionBodyContext(
        IrFunctionDecl irFn,
        List<IrParam> parameters,
        List<IrCapParam> caps,
        Dictionary<string, ShardType> fnTypeMap,
        string canonicalKey,
        string? ownerLibraryKey,
        BodyContext? enclosingLocalCtx,
        DepthNode nextDepth)
    {
        var locals = enclosingLocalCtx is not null
            ? new Dictionary<string, IrScopeLocal>(enclosingLocalCtx.Locals, StringComparer.Ordinal)
            : new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
        foreach (var p in parameters)
            locals[p.Name] = new IrScopeLocal(p.Name, p.Type, IsVar: false, p.IsMutable, IsInner: false, IsParam: true);

        var allCaps = enclosingLocalCtx is not null ? enclosingLocalCtx.Capabilities.Concat(caps).ToList() : caps.ToList();
        var localFns = enclosingLocalCtx is not null
            ? new Dictionary<string, FunctionDecl>(enclosingLocalCtx.LocalFunctions, StringComparer.Ordinal)
            : new Dictionary<string, FunctionDecl>(StringComparer.Ordinal);

        return new BodyContext(
            irFn,
            fnTypeMap,
            nextDepth,
            enclosingLocalCtx?.EnclosingImplKey,
            enclosingLocalCtx?.EnclosingThisType,
            ownerLibraryKey ?? enclosingLocalCtx?.EnclosingLibraryKey,
            canonicalKey,
            locals,
            enclosingLocalCtx?.ImplMembers ?? new HashSet<string>(StringComparer.Ordinal),
            allCaps,
            localFns);
    }
}
