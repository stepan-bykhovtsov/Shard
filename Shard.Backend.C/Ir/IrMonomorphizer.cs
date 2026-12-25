using Shard.Backend.C.Ir.Monomorphization;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

public sealed record IrGenericSeed(
    string Kind,
    string CanonicalKey,
    IReadOnlyList<string> TypeArgKeys);

/// <summary>
/// Whole-program fixed-point monomorphization worklist orchestrator.
/// Coordinates <see cref="TypeDeclMonomorphizer"/>, <see cref="ImplAndSlotMonomorphizer"/>,
/// <see cref="AmbientMonomorphizer"/>, <see cref="BodyWalker"/>, and <see cref="CallWalker"/>.
/// </summary>
internal sealed class IrMonomorphizer
{
    public const int MaxMonomorphizationDepth = 32;

    private readonly MonomorphizerState _state;

    private IrMonomorphizer(ISymbolTable symbols, CompileOptions options, string modulePrefix)
    {
        _state = new MonomorphizerState(symbols, options) { ModulePrefix = modulePrefix };
        _state.Types = new TypeDeclMonomorphizer(_state);
        _state.Impls = new ImplAndSlotMonomorphizer(_state);
        _state.Ambients = new AmbientMonomorphizer(_state);
        _state.Body = new BodyWalker(_state);
        _state.Calls = new CallWalker(_state);
    }

    public static IrProgram Run(
        ISymbolTable symbols,
        CompileOptions options,
        string modulePrefix = "",
        bool seedAllConcrete = false,
        IReadOnlyList<string>? extraAmbientKeys = null,
        IReadOnlyList<IrGenericSeed>? extraGenericSeeds = null)
    {
        var mono = new IrMonomorphizer(symbols, options, modulePrefix);
        mono.Execute(seedAllConcrete, extraAmbientKeys, extraGenericSeeds);
        return mono._state.Program;
    }

    internal static bool IsDefaultActionExpectation(IrImplDecl impl)
    {
        if (!SymbolTable.TryParseImplKey(impl.ImplKey, out var k))
            return false;
        return ModulePathHelper.ShortName(k.ImplName) == "Default"
            && ModulePathHelper.ShortName(k.IfaceName) == "ActionExpectation";
    }

    internal static bool IsStdConcurrencyKey(string key) =>
        ModulePathHelper.SplitCanonicalName(key).Namespace is "std/concurrency" or "";

    internal static bool IsStdBytesKey(string key) =>
        ModulePathHelper.SplitCanonicalName(key).Namespace is "std/bytes" or "";

    internal static bool IsStdEnvKey(string key) =>
        ModulePathHelper.SplitCanonicalName(key).Namespace is "std/env" or "";

    internal static bool IsStdNetKey(string key) =>
        ModulePathHelper.SplitCanonicalName(key).Namespace is "std/net" or "";

    private void Execute(bool seedAllConcrete, IReadOnlyList<string>? extraAmbientKeys, IReadOnlyList<IrGenericSeed>? extraGenericSeeds)
    {
        SeedPrimitiveTypeNames();
        SeedNonIntrinsicLibraryStaticFields();

        if (seedAllConcrete)
            SeedAllConcreteTopLevelDeclarations();
        else if (_state.Options.Mode == CompileMode.Test)
            SeedTestMode();
        else
            SeedRunMode();

        if (extraGenericSeeds is { Count: > 0 })
            SeedExternalGenericRequests(extraGenericSeeds);

        var ambients = new HashSet<string>(_state.Symbols.UsedAmbientKeys, StringComparer.Ordinal);
        if (extraAmbientKeys is not null)
        {
            foreach (var k in extraAmbientKeys)
                ambients.Add(k);
        }
        foreach (var key in ambients.OrderBy(k => k, StringComparer.Ordinal))
            _state.Ambients.EnqueueAmbient(key, MonomorphizerState.RootDepth);

        while (_state.Worklist.Count > 0)
            _state.Worklist.Dequeue()();
    }

