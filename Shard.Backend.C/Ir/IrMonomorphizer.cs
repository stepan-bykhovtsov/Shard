using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Whole-program fixed-point monomorphization worklist.
/// Discovers all reachable concrete types, functions, implementations, lambdas,
/// ambient capability singletons, and whole-program generic interface vtable slots.
/// </summary>
internal sealed class IrMonomorphizer
{
    public const int MaxMonomorphizationDepth = 32;

    private sealed record DepthNode(string BaseKey, int Count, DepthNode? Parent)
    {
        public bool TryEnter(string baseKey, out DepthNode next)
        {
            int count = 1;
            for (var cur = this; cur is not null; cur = cur.Parent)
            {
                if (cur.BaseKey == baseKey)
                {
                    count = cur.Count + 1;
                    break;
                }
            }
            next = new DepthNode(baseKey, count, this);
            return count <= MaxMonomorphizationDepth;
        }
    }

    private sealed record BodyContext(
        object Owner,
        IReadOnlyDictionary<string, ShardType> TypeMap,
        DepthNode Depth,
        string? EnclosingImplKey,
        IrType? EnclosingThisType,
        string? EnclosingLibraryKey,
        string? EnclosingFunctionKey,
        Dictionary<string, IrScopeLocal> Locals,
        IReadOnlySet<string> ImplMembers,
        List<IrCapParam> Capabilities,
        Dictionary<string, FunctionDecl> LocalFunctions);

    private readonly ISymbolTable _symbols;
    private readonly CompileOptions _options;
    private readonly IrProgram _program;
    private readonly Queue<Action> _worklist = new();
    private readonly HashSet<string> _depthDiagnosticsReported = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enqueuedImplMethods = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IrGenericSlot>> _slotsByInterfaceKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _interfaceClosureCache = new(StringComparer.Ordinal);
    private int _anonImplCounter;
    private int _lambdaCounter;

    private static readonly DepthNode RootDepth = new("<root>", 0, null);

    private IrMonomorphizer(ISymbolTable symbols, CompileOptions options)
    {
        _symbols = symbols;
        _options = options;
        _program = new IrProgram { Mode = options.Mode };
    }

    public static IrProgram Run(ISymbolTable symbols, CompileOptions options)
    {
        var mono = new IrMonomorphizer(symbols, options);
        mono.Execute();
        return mono._program;
    }

    private void Execute()
    {
        SeedPrimitiveTypeNames();
        SeedNonIntrinsicLibraryStaticFields();

        if (_options.Mode == CompileMode.Test)
            SeedTestMode();
        else
            SeedRunMode();

        SeedUsedAmbientKeys();

        while (_worklist.Count > 0)
        {
            var action = _worklist.Dequeue();
            action();
        }
    }

    private void SeedPrimitiveTypeNames()
    {
        _program.TypeNamesMap[IrType.Int8.MangledName] = "int8";
        _program.TypeNamesMap[IrType.Int16.MangledName] = "int16";
        _program.TypeNamesMap[IrType.Int32.MangledName] = "int32";
        _program.TypeNamesMap[IrType.Int64.MangledName] = "int";
        _program.TypeNamesMap[IrType.UInt8.MangledName] = "uint8";
        _program.TypeNamesMap[IrType.UInt16.MangledName] = "uint16";
        _program.TypeNamesMap[IrType.UInt32.MangledName] = "uint32";
        _program.TypeNamesMap[IrType.UInt64.MangledName] = "uint64";
        _program.TypeNamesMap[IrType.Double.MangledName] = "double";
        _program.TypeNamesMap[IrType.Bool.MangledName] = "bool";
        _program.TypeNamesMap[IrType.Char.MangledName] = "char";
        _program.TypeNamesMap[IrType.String.MangledName] = "string";
        _program.TypeNamesMap[IrType.Unit.MangledName] = "void";
        _program.TypeNamesMap[IrType.Void.MangledName] = "void";
    }

    private void SeedRunMode()
    {
        var mainFn = _symbols.Functions.GetValueOrDefault("main")
            ?? _symbols.Functions.FirstOrDefault(kv => ModulePathHelper.ShortName(kv.Key) == "main").Value;

        if (mainFn is not null)
        {
            _program.HasMain = true;
            _program.MainReturnsInt = mainFn.ReturnType?.Name is "int" or "int64";
            var irMain = EnqueueFunction(mainFn, [], new Dictionary<string, ShardType>(), RootDepth, isEntryPoint: true);
            _program.MainFunction = irMain;

            foreach (var p in mainFn.Parameters)
                EnqueueReferencedType(IrTypeConverter.FromTypeRef(p.Type, null, _symbols), RootDepth);
            foreach (var c in mainFn.WithCapabilities)
                EnqueueReferencedType(IrTypeConverter.FromTypeRef(c.Type, null, _symbols), RootDepth);

            // Ensure runtime host capability interfaces referenced by main(System) are materialized.
            SeedBuiltinIfPresent("System");
            SeedBuiltinIfPresent("Console");
            SeedBuiltinIfPresent("ConsoleInput");
            SeedBuiltinIfPresent("ConsoleOutput");
            SeedBuiltinIfPresent("Clock");
            SeedBuiltinIfPresent("Async");
            SeedBuiltinIfPresent("Threads");
            SeedBuiltinIfPresent("Cancellation");
            return;
        }

        // Library project without main(): seed all concrete non-generic top-level declarations.
        SeedAllConcreteTopLevelDeclarations();
    }

