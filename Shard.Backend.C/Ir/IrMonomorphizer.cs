using Shard.Backend.C.Ir.Monomorphization;
using Shard.Compiler.Ast;
using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Whole-program fixed-point monomorphization worklist orchestrator.
/// Coordinates <see cref="TypeDeclMonomorphizer"/>, <see cref="ImplAndSlotMonomorphizer"/>,
/// <see cref="AmbientMonomorphizer"/>, <see cref="BodyWalker"/>, and <see cref="CallWalker"/>.
/// </summary>
internal sealed class IrMonomorphizer
{
    public const int MaxMonomorphizationDepth = 32;

    private readonly MonomorphizerState _state;

    private IrMonomorphizer(ISymbolTable symbols, CompileOptions options)
    {
        _state = new MonomorphizerState(symbols, options);
        _state.Types = new TypeDeclMonomorphizer(_state);
        _state.Impls = new ImplAndSlotMonomorphizer(_state);
        _state.Ambients = new AmbientMonomorphizer(_state);
        _state.Body = new BodyWalker(_state);
        _state.Calls = new CallWalker(_state);
    }

    public static IrProgram Run(ISymbolTable symbols, CompileOptions options)
    {
        var mono = new IrMonomorphizer(symbols, options);
        mono.Execute();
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

    private void Execute()
    {
        SeedPrimitiveTypeNames();
        SeedNonIntrinsicLibraryStaticFields();

        if (_state.Options.Mode == CompileMode.Test)
            SeedTestMode();
        else
            SeedRunMode();

        foreach (var key in _state.Symbols.UsedAmbientKeys.OrderBy(k => k, StringComparer.Ordinal))
            _state.Ambients.EnqueueAmbient(key, MonomorphizerState.RootDepth);

        while (_state.Worklist.Count > 0)
            _state.Worklist.Dequeue()();
    }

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

        foreach (var name in new[] { "System", "Console", "ConsoleInput", "ConsoleOutput", "Clock", "Async", "Threads", "Cancellation" })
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