    private void SeedExternalGenericRequests(IReadOnlyList<IrGenericSeed> seeds)
    {
        var symbols = _state.Symbols;
        foreach (var seed in seeds)
        {
            var typeArgs = new List<IrType>(seed.TypeArgKeys.Count);
            bool allResolved = true;
            foreach (var argKey in seed.TypeArgKeys)
            {
                var resolved = IrTypeConverter.FromCanonicalKey(argKey, symbols);
                if (resolved is null)
                {
                    allResolved = false;
                    break;
                }
                typeArgs.Add(resolved);
            }
            if (!allResolved)
                continue;

            switch (seed.Kind)
            {
                case "interface":
                    if (symbols.Interfaces.ContainsKey(seed.CanonicalKey))
                        _state.Types.EnqueueInterface(seed.CanonicalKey, typeArgs, MonomorphizerState.RootDepth);
                    break;
                case "data":
                    if (symbols.DataTypes.ContainsKey(seed.CanonicalKey))
                        _state.Types.EnqueueData(seed.CanonicalKey, typeArgs, MonomorphizerState.RootDepth);
                    break;
                case "union":
                    if (symbols.Unions.ContainsKey(seed.CanonicalKey))
                        _state.Types.EnqueueUnion(seed.CanonicalKey, typeArgs, MonomorphizerState.RootDepth);
                    break;
                case "impl":
                    if (symbols.Implementations.ContainsKey(seed.CanonicalKey))
                        _state.Impls.EnqueueNamedImpl(seed.CanonicalKey, typeArgs, MonomorphizerState.RootDepth);
                    break;
                case "fun":
                    if (symbols.Functions.TryGetValue(seed.CanonicalKey, out var fn) && fn.TypeParams is { Count: > 0 })
                    {
                        var map = BuildTypeMap(fn.TypeParams, typeArgs);
                        _state.Types.EnqueueFunction(fn, typeArgs, map, MonomorphizerState.RootDepth);
                    }
                    break;
                case "lib_fun":
                    int sep = seed.CanonicalKey.IndexOf("::", StringComparison.Ordinal);
                    if (sep > 0)
                    {
                        string libKey = seed.CanonicalKey[..sep];
                        string methodName = seed.CanonicalKey[(sep + 2)..];
                        if (symbols.Libraries.TryGetValue(libKey, out var lib))
                        {
                            var method = lib.Members.OfType<MemberMethodDecl>()
                                .Select(m => m.Method)
                                .FirstOrDefault(m => m.Name == methodName && (m.TypeParams?.Count ?? 0) == typeArgs.Count);
                            if (method is not null && method.TypeParams is { Count: > 0 })
                            {
                                var map = BuildTypeMap(method.TypeParams, typeArgs);
                                _state.Types.EnqueueLibraryMethod(libKey, method, typeArgs, map, MonomorphizerState.RootDepth);
                            }
                        }
                    }
                    break;
                case "vslot":
                    int vsep = seed.CanonicalKey.IndexOf("::", StringComparison.Ordinal);
                    if (vsep > 0)
                    {
                        string ifaceKey = seed.CanonicalKey[..vsep];
                        string methodName = seed.CanonicalKey[(vsep + 2)..];
                        if (symbols.Interfaces.TryGetValue(ifaceKey, out var iface))
                        {
                            var method = iface.Members.OfType<MemberMethodDecl>()
                                .Select(m => m.Method)
                                .FirstOrDefault(m => m.Name == methodName && (m.TypeParams?.Count ?? 0) == typeArgs.Count);
                            if (method is not null)
                                _state.Impls.AddGenericInterfaceSlot(ifaceKey, method, typeArgs, MonomorphizerState.RootDepth);
                        }
                    }
                    break;
            }
        }
    }