    private void SeedTestMode()
    {
        _program.UsesUnwind = true;
        SeedBuiltinIfPresent("TestRunner");

        foreach (var registered in _symbols.Tests)
        {
            var test = registered.Decl.Test;
            string name = test.Name switch
            {
                SourceTestName st => st.Text,
                LiteralTestName { NameExpr: StringLiteralExpr s } => s.Value,
                _ => "<test>"
            };
            var entry = new IrTestEntry
            {
                Registered = registered,
                Name = name,
                Location = $"{registered.Unit.FilePath}:{test.Span.Line}",
                IsLiteralName = test.Name is LiteralTestName,
                NameExpr = (test.Name as LiteralTestName)?.NameExpr,
                Body = test.Body
            };
            _program.Tests.Add(entry);

            var testCaps = new List<IrCapParam>();
            if (_symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
            {
                var trType = IrTypeConverter.MakeInterface(trKey, []);
                testCaps.Add(new IrCapParam(trKey, trType, null, "test_runner", IsMutable: true));
            }
            _program.EnclosingCapabilities[entry] = testCaps;

            var ctx = new BodyContext(
                Owner: entry,
                TypeMap: new Dictionary<string, ShardType>(),
                Depth: RootDepth,
                EnclosingImplKey: null,
                EnclosingThisType: null,
                EnclosingLibraryKey: null,
                EnclosingFunctionKey: null,
                Locals: new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal),
                ImplMembers: new HashSet<string>(StringComparer.Ordinal),
                Capabilities: testCaps,
                LocalFunctions: new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

            _worklist.Enqueue(() =>
            {
                if (entry.NameExpr is not null)
                    WalkExpr(entry.NameExpr, ctx);
                WalkStmt(entry.Body, ctx);
            });
        }
    }

    private void SeedAllConcreteTopLevelDeclarations()
    {
        foreach (var (ifaceKey, iface) in _symbols.Interfaces)
        {
            if (_symbols.IsRawArrayName(ifaceKey) || _symbols.IsRawArraysName(ifaceKey))
                continue;
            if (iface.TypeParams is null or { Count: 0 })
                EnqueueInterface(ifaceKey, [], RootDepth);
        }

        foreach (var (dataKey, data) in _symbols.DataTypes)
        {
            if (data.TypeParams is null or { Count: 0 })
                EnqueueData(dataKey, [], RootDepth);
        }

        foreach (var errKey in _symbols.Errors.Keys)
            EnqueueError(errKey, RootDepth);

        foreach (var (implKey, impl) in _symbols.Implementations)
        {
            if (impl.TypeParams is null or { Count: 0 })
                EnqueueNamedImpl(implKey, [], RootDepth);
        }

        foreach (var (libKey, lib) in _symbols.Libraries)
        {
            var irLib = EnqueueLibrary(libKey, RootDepth);
            if (irLib.IsIntrinsicOnly)
                continue;

            foreach (var member in lib.Members.OfType<MemberMethodDecl>())
            {
                if (member.Method.TypeParams is null or { Count: 0 } && !IsIntrinsicMethod(member.Method))
                    EnqueueLibraryMethod(libKey, member.Method, [], new Dictionary<string, ShardType>(), RootDepth);
            }
        }

        if (_symbols.FunctionOverloads.Count > 0)
        {
            foreach (var overloads in _symbols.FunctionOverloads.Values)
            {
                foreach (var fn in overloads)
                {
                    if (fn.TypeParams is null or { Count: 0 })
                        EnqueueFunction(fn, [], new Dictionary<string, ShardType>(), RootDepth);
                }
            }
        }
        else
        {
            foreach (var fn in _symbols.Functions.Values)
            {
                if (fn.TypeParams is null or { Count: 0 })
                    EnqueueFunction(fn, [], new Dictionary<string, ShardType>(), RootDepth);
            }
        }
    }

    private void SeedNonIntrinsicLibraryStaticFields()
    {
        foreach (var (libKey, lib) in _symbols.Libraries)
        {
            bool hasStaticFields = lib.Members.Any(m => m is MemberFieldDecl or MemberVarDecl);
            if (!hasStaticFields)
                continue;
            EnqueueLibrary(libKey, RootDepth);
        }
    }

    private void SeedUsedAmbientKeys()
    {
        foreach (var key in _symbols.UsedAmbientKeys.OrderBy(k => k, StringComparer.Ordinal))
            EnqueueAmbient(key, RootDepth);
    }

    private void SeedBuiltinIfPresent(string shortName)
    {
        if (_symbols.FindBuiltinInterfaceKey(shortName) is { } key)
            EnqueueInterface(key, [], RootDepth);
    }

    private bool CheckDepth(string baseKey, DepthNode parentDepth, out DepthNode nextDepth)
    {
        if (parentDepth.TryEnter(baseKey, out nextDepth))
            return true;

        if (_depthDiagnosticsReported.Add(baseKey))
        {
            _program.DiagnosticsList.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                $"[monomorphizer] Polymorphic recursion depth limit ({MaxMonomorphizationDepth}) exceeded while instantiating '{ModulePathHelper.ShortName(baseKey)}'.",
                RawMessage: $"Polymorphic recursion depth limit ({MaxMonomorphizationDepth}) exceeded while instantiating '{ModulePathHelper.ShortName(baseKey)}'."));
        }
        return false;
    }

    private void RecordType(IrType type, DepthNode depth)
    {
        switch (type)
        {
            case IrDataType data:
                _program.TypeNamesMap[data.MangledName] = data.DisplayName;
                EnqueueData(data.BaseCanonicalKey, data.TypeArgs, depth);
                break;
            case IrEnumType en:
                _program.TypeNamesMap[en.MangledName] = en.DisplayName;
                EnqueueEnum(en.BaseCanonicalKey, depth);
                break;
            case IrUnionType u:
                _program.TypeNamesMap[u.MangledName] = u.DisplayName;
                EnqueueUnion(u.BaseCanonicalKey, u.TypeArgs, depth);
                break;
            case IrErrorFamilyType err:
                _program.TypeNamesMap[err.MangledName] = err.DisplayName;
                EnqueueError(err.BaseCanonicalKey, depth);
                break;
            case IrInterfaceType iface:
                _program.TypeNamesMap[iface.MangledName] = iface.DisplayName;
                if (!_symbols.IsRawArrayName(iface.BaseCanonicalKey) && !_symbols.IsRawArraysName(iface.BaseCanonicalKey))
                    EnqueueInterface(iface.BaseCanonicalKey, iface.TypeArgs, depth);
                break;
            case IrImplType impl:
                _program.TypeNamesMap[impl.MangledName] = impl.DisplayName;
                EnqueueNamedImpl(impl.ImplKey, impl.TypeArgs, depth);
                break;
            case IrRawArrayType arr:
                _program.TypeNamesMap[arr.MangledName] = arr.DisplayName;
                _program.RegisterRawArray(arr);
                RecordType(arr.ElementType, depth);
                break;
            case IrOptionType opt:
                _program.TypeNamesMap[opt.MangledName] = opt.DisplayName;
                _program.RegisterOption(opt);
                RecordType(opt.InnerType, depth);
                break;
            case IrResultType res:
                _program.TypeNamesMap[res.MangledName] = res.DisplayName;
                _program.RegisterResult(res);
                RecordType(res.ValueType, depth);
                RecordType(res.ErrorType, depth);
                break;
            case IrFunctionType fn:
                _program.TypeNamesMap[fn.MangledName] = fn.DisplayName;
                _program.RegisterFunctionType(fn);
                foreach (var p in fn.ParamTypes)
                    RecordType(p, depth);
                RecordType(fn.ReturnType, depth);
                break;
        }
    }

    private void EnqueueReferencedType(IrType type, DepthNode depth) => RecordType(type, depth);

    private IrInterfaceDecl? EnqueueInterface(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!_symbols.Interfaces.TryGetValue(baseKey, out var ifaceDecl))
            return null;
        if (_symbols.IsRawArrayName(baseKey) || _symbols.IsRawArraysName(baseKey))
            return null;

        int expected = ifaceDecl.TypeParams?.Count ?? 0;
        if (typeArgs.Count != expected)
            return null;

        var ifaceType = IrTypeConverter.MakeInterface(baseKey, typeArgs);
        string canonical = ifaceType.CanonicalKey;
        if (_program.InterfacesByKey.TryGetValue(canonical, out var existing))
            return existing;

        if (!CheckDepth($"iface:{baseKey}", depth, out var nextDepth))
            return null;

        var typeMap = BuildIrTypeMap(ifaceDecl.TypeParams, typeArgs);
        var irIface = new IrInterfaceDecl
        {
            BaseCanonicalKey = baseKey,
            TypeArgs = typeArgs,
            CanonicalKey = canonical,
            MangledName = ifaceType.MangledName,
            DisplayName = ifaceType.DisplayName,
            Decl = ifaceDecl,
            IsLibrary = ifaceDecl.IsLibrary,
            TypeMap = typeMap
        };

        _program.InterfacesByKey[canonical] = irIface;
        _program.InterfacesByMangled[irIface.MangledName] = irIface;
        _program.Interfaces.Add(irIface);
        _program.TypeNamesMap[irIface.MangledName] = irIface.DisplayName;

        if (IsStdConcurrencyKey(baseKey) && typeArgs is [var concElem])
        {
            string concShort = ModulePathHelper.ShortName(baseKey);
            if (concShort is "Channel" or "Shared" or "Task" or "ThreadHandle")
            {
                _program.UsesConcurrency = true;
                RecordType(concElem, nextDepth);
                _program.RegisterDeepCopyType(concElem);
                if (concShort == "Channel")
                {
                    EnqueueConcurrencyError("ChannelError", nextDepth);
                    RecordType(IrTypeConverter.MakeOption(concElem), nextDepth);
                    EnqueueConcurrencyErrorResult(concElem, "ChannelError", nextDepth);
                }
                else if (concShort == "ThreadHandle")
                {
                    EnqueueConcurrencyError("ThreadError", nextDepth);
                    EnqueueConcurrencyErrorResult(concElem, "ThreadError", nextDepth);
                }
            }
        }

        _worklist.Enqueue(() => PopulateInterface(irIface, nextDepth));
        return irIface;
    }

    private void PopulateInterface(IrInterfaceDecl irIface, DepthNode depth)
    {
        // Direct base interfaces for sub-vtable upcasts.
        foreach (var baseRef in irIface.Decl.BaseInterfaces)
        {
            if (IrTypeConverter.FromTypeRef(baseRef, irIface.TypeMap, _symbols) is IrInterfaceType baseIr)
            {
                irIface.BaseInterfaces.Add(baseIr);
                EnqueueInterface(baseIr.BaseCanonicalKey, baseIr.TypeArgs, depth);
            }
        }

        // Interface fields (own + inherited) compiled to getter/setter slots.
        var startNamed = new ShardType.NamedType(irIface.BaseCanonicalKey, TypeArgs: IrTypesToShardTypes(irIface.TypeArgs));
        foreach (var field in _symbols.GetAllInterfaceFields(irIface.BaseCanonicalKey))
        {
            var fieldTypeMap = BuildInterfaceOwnerTypeMap(startNamed, fieldDecl: field) ?? irIface.TypeMap;
            var fieldType = IrTypeConverter.FromTypeRef(field.Type, fieldTypeMap, _symbols, defaultFunctionScoped: false);
            RecordType(fieldType, depth);

            string getter = IrMangler.MangleSlotName($"get_{field.Name}");
            string? setter = field.IsVar ? IrMangler.MangleSlotName($"set_{field.Name}") : null;
            irIface.Fields.Add(new IrInterfaceFieldSlot
            {
                Name = field.Name,
                Type = fieldType,
                IsVar = field.IsVar,
                GetterSlotName = getter,
                SetterSlotName = setter,
                Decl = field
            });
        }

        // Non-generic interface methods (generic methods are instantiated on demand as GenericSlots).
        var usedSlotNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in _symbols.GetAllInterfaceMethods(irIface.BaseCanonicalKey))
        {
            if (method.TypeParams is { Count: > 0 })
                continue;

            var methodTypeMap = BuildInterfaceOwnerTypeMap(startNamed, methodDecl: method) ?? irIface.TypeMap;
            var parameters = BuildParams(method.Parameters, methodTypeMap, depth, defaultFunctionScoped: true);
            var caps = BuildCapParams(method.WithCapabilities, methodTypeMap, depth);
            var retType = IrTypeConverter.FromTypeRef(method.ReturnType, methodTypeMap, _symbols, defaultFunctionScoped: false);
            RecordType(retType, depth);

            string baseSlotId = BuildMethodSlotId(method, []);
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

            if (IsCompilerInterface(irIface.BaseCanonicalKey)
                && method.Name is "getMyArgumentName" or "getMyArgumentExpression")
            {
                _program.MarkDirectCompilerUse(irMethod);
            }
        }

        // Attach any generic slots already requested for this interface or its base interfaces.
        foreach (var closureKey in GetInterfaceInstantiationClosure(new IrInterfaceType(irIface.BaseCanonicalKey, irIface.TypeArgs, irIface.MangledName)))
        {
            if (_slotsByInterfaceKey.TryGetValue(closureKey, out var pendingSlots))
            {
                foreach (var slot in pendingSlots)
                {
                    if (irIface.GenericSlots.All(s => s.SlotId != slot.SlotId))
                        irIface.GenericSlots.Add(slot);
                }
            }
        }

        // Propagate any already-instantiated impls implementing this interface.
        if (_program.ImplsByInterfaceKey.TryGetValue(irIface.CanonicalKey, out var impls))
        {
            foreach (var impl in impls.ToList())
                AttachExistingSlotsToImpl(impl, depth);
        }
    }

    private IrDataDecl? EnqueueData(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!_symbols.DataTypes.TryGetValue(baseKey, out var dataDecl))
            return null;

        int expected = dataDecl.TypeParams?.Count ?? 0;
        if (typeArgs.Count != expected)
            return null;

        var dataType = IrTypeConverter.MakeData(baseKey, typeArgs);
        string canonical = dataType.CanonicalKey;
        if (_program.DataByKey.TryGetValue(canonical, out var existing))
            return existing;

        if (!CheckDepth($"data:{baseKey}", depth, out var nextDepth))
            return null;

        var typeMap = BuildIrTypeMap(dataDecl.TypeParams, typeArgs);
        var irData = new IrDataDecl
        {
            BaseCanonicalKey = baseKey,
            TypeArgs = typeArgs,
            CanonicalKey = canonical,
            MangledName = dataType.MangledName,
            DisplayName = dataType.DisplayName,
            Decl = dataDecl,
            TypeMap = typeMap
        };

        _program.DataByKey[canonical] = irData;
        _program.DataByMangled[irData.MangledName] = irData;
        _program.DataTypes.Add(irData);
        _program.TypeNamesMap[irData.MangledName] = irData.DisplayName;

        _worklist.Enqueue(() => PopulateData(irData, nextDepth));
        return irData;
    }

    private void PopulateData(IrDataDecl irData, DepthNode depth)
    {
        bool hasRef = false;
        var ctx = CreateMinimalContext(irData, irData.TypeMap, depth);
        foreach (var field in irData.Decl.Fields)
        {
            var fieldType = IrTypeConverter.FromTypeRef(field.Type, irData.TypeMap, _symbols, defaultFunctionScoped: false);
            RecordType(fieldType, depth);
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
                WalkExpr(field.Initializer, ctx);
        }
        irData.HasRefFields = hasRef;
    }

    private IrEnumDecl? EnqueueEnum(string enumKey, DepthNode depth)
    {
        if (!_symbols.Enums.TryGetValue(enumKey, out var enumDecl))
            return null;
        if (_program.EnumsByKey.TryGetValue(enumKey, out var existing))
            return existing;

        var enumType = IrTypeConverter.MakeEnum(enumKey, _symbols);
        IrType? valType = enumDecl.ValueType is not null
            ? IrTypeConverter.FromTypeRef(enumDecl.ValueType, null, _symbols, defaultFunctionScoped: false)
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

        _program.EnumsByKey[enumKey] = irEnum;
        _program.Enums.Add(irEnum);
        _program.TypeNamesMap[irEnum.MangledName] = irEnum.DisplayName;
        RecordType(IrTypeConverter.MakeOption(enumType), depth);
        if (valType is not null)
            RecordType(valType, depth);
        return irEnum;
    }

    private IrUnionDecl? EnqueueUnion(string baseKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!_symbols.Unions.TryGetValue(baseKey, out var unionDecl))
            return null;
        int expected = unionDecl.TypeParams?.Count ?? 0;
        if (typeArgs.Count != expected)
            return null;

        var unionType = IrTypeConverter.MakeUnion(baseKey, typeArgs, _symbols);
        if (_program.UnionsByKey.TryGetValue(unionType.CanonicalKey, out var existing))
            return existing;
        if (!CheckDepth($"union:{baseKey}", depth, out var nextDepth))
            return null;

        var typeMap = new Dictionary<string, ShardType>(StringComparer.Ordinal);
        if (unionDecl.TypeParams is { Count: > 0 } tps)
        {
            for (int i = 0; i < tps.Count; i++)
                typeMap[tps[i].Name] = IrTypeToShardType(typeArgs[i]);
        }

        var irUnion = new IrUnionDecl
        {
            BaseCanonicalKey = baseKey,
            TypeArgs = typeArgs,
            CanonicalKey = unionType.CanonicalKey,
            MangledName = unionType.MangledName,
            DisplayName = unionType.DisplayName,
            Decl = unionDecl,
            TypeMap = typeMap,
            IsHeap = unionType.IsHeap,
            HasRefFields = unionType.HasRefFields
        };
        _program.UnionsByKey[irUnion.CanonicalKey] = irUnion;
        _program.UnionsByMangled[irUnion.MangledName] = irUnion;
        _program.Unions.Add(irUnion);
        _program.TypeNamesMap[irUnion.MangledName] = irUnion.DisplayName;

        _worklist.Enqueue(() => PopulateUnion(irUnion, nextDepth));
        return irUnion;
    }

    private void PopulateUnion(IrUnionDecl irUnion, DepthNode depth)
    {
        bool anyRef = PopulateVariants(irUnion.CanonicalKey, "unv", irUnion.Decl.Variants, irUnion.TypeMap, irUnion.Variants, defaultFieldName: i => "value", depth);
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
                var fType = IrTypeConverter.FromTypeRef(p.Type, typeMap, _symbols, defaultFunctionScoped: false);
                RecordType(fType, depth);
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

    private IrErrorDecl? EnqueueError(string errKey, DepthNode depth)
    {
        if (!_symbols.Errors.TryGetValue(errKey, out var errDecl))
            return null;

        if (_program.ErrorsByKey.TryGetValue(errKey, out var existing))
            return existing;

        var errType = IrTypeConverter.MakeError(errKey, _symbols);
        var irErr = new IrErrorDecl
        {
            CanonicalKey = errKey,
            MangledName = errType.MangledName,
            DisplayName = errType.DisplayName,
            Decl = errDecl,
            HasRefFields = errType.HasRefFields
        };

        _program.ErrorsByKey[errKey] = irErr;
        _program.ErrorsByMangled[irErr.MangledName] = irErr;
        _program.Errors.Add(irErr);
        _program.TypeNamesMap[irErr.MangledName] = irErr.DisplayName;

        _worklist.Enqueue(() => PopulateError(irErr, depth));
        return irErr;
    }

    private void PopulateError(IrErrorDecl irErr, DepthNode depth) =>
        irErr.HasRefFields = PopulateVariants(irErr.CanonicalKey, "errv", irErr.Decl.Variants, new Dictionary<string, ShardType>(), irErr.Variants, defaultFieldName: i => $"arg{i}", depth);

    private IrImplDecl? EnqueueNamedImpl(string implKey, IReadOnlyList<IrType> typeArgs, DepthNode depth)
    {
        if (!_symbols.Implementations.TryGetValue(implKey, out var implDecl))
            return null;

        int expected = implDecl.TypeParams?.Count ?? 0;
        if (typeArgs.Count != expected)
            return null;

        var implType = IrTypeConverter.MakeImpl(implKey, typeArgs);
        string canonical = implType.CanonicalKey;
        if (_program.ImplsByKey.TryGetValue(canonical, out var existing))
            return existing;

        if (!CheckDepth($"impl:{implKey}", depth, out var nextDepth))
            return null;

        var typeMap = BuildIrTypeMap(implDecl.TypeParams, typeArgs);
        if (IrTypeConverter.FromTypeRef(implDecl.InterfaceType, typeMap, _symbols) is not IrInterfaceType ifaceType)
            return null;

        var irImpl = new IrImplDecl
        {
            MangledName = implType.MangledName,
            ImplKey = implKey,
            TypeArgs = typeArgs,
            CanonicalKey = canonical,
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
        _worklist.Enqueue(() => PopulateImpl(irImpl, outerCtx: null, nextDepth));
        return irImpl;
    }

    private IrImplDecl CreateAnonymousImpl(
        AnonImplExpr? anonExpr,
        UseStmt? useStmt,
        IrInterfaceType ifaceType,
        IReadOnlyList<MemberDecl> members,
        BodyContext outerCtx)
    {
        bool isUseStmt = useStmt is not null;
        string rawId = $"anon_{++_anonImplCounter}";
        string canonical = $"{rawId}:{ifaceType.CanonicalKey}";
        string mangled = IrMangler.MangleTypeName(isUseStmt ? "uimpl" : "aimpl", canonical);

        var irImpl = new IrImplDecl
        {
            MangledName = mangled,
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

        _program.EnclosingLocals[irImpl] = new Dictionary<string, IrScopeLocal>(outerCtx.Locals, StringComparer.Ordinal);
        _program.EnclosingImplMembers[irImpl] = new HashSet<string>(outerCtx.ImplMembers, StringComparer.Ordinal);
        _program.EnclosingCapabilities[irImpl] = outerCtx.Capabilities.ToList();

        if (anonExpr is not null)
        {
            if (!_program.AnonImplsByExpr.TryGetValue(anonExpr, out var list))
            {
                list = [];
                _program.AnonImplsByExpr[anonExpr] = list;
            }
            list.Add(irImpl);
        }

        if (useStmt is not null)
        {
            if (!_program.UseStmtImplsByStmt.TryGetValue(useStmt, out var list))
            {
                list = [];
                _program.UseStmtImplsByStmt[useStmt] = list;
            }
            list.Add(irImpl);
        }

        RegisterImpl(irImpl, outerCtx.Depth);
        _worklist.Enqueue(() => PopulateImpl(irImpl, outerCtx, outerCtx.Depth));
        return irImpl;
    }

    private void RegisterImpl(IrImplDecl irImpl, DepthNode depth)
    {
        _program.ImplsByKey[irImpl.CanonicalKey] = irImpl;
        _program.ImplsByMangled[irImpl.MangledName] = irImpl;
        _program.Implementations.Add(irImpl);
        _program.TypeNamesMap[irImpl.MangledName] = irImpl.DisplayName;

        EnqueueInterface(irImpl.InterfaceType.BaseCanonicalKey, irImpl.InterfaceType.TypeArgs, depth);
        foreach (var closureIfaceKey in GetInterfaceInstantiationClosure(irImpl.InterfaceType))
        {
            if (!_program.ImplsByInterfaceKey.TryGetValue(closureIfaceKey, out var list))
            {
                list = [];
                _program.ImplsByInterfaceKey[closureIfaceKey] = list;
            }
            list.Add(irImpl);
        }
    }

    private void PopulateImpl(IrImplDecl irImpl, BodyContext? outerCtx, DepthNode depth)
    {
        bool isActionExpectation = IsDefaultActionExpectation(irImpl);
        var implMembersSet = new HashSet<string>(StringComparer.Ordinal);
        var implLocals = new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
        var implCaps = new List<IrCapParam>();

        if (irImpl.SourceDecl is { } srcDecl)
        {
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
                var pType = IrTypeConverter.FromTypeRef(p.Type, irImpl.TypeMap, _symbols, defaultFunctionScoped: isScopedParam);
                RecordType(pType, depth);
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
                if (IrTypeConverter.FromTypeRef(dep.Type, irImpl.TypeMap, _symbols) is IrInterfaceType depIface)
                {
                    RecordType(depIface, depth);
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
        }

        // Interface fields backed on this impl.
        var explicitFieldNames = irImpl.Members.OfType<MemberFieldDecl>().Select(m => m.Field.Name).ToHashSet(StringComparer.Ordinal);
        var ifaceStart = new ShardType.NamedType(irImpl.InterfaceType.BaseCanonicalKey, TypeArgs: IrTypesToShardTypes(irImpl.InterfaceType.TypeArgs));
        foreach (var ifaceField in _symbols.GetAllInterfaceFields(irImpl.InterfaceType.BaseCanonicalKey))
        {
            var fMap = BuildInterfaceOwnerTypeMap(ifaceStart, fieldDecl: ifaceField) ?? irImpl.TypeMap;
            var fType = IrTypeConverter.FromTypeRef(ifaceField.Type, fMap, _symbols, defaultFunctionScoped: false);
            RecordType(fType, depth);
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

        var localFns = outerCtx is not null
            ? new Dictionary<string, FunctionDecl>(outerCtx.LocalFunctions, StringComparer.Ordinal)
            : new Dictionary<string, FunctionDecl>(StringComparer.Ordinal);

        var ctorCtx = new BodyContext(
            Owner: irImpl,
            TypeMap: irImpl.TypeMap,
            Depth: depth,
            EnclosingImplKey: irImpl.CanonicalKey,
            EnclosingThisType: IrTypeConverter.MakeImpl(irImpl.ImplKey, irImpl.TypeArgs),
            EnclosingLibraryKey: irImpl.EnclosingLibraryKey,
            EnclosingFunctionKey: null,
            Locals: implLocals,
            ImplMembers: implMembersSet,
            Capabilities: implCaps,
            LocalFunctions: localFns);

        // Own fields, vars, assignments, and delegates.
        foreach (var member in irImpl.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                {
                    var f = mf.Field;
                    var fType = IrTypeConverter.FromTypeRef(f.Type, irImpl.TypeMap, _symbols, defaultFunctionScoped: false);
                    RecordType(fType, depth);
                    implMembersSet.Add(f.Name);
                    implLocals[f.Name] = new IrScopeLocal(f.Name, fType, f.IsVar, f.Type.IsMutable, f.IsInner, IsParam: false);
                    irImpl.Fields.Add(new IrField
                    {
                        Name = f.Name,
                        Type = fType,
                        MangledName = IrMangler.MangleFieldName(f.Name),
                        IsVar = f.IsVar,
                        IsInner = f.IsInner,
                        Initializer = f.Initializer,
                        SourceDecl = f,
                        TypeMap = irImpl.TypeMap,
                        IsInterfaceField = explicitFieldNames.Contains(f.Name) && _symbols.GetAllInterfaceFields(irImpl.InterfaceType.BaseCanonicalKey).Any(x => x.Name == f.Name)
                    });
                    if (f.Initializer is not null)
                        WalkExpr(f.Initializer, ctorCtx);
                    break;
                }
                case MemberVarDecl mv:
                {
                    var vd = mv.VarDecl;
                    var vType = InferVarDeclType(vd, ctorCtx);
                    RecordType(vType, depth);
                    implMembersSet.Add(vd.Name);
                    implLocals[vd.Name] = new IrScopeLocal(vd.Name, vType, vd.IsVar, vd.IsMutable, vd.IsInner, IsParam: false);
                    irImpl.Fields.Add(new IrField
                    {
                        Name = vd.Name,
                        Type = vType,
                        MangledName = IrMangler.MangleFieldName(vd.Name),
                        IsVar = vd.IsVar,
                        IsInner = vd.IsInner,
                        Initializer = vd.Initializer,
                        SourceVarDecl = vd,
                        TypeMap = irImpl.TypeMap
                    });
                    if (vd.Initializer is not null)
                        WalkExpr(vd.Initializer, ctorCtx);
                    break;
                }
                case MemberAssignDecl ma:
                    WalkExpr(ma.Value, ctorCtx);
                    break;
                case DelegateAllDecl da:
                    irImpl.Delegates.Add(new IrDelegateSpec(null, irImpl.InterfaceType, da.Target, IsDelegateAll: true));
                    WalkExpr(da.Target, ctorCtx);
                    break;
                case DelegateMemberDecl dm:
                {
                    var delIface = IrTypeConverter.FromTypeRef(dm.InterfaceType, irImpl.TypeMap, _symbols) as IrInterfaceType;
                    if (delIface is not null)
                        RecordType(delIface, depth);
                    irImpl.Delegates.Add(new IrDelegateSpec(dm.InterfaceType, delIface, dm.Target, IsDelegateAll: false));
                    WalkExpr(dm.Target, ctorCtx);
                    break;
                }
                case MemberMethodDecl mm:
                    implMembersSet.Add(mm.Method.Name);
                    break;
            }
        }

        // Own non-generic methods implementing interface contracts (plus library-mode own helpers).
        var ifaceMethods = _symbols.GetAllInterfaceMethods(irImpl.InterfaceType.BaseCanonicalKey).ToList();
        var ifaceShardTarget = new ShardType.NamedType(irImpl.InterfaceType.BaseCanonicalKey, TypeArgs: IrTypesToShardTypes(irImpl.InterfaceType.TypeArgs));
        var explicitContracts = new HashSet<FunctionDecl>(ReferenceEqualityComparer.Instance);

        var explicitMethodNamesAndArity = new HashSet<(string Name, int ParamCount)>();
        foreach (var mm in irImpl.Members.OfType<MemberMethodDecl>())
        {
            var reqMethod = ifaceMethods.FirstOrDefault(m =>
                OverloadResolver.MatchesInterfaceContractForTarget(mm.Method, m, ifaceShardTarget, _symbols));
            if (reqMethod is not null)
                explicitContracts.Add(reqMethod);
            explicitMethodNamesAndArity.Add((mm.Method.Name, mm.Method.Parameters.Count));

            if (mm.Method.TypeParams is { Count: > 0 })
                continue;

            EnqueueImplMethod(irImpl, mm.Method, reqMethod, [], irImpl.TypeMap, isDelegated: false, delegateFieldName: null, slotId: null, depth);
        }

        // Delegated non-generic methods.
        foreach (var del in irImpl.Delegates)
        {
            string? delIfaceBase = del.InterfaceType?.BaseCanonicalKey;
            if (delIfaceBase is null)
                continue;

            string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType!.CanonicalKey)}";
            var delStart = new ShardType.NamedType(delIfaceBase, TypeArgs: IrTypesToShardTypes(del.InterfaceType!.TypeArgs));
            foreach (var ifaceMethod in _symbols.GetAllInterfaceMethods(delIfaceBase))
            {
                if (ifaceMethod.TypeParams is { Count: > 0 })
                    continue;
                if (!explicitContracts.Add(ifaceMethod))
                    continue;
                if (irImpl.Members.OfType<MemberMethodDecl>().Any(mm =>
                    OverloadResolver.MatchesInterfaceContractForTarget(mm.Method, ifaceMethod, delStart, _symbols)))
                {
                    continue;
                }
                if (explicitMethodNamesAndArity.Contains((ifaceMethod.Name, ifaceMethod.Parameters.Count))
                    && !_symbols.GetMethodOverloads(delIfaceBase, ifaceMethod.Name).Skip(1).Any())
                {
                    continue;
                }

                var mMap = BuildInterfaceOwnerTypeMap(delStart, methodDecl: ifaceMethod) ?? irImpl.TypeMap;
                EnqueueImplMethod(irImpl, ifaceMethod, ifaceMethod, [], mMap, isDelegated: true, delField, slotId: null, depth);
            }
        }

        // Attach already-discovered generic interface slots to this impl.
        AttachExistingSlotsToImpl(irImpl, depth);
    }

    private IrImplMethodDecl? EnqueueImplMethod(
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
        string dedupKey = $"{irImpl.CanonicalKey}::{methodDecl.Name}::{GetDeclKey(methodDecl)}::{argsKey}";
        if (!_enqueuedImplMethods.Add(dedupKey))
            return irImpl.Methods.FirstOrDefault(m => ReferenceEquals(m.Decl, methodDecl) && IrProgram.FormatTypeArgsKey(m.MethodTypeArgs) == argsKey);

        var parameters = BuildParams(methodDecl.Parameters, methodTypeMap, depth, defaultFunctionScoped: true);
        var caps = BuildCapParams(methodDecl.WithCapabilities, methodTypeMap, depth);
        var retType = IrTypeConverter.FromTypeRef(methodDecl.ReturnType, methodTypeMap, _symbols, defaultFunctionScoped: false);
        RecordType(retType, depth);

        string baseMangled = IrMangler.MangleFunctionName(
            methodDecl.Name,
            _symbols.GetFunctionMangleInfo(methodDecl),
            methodTypeArgs,
            ownerPrefix: irImpl.MangledName);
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

        if (methodDecl.WithCapabilities.Any(c => IsCompilerTypeRef(c.Type)))
            _program.MarkDirectCompilerUse(irMethod);

        if (!isDelegated && methodDecl.Body is not null)
        {
            var locals = new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
            foreach (var f in irImpl.Fields)
                locals[f.Name] = new IrScopeLocal(f.Name, f.Type, f.IsVar, f.Type is IrImplType or IrInterfaceType or IrDataType, f.IsInner, IsParam: false);
            foreach (var p in irImpl.CtorParams)
                locals[p.Name] = new IrScopeLocal(p.Name, p.Type, IsVar: false, p.IsMutable, IsInner: false, IsParam: true);
            foreach (var p in parameters)
                locals[p.Name] = new IrScopeLocal(p.Name, p.Type, IsVar: false, p.IsMutable, IsInner: false, IsParam: true);

            var allCaps = irImpl.UsesCaps.Concat(caps).ToList();
            if (irImpl.IsAnonymous && _program.EnclosingCapabilities.TryGetValue(irImpl, out var encCaps))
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
            if (irImpl.IsAnonymous && _program.EnclosingImplMembers.TryGetValue(irImpl, out var outerMembers))
                implMembers.UnionWith(outerMembers);

            var thisType = new IrImplType(irImpl.ImplKey, irImpl.TypeArgs, irImpl.MangledName);
            _program.EnclosingLocals[irMethod] = irImpl.IsAnonymous && _program.EnclosingLocals.TryGetValue(irImpl, out var encLocals)
                ? encLocals
                : new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);

            var ctx = new BodyContext(
                Owner: irMethod,
                TypeMap: methodTypeMap,
                Depth: depth,
                EnclosingImplKey: irImpl.CanonicalKey,
                EnclosingThisType: thisType,
                EnclosingLibraryKey: irImpl.EnclosingLibraryKey,
                EnclosingFunctionKey: null,
                Locals: locals,
                ImplMembers: implMembers,
                Capabilities: allCaps,
                LocalFunctions: new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

            _worklist.Enqueue(() => WalkFunctionBody(methodDecl.Body, ctx));
        }

        return irMethod;
    }

    private IrGenericSlot? AddGenericInterfaceSlot(
        string ifaceCanonicalKey,
        FunctionDecl methodDecl,
        IReadOnlyList<IrType> methodTypeArgs,
        DepthNode depth)
    {
        if (methodDecl.TypeParams is not { Count: > 0 } tps || methodTypeArgs.Count != tps.Count)
            return null;

        if (!_program.InterfacesByKey.TryGetValue(ifaceCanonicalKey, out var irIface))
            return null;

        string slotId = BuildMethodSlotId(methodDecl, methodTypeArgs);
        if (!_slotsByInterfaceKey.TryGetValue(ifaceCanonicalKey, out var slotList))
        {
            slotList = [];
            _slotsByInterfaceKey[ifaceCanonicalKey] = slotList;
        }

        var existing = slotList.FirstOrDefault(s => s.SlotId == slotId);
        if (existing is not null)
            return existing;

        if (!CheckDepth($"slot:{ifaceCanonicalKey}.{methodDecl.Name}", depth, out var nextDepth))
            return null;

        var startNamed = new ShardType.NamedType(irIface.BaseCanonicalKey, TypeArgs: IrTypesToShardTypes(irIface.TypeArgs));
        var ownerMap = BuildInterfaceOwnerTypeMap(startNamed, methodDecl: methodDecl) ?? irIface.TypeMap;
        var slotMap = new Dictionary<string, ShardType>(ownerMap, StringComparer.Ordinal);
        var shardMethodArgs = IrTypesToShardTypes(methodTypeArgs);
        for (int i = 0; i < tps.Count; i++)
            slotMap[tps[i].Name] = shardMethodArgs[i];

        bool isCapturingSpawnSlot = IsStdConcurrencyKey(irIface.BaseCanonicalKey)
            && methodDecl.Name == "spawn"
            && ModulePathHelper.ShortName(irIface.BaseCanonicalKey) is "TaskScope" or "Threads";
        var parameters = BuildParams(methodDecl.Parameters, slotMap, nextDepth, defaultFunctionScoped: !isCapturingSpawnSlot);
        var caps = BuildCapParams(methodDecl.WithCapabilities, slotMap, nextDepth);
        var retType = IrTypeConverter.FromTypeRef(methodDecl.ReturnType, slotMap, _symbols, defaultFunctionScoped: false);
        RecordType(retType, nextDepth);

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

        // Compiler.getTypeName<T>() registers the concrete type name as a constant.
        if (IsCompilerInterface(irIface.BaseCanonicalKey) && methodDecl.Name == "getTypeName" && methodTypeArgs is [var tnArg])
        {
            _program.TypeNamesMap[tnArg.MangledName] = tnArg.DisplayName;
            RecordType(tnArg, nextDepth);
        }

        // Propagate slot to every concrete impl implementing this interface (including subtypes and delegates).
        if (_program.ImplsByInterfaceKey.TryGetValue(ifaceCanonicalKey, out var impls))
        {
            foreach (var impl in impls.ToList())
                AttachSlotToImpl(impl, slot, nextDepth);
        }

        // Also propagate slot down to any already-instantiated derived interface sharing this method.
        foreach (var otherIface in _program.Interfaces.ToList())
        {
            if (otherIface.CanonicalKey == ifaceCanonicalKey)
                continue;
            if (GetInterfaceInstantiationClosure(new IrInterfaceType(otherIface.BaseCanonicalKey, otherIface.TypeArgs, otherIface.MangledName))
                .Contains(ifaceCanonicalKey))
            {
                if (otherIface.GenericSlots.All(s => s.SlotId != slotId))
                    otherIface.GenericSlots.Add(slot);
            }
        }

        return slot;
    }

    private void AttachExistingSlotsToImpl(IrImplDecl irImpl, DepthNode depth)
    {
        foreach (var ifaceKey in GetInterfaceInstantiationClosure(irImpl.InterfaceType))
        {
            if (!_slotsByInterfaceKey.TryGetValue(ifaceKey, out var slots))
                continue;
            foreach (var slot in slots.ToList())
                AttachSlotToImpl(irImpl, slot, depth);
        }
    }

    private void AttachSlotToImpl(IrImplDecl irImpl, IrGenericSlot slot, DepthNode depth)
    {
        var ifaceStart = new ShardType.NamedType(irImpl.InterfaceType.BaseCanonicalKey, TypeArgs: IrTypesToShardTypes(irImpl.InterfaceType.TypeArgs));
        var implMember = irImpl.Members.OfType<MemberMethodDecl>()
            .Select(m => m.Method)
            .FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForTarget(m, slot.MethodDecl, ifaceStart, _symbols));

        if (implMember is not null)
        {
            var mMap = new Dictionary<string, ShardType>(irImpl.TypeMap, StringComparer.Ordinal);
            if (implMember.TypeParams is { Count: > 0 } implTps && implTps.Count == slot.MethodTypeArgs.Count)
            {
                var shardArgs = IrTypesToShardTypes(slot.MethodTypeArgs);
                for (int i = 0; i < implTps.Count; i++)
                    mMap[implTps[i].Name] = shardArgs[i];
            }
            EnqueueImplMethod(irImpl, implMember, slot.MethodDecl, slot.MethodTypeArgs, mMap, isDelegated: false, delegateFieldName: null, slotId: slot.SlotId, depth);
            return;
        }

        // Check delegates implementing the interface declaring the slot.
        foreach (var del in irImpl.Delegates)
        {
            if (del.InterfaceType is null)
                continue;
            if (!GetInterfaceInstantiationClosure(del.InterfaceType).Contains(slot.InterfaceCanonicalKey))
                continue;
            string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
            EnqueueImplMethod(irImpl, slot.MethodDecl, slot.MethodDecl, slot.MethodTypeArgs, slot.TypeMap, isDelegated: true, delField, slotId: slot.SlotId, depth);
            return;
        }
    }

    private IrLibraryDecl EnqueueLibrary(string libKey, DepthNode depth)
    {
        if (_program.LibrariesByKey.TryGetValue(libKey, out var existing))
            return existing;

        var libDecl = _symbols.Libraries[libKey];
        var methods = libDecl.Members.OfType<MemberMethodDecl>().Select(m => m.Method).ToList();
        bool hasFields = libDecl.Members.Any(m => m is MemberFieldDecl or MemberVarDecl);
        bool isIntrinsicOnly = !hasFields && methods.Count > 0 && methods.All(IsIntrinsicMethod);

        string? ifaceKey = libDecl.InterfaceType is not null
            ? _symbols.ResolveTypeRefName(libDecl.InterfaceType)
            : null;

        var irLib = new IrLibraryDecl
        {
            CanonicalKey = libKey,
            MangledName = IrMangler.MangleTypeName("lib", libKey),
            Decl = libDecl,
            InterfaceKey = ifaceKey,
            IsIntrinsicOnly = isIntrinsicOnly
        };

        _program.LibrariesByKey[libKey] = irLib;
        _program.Libraries.Add(irLib);

        if (!isIntrinsicOnly)
            _worklist.Enqueue(() => PopulateLibrary(irLib, depth));

        return irLib;
    }

    private void PopulateLibrary(IrLibraryDecl irLib, DepthNode depth)
    {
        var emptyMap = new Dictionary<string, ShardType>();
        var libLocals = new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
        var ctx = new BodyContext(
            Owner: irLib,
            TypeMap: emptyMap,
            Depth: depth,
            EnclosingImplKey: null,
            EnclosingThisType: null,
            EnclosingLibraryKey: irLib.CanonicalKey,
            EnclosingFunctionKey: null,
            Locals: libLocals,
            ImplMembers: new HashSet<string>(StringComparer.Ordinal),
            Capabilities: [],
            LocalFunctions: new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

        foreach (var member in irLib.Decl.Members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                {
                    var fType = IrTypeConverter.FromTypeRef(mf.Field.Type, emptyMap, _symbols, defaultFunctionScoped: false);
                    RecordType(fType, depth);
                    libLocals[mf.Field.Name] = new IrScopeLocal(mf.Field.Name, fType, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
                    irLib.StaticFields.Add(new IrField
                    {
                        Name = mf.Field.Name,
                        Type = fType,
                        MangledName = IrMangler.MangleFieldName(mf.Field.Name),
                        IsVar = false,
                        IsInner = false,
                        Initializer = mf.Field.Initializer,
                        SourceDecl = mf.Field,
                        TypeMap = emptyMap
                    });
                    if (mf.Field.Initializer is not null)
                        WalkExpr(mf.Field.Initializer, ctx);
                    break;
                }
                case MemberVarDecl mv:
                {
                    var vType = InferVarDeclType(mv.VarDecl, ctx);
                    RecordType(vType, depth);
                    libLocals[mv.VarDecl.Name] = new IrScopeLocal(mv.VarDecl.Name, vType, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
                    irLib.StaticFields.Add(new IrField
                    {
                        Name = mv.VarDecl.Name,
                        Type = vType,
                        MangledName = IrMangler.MangleFieldName(mv.VarDecl.Name),
                        IsVar = false,
                        IsInner = false,
                        Initializer = mv.VarDecl.Initializer,
                        SourceVarDecl = mv.VarDecl,
                        TypeMap = emptyMap
                    });
                    if (mv.VarDecl.Initializer is not null)
                        WalkExpr(mv.VarDecl.Initializer, ctx);
                    break;
                }
                case DelegateAllDecl da:
                    irLib.Delegates.Add(new IrDelegateSpec(null, null, da.Target, IsDelegateAll: true));
                    WalkExpr(da.Target, ctx);
                    break;
                case DelegateMemberDecl dm:
                    irLib.Delegates.Add(new IrDelegateSpec(dm.InterfaceType, null, dm.Target, IsDelegateAll: false));
                    WalkExpr(dm.Target, ctx);
                    break;
            }
        }
    }

    private IrFunctionDecl? EnqueueLibraryMethod(
        string libKey,
        FunctionDecl methodDecl,
        IReadOnlyList<IrType> typeArgs,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth)
    {
        if (IsIntrinsicMethod(methodDecl))
            return null;

        string effectiveLibKey = libKey;
        FunctionDecl effectiveMethodDecl = methodDecl;
        if (_symbols.Libraries.TryGetValue(libKey, out var reqLib)
            && !reqLib.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, methodDecl)))
        {
            var ownerLib = _symbols.Libraries.FirstOrDefault(kv =>
                kv.Value.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, methodDecl))).Key;
            if (!string.IsNullOrEmpty(ownerLib))
            {
                effectiveLibKey = ownerLib;
            }
            else if (TryResolveConcreteLibraryMethod(libKey, methodDecl) is { } resolvedConcrete)
            {
                effectiveLibKey = resolvedConcrete.LibKey;
                effectiveMethodDecl = resolvedConcrete.Method;
            }
        }

        var irLib = EnqueueLibrary(effectiveLibKey, depth);
        var fn = EnqueueFunction(effectiveMethodDecl, typeArgs, typeMap, depth, isLibraryMethod: true, ownerLibraryKey: effectiveLibKey);
        if (fn is not null && !irLib.Methods.Contains(fn))
            irLib.Methods.Add(fn);
        return fn;
    }

    private (string LibKey, FunctionDecl Method)? TryResolveConcreteLibraryMethod(string libKey, FunctionDecl methodDecl)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(libKey);
        while (queue.Count > 0)
        {
            string curKey = queue.Dequeue();
            if (!visited.Add(curKey) || !_symbols.Libraries.TryGetValue(curKey, out var curLib))
                continue;

            var own = curLib.Members.OfType<MemberMethodDecl>()
                .Select(m => m.Method)
                .FirstOrDefault(m => m.Name == methodDecl.Name
                    && m.Parameters.Count == methodDecl.Parameters.Count
                    && m.Body is not null);
            if (own is not null)
                return (curKey, own);

            foreach (var member in curLib.Members)
            {
                Expr? target = member switch
                {
                    DelegateAllDecl da => da.Target,
                    DelegateMemberDecl dm => dm.Target,
                    _ => null
                };
                if (target is null)
                    continue;
                string delKey = _symbols.GetResolvedExprSymbol(target)
                    ?? target switch
                    {
                        IdentifierExpr id => id.Name,
                        QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                        ImplRefExpr ir => SymbolTable.ImplKey(ir.ImplName, _symbols.ResolveTypeRefName(ir.InterfaceType)),
                        _ => ""
                    };
                if (!string.IsNullOrEmpty(delKey))
                    queue.Enqueue(delKey);
            }
        }
        return null;
    }

    private void EnqueueListEmptyForElem(IrType elemType, DepthNode depth)
    {
        string? listKey = _symbols.FindBuiltinInterfaceKey("List");
        if (listKey is null)
            return;

        EnqueueInterface(listKey, [elemType], depth);

        string? libKey = _symbols.Libraries.Keys.FirstOrDefault(k =>
            _symbols.Libraries[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(_symbols.ResolveTypeRefName(it)) == "List");
        if (libKey is not null && _symbols.Libraries.TryGetValue(libKey, out var listLibDecl))
        {
            var emptyFnDecl = _symbols.FindLibraryMethod(listLibDecl, "empty");
            if (emptyFnDecl is not null)
            {
                EnqueueLibraryMethod(libKey, emptyFnDecl, [elemType], new Dictionary<string, ShardType>(), depth);
                return;
            }
        }

        string? arrImplKey = _symbols.Implementations.Keys.FirstOrDefault(k =>
            _symbols.Implementations[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(_symbols.ResolveTypeRefName(it)) == "List"
            && (_symbols.Implementations[k].TypeParams?.Count ?? 0) == 1);
        if (arrImplKey is not null)
            EnqueueNamedImpl(arrImplKey, [elemType], depth);
    }

    private IrFunctionDecl? EnqueueFunction(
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
        if (_program.FunctionsByDecl.TryGetValue((decl, argsKey), out var existing))
            return existing;

        string canonicalKey = ownerLibraryKey is not null
            ? $"{ownerLibraryKey}::{decl.Name}"
            : _symbols.GetCanonicalKey(decl);
        if (string.IsNullOrEmpty(canonicalKey))
            canonicalKey = decl.Name;

        if (!CheckDepth($"fn:{canonicalKey}", depth, out var nextDepth))
            return null;

        var fnTypeMap = new Dictionary<string, ShardType>(typeMap, StringComparer.Ordinal);
        if (decl.TypeParams is { Count: > 0 } tps && typeArgs.Count == tps.Count)
        {
            var shardArgs = IrTypesToShardTypes(typeArgs);
            for (int i = 0; i < tps.Count; i++)
                fnTypeMap[tps[i].Name] = shardArgs[i];
        }

        var parameters = BuildParams(decl.Parameters, fnTypeMap, nextDepth, defaultFunctionScoped: true);
        var caps = BuildCapParams(decl.WithCapabilities, fnTypeMap, nextDepth);
        var retType = IrTypeConverter.FromTypeRef(decl.ReturnType, fnTypeMap, _symbols, defaultFunctionScoped: false);
        RecordType(retType, nextDepth);

        string mangled = IrMangler.MangleFunctionName(
            canonicalKey,
            _symbols.GetFunctionMangleInfo(decl),
            typeArgs,
            ownerPrefix: isLocalFunction ? "local" : null);

        bool isIntrinsic = IsIntrinsicMethod(decl);
        var irFn = new IrFunctionDecl
        {
            CanonicalKey = canonicalKey,
            MangledName = mangled,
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

        _program.FunctionsByDecl[(decl, argsKey)] = irFn;
        _program.FunctionsByMangled[irFn.MangledName] = irFn;
        _program.Functions.Add(irFn);

        if (decl.WithCapabilities.Any(c => IsCompilerTypeRef(c.Type)))
            _program.MarkDirectCompilerUse(irFn);

        if (!isIntrinsic && decl.Body is not null)
        {
            var locals = enclosingLocalCtx is not null
                ? new Dictionary<string, IrScopeLocal>(enclosingLocalCtx.Locals, StringComparer.Ordinal)
                : new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal);
            foreach (var p in parameters)
                locals[p.Name] = new IrScopeLocal(p.Name, p.Type, IsVar: false, p.IsMutable, IsInner: false, IsParam: true);

            var allCaps = enclosingLocalCtx is not null
                ? enclosingLocalCtx.Capabilities.Concat(caps).ToList()
                : caps.ToList();

            var ctx = new BodyContext(
                Owner: irFn,
                TypeMap: fnTypeMap,
                Depth: nextDepth,
                EnclosingImplKey: enclosingLocalCtx?.EnclosingImplKey,
                EnclosingThisType: enclosingLocalCtx?.EnclosingThisType,
                EnclosingLibraryKey: ownerLibraryKey ?? enclosingLocalCtx?.EnclosingLibraryKey,
                EnclosingFunctionKey: canonicalKey,
                Locals: locals,
                ImplMembers: enclosingLocalCtx?.ImplMembers ?? new HashSet<string>(StringComparer.Ordinal),
                Capabilities: allCaps,
                LocalFunctions: enclosingLocalCtx is not null
                    ? new Dictionary<string, FunctionDecl>(enclosingLocalCtx.LocalFunctions, StringComparer.Ordinal)
                    : new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

            _worklist.Enqueue(() => WalkFunctionBody(decl.Body, ctx));
        }

        return irFn;
    }

    private IrAmbientDecl? EnqueueAmbient(string capabilityKey, DepthNode depth)
    {
        if (_program.AmbientsByKey.TryGetValue(capabilityKey, out var existing))
            return existing;

        var (capName, capArgs) = SymbolTable.ParseGenericKey(capabilityKey);
        if (!_symbols.Interfaces.ContainsKey(capName))
            return null;

        string shortCap = ModulePathHelper.ShortName(capName);
        if (shortCap == "Compiler" && capArgs.Count == 0)
        {
            var compIface = IrTypeConverter.MakeInterface(capName, []);
            var compAmb = new IrAmbientDecl
            {
                CapabilityKey = capabilityKey,
                MangledName = IrMangler.MangleAmbientName(capabilityKey),
                Kind = IrAmbientKind.Compiler,
                InterfaceType = compIface
            };
            _program.AmbientsByKey[capabilityKey] = compAmb;
            _program.Ambients.Add(compAmb);
            EnqueueInterface(capName, [], depth);
            return compAmb;
        }

        if (capArgs.Count != 1)
            return null;

        IrAmbientKind? kind = shortCap switch
        {
            "Eq" => IrAmbientKind.Eq,
            "Hash" => IrAmbientKind.Hash,
            "Ord" => IrAmbientKind.Ord,
            "Display" => IrAmbientKind.Display,
            "Encode" => IrAmbientKind.Encode,
            "Decode" => IrAmbientKind.Decode,
            _ => null
        };
        if (kind is null)
            return null;

        var targetShard = AmbientCapabilities.ParseSimpleTypeKey(capArgs[0], _symbols);
        if (targetShard is null || IrTypeConverter.ContainsUnboundTypeParam(targetShard, _symbols))
            return null;

        if (!CheckDepth($"amb:{capabilityKey}", depth, out var nextDepth))
            return null;

        var targetIr = IrTypeConverter.FromShardType(targetShard, null, _symbols, defaultFunctionScoped: false);
        var ifaceType = IrTypeConverter.MakeInterface(capName, [targetIr]);

        var amb = new IrAmbientDecl
        {
            CapabilityKey = capabilityKey,
            MangledName = IrMangler.MangleAmbientName(capabilityKey),
            Kind = kind.Value,
            InterfaceType = ifaceType,
            TargetType = targetIr
        };

        _program.AmbientsByKey[capabilityKey] = amb;
        _program.Ambients.Add(amb);
        RecordType(ifaceType, nextDepth);
        RecordType(targetIr, nextDepth);

        _worklist.Enqueue(() => PopulateAmbient(amb, capName, targetShard, nextDepth));
        return amb;
    }

    private void PopulateAmbient(IrAmbientDecl amb, string capName, ShardType targetShard, DepthNode depth)
    {
        switch (amb.Kind)
        {
            case IrAmbientKind.Eq:
            case IrAmbientKind.Hash:
            case IrAmbientKind.Ord:
                if (targetShard.IsNullableType)
                {
                    string baseKey = $"{capName}<{targetShard.AsNonNullable().AsReadOnly().ToCapabilityKey()}>";
                    amb.Dependencies.Add(baseKey);
                    EnqueueAmbient(baseKey, depth);
                }
                break;

            case IrAmbientKind.Display:
                PopulateDisplayAmbient(amb, capName, targetShard, depth);
                break;

            case IrAmbientKind.Encode:
                PopulateCodecAmbient(amb, capName, targetShard, isDecode: false, depth);
                break;

            case IrAmbientKind.Decode:
                PopulateCodecAmbient(amb, capName, targetShard, isDecode: true, depth);
                break;
        }
    }

    private void PopulateDisplayAmbient(IrAmbientDecl amb, string displayCapName, ShardType targetShard, DepthNode depth)
    {
        string targetKey = targetShard.AsReadOnly().ToCapabilityKeyWithNullability();
        if (AmbientCapabilities.TryResolveCollectionDisplayKind(targetKey, _symbols, out var colKind, out var keyOrElem, out var mapVal)
            && keyOrElem is not null)
        {
            var irElem = IrTypeConverter.FromShardType(keyOrElem, null, _symbols, defaultFunctionScoped: false);
            var irVal = mapVal is not null ? IrTypeConverter.FromShardType(mapVal, null, _symbols, defaultFunctionScoped: false) : null;
            RecordType(irElem, depth);
            if (irVal is not null)
                RecordType(irVal, depth);

            var displayKind = colKind switch
            {
                AmbientCapabilities.CollectionDisplayKind.List => IrCollectionDisplayKind.List,
                AmbientCapabilities.CollectionDisplayKind.Map => IrCollectionDisplayKind.Map,
                AmbientCapabilities.CollectionDisplayKind.Iterable => IrCollectionDisplayKind.Iterable,
                _ => IrCollectionDisplayKind.None
            };

            // Recreate immutable fields? Set via reflection-free replacement on list/dict? Actually, update helper properties below.
            ReplaceAmbient(amb, new IrAmbientDecl
            {
                CapabilityKey = amb.CapabilityKey,
                MangledName = amb.MangledName,
                Kind = amb.Kind,
                InterfaceType = amb.InterfaceType,
                TargetType = amb.TargetType,
                CollectionDisplayKind = displayKind,
                ElementOrKeyType = irElem,
                ValueType = irVal
            }, out amb);

            EnqueueDisplayDep(amb, displayCapName, keyOrElem, depth);
            if (mapVal is not null)
                EnqueueDisplayDep(amb, displayCapName, mapVal, depth);

            if (_symbols.FindBuiltinInterfaceKey("Iterable") is { } iterKey)
            {
                var iterElem = colKind == AmbientCapabilities.CollectionDisplayKind.Map && mapVal is not null
                    ? IrTypeConverter.MakeData(FindMapEntryKey(), [irElem, irVal!])
                    : irElem;
                EnqueueInterface(iterKey, [iterElem], depth);
                if (_symbols.FindBuiltinInterfaceKey("Iterator") is { } itKey)
                    EnqueueInterface(itKey, [iterElem], depth);
            }
        }
    }

    private void EnqueueDisplayDep(IrAmbientDecl amb, string displayCapName, ShardType elemType, DepthNode depth)
    {
        var nonNull = elemType.AsNonNullable().AsReadOnly();
        if (nonNull is ShardType.NamedType named)
        {
            string elemKey = named.ToCapabilityKey();
            if (_symbols.DataTypes.ContainsKey(named.Name)
                || _symbols.Enums.ContainsKey(named.Name)
                || _symbols.Unions.ContainsKey(named.Name)
                || _symbols.Errors.ContainsKey(named.Name)
                || AmbientCapabilities.TryResolveCollectionDisplayKind(elemKey, _symbols, out _, out _, out _))
            {
                string depKey = $"{displayCapName}<{elemKey}>";
                amb.Dependencies.Add(depKey);
                EnqueueAmbient(depKey, depth);
            }
        }
    }

    private void PopulateCodecAmbient(IrAmbientDecl amb, string codecCapName, ShardType targetShard, bool isDecode, DepthNode depth)
    {
        var info = CodecSynthesizability.ResolveTarget(targetShard, isDecode, _symbols);
        if (info is null)
            return;

        if (isDecode && CodecSynthesizability.FindBuiltinErrorKey(_symbols, "DecodeError") is { } errKey)
            EnqueueError(errKey, depth);

        string codecIfaceKey = _symbols.FindBuiltinInterfaceKey(isDecode ? "Decoder" : "Encoder")!;
        EnqueueInterface(codecIfaceKey, [], depth);

        var irCodecKind = info.Kind switch
        {
            CodecTargetKind.Primitive => IrCodecKind.Primitive,
            CodecTargetKind.Enum => IrCodecKind.Enum,
            CodecTargetKind.Union => IrCodecKind.Union,
            CodecTargetKind.Nullable => IrCodecKind.Nullable,
            CodecTargetKind.Data => IrCodecKind.Data,
            CodecTargetKind.List => IrCodecKind.List,
            CodecTargetKind.Set => IrCodecKind.Set,
            CodecTargetKind.Map => IrCodecKind.Map,
            CodecTargetKind.Iterable => IrCodecKind.Iterable,
            _ => IrCodecKind.None
        };

        IrType? elemIr = info.InnerOrKeyType is not null
            ? IrTypeConverter.FromShardType(info.InnerOrKeyType, null, _symbols, defaultFunctionScoped: false)
            : null;
        IrType? valIr = info.ValueType is not null
            ? IrTypeConverter.FromShardType(info.ValueType, null, _symbols, defaultFunctionScoped: false)
            : null;

        string? defaultImplKey = null;
        if (isDecode && info.Kind is CodecTargetKind.List or CodecTargetKind.Set or CodecTargetKind.Map)
        {
            string ifaceShort = info.Kind switch
            {
                CodecTargetKind.List => "List",
                CodecTargetKind.Set => "Set",
                _ => "Map"
            };
            if (_symbols.FindBuiltinInterfaceKey(ifaceShort) is { } colIfaceKey
                && CodecSynthesizability.FindDefaultCollectionImpl(colIfaceKey, _symbols) is { } colImpl)
            {
                defaultImplKey = _symbols.GetCanonicalKey(colImpl);
            }
        }

        ReplaceAmbient(amb, new IrAmbientDecl
        {
            CapabilityKey = amb.CapabilityKey,
            MangledName = amb.MangledName,
            Kind = amb.Kind,
            InterfaceType = amb.InterfaceType,
            TargetType = amb.TargetType,
            CodecKind = irCodecKind,
            ElementOrKeyType = elemIr,
            ValueType = valIr,
            DefaultCollectionImplKey = defaultImplKey
        }, out amb);

        switch (info.Kind)
        {
            case CodecTargetKind.Nullable when info.InnerOrKeyType is not null:
            {
                string innerKey = $"{codecCapName}<{info.InnerOrKeyType.AsReadOnly().ToCapabilityKeyWithNullability()}>";
                amb.Dependencies.Add(innerKey);
                EnqueueAmbient(innerKey, depth);
                break;
            }
            case CodecTargetKind.Union when info.UnionDecl is not null:
            {
                string structIfaceShort = isDecode ? "StructDecoder" : "StructEncoder";
                string structIfaceKey = _symbols.FindBuiltinInterfaceKey(structIfaceShort)!;
                EnqueueInterface(structIfaceKey, [], depth);
                var fieldMethod = _symbols.FindMethod(structIfaceKey, "field");
                if (fieldMethod is not null)
                    AddGenericInterfaceSlot(structIfaceKey, fieldMethod, [IrType.String], depth);
                EnqueueAmbient($"{codecCapName}<string>", depth);
                foreach (var variant in info.UnionDecl.Variants)
                {
                    foreach (var field in variant.Fields)
                    {
                        var fieldShard = ShardType.FromTypeRef(field.Type, _symbols).AsReadOnly();
                        if (info.DataTypeMap is { Count: > 0 })
                            fieldShard = GenericTypeSubstitution.Substitute(fieldShard, info.DataTypeMap);
                        var fieldIr = IrTypeConverter.FromShardType(fieldShard, null, _symbols, defaultFunctionScoped: false);
                        RecordType(fieldIr, depth);
                        if (fieldMethod is not null)
                            AddGenericInterfaceSlot(structIfaceKey, fieldMethod, [fieldIr], depth);
                        string depKey = $"{codecCapName}<{fieldShard.ToCapabilityKeyWithNullability()}>";
                        amb.Dependencies.Add(depKey);
                        EnqueueAmbient(depKey, depth);
                    }
                }
                break;
            }
            case CodecTargetKind.Data when info.DataDecl is not null:
            {
                string structIfaceShort = isDecode ? "StructDecoder" : "StructEncoder";
                string structIfaceKey = _symbols.FindBuiltinInterfaceKey(structIfaceShort)!;
                EnqueueInterface(structIfaceKey, [], depth);
                var fieldMethod = _symbols.FindMethod(structIfaceKey, "field");

                foreach (var field in info.DataDecl.Fields)
                {
                    var fieldShard = ShardType.FromTypeRef(field.Type, _symbols).AsReadOnly();
                    if (info.DataTypeMap is { Count: > 0 })
                        fieldShard = GenericTypeSubstitution.Substitute(fieldShard, info.DataTypeMap);

                    var fieldIr = IrTypeConverter.FromShardType(fieldShard, null, _symbols, defaultFunctionScoped: false);
                    RecordType(fieldIr, depth);

                    if (fieldMethod is not null)
                        AddGenericInterfaceSlot(structIfaceKey, fieldMethod, [fieldIr], depth);

                    string depKey = $"{codecCapName}<{fieldShard.ToCapabilityKeyWithNullability()}>";
                    amb.Dependencies.Add(depKey);
                    EnqueueAmbient(depKey, depth);
                }
                break;
            }
            case CodecTargetKind.List or CodecTargetKind.Set or CodecTargetKind.Iterable when info.InnerOrKeyType is not null:
            {
                string seqIfaceShort = isDecode ? "SeqDecoder" : "SeqEncoder";
                string seqIfaceKey = _symbols.FindBuiltinInterfaceKey(seqIfaceShort)!;
                EnqueueInterface(seqIfaceKey, [], depth);
                var seqMethod = _symbols.FindMethod(seqIfaceKey, isDecode ? "next" : "item");
                if (elemIr is not null)
                {
                    RecordType(elemIr, depth);
                    if (seqMethod is not null)
                        AddGenericInterfaceSlot(seqIfaceKey, seqMethod, [elemIr], depth);
                }
                string elemDep = $"{codecCapName}<{info.InnerOrKeyType.AsReadOnly().ToCapabilityKeyWithNullability()}>";
                amb.Dependencies.Add(elemDep);
                EnqueueAmbient(elemDep, depth);

                if (isDecode && defaultImplKey is not null && elemIr is not null)
                {
                    var colImpl = EnqueueNamedImpl(defaultImplKey, [elemIr], depth);
                    if (colImpl is not null)
                        EnqueueCollectionPolicyDeps(amb, colImpl, info.InnerOrKeyType, null, depth);
                }
                break;
            }
            case CodecTargetKind.Map when info.InnerOrKeyType is not null && info.ValueType is not null:
            {
                string mapIfaceShort = isDecode ? "MapDecoder" : "MapEncoder";
                string mapIfaceKey = _symbols.FindBuiltinInterfaceKey(mapIfaceShort)!;
                EnqueueInterface(mapIfaceKey, [], depth);
                if (elemIr is not null && valIr is not null)
                {
                    RecordType(elemIr, depth);
                    RecordType(valIr, depth);
                    if (isDecode)
                    {
                        if (_symbols.FindMethod(mapIfaceKey, "nextKey") is { } nextKey)
                            AddGenericInterfaceSlot(mapIfaceKey, nextKey, [elemIr], depth);
                        if (_symbols.FindMethod(mapIfaceKey, "nextValue") is { } nextVal)
                            AddGenericInterfaceSlot(mapIfaceKey, nextVal, [valIr], depth);
                    }
                    else
                    {
                        if (_symbols.FindMethod(mapIfaceKey, "entry") is { } entryMethod)
                            AddGenericInterfaceSlot(mapIfaceKey, entryMethod, [elemIr, valIr], depth);
                    }
                }
                string kDep = $"{codecCapName}<{info.InnerOrKeyType.AsReadOnly().ToCapabilityKeyWithNullability()}>";
                string vDep = $"{codecCapName}<{info.ValueType.AsReadOnly().ToCapabilityKeyWithNullability()}>";
                amb.Dependencies.Add(kDep);
                amb.Dependencies.Add(vDep);
                EnqueueAmbient(kDep, depth);
                EnqueueAmbient(vDep, depth);

                if (isDecode && defaultImplKey is not null && elemIr is not null && valIr is not null)
                {
                    var colImpl = EnqueueNamedImpl(defaultImplKey, [elemIr, valIr], depth);
                    if (colImpl is not null)
                        EnqueueCollectionPolicyDeps(amb, colImpl, info.InnerOrKeyType, info.ValueType, depth);
                }
                break;
            }
        }
    }

    private void EnqueueCollectionPolicyDeps(IrAmbientDecl amb, IrImplDecl colImpl, ShardType keyType, ShardType? valType, DepthNode depth)
    {
        if (colImpl.SourceDecl is not { UsesDependencies.Count: > 0 } srcDecl)
            return;

        var shardArgs = valType is not null ? new[] { keyType, valType } : new[] { keyType };
        var typeMap = srcDecl.TypeParams is { Count: > 0 }
            ? GenericTypeSubstitution.BuildTypeMap(srcDecl.TypeParams, shardArgs)
            : new Dictionary<string, ShardType>();

        foreach (var dep in srcDecl.UsesDependencies)
        {
            var depShard = ShardType.FromTypeRef(dep.Type, _symbols).AsReadOnly().AsNonNullable();
            if (typeMap.Count > 0)
                depShard = GenericTypeSubstitution.Substitute(depShard, typeMap);
            string depKey = depShard.ToCapabilityKey();
            amb.Dependencies.Add(depKey);
            EnqueueAmbient(depKey, depth);
        }
    }

    private void ReplaceAmbient(IrAmbientDecl oldAmb, IrAmbientDecl newAmb, out IrAmbientDecl result)
    {
        foreach (var d in oldAmb.Dependencies)
            newAmb.Dependencies.Add(d);
        _program.AmbientsByKey[oldAmb.CapabilityKey] = newAmb;
        int idx = _program.Ambients.IndexOf(oldAmb);
        if (idx >= 0)
            _program.Ambients[idx] = newAmb;
        result = newAmb;
    }

    private void WalkFunctionBody(FunctionBody body, BodyContext ctx)
    {
        switch (body)
        {
            case BlockBody bb:
                WalkBlock(bb.Block, ctx);
                break;
            case ExpressionBody eb:
                WalkExpr(eb.Expression, ctx);
                break;
            case DelegatedBody db:
                WalkExpr(db.Target, ctx);
                break;
        }
    }

    private void WalkBlock(BlockStmt block, BodyContext ctx)
    {
        var childLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
        var childLocalFns = new Dictionary<string, FunctionDecl>(ctx.LocalFunctions, StringComparer.Ordinal);
        var childCaps = new List<IrCapParam>(ctx.Capabilities);
        var childCtx = ctx with { Locals = childLocals, LocalFunctions = childLocalFns, Capabilities = childCaps };
        foreach (var stmt in block.Statements)
            WalkStmt(stmt, childCtx);
    }

    private void WalkStmt(Stmt stmt, BodyContext ctx)
    {
        switch (stmt)
        {
            case BlockStmt b:
                WalkBlock(b, ctx);
                break;
            case VarDeclStmt vd:
            {
                if (vd.Initializer is not null)
                    WalkExpr(vd.Initializer, ctx);
                var vType = InferVarDeclType(vd, ctx);
                RecordType(vType, ctx.Depth);
                ctx.Locals[vd.Name] = new IrScopeLocal(vd.Name, vType, vd.IsVar, vd.IsMutable, vd.IsInner, IsParam: false);
                break;
            }
            case AssignStmt a:
                WalkExpr(a.Target, ctx);
                WalkExpr(a.Value, ctx);
                break;
            case ExprStmt e:
                WalkExpr(e.Expression, ctx);
                break;
            case ReturnStmt r when r.Value is not null:
                WalkExpr(r.Value, ctx);
                break;
            case UseStmt u:
            {
                WalkExpr(u.Target, ctx);
                if (u.AnonymousImplMembers is not null
                    && ResolveUseTargetInterface(u.Target, ctx) is { } useIface)
                {
                    CreateAnonymousImpl(anonExpr: null, useStmt: u, useIface, u.AnonymousImplMembers, ctx);
                    ctx.Capabilities.Add(new IrCapParam(useIface.CanonicalKey, useIface, null, $"use_{ModulePathHelper.ShortName(useIface.BaseCanonicalKey)}", IsMutable: true, IsInner: false));
                }
                else if (IrTypeConverter.FromShardType(ResolveExprShardType(u.Target, ctx), ctx.TypeMap, _symbols) is IrInterfaceType usedIface)
                {
                    RecordType(usedIface, ctx.Depth);
                    ctx.Capabilities.Add(new IrCapParam(usedIface.CanonicalKey, usedIface, null, $"use_{ModulePathHelper.ShortName(usedIface.BaseCanonicalKey)}", IsMutable: true, IsInner: false));
                }
                break;
            }
            case UselibStmt s:
                WalkExpr(s.Target, ctx);
                break;
            case IfStmt i:
            {
                WalkExpr(i.Condition, ctx);
                var thenCtx = ctx;
                var patBindings = CollectIfPatternBindings(i.Condition);
                if (patBindings.Count > 0)
                {
                    var thenLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
                    foreach (var (name, bType) in patBindings)
                    {
                        var irT = IrTypeConverter.FromShardType(bType, ctx.TypeMap, _symbols, defaultFunctionScoped: false);
                        RecordType(irT, ctx.Depth);
                        thenLocals[name] = new IrScopeLocal(name, irT, IsVar: false, IsMutable: bType.IsMutableType, IsInner: false, IsParam: false);
                    }
                    thenCtx = ctx with { Locals = thenLocals };
                }
                WalkStmt(i.ThenBranch, thenCtx);
                if (i.ElseBranch is not null)
                    WalkStmt(i.ElseBranch, ctx);
                break;
            }
            case WhileStmt w:
                WalkExpr(w.Condition, ctx);
                WalkStmt(w.Body, ctx);
                break;
            case ForStmt f:
                WalkExpr(f.Range, ctx);
                var forCtx = ctx with { Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal) };
                forCtx.Locals[f.VarName] = new IrScopeLocal(f.VarName, IrType.Int64, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
                WalkStmt(f.Body, forCtx);
                break;
            case ForInStmt fi:
            {
                WalkExpr(fi.Collection, ctx);
                var colType = IrTypeConverter.FromShardType(ResolveExprShardType(fi.Collection, ctx), null, _symbols);
                RecordType(colType, ctx.Depth);
                IrType elemType = IrType.Int64;
                if (colType is IrRawArrayType rawArr)
                {
                    elemType = rawArr.ElementType;
                }
                else if (colType is IrStringType)
                {
                    elemType = IrType.Char;
                }
                else if (_symbols.FindBuiltinInterfaceKey("Iterable") is { } iterKey)
                {
                    var colShard = ResolveExprShardType(fi.Collection, ctx);
                    var matches = GenericTypeSubstitution.FindInterfaceInstantiations(colShard, iterKey, _symbols);
                    if (matches.Count == 1 && matches[0].TypeArgs is [var eShard])
                        elemType = IrTypeConverter.FromShardType(eShard, null, _symbols, defaultFunctionScoped: false);
                    EnqueueInterface(iterKey, [elemType], ctx.Depth);
                    if (_symbols.FindBuiltinInterfaceKey("Iterator") is { } itKey)
                        EnqueueInterface(itKey, [elemType], ctx.Depth);
                }
                var fiCtx = ctx with { Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal) };
                fiCtx.Locals[fi.VarName] = new IrScopeLocal(fi.VarName, elemType, IsVar: false, IsMutable: false, IsInner: false, IsParam: false);
                WalkStmt(fi.Body, fiCtx);
                break;
            }
            case ForLoopStmt fl:
            {
                var flCtx = ctx with { Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal) };
                if (fl.Init is not null)
                    WalkStmt(fl.Init, flCtx);
                if (fl.Condition is not null)
                    WalkExpr(fl.Condition, flCtx);
                if (fl.Step is not null)
                    WalkStmt(fl.Step, flCtx);
                WalkStmt(fl.Body, flCtx);
                break;
            }
            case LocalFunctionStmt lf:
            {
                ctx.LocalFunctions[lf.Function.Name] = lf.Function;
                if (lf.Function.TypeParams is null or { Count: 0 })
                    EnqueueFunction(lf.Function, [], ctx.TypeMap, ctx.Depth, isLocalFunction: true, enclosingLocalCtx: ctx);
                break;
            }
            case TestStmt ts:
            {
                if (ts.Test.Name is LiteralTestName lit)
                    WalkExpr(lit.NameExpr, ctx);
                WalkStmt(ts.Test.Body, ctx);
                break;
            }
        }
    }

    private void WalkExpr(Expr expr, BodyContext ctx)
    {
        if (_symbols.GetExprType(expr) is { } exprShard && !IrTypeConverter.ContainsUnboundTypeParam(Substitute(exprShard, ctx.TypeMap), _symbols))
        {
            var exprIr = IrTypeConverter.FromShardType(exprShard, ctx.TypeMap, _symbols, defaultFunctionScoped: expr is LambdaExpr);
            RecordType(exprIr, ctx.Depth);
        }

        switch (expr)
        {
            case IdentifierExpr id:
            {
                if (IsCompilerIdentifier(id.Name))
                    _program.MarkDirectCompilerUse(ctx.Owner);
                break;
            }
            case QualifiedRefExpr qr:
            {
                if (_symbols.GetResolvedExprSymbol(qr) is { } res && IsCompilerInterface(res))
                    _program.MarkDirectCompilerUse(ctx.Owner);
                break;
            }
            case GenericRefExpr gen:
            {
                var genName = _symbols.GetResolvedExprSymbol(gen) ?? gen.Name;
                var typeArgs = gen.TypeArgs.OfType<TypeRefArg>()
                    .Select(a => IrTypeConverter.FromTypeRef(a.Type, ctx.TypeMap, _symbols, defaultFunctionScoped: false))
                    .ToList();
                if (_symbols.DataTypes.ContainsKey(genName))
                    EnqueueData(genName, typeArgs, ctx.Depth);
                else if (_symbols.Interfaces.ContainsKey(genName))
                    EnqueueInterface(genName, typeArgs, ctx.Depth);
                break;
            }
            case ImplRefExpr implRef:
            {
                string ifaceName = _symbols.ResolveTypeRefName(implRef.InterfaceType);
                string implKey = _symbols.GetResolvedExprSymbol(implRef) is { } resolvedImpl
                    && _symbols.Implementations.ContainsKey(resolvedImpl)
                    ? resolvedImpl
                    : SymbolTable.ImplKey(implRef.ImplName, ifaceName);
                var typeArgs = ResolveTypeArgs(implRef.TypeArgs, ctx.TypeMap);
                EnqueueNamedImpl(implKey, typeArgs, ctx.Depth);
                break;
            }
            case AnonImplExpr anon:
            {
                if (IrTypeConverter.FromTypeRef(anon.InterfaceType, ctx.TypeMap, _symbols) is IrInterfaceType anonIface)
                    CreateAnonymousImpl(anon, useStmt: null, anonIface, anon.Members, ctx);
                break;
            }
            case LambdaExpr lambda:
                WalkLambda(lambda, ctx);
                break;
            case MemberAccessExpr ma:
                if (ma.Target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr
                    && _symbols.GetResolvedExprSymbol(ma.Target) is { } maSym)
                {
                    if (_symbols.Enums.ContainsKey(maSym))
                        EnqueueEnum(maSym, ctx.Depth);
                    else if (_symbols.Unions.ContainsKey(maSym))
                        RecordType(IrTypeConverter.FromShardType(ResolveExprShardType(ma, ctx), ctx.TypeMap, _symbols, defaultFunctionScoped: false), ctx.Depth);
                }
                WalkExpr(ma.Target, ctx);
                break;
            case StaticAccessExpr sa:
                if (sa.Target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr)
                {
                    if (_symbols.GetResolvedExprSymbol(sa.Target) is { } resSym)
                    {
                        if (_symbols.Enums.ContainsKey(resSym))
                        {
                            var irEnum = EnqueueEnum(resSym, ctx.Depth);
                            if (sa.MemberName == "values" && irEnum is not null && _symbols.FindBuiltinInterfaceKey("List") is { } listKey)
                            {
                                EnqueueInterface(listKey, [irEnum.EnumType], ctx.Depth);
                                if (CodecSynthesizability.FindDefaultCollectionImpl(listKey, _symbols) is { } arrayImpl)
                                    EnqueueNamedImpl(_symbols.GetCanonicalKey(arrayImpl), [irEnum.EnumType], ctx.Depth);
                            }
                        }
                    }
                }
                WalkExpr(sa.Target, ctx);
                CheckAmbientStaticAccess(sa, ctx);
                break;
            case TypedObjectInitExpr init:
            {
                WalkExpr(init.TypeTarget, ctx);
                foreach (var (_, val) in init.Fields)
                    WalkExpr(val, ctx);
                break;
            }
            case IndexExpr idx:
                _program.MarkDirectPanic(ctx.Owner);
                WalkExpr(idx.Target, ctx);
                WalkExpr(idx.Index, ctx);
                break;
            case UnaryExpr un:
                WalkExpr(un.Operand, ctx);
                break;
            case PostfixUnaryExpr post:
                if (post.Operator == "!")
                    _program.MarkDirectPanic(ctx.Owner);
                WalkExpr(post.Operand, ctx);
                break;
            case BinaryExpr bin:
                WalkBinaryExpr(bin, ctx);
                break;
            case IsExpr isExpr:
                WalkExpr(isExpr.Target, ctx);
                if (isExpr.MatchPattern is not null)
                    WalkPattern(isExpr.MatchPattern, ctx);
                break;
            case MatchExpr matchExpr:
                WalkMatchExpr(matchExpr, ctx);
                break;
            case SelectExpr selectExpr:
                WalkSelectExpr(selectExpr, ctx);
                break;
            case ContextualVariantExpr cv:
                if (cv.PositionalArgs is not null)
                    foreach (var a in cv.PositionalArgs) WalkExpr(a, ctx);
                break;
            case AsExpr asExpr:
                WalkExpr(asExpr.Target, ctx);
                RecordType(IrTypeConverter.FromTypeRef(asExpr.TargetType, ctx.TypeMap, _symbols, defaultFunctionScoped: false), ctx.Depth);
                break;
            case ReturnExpr ret when ret.Value is not null:
                WalkExpr(ret.Value, ctx);
                break;
            case OrElseExpr orElse:
                WalkExpr(orElse.Target, ctx);
                WalkExpr(orElse.Handler, ctx);
                break;
            case BlockExpr blockExpr:
            {
                var blockCtx = ctx with
                {
                    Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal),
                    LocalFunctions = new Dictionary<string, FunctionDecl>(ctx.LocalFunctions, StringComparer.Ordinal)
                };
                foreach (var s in blockExpr.Statements)
                    WalkStmt(s, blockCtx);
                if (blockExpr.ResultExpr is not null)
                    WalkExpr(blockExpr.ResultExpr, blockCtx);
                break;
            }
            case IfExpr ifExpr:
                WalkExpr(ifExpr.Condition, ctx);
                WalkExpr(ifExpr.ThenBranch, ctx);
                WalkExpr(ifExpr.ElseBranch, ctx);
                break;
            case InterpolatedStringExpr interp:
                foreach (var part in interp.Parts.OfType<ExprPart>())
                    WalkExpr(part.Expression, ctx);
                break;
            case ArrayLiteralExpr arr:
                foreach (var el in arr.Elements)
                    WalkExpr(el, ctx);
                if (_symbols.GetExprType(arr) is { } arrShard)
                {
                    var arrIr = IrTypeConverter.FromShardType(arrShard, ctx.TypeMap, _symbols, defaultFunctionScoped: false);
                    RecordType(arrIr, ctx.Depth);
                    if (arrIr is IrInterfaceType { TypeArgs: [var listElem] } li
                        && ModulePathHelper.ShortName(li.BaseCanonicalKey) == "List")
                    {
                        var arrayImplKey = _symbols.Implementations.Keys.FirstOrDefault(k =>
                            SymbolTable.TryParseImplKey(k, out var p)
                            && ModulePathHelper.ShortName(p.ImplName) == "Array"
                            && p.IfaceName == li.BaseCanonicalKey);
                        if (arrayImplKey is not null)
                            EnqueueNamedImpl(arrayImplKey, [listElem], ctx.Depth);
                    }
                }
                break;
            case CallExpr call:
                WalkCallExpr(call, ctx);
                break;
        }
    }

    private void WalkMatchExpr(MatchExpr matchExpr, BodyContext ctx)
    {
        foreach (var scr in matchExpr.Scrutinees)
            WalkExpr(scr, ctx);
        foreach (var arm in matchExpr.Arms)
        {
            var armLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
            WalkPattern(arm.Pattern, ctx, armLocals);
            var armCtx = ctx with { Locals = armLocals };
            if (arm.Guard is not null)
                WalkExpr(arm.Guard, armCtx);
            WalkExpr(arm.Body, armCtx);
        }
    }

    private void WalkPattern(Pattern pat, BodyContext ctx, Dictionary<string, IrScopeLocal>? locals = null)
    {
        if (_symbols.GetPatternType(pat) is { } pShard && pShard is not ShardType.UnknownType)
            RecordType(IrTypeConverter.FromShardType(pShard, ctx.TypeMap, _symbols, defaultFunctionScoped: false), ctx.Depth);

        switch (pat)
        {
            case BindingPattern bp when locals is not null && _symbols.GetPatternType(bp) is { } bType:
            {
                var irT = IrTypeConverter.FromShardType(bType, ctx.TypeMap, _symbols, defaultFunctionScoped: false);
                RecordType(irT, ctx.Depth);
                locals[bp.Name] = new IrScopeLocal(bp.Name, irT, IsVar: false, IsMutable: bType.IsMutableType, IsInner: false, IsParam: false);
                break;
            }
            case LiteralPattern lp:
                WalkExpr(lp.Literal, ctx);
                break;
            case RangePattern rp:
                WalkExpr(rp.Start, ctx);
                WalkExpr(rp.End, ctx);
                break;
            case VariantPattern vp:
                if (vp.Alias is not null && locals is not null && _symbols.GetPatternType(vp) is { } vpType)
                {
                    var vpIr = IrTypeConverter.FromShardType(vpType, ctx.TypeMap, _symbols, defaultFunctionScoped: false);
                    RecordType(vpIr, ctx.Depth);
                    locals[vp.Alias] = new IrScopeLocal(vp.Alias, vpIr, IsVar: false, IsMutable: vpType.IsMutableType, IsInner: false, IsParam: false);
                }
                if (vp.PositionalArgs is not null)
                    foreach (var a in vp.PositionalArgs) WalkPattern(a, ctx, locals);
                break;
            case OrPattern op:
                foreach (var alt in op.Alternatives) WalkPattern(alt, ctx, locals);
                break;
            case TuplePattern tp:
                foreach (var el in tp.Elements) WalkPattern(el, ctx, locals);
                break;
        }
    }

    private List<(string Name, ShardType Type)> CollectIfPatternBindings(Expr cond)
    {
        var result = new List<(string Name, ShardType Type)>();
        void Collect(Expr e)
        {
            if (e is IsExpr { IsNegated: false } isExpr)
                result.AddRange(_symbols.GetIsPatternBindings(isExpr));
            else if (e is BinaryExpr { Operator: "&&" } andExpr)
            {
                Collect(andExpr.Left);
                Collect(andExpr.Right);
            }
        }
        Collect(cond);
        return result;
    }

    private void WalkBinaryExpr(BinaryExpr bin, BodyContext ctx)
    {
        if (bin.Operator is "/" or "%")
            _program.MarkDirectPanic(ctx.Owner);

        if (_symbols.GetEqualityResolution(bin) is { } eqRes)
        {
            var operandShard = Substitute(eqRes.OperandType, ctx.TypeMap);
            if (!IrTypeConverter.ContainsUnboundTypeParam(operandShard, _symbols))
            {
                var (capName, _) = SymbolTable.ParseGenericKey(eqRes.CapabilityKey);
                string key = $"{capName}<{operandShard.AsReadOnly().ToCapabilityKey()}>";
                _program.RegisterDirectAmbient(ctx.Owner, key);
                EnqueueAmbient(key, ctx.Depth);
            }
        }

        WalkExpr(bin.Left, ctx);
        WalkExpr(bin.Right, ctx);
    }

    private void WalkCallExpr(CallExpr call, BodyContext ctx)
    {
        var resolvedTarget = _symbols.GetResolvedCallTarget(call);

        if (call.Callee is IdentifierExpr { Name: "panic" })
            _program.MarkDirectPanic(ctx.Owner);

        switch (call.Callee)
        {
            case StaticAccessExpr sa:
                HandleStaticCall(call, sa, resolvedTarget, ctx);
                break;
            case MemberAccessExpr ma:
                HandleMemberCall(call, ma, resolvedTarget, ctx);
                break;
            case ImplRefExpr implRef:
                WalkExpr(implRef, ctx);
                break;
            case IdentifierExpr id:
                HandleDirectCall(call, id.Name, null, resolvedTarget, ctx);
                break;
            case GenericRefExpr gen:
                HandleDirectCall(call, gen.Name, gen.TypeArgs, resolvedTarget, ctx);
                break;
            case QualifiedRefExpr qr:
                if (resolvedTarget is not null)
                {
                    var callTypeArgs = ResolveCallTypeArgs(call, null, ctx.TypeMap);
                    var callee = EnqueueFunction(resolvedTarget, callTypeArgs, ctx.TypeMap, ctx.Depth);
                    if (callee is not null)
                        _program.RegisterDirectCall(ctx.Owner, callee);
                }
                break;
            default:
                WalkExpr(call.Callee, ctx);
                break;
        }

        foreach (var arg in call.Arguments)
            WalkExpr(arg, ctx);
    }

    private void HandleStaticCall(CallExpr call, StaticAccessExpr sa, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        WalkExpr(sa.Target, ctx);

        if (sa.MemberName == "values"
            && _symbols.GetResolvedExprSymbol(sa.Target) is { } enumSym
            && _symbols.Enums.ContainsKey(enumSym))
        {
            var irEnum = EnqueueEnum(enumSym, ctx.Depth);
            if (irEnum is not null && _symbols.FindBuiltinInterfaceKey("List") is { } listKey)
            {
                EnqueueInterface(listKey, [irEnum.EnumType], ctx.Depth);
                if (CodecSynthesizability.FindDefaultCollectionImpl(listKey, _symbols) is { } arrayImpl)
                    EnqueueNamedImpl(_symbols.GetCanonicalKey(arrayImpl), [irEnum.EnumType], ctx.Depth);
            }
            return;
        }

        // RawArray intrinsics: alloc<T>, filled<T>, copy<T>
        if (sa.Target is IdentifierExpr rawId && _symbols.IsRawArrayName(_symbols.GetResolvedExprSymbol(rawId) ?? rawId.Name))
        {
            _program.MarkDirectPanic(ctx.Owner);
            var typeArgs = ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap);
            if (typeArgs is [var elemIr])
            {
                var actualElem = sa.MemberName == "alloc" ? IrTypeConverter.MakeOption(elemIr) : elemIr;
                RecordType(IrTypeConverter.MakeRawArray(actualElem), ctx.Depth);
            }
            return;
        }

        // Concurrency library intrinsics: Channel::*, Shared::*, Cancellation::*
        string saTargetKey = _symbols.GetResolvedExprSymbol(sa.Target) ?? (sa.Target as IdentifierExpr)?.Name ?? "";
        string saShort = ModulePathHelper.ShortName(saTargetKey);
        if (saShort is "Channel" or "Shared" or "Cancellation" && IsStdConcurrencyKey(saTargetKey))
        {
            HandleConcurrencyStaticCall(call, sa, saShort, ctx);
            return;
        }

        // Expect::expect(() -> void action) -> record lambda for scoped ActionExpectation (Open Question #1)
        if (sa.MemberName == "expect" && call.Arguments is [LambdaExpr actionLambda]
            && sa.Target is IdentifierExpr expectId
            && ModulePathHelper.ShortName(_symbols.GetResolvedExprSymbol(expectId) ?? expectId.Name) == "Expect")
        {
            _program.ExpectActionLambdas.Add(actionLambda);
        }

        // Ambient interface static access: Eq<T>.eq, Hash<T>.hash, Display<T>.display, Ord<T>.compare, Encode<T>.encode, Decode<T>.decode, Compiler.*
        if (CheckAmbientStaticAccess(sa, ctx))
        {
            if (IsCompilerTarget(sa.Target))
            {
                if (sa.MemberName is "getMyArgumentName" or "getMyArgumentExpression")
                {
                    _program.MarkDirectCompilerUse(ctx.Owner);
                }
                else if (sa.MemberName == "getTypeName")
                {
                    var typeArgs = ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap);
                    if (typeArgs is [var tnArg])
                    {
                        _program.TypeNamesMap[tnArg.MangledName] = tnArg.DisplayName;
                        RecordType(tnArg, ctx.Depth);
                    }
                }
            }
            return;
        }

        // Library method call
        var lib = _symbols.ResolveStaticLibrary(sa.Target);
        if (lib is not null)
        {
            string libKey = _symbols.GetCanonicalKey(lib);
            var method = resolvedTarget ?? _symbols.FindLibraryMethod(lib, sa.MemberName);
            if (method is not null)
            {
                var typeArgs = ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap);
                var irFn = EnqueueLibraryMethod(libKey, method, typeArgs, ctx.TypeMap, ctx.Depth);
                if (irFn is not null)
                    _program.RegisterDirectCall(ctx.Owner, irFn);
                else if (IsIntrinsicMethod(method) && (ModulePathHelper.ShortName(libKey) == "String" || (ModulePathHelper.ShortName(libKey) == "Math" && sa.MemberName == "clamp")))
                    _program.MarkDirectPanic(ctx.Owner);
            }
        }
    }

    private void HandleMemberCall(CallExpr call, MemberAccessExpr ma, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        if (ma.Target is IdentifierExpr or QualifiedRefExpr or GenericRefExpr
            && _symbols.GetResolvedExprSymbol(ma.Target) is { } maSym
            && _symbols.Unions.ContainsKey(maSym))
        {
            RecordType(IrTypeConverter.FromShardType(ResolveExprShardType(call, ctx), ctx.TypeMap, _symbols, defaultFunctionScoped: false), ctx.Depth);
            WalkExpr(ma.Target, ctx);
            return;
        }

        WalkExpr(ma.Target, ctx);

        var targetShard = ResolveExprShardType(ma.Target, ctx);
        var targetIr = IrTypeConverter.FromShardType(targetShard, null, _symbols);
        if (targetIr is IrOptionType opt)
            targetIr = opt.InnerType;

        if (targetIr is IrRawArrayType)
        {
            if (ma.MemberName is "get" or "set")
                _program.MarkDirectPanic(ctx.Owner);
            return;
        }

        if (targetIr is IrStringType)
        {
            if (ma.MemberName is "get" or "charAt" or "substring" or "substringFrom" or "remove" or "insert")
                _program.MarkDirectPanic(ctx.Owner);
            else if (ma.MemberName is "split" or "splitChar" or "splitLines")
                EnqueueListEmptyForElem(IrType.String, ctx.Depth);
            else if (ma.MemberName == "toChars")
                EnqueueListEmptyForElem(IrType.Char, ctx.Depth);
            return;
        }

        var methodTypeArgs = ResolveCallTypeArgs(call, ma.TypeArgs, ctx.TypeMap);

        // TestRunner.runCatchingPanic -> enables unwind & marks lambda scoped!
        if (ma.MemberName == "runCatchingPanic"
            && targetIr is IrInterfaceType trIface
            && ModulePathHelper.ShortName(trIface.BaseCanonicalKey) == "TestRunner")
        {
            _program.UsesUnwind = true;
            if (call.Arguments is [LambdaExpr panicLambda])
                _program.RunCatchingPanicLambdas.Add(panicLambda);
        }

        // Concurrency interface calls (Async, TaskScope, Task, Threads, ThreadHandle, Channel, Shared, Cancellation)
        if (targetIr is IrInterfaceType concIface && IsStdConcurrencyKey(concIface.BaseCanonicalKey))
        {
            _program.UsesConcurrency = true;
            string concShort = ModulePathHelper.ShortName(concIface.BaseCanonicalKey);
            if (concShort == "Async" && ma.MemberName == "scope")
            {
                _program.UsesUnwind = true;
                _program.MarkDirectPanic(ctx.Owner);
                SeedBuiltinIfPresent("TaskScope");
                if (call.Arguments is [LambdaExpr scopeLambda])
                    _program.AsyncScopeLambdas.Add(scopeLambda);
            }
            else if (concShort == "Async" && ma.MemberName == "sleep")
            {
                EnqueueConcurrencyError("CancelledError", ctx.Depth);
            }
            else if (concShort == "TaskScope" && ma.MemberName == "spawn")
            {
                _program.UsesUnwind = true;
                _program.MarkDirectPanic(ctx.Owner);
                if (call.Arguments is [LambdaExpr spawnLambda])
                {
                    _program.SpawnLambdas.Add(spawnLambda);
                    _program.MarkEscaping(spawnLambda);
                }
                if (methodTypeArgs is [var taskElem])
                {
                    RecordType(taskElem, ctx.Depth);
                    _program.RegisterDeepCopyType(taskElem);
                    if (_symbols.FindBuiltinInterfaceKey("Task") is { } taskKey)
                        EnqueueInterface(taskKey, [taskElem], ctx.Depth);
                }
            }
            else if (concShort == "Threads" && ma.MemberName == "spawn")
            {
                _program.UsesUnwind = true;
                _program.MarkDirectPanic(ctx.Owner);
                EnqueueConcurrencyError("ThreadError", ctx.Depth);
                if (call.Arguments is [LambdaExpr thrLambda])
                {
                    _program.ThreadSpawnLambdas.Add(thrLambda);
                    _program.MarkEscaping(thrLambda);
                }
                if (methodTypeArgs is [var thrElem])
                {
                    RecordType(thrElem, ctx.Depth);
                    _program.RegisterDeepCopyType(thrElem);
                    if (_symbols.FindBuiltinInterfaceKey("ThreadHandle") is { } thKey)
                        EnqueueInterface(thKey, [thrElem], ctx.Depth);
                }
            }
            else if (concShort == "ThreadHandle" && ma.MemberName == "join")
            {
                EnqueueConcurrencyError("ThreadError", ctx.Depth);
                if (concIface.TypeArgs is [var joinElem])
                {
                    RecordType(joinElem, ctx.Depth);
                    _program.RegisterDeepCopyType(joinElem);
                    EnqueueConcurrencyErrorResult(joinElem, "ThreadError", ctx.Depth);
                }
            }
            else if (concShort == "Channel")
            {
                EnqueueConcurrencyError("ChannelError", ctx.Depth);
                if (concIface.TypeArgs is [var chElem])
                {
                    RecordType(chElem, ctx.Depth);
                    _program.RegisterDeepCopyType(chElem);
                    RecordType(IrTypeConverter.MakeOption(chElem), ctx.Depth);
                    EnqueueConcurrencyErrorResult(chElem, "ChannelError", ctx.Depth);
                }
            }
            else if (concShort == "Shared" && concIface.TypeArgs is [var shElem])
            {
                RecordType(shElem, ctx.Depth);
                _program.RegisterDeepCopyType(shElem);
            }
            else if (concShort == "Cancellation" && ma.MemberName == "check")
            {
                EnqueueConcurrencyError("CancelledError", ctx.Depth);
            }
        }

        // Compiler capability instance call
        if (targetIr is IrInterfaceType compIface && IsCompilerInterface(compIface.BaseCanonicalKey))
        {
            if (ma.MemberName is "getMyArgumentName" or "getMyArgumentExpression")
                _program.MarkDirectCompilerUse(ctx.Owner);
            else if (ma.MemberName == "getTypeName" && methodTypeArgs is [var tnArg])
            {
                _program.TypeNamesMap[tnArg.MangledName] = tnArg.DisplayName;
                RecordType(tnArg, ctx.Depth);
            }
        }

        if (targetIr is IrInterfaceType ifaceIr)
        {
            EnqueueInterface(ifaceIr.BaseCanonicalKey, ifaceIr.TypeArgs, ctx.Depth);
            var methodDecl = resolvedTarget ?? _symbols.FindMethod(ifaceIr.BaseCanonicalKey, ma.MemberName);
            if (methodDecl is not null)
            {
                if (methodDecl.TypeParams is { Count: > 0 } && methodTypeArgs.Count == methodDecl.TypeParams.Count)
                {
                    var slot = AddGenericInterfaceSlot(ifaceIr.CanonicalKey, methodDecl, methodTypeArgs, ctx.Depth);
                    if (slot is not null)
                        _program.RegisterDirectCall(ctx.Owner, slot);
                }
                else if (_program.InterfacesByKey.TryGetValue(ifaceIr.CanonicalKey, out var irIfaceDecl))
                {
                    var m = irIfaceDecl.Methods.FirstOrDefault(x => ReferenceEquals(x.Decl, methodDecl) || x.MethodName == ma.MemberName);
                    if (m is not null)
                        _program.RegisterDirectCall(ctx.Owner, m);
                }
            }
        }
        else if (targetIr is IrImplType implIr && _program.ImplsByKey.TryGetValue(implIr.CanonicalKey, out var irImplDecl))
        {
            var ownMethod = irImplDecl.Members.OfType<MemberMethodDecl>()
                .Select(m => m.Method)
                .FirstOrDefault(m => (resolvedTarget is not null && ReferenceEquals(m, resolvedTarget))
                    || (m.Name == ma.MemberName && m.Parameters.Count == call.Arguments.Count));
            if (ownMethod is not null)
            {
                var mMap = new Dictionary<string, ShardType>(irImplDecl.TypeMap, StringComparer.Ordinal);
                if (ownMethod.TypeParams is { Count: > 0 } tps && methodTypeArgs.Count == tps.Count)
                {
                    var shardArgs = IrTypesToShardTypes(methodTypeArgs);
                    for (int i = 0; i < tps.Count; i++)
                        mMap[tps[i].Name] = shardArgs[i];
                }
                var irMethod = EnqueueImplMethod(irImplDecl, ownMethod, null, methodTypeArgs, mMap, isDelegated: false, null, null, ctx.Depth);
                if (irMethod is not null)
                    _program.RegisterDirectCall(ctx.Owner, irMethod);
            }
            else if (resolvedTarget is not null && irImplDecl.Delegates.Count > 0)
            {
                // Delegated method (e.g. `by next`): enqueue with isDelegated=true and delegate field name.
                foreach (var del in irImplDecl.Delegates)
                {
                    if (del.InterfaceType is null)
                        continue;
                    var delIfaceMethods = _symbols.GetAllInterfaceMethods(del.InterfaceType.BaseCanonicalKey);
                    if (delIfaceMethods.Any(m => ReferenceEquals(m, resolvedTarget) || (m.Name == ma.MemberName && m.Parameters.Count == call.Arguments.Count)))
                    {
                        string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
                        var delStart = new ShardType.NamedType(del.InterfaceType.BaseCanonicalKey, TypeArgs: IrTypesToShardTypes(del.InterfaceType.TypeArgs));
                        var mMap = BuildInterfaceOwnerTypeMap(delStart, methodDecl: resolvedTarget) ?? irImplDecl.TypeMap;
                        var irMethod = EnqueueImplMethod(irImplDecl, resolvedTarget, resolvedTarget, methodTypeArgs, mMap, isDelegated: true, delField, slotId: null, ctx.Depth);
                        if (irMethod is not null)
                            _program.RegisterDirectCall(ctx.Owner, irMethod);
                        break;
                    }
                }
            }
            // Otherwise if irImplDecl.Delegates isn't populated yet, PopulateImpl will enqueue the delegated method cleanly.
        }
    }

    private void HandleDirectCall(CallExpr call, string name, IReadOnlyList<TypeArg>? explicitTypeArgs, FunctionDecl? resolvedTarget, BodyContext ctx)
    {
        var callTypeArgs = ResolveCallTypeArgs(call, explicitTypeArgs, ctx.TypeMap);

        // Local function call?
        if (ctx.LocalFunctions.TryGetValue(name, out var localFn))
        {
            var irLocal = EnqueueFunction(localFn, callTypeArgs, ctx.TypeMap, ctx.Depth, isLocalFunction: true, enclosingLocalCtx: ctx);
            if (irLocal is not null)
                _program.RegisterDirectCall(ctx.Owner, irLocal);
            return;
        }

        // Sibling method call inside an Impl?
        if (ctx.EnclosingImplKey is not null
            && _program.ImplsByKey.TryGetValue(ctx.EnclosingImplKey, out var irImpl))
        {
            var ownMethod = irImpl.Members.OfType<MemberMethodDecl>()
                .Select(m => m.Method)
                .FirstOrDefault(m => (resolvedTarget is not null && ReferenceEquals(m, resolvedTarget)) || m.Name == name);
            if (ownMethod is not null)
            {
                var mMap = new Dictionary<string, ShardType>(irImpl.TypeMap, StringComparer.Ordinal);
                if (ownMethod.TypeParams is { Count: > 0 } tps && callTypeArgs.Count == tps.Count)
                {
                    var shardArgs = IrTypesToShardTypes(callTypeArgs);
                    for (int i = 0; i < tps.Count; i++)
                        mMap[tps[i].Name] = shardArgs[i];
                }
                var irMethod = EnqueueImplMethod(irImpl, ownMethod, null, callTypeArgs, mMap, isDelegated: false, null, null, ctx.Depth);
                if (irMethod is not null)
                    _program.RegisterDirectCall(ctx.Owner, irMethod);
                return;
            }
        }

        // Sibling method call inside a Library?
        if (ctx.EnclosingLibraryKey is not null
            && _symbols.Libraries.TryGetValue(ctx.EnclosingLibraryKey, out var lib))
        {
            var libMethod = lib.Members.OfType<MemberMethodDecl>()
                .Select(m => m.Method)
                .FirstOrDefault(m => (resolvedTarget is not null && ReferenceEquals(m, resolvedTarget)) || m.Name == name);
            if (libMethod is not null)
            {
                var irLibFn = EnqueueLibraryMethod(ctx.EnclosingLibraryKey, libMethod, callTypeArgs, ctx.TypeMap, ctx.Depth);
                if (irLibFn is not null)
                    _program.RegisterDirectCall(ctx.Owner, irLibFn);
                return;
            }
        }

        // Top-level free function call.
        if (resolvedTarget is not null)
        {
            if (_symbols.GetLocalFunctionCsName(resolvedTarget) is not null)
            {
                var irLocal = EnqueueFunction(resolvedTarget, callTypeArgs, ctx.TypeMap, ctx.Depth, isLocalFunction: true, enclosingLocalCtx: ctx);
                if (irLocal is not null)
                    _program.RegisterDirectCall(ctx.Owner, irLocal);
                return;
            }

            var ownerLib = _symbols.Libraries.FirstOrDefault(kv =>
                kv.Value.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, resolvedTarget))).Key;
            if (!string.IsNullOrEmpty(ownerLib))
            {
                var irLibFn = EnqueueLibraryMethod(ownerLib, resolvedTarget, callTypeArgs, ctx.TypeMap, ctx.Depth);
                if (irLibFn is not null)
                    _program.RegisterDirectCall(ctx.Owner, irLibFn);
                return;
            }

            var fn = EnqueueFunction(resolvedTarget, callTypeArgs, ctx.TypeMap, ctx.Depth);
            if (fn is not null)
                _program.RegisterDirectCall(ctx.Owner, fn);
        }
    }

    private bool CheckAmbientStaticAccess(StaticAccessExpr sa, BodyContext ctx)
    {
        if (sa.Target is GenericRefExpr gen)
        {
            string baseName = _symbols.GetResolvedExprSymbol(gen) ?? gen.Name;
            string shortName = ModulePathHelper.ShortName(baseName);
            if (shortName is "Eq" or "Hash" or "Ord" or "Display" or "Encode" or "Decode")
            {
                var args = gen.TypeArgs.OfType<TypeRefArg>()
                    .Select(a => Substitute(ShardType.FromTypeRef(a.Type, _symbols), ctx.TypeMap))
                    .ToList();
                if (args.Count == 1 && !IrTypeConverter.ContainsUnboundTypeParam(args[0], _symbols))
                {
                    string key = $"{baseName}<{args[0].AsReadOnly().ToCapabilityKeyWithNullability()}>";
                    _program.RegisterDirectAmbient(ctx.Owner, key);
                    EnqueueAmbient(key, ctx.Depth);
                    return true;
                }
            }
        }
        else if (IsCompilerTarget(sa.Target))
        {
            if (_symbols.FindBuiltinInterfaceKey("Compiler") is { } compKey)
            {
                _program.RegisterDirectAmbient(ctx.Owner, compKey);
                EnqueueAmbient(compKey, ctx.Depth);
            }
            return true;
        }
        return false;
    }

    private void WalkLambda(LambdaExpr lambda, BodyContext ctx)
    {
        IrFunctionType fnType;
        if (_symbols.GetExprType(lambda) is { } lambdaShard
            && IrTypeConverter.FromShardType(lambdaShard, ctx.TypeMap, _symbols, defaultFunctionScoped: true) is IrFunctionType ft)
        {
            fnType = ft;
        }
        else
        {
            var paramTypes = new List<IrType>(lambda.Parameters.Count);
            for (int i = 0; i < lambda.Parameters.Count; i++)
            {
                var pRef = lambda.ParameterTypes is not null && i < lambda.ParameterTypes.Count ? lambda.ParameterTypes[i] : null;
                paramTypes.Add(pRef is not null ? IrTypeConverter.FromTypeRef(pRef, ctx.TypeMap, _symbols) : IrType.Int64);
            }
            fnType = IrTypeConverter.MakeFunction(paramTypes, IrType.Void, isScoped: true);
        }

        string mangled = IrMangler.MangleTypeName("lam", $"lam_{++_lambdaCounter}");
        var irLambda = new IrLambdaDecl
        {
            SourceExpr = lambda,
            MangledName = mangled,
            FunctionType = fnType,
            TypeMap = ctx.TypeMap,
            EnclosingImplKey = ctx.EnclosingImplKey,
            EnclosingThisType = ctx.EnclosingThisType,
            EnclosingFunctionKey = ctx.EnclosingFunctionKey,
            IsScoped = true
        };

        _program.Lambdas.Add(irLambda);
        if (!_program.LambdasByExpr.TryGetValue(lambda, out var list))
        {
            list = [];
            _program.LambdasByExpr[lambda] = list;
        }
        list.Add(irLambda);

        _program.EnclosingLocals[irLambda] = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
        _program.EnclosingImplMembers[irLambda] = new HashSet<string>(ctx.ImplMembers, StringComparer.Ordinal);
        _program.EnclosingCapabilities[irLambda] = ctx.Capabilities.ToList();
        RecordType(fnType, ctx.Depth);

        var lamLocals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal);
        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            var pType = i < fnType.ParamTypes.Count ? fnType.ParamTypes[i] : IrType.Int64;
            lamLocals[lambda.Parameters[i]] = new IrScopeLocal(lambda.Parameters[i], pType, IsVar: false, IsMutable: false, IsInner: false, IsParam: true);
        }

        var lamCtx = ctx with { Owner = irLambda, Locals = lamLocals };
        foreach (var stmt in lambda.Body)
            WalkStmt(stmt, lamCtx);
    }

    private List<IrParam> BuildParams(
        IReadOnlyList<Parameter> parameters,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth,
        bool defaultFunctionScoped)
    {
        var result = new List<IrParam>(parameters.Count);
        for (int i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            string pName = p.Name ?? $"arg{i}";
            var pType = IrTypeConverter.FromTypeRef(p.Type, typeMap, _symbols, defaultFunctionScoped);
            RecordType(pType, depth);
            result.Add(new IrParam(pName, pType, p.Type.IsMutable));
        }
        return result;
    }

    private List<IrCapParam> BuildCapParams(
        IReadOnlyList<CapabilityRequirement> reqs,
        IReadOnlyDictionary<string, ShardType> typeMap,
        DepthNode depth)
    {
        var result = new List<IrCapParam>(reqs.Count);
        foreach (var req in reqs)
        {
            if (IrTypeConverter.FromTypeRef(req.Type, typeMap, _symbols) is IrInterfaceType ifaceType)
            {
                RecordType(ifaceType, depth);
                string shortCap = ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey);
                if (shortCap is "Eq" or "Hash" or "Ord" or "Display" or "Compiler")
                    EnqueueAmbient(ifaceType.CanonicalKey, depth);
                string pName = req.Alias ?? $"with_{IrMangler.MangleSegment(ifaceType.CanonicalKey)}";
                result.Add(new IrCapParam(ifaceType.CanonicalKey, ifaceType, req.Alias, pName, req.Type.IsMutable, req.IsInner));
            }
        }
        return result;
    }

    private IReadOnlyList<IrType> ResolveCallTypeArgs(
        CallExpr call,
        IReadOnlyList<TypeArg>? explicitArgs,
        IReadOnlyDictionary<string, ShardType> typeMap)
    {
        if (explicitArgs is { Count: > 0 })
            return ResolveTypeArgs(explicitArgs, typeMap);

        if (_symbols.GetCallTypeArgs(call) is { Count: > 0 } inferred)
            return inferred.Select(t => IrTypeConverter.FromShardType(t, typeMap, _symbols, defaultFunctionScoped: false)).ToList();

        if (call.Callee is StaticAccessExpr sa && _symbols.GetStaticCallTypeArgs(sa) is { Count: > 0 } staticInferred)
            return staticInferred.Select(t => IrTypeConverter.FromShardType(t, typeMap, _symbols, defaultFunctionScoped: false)).ToList();

        return [];
    }

    private IReadOnlyList<IrType> ResolveTypeArgs(IReadOnlyList<TypeArg>? typeArgs, IReadOnlyDictionary<string, ShardType> typeMap)
    {
        if (typeArgs is null or { Count: 0 })
            return [];
        return typeArgs.OfType<TypeRefArg>()
            .Select(a => IrTypeConverter.FromTypeRef(a.Type, typeMap, _symbols, defaultFunctionScoped: false))
            .ToList();
    }

    private IrType InferVarDeclType(VarDeclStmt vd, BodyContext ctx)
    {
        if (vd.ExplicitType is not null)
            return IrTypeConverter.FromTypeRef(vd.ExplicitType, ctx.TypeMap, _symbols, defaultFunctionScoped: vd.Initializer is LambdaExpr);
        if (vd.Initializer is not null)
            return IrTypeConverter.FromShardType(ResolveExprShardType(vd.Initializer, ctx), null, _symbols, defaultFunctionScoped: vd.Initializer is LambdaExpr);
        return IrType.Void;
    }

    private ShardType ResolveExprShardType(Expr expr, BodyContext ctx)
    {
        if (expr is IdentifierExpr id && ctx.Locals.TryGetValue(id.Name, out var local))
            return IrTypeToShardType(local.Type);
        if (_symbols.GetExprType(expr) is { } shardType)
            return Substitute(shardType, ctx.TypeMap);
        return ShardType.Unknown;
    }

    private static ShardType Substitute(ShardType type, IReadOnlyDictionary<string, ShardType> typeMap) =>
        typeMap.Count > 0 ? GenericTypeSubstitution.Substitute(type, typeMap) : type;

    private static Dictionary<string, ShardType> BuildIrTypeMap(IReadOnlyList<TypeParameter>? typeParams, IReadOnlyList<IrType> typeArgs)
    {
        var map = new Dictionary<string, ShardType>(StringComparer.Ordinal);
        if (typeParams is null)
            return map;
        int count = Math.Min(typeParams.Count, typeArgs.Count);
        for (int i = 0; i < count; i++)
            map[typeParams[i].Name] = IrTypeToShardType(typeArgs[i]);
        return map;
    }

    private static List<ShardType> IrTypesToShardTypes(IReadOnlyList<IrType> types) =>
        types.Select(IrTypeToShardType).ToList();

    private static ShardType IrTypeToShardType(IrType type) => type switch
    {
        IrVoidType => ShardType.Void,
        IrUnitType => ShardType.Void,
        IrNullType => ShardType.Null,
        IrPrimitiveType p => ShardType.Named(p.CanonicalKey),
        IrStringType => ShardType.Named("string"),
        IrStringCursorType => ShardType.Named("StringCursor"),
        IrEnumType en => ShardType.Named(en.BaseCanonicalKey),
        IrUnionType u => ShardType.Named(u.BaseCanonicalKey, typeArgs: u.TypeArgs.Count > 0 ? IrTypesToShardTypes(u.TypeArgs) : null),
        IrDataType d => ShardType.Named(d.BaseCanonicalKey, typeArgs: d.TypeArgs.Count > 0 ? IrTypesToShardTypes(d.TypeArgs) : null),
        IrErrorFamilyType e => ShardType.ErrorType(e.BaseCanonicalKey),
        IrInterfaceType i => ShardType.Named(i.BaseCanonicalKey, typeArgs: i.TypeArgs.Count > 0 ? IrTypesToShardTypes(i.TypeArgs) : null),
        IrImplType im => SymbolTable.TryParseImplKey(im.ImplKey, out var k)
            ? ShardType.Impl(k.ImplName, k.IfaceName, typeArgs: im.TypeArgs.Count > 0 ? IrTypesToShardTypes(im.TypeArgs) : null)
            : ShardType.Named(im.ImplKey),
        IrRawArrayType a => ShardType.Named("std/collections#RawArray", typeArgs: [IrTypeToShardType(a.ElementType)]),
        IrOptionType o => IrTypeToShardType(o.InnerType).WrapOptional(),
        IrResultType r => ShardType.ErrorUnion(IrTypeToShardType(r.ValueType), r.ErrorType.CanonicalKey),
        IrFunctionType f => new ShardType.FunctionType(IrTypesToShardTypes(f.ParamTypes), IrTypeToShardType(f.ReturnType)),
        _ => ShardType.Unknown
    };

    private HashSet<string> GetInterfaceInstantiationClosure(IrInterfaceType ifaceType)
    {
        string key = ifaceType.CanonicalKey;
        if (_interfaceClosureCache.TryGetValue(key, out var cached))
            return cached;

        var result = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<IrInterfaceType>();
        queue.Enqueue(ifaceType);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!result.Add(cur.CanonicalKey))
                continue;
            if (!_symbols.Interfaces.TryGetValue(cur.BaseCanonicalKey, out var decl))
                continue;
            var curMap = BuildIrTypeMap(decl.TypeParams, cur.TypeArgs);
            foreach (var baseRef in decl.BaseInterfaces)
            {
                if (IrTypeConverter.FromTypeRef(baseRef, curMap, _symbols) is IrInterfaceType baseIr)
                    queue.Enqueue(baseIr);
            }
        }
        _interfaceClosureCache[key] = result;
        return result;
    }

    private Dictionary<string, ShardType>? BuildInterfaceOwnerTypeMap(
        ShardType.NamedType startNamed,
        FieldDecl? fieldDecl = null,
        FunctionDecl? methodDecl = null)
    {
        var queue = new Queue<ShardType.NamedType>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(startNamed);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur.Name) || !_symbols.Interfaces.TryGetValue(cur.Name, out var decl))
                continue;

            var localMap = decl.TypeParams is { Count: > 0 } tp && cur.TypeArgs is { Count: > 0 } ca
                ? GenericTypeSubstitution.BuildTypeMap(tp, ca)
                : new Dictionary<string, ShardType>(StringComparer.Ordinal);

            bool ownsField = fieldDecl is not null && decl.Members.OfType<MemberFieldDecl>().Any(m => ReferenceEquals(m.Field, fieldDecl));
            bool ownsMethod = methodDecl is not null && decl.Members.OfType<MemberMethodDecl>().Any(m => ReferenceEquals(m.Method, methodDecl));
            if (ownsField || ownsMethod)
                return localMap;

            foreach (var baseRef in decl.BaseInterfaces)
            {
                if (ShardType.FromTypeRef(baseRef, _symbols) is ShardType.NamedType baseNamed)
                {
                    if (localMap.Count > 0)
                        baseNamed = (ShardType.NamedType)GenericTypeSubstitution.Substitute(baseNamed, localMap);
                    queue.Enqueue(baseNamed);
                }
            }
        }
        return null;
    }

    private BodyContext CreateMinimalContext(object owner, IReadOnlyDictionary<string, ShardType> typeMap, DepthNode depth) =>
        new(owner, typeMap, depth, null, null, null, null, new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), [], new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

    private IrInterfaceType? ResolveUseTargetInterface(Expr target, BodyContext ctx)
    {
        if (target is GenericRefExpr gen)
        {
            string rawGenName = _symbols.GetResolvedExprSymbol(gen)
                ?? _symbols.ResolveTypeRefName(new TypeRef(gen.Name, gen.TypeArgs, Namespace: gen.Namespace));
            string genName = SymbolTable.ParseGenericKey(rawGenName).Name;
            if (!_symbols.Interfaces.ContainsKey(genName) && gen.Namespace is not null)
            {
                string cand = ModulePathHelper.CanonicalName(gen.Namespace, gen.Name);
                if (_symbols.Interfaces.ContainsKey(cand))
                    genName = cand;
            }
            if (!_symbols.Interfaces.ContainsKey(genName) && _symbols.FindBuiltinInterfaceKey(gen.Name) is { } bKey)
                genName = bKey;
            if (_symbols.Interfaces.ContainsKey(genName))
            {
                var args = gen.TypeArgs.OfType<TypeRefArg>()
                    .Select(a => IrTypeConverter.FromTypeRef(a.Type, ctx.TypeMap, _symbols, defaultFunctionScoped: false))
                    .ToList();
                return IrTypeConverter.MakeInterface(genName, args);
            }
        }
        if (_symbols.GetResolvedExprSymbol(target) is { } sym && _symbols.Interfaces.ContainsKey(sym))
            return IrTypeConverter.MakeInterface(sym, []);
        if (target is IdentifierExpr id && _symbols.Interfaces.ContainsKey(id.Name))
            return IrTypeConverter.MakeInterface(id.Name, []);
        if (target is QualifiedRefExpr qr)
        {
            string qKey = ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
            if (_symbols.Interfaces.ContainsKey(qKey))
                return IrTypeConverter.MakeInterface(qKey, []);
        }
        return IrTypeConverter.FromShardType(ResolveExprShardType(target, ctx), ctx.TypeMap, _symbols) as IrInterfaceType;
    }

    private string FindMapEntryKey() =>
        _symbols.DataTypes.Keys.FirstOrDefault(k => ModulePathHelper.ShortName(k) == "MapEntry") ?? "std/collections#MapEntry";

    private string BuildMethodSlotId(FunctionDecl method, IReadOnlyList<IrType> typeArgs)
    {
        string args = typeArgs.Count > 0 ? $"<{string.Join(", ", typeArgs.Select(a => a.CanonicalKey))}>" : "";
        var mangle = _symbols.GetFunctionMangleInfo(method);
        string ov = mangle is not null ? $"_ov{mangle.OverloadIndex}" : "";
        return $"{method.Name}{ov}{args}({method.Parameters.Count})";
    }

    private static string GetDeclKey(FunctionDecl decl) =>
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(decl).ToString();

    private static bool IsIntrinsicMethod(FunctionDecl method) =>
        method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } };

    private static bool IsCompilerInterface(string key) =>
        ModulePathHelper.ShortName(key) == "Compiler";

    private bool IsCompilerTypeRef(TypeRef typeRef) =>
        IsCompilerInterface(_symbols.ResolveTypeRefName(typeRef));

    private static bool IsCompilerIdentifier(string name) =>
        name == "Compiler";

    private bool IsCompilerTarget(Expr target) => target switch
    {
        IdentifierExpr id => IsCompilerInterface(_symbols.GetResolvedExprSymbol(id) ?? id.Name),
        QualifiedRefExpr qr => IsCompilerInterface(_symbols.GetResolvedExprSymbol(qr) ?? qr.Name),
        _ => false
    };

    internal static bool IsDefaultActionExpectation(IrImplDecl impl)
    {
        if (!SymbolTable.TryParseImplKey(impl.ImplKey, out var k))
            return false;
        return ModulePathHelper.ShortName(k.ImplName) == "Default"
            && ModulePathHelper.ShortName(k.IfaceName) == "ActionExpectation";
    }

    internal static bool IsStdConcurrencyKey(string key)
    {
        string ns = ModulePathHelper.SplitCanonicalName(key).Namespace;
        return ns is "std/concurrency" or "";
    }

    private void EnqueueConcurrencyError(string shortName, DepthNode depth)
    {
        string? key = _symbols.Errors.Keys.FirstOrDefault(k => IsStdConcurrencyKey(k) && ModulePathHelper.ShortName(k) == shortName);
        if (key is not null)
            EnqueueError(key, depth);
    }

    private void EnqueueConcurrencyErrorResult(IrType valueType, string errorShortName, DepthNode depth)
    {
        string? errKey = _symbols.Errors.Keys.FirstOrDefault(k => IsStdConcurrencyKey(k) && ModulePathHelper.ShortName(k) == errorShortName);
        if (errKey is null)
            return;
        EnqueueError(errKey, depth);
        var valIr = valueType is IrVoidType ? IrType.Unit : valueType;
        var resIr = IrTypeConverter.MakeResult(valIr, IrTypeConverter.MakeError(errKey, _symbols));
        RecordType(resIr, depth);
    }

    private void HandleConcurrencyStaticCall(CallExpr call, StaticAccessExpr sa, string libShort, BodyContext ctx)
    {
        _program.UsesConcurrency = true;
        var typeArgs = ResolveCallTypeArgs(call, sa.TypeArgs, ctx.TypeMap);
        if (libShort == "Channel" && sa.MemberName is "bounded" or "unbounded")
        {
            EnqueueConcurrencyError("ChannelError", ctx.Depth);
            if (typeArgs is [var elemIr])
            {
                RecordType(elemIr, ctx.Depth);
                _program.RegisterDeepCopyType(elemIr);
                RecordType(IrTypeConverter.MakeOption(elemIr), ctx.Depth);
                EnqueueConcurrencyErrorResult(elemIr, "ChannelError", ctx.Depth);
                if (_symbols.FindBuiltinInterfaceKey("Channel") is { } chKey)
                    EnqueueInterface(chKey, [elemIr], ctx.Depth);
            }
        }
        else if (libShort == "Shared" && sa.MemberName == "of")
        {
            IrType? elemIr = typeArgs is [var explicitElem]
                ? explicitElem
                : call.Arguments.Count == 1
                    ? IrTypeConverter.FromShardType(ResolveExprShardType(call.Arguments[0], ctx), ctx.TypeMap, _symbols, defaultFunctionScoped: false)
                    : null;
            if (elemIr is not null)
            {
                RecordType(elemIr, ctx.Depth);
                _program.RegisterDeepCopyType(elemIr);
                if (_symbols.FindBuiltinInterfaceKey("Shared") is { } shKey)
                    EnqueueInterface(shKey, [elemIr], ctx.Depth);
            }
        }
        else if (libShort == "Cancellation" && sa.MemberName == "create")
        {
            SeedBuiltinIfPresent("Cancellation");
            SeedBuiltinIfPresent("CancellationSource");
            EnqueueConcurrencyError("CancelledError", ctx.Depth);
            EnqueueConcurrencyErrorResult(IrType.Void, "CancelledError", ctx.Depth);
        }
        else if (libShort == "Cancellation" && sa.MemberName == "withTimeout")
        {
            SeedBuiltinIfPresent("Cancellation");
            SeedBuiltinIfPresent("Async");
            EnqueueConcurrencyError("CancelledError", ctx.Depth);
            EnqueueConcurrencyErrorResult(IrType.Void, "CancelledError", ctx.Depth);
        }
    }

    private void WalkSelectExpr(SelectExpr sel, BodyContext ctx)
    {
        _program.UsesConcurrency = true;
        _program.UsesUnwind = true;
        _program.MarkDirectPanic(ctx.Owner);
        foreach (var arm in sel.Arms)
        {
            var armCtx = ctx with
            {
                Locals = new Dictionary<string, IrScopeLocal>(ctx.Locals, StringComparer.Ordinal),
                LocalFunctions = new Dictionary<string, FunctionDecl>(ctx.LocalFunctions, StringComparer.Ordinal)
            };
            switch (arm)
            {
                case SelectRecvArm r:
                    WalkExpr(r.ChannelExpr, ctx);
                    var chanIr = IrTypeConverter.FromShardType(ResolveExprShardType(r.ChannelExpr, ctx), ctx.TypeMap, _symbols);
                    if (chanIr is IrInterfaceType { TypeArgs: [var elemIr] })
                    {
                        RecordType(elemIr, ctx.Depth);
                        _program.RegisterDeepCopyType(elemIr);
                        if (r.BindingName is not null)
                            armCtx.Locals[r.BindingName] = new IrScopeLocal(r.BindingName, elemIr, false, r.IsMutable, false, false);
                    }
                    break;
                case SelectSendArm s:
                    WalkExpr(s.ChannelExpr, ctx);
                    WalkExpr(s.ValueExpr, ctx);
                    var sendChanIr = IrTypeConverter.FromShardType(ResolveExprShardType(s.ChannelExpr, ctx), ctx.TypeMap, _symbols);
                    if (sendChanIr is IrInterfaceType { TypeArgs: [var sElemIr] })
                    {
                        RecordType(sElemIr, ctx.Depth);
                        _program.RegisterDeepCopyType(sElemIr);
                    }
                    break;
                case SelectAfterArm a:
                    WalkExpr(a.DurationExpr, ctx);
                    break;
            }
            if (arm.BodyExpr is not null)
                WalkExpr(arm.BodyExpr, armCtx);
            if (arm.BodyStmt is not null)
                WalkStmt(arm.BodyStmt, armCtx);
        }
    }
}