    private Dictionary<string, ShardType> BuildTypeMap(IReadOnlyList<TypeParameter> typeParams, IReadOnlyList<IrType> typeArgs)
    {
        var map = new Dictionary<string, ShardType>(StringComparer.Ordinal);
        for (int i = 0; i < typeParams.Count && i < typeArgs.Count; i++)
            map[typeParams[i].Name] = IrTypeToShardType(typeArgs[i]);
        return map;
    }

    private static ShardType IrTypeToShardType(IrType type) => type switch
    {
        IrPrimitiveType p => ShardType.Named(p.DisplayName),
        IrStringType => ShardType.Named("string"),
        IrVoidType => new ShardType.VoidType(),
        IrUnitType => ShardType.Named("unit"),
        IrOptionType opt => IrTypeToShardType(opt.InnerType).WrapOptional(),
        IrResultType res => new ShardType.ErrorUnionType(IrTypeToShardType(res.ValueType), res.ErrorType.CanonicalKey),
        IrDataType d => new ShardType.NamedType(d.BaseCanonicalKey, TypeArgs: d.TypeArgs.Select(IrTypeToShardType).ToList()),
        IrInterfaceType i => new ShardType.NamedType(i.BaseCanonicalKey, TypeArgs: i.TypeArgs.Select(IrTypeToShardType).ToList()),
        IrUnionType u => new ShardType.NamedType(u.BaseCanonicalKey, TypeArgs: u.TypeArgs.Select(IrTypeToShardType).ToList()),
        IrEnumType en => ShardType.Named(en.BaseCanonicalKey),
        IrErrorFamilyType er => new ShardType.ErrorFamilyType(er.BaseCanonicalKey),
        IrImplType im => SymbolTable.TryParseImplKey(im.ImplKey, out var pk)
            ? new ShardType.ImplType(pk.ImplName, pk.IfaceName, TypeArgs: im.TypeArgs.Select(IrTypeToShardType).ToList())
            : new ShardType.NamedType(im.ImplKey, TypeArgs: im.TypeArgs.Select(IrTypeToShardType).ToList()),
        _ => ShardType.Named(type.CanonicalKey)
    };

    private void SeedPrimitiveTypeNames()
    {
        var map = _state.Program.TypeNamesMap;
        map[IrType.Int8.MangledName] = "int8";
        map[IrType.Int16.MangledName] = "int16";
        map[IrType.Int32.MangledName] = "int32";
        map[IrType.Int64.MangledName] = "int";
        map[IrType.UInt8.MangledName] = "uint8";
        map[IrType.UInt16.MangledName] = "uint16";
        map[IrType.UInt32.MangledName] = "uint32";
        map[IrType.UInt64.MangledName] = "uint64";
        map[IrType.Double.MangledName] = "double";
        map[IrType.Bool.MangledName] = "bool";
        map[IrType.Char.MangledName] = "char";
        map[IrType.String.MangledName] = "string";
        map[IrType.Unit.MangledName] = "void";
        map[IrType.Void.MangledName] = "void";
    }

    private void SeedRunMode()
    {
        var symbols = _state.Symbols;
        var mainFn = symbols.Functions.GetValueOrDefault("main")
            ?? symbols.Functions.FirstOrDefault(kv => ModulePathHelper.ShortName(kv.Key) == "main").Value;

        if (mainFn is null)
        {
            SeedAllConcreteTopLevelDeclarations();
            return;
        }

        _state.Program.HasMain = true;
        _state.Program.MainReturnsInt = mainFn.ReturnType?.Name is "int" or "int64";
        _state.Program.MainFunction = _state.Types.EnqueueFunction(mainFn, [], new Dictionary<string, ShardType>(), MonomorphizerState.RootDepth, isEntryPoint: true);

        foreach (var p in mainFn.Parameters)
            _state.RecordType(IrTypeConverter.FromTypeRef(p.Type, null, symbols), MonomorphizerState.RootDepth);
        foreach (var c in mainFn.WithCapabilities)
            _state.RecordType(IrTypeConverter.FromTypeRef(c.Type, null, symbols), MonomorphizerState.RootDepth);

        foreach (var name in new[] { "System", "Console", "ConsoleInput", "ConsoleOutput", "Clock", "Async", "Threads", "Cancellation", "Env", "Net" })
            _state.SeedBuiltinIfPresent(name);
    }

    private void SeedTestMode()
    {
        _state.Program.UsesUnwind = true;
        _state.SeedBuiltinIfPresent("TestRunner");

        foreach (var registered in _state.Symbols.Tests)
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
            _state.Program.Tests.Add(entry);

            var testCaps = new List<IrCapParam>();
            if (_state.Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
                testCaps.Add(new IrCapParam(trKey, IrTypeConverter.MakeInterface(trKey, []), null, "test_runner", IsMutable: true));
            _state.Program.EnclosingCapabilities[entry] = testCaps;

            var ctx = new BodyContext(
                entry, new Dictionary<string, ShardType>(), MonomorphizerState.RootDepth,
                null, null, null, null,
                new Dictionary<string, IrScopeLocal>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                testCaps,
                new Dictionary<string, FunctionDecl>(StringComparer.Ordinal));

            _state.Worklist.Enqueue(() =>
            {
                if (entry.NameExpr is not null)
                    _state.Body.WalkExpr(entry.NameExpr, ctx);
                _state.Body.WalkStmt(entry.Body, ctx);
            });
        }
    }

    private void SeedAllConcreteTopLevelDeclarations()
    {
        var symbols = _state.Symbols;
        foreach (var (ifaceKey, iface) in symbols.Interfaces)
        {
            if (!symbols.IsRawArrayName(ifaceKey) && !symbols.IsRawArraysName(ifaceKey) && iface.TypeParams is null or { Count: 0 })
                _state.Types.EnqueueInterface(ifaceKey, [], MonomorphizerState.RootDepth);
        }
        foreach (var (dataKey, data) in symbols.DataTypes)
        {
            if (data.TypeParams is null or { Count: 0 })
                _state.Types.EnqueueData(dataKey, [], MonomorphizerState.RootDepth);
        }
        foreach (var errKey in symbols.Errors.Keys)
            _state.Types.EnqueueError(errKey, MonomorphizerState.RootDepth);
        foreach (var (implKey, impl) in symbols.Implementations)
        {
            if (impl.TypeParams is null or { Count: 0 })
                _state.Impls.EnqueueNamedImpl(implKey, [], MonomorphizerState.RootDepth);
        }
        SeedLibraryAndFreeFunctions();
    }

    private void SeedLibraryAndFreeFunctions()
    {
        var symbols = _state.Symbols;
        foreach (var (libKey, lib) in symbols.Libraries)
        {
            var irLib = _state.Types.EnqueueLibrary(libKey, MonomorphizerState.RootDepth);
            if (irLib.IsIntrinsicOnly)
                continue;
            foreach (var member in lib.Members.OfType<MemberMethodDecl>())
            {
                if (member.Method.TypeParams is null or { Count: 0 } && !MonomorphizerState.IsIntrinsicMethod(member.Method))
                    _state.Types.EnqueueLibraryMethod(libKey, member.Method, [], new Dictionary<string, ShardType>(), MonomorphizerState.RootDepth);
            }
        }

        var funcs = symbols.FunctionOverloads.Count > 0
            ? symbols.FunctionOverloads.Values.SelectMany(x => x)
            : symbols.Functions.Values;
        foreach (var fn in funcs)
        {
            if (fn.TypeParams is null or { Count: 0 })
                _state.Types.EnqueueFunction(fn, [], new Dictionary<string, ShardType>(), MonomorphizerState.RootDepth);
        }
    }

    private void SeedNonIntrinsicLibraryStaticFields()
    {
        foreach (var (libKey, lib) in _state.Symbols.Libraries)
        {
            if (lib.Members.Any(m => m is MemberFieldDecl or MemberVarDecl))
                _state.Types.EnqueueLibrary(libKey, MonomorphizerState.RootDepth);
        }
    }
}
