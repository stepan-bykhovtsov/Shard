using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics;

public enum ImmutBoundaryKind
{
    None,
    Test,
    Spawn,
    ThreadSpawn
}

/// <summary>
/// Lexical semantic scope combining local variable types, visible member methods,
/// flow-narrowed smart-cast types, enclosing function context, and an <see cref="ICapabilityContainer"/>.
/// </summary>
public sealed class SemanticScope
{
    private readonly SemanticScope? _parent;
    private readonly Dictionary<string, ShardType> _declaredTypes = new();
    private readonly Dictionary<string, ShardType> _narrowedTypes = new();
    private readonly Dictionary<string, bool> _isVarBindings = new();
    private readonly Dictionary<string, bool> _isInnerBindings = new();
    private readonly Dictionary<string, bool> _isMemberField = new();
    private readonly Dictionary<string, TypeParameter> _typeParams = new();
    private readonly Dictionary<string, string> _selectedLibraries = new();
    private readonly Dictionary<string, List<(FunctionDecl Decl, string CsName)>> _localFunctions = new();
    private readonly Dictionary<string, List<FunctionDecl>> _methodOverloads = new();
    private readonly bool _blockOuterVarNarrowing;
    private readonly ImmutBoundaryKind _immutBoundary;

    public Dictionary<string, string> Locals { get; } = new();
    public Dictionary<string, FunctionDecl> Methods { get; }
    public ICapabilityContainer Capabilities { get; }

    internal ShardType? CurrentFunctionReturnType { get; set; }
    internal ShardType? ErrorVarType { get; set; }
    internal ShardType? ThisType { get; set; }
    internal bool IsInsideImpl { get; set; }
    internal bool IsInsideMutableMethod { get; set; }
    internal bool IsInsideLoop { get; set; }
    internal bool IsInsideTest { get; set; }
    internal bool IsInsideSpawnBoundary => _immutBoundary is ImmutBoundaryKind.Spawn or ImmutBoundaryKind.ThreadSpawn || (_parent?.IsInsideSpawnBoundary ?? false);
    internal UnitImportScope? UnitScope { get; set; }

    public SemanticScope(ICapabilityContainer capabilities)
    {
        _parent = null;
        Methods = new();
        Capabilities = capabilities;
    }

    private SemanticScope(
        SemanticScope parent,
        bool blockOuterVarNarrowing = false,
        ImmutBoundaryKind immutBoundary = ImmutBoundaryKind.None,
        ICapabilityContainer? capabilities = null)
    {
        _parent = parent;
        _blockOuterVarNarrowing = blockOuterVarNarrowing;
        _immutBoundary = immutBoundary;
        Methods = new(parent.Methods);
        foreach (var (name, list) in parent._methodOverloads)
            _methodOverloads[name] = new(list);
        Capabilities = capabilities ?? parent.Capabilities.Fork();
        CurrentFunctionReturnType = parent.CurrentFunctionReturnType;
        ErrorVarType = parent.ErrorVarType;
        ThisType = parent.ThisType;
        IsInsideImpl = parent.IsInsideImpl;
        IsInsideMutableMethod = parent.IsInsideMutableMethod;
        IsInsideLoop = parent.IsInsideLoop;
        IsInsideTest = parent.IsInsideTest;
        UnitScope = parent.UnitScope;
        foreach (var kv in parent._typeParams)
            _typeParams[kv.Key] = kv.Value;
    }

    internal void AddTypeParams(IReadOnlyList<TypeParameter>? typeParams)
    {
        if (typeParams is null) return;
        foreach (var tp in typeParams)
            _typeParams[tp.Name] = tp;
    }

    internal TypeParameter? LookupTypeParam(string name) =>
        _typeParams.GetValueOrDefault(name) ?? _parent?.LookupTypeParam(name);

    internal void SelectLibrary(string interfaceName, string libraryKey) =>
        _selectedLibraries[interfaceName] = libraryKey;

    internal string? LookupSelectedLibrary(string interfaceName) =>
        _selectedLibraries.GetValueOrDefault(interfaceName) ?? _parent?.LookupSelectedLibrary(interfaceName);

    public SemanticScope CreateChild() => new(this);

    internal SemanticScope CreateFunctionBoundaryChild() => new(this, blockOuterVarNarrowing: true)
    {
        IsInsideLoop = false,
        IsInsideTest = false
    };

    internal SemanticScope CreateTestBoundaryChild() => new(
        this,
        blockOuterVarNarrowing: true,
        immutBoundary: ImmutBoundaryKind.Test,
        capabilities: Capabilities.ForkReadOnly())
    {
        CurrentFunctionReturnType = ShardType.Void,
        ThisType = null,
        IsInsideLoop = false,
        IsInsideMutableMethod = false,
        IsInsideTest = true
    };

    internal SemanticScope CreateSpawnBoundaryChild(ImmutBoundaryKind kind) => new(
        this,
        blockOuterVarNarrowing: true,
        immutBoundary: kind,
        capabilities: Capabilities.ForkReadOnly())
    {
        CurrentFunctionReturnType = null,
        ThisType = ThisType?.AsReadOnly(),
        IsInsideLoop = false,
        IsInsideMutableMethod = false,
        IsInsideTest = kind == ImmutBoundaryKind.Spawn && IsInsideTest
    };

    internal void AddMethod(FunctionDecl method)
    {
        Methods.TryAdd(method.Name, method);
        if (!_methodOverloads.TryGetValue(method.Name, out var list))
        {
            list = [];
            _methodOverloads[method.Name] = list;
        }
        list.Add(method);
    }

    internal IReadOnlyList<FunctionDecl> GetMethods(string name) =>
        _methodOverloads.TryGetValue(name, out var list)
            ? list
            : Methods.TryGetValue(name, out var single)
                ? [single]
                : [];

    internal void SetLocalFunction(string name, FunctionDecl decl, string csName) =>
        AddLocalFunction(decl, csName);

    internal void AddLocalFunction(FunctionDecl decl, string csName)
    {
        if (!_localFunctions.TryGetValue(decl.Name, out var list))
        {
            list = [];
            _localFunctions[decl.Name] = list;
        }
        list.Add((decl, csName));
    }

    internal (FunctionDecl Decl, string CsName)? LookupLocalFunction(string name) =>
        LookupLocalFunctions(name) is { Count: > 0 } list ? list[0] : null;

    internal IReadOnlyList<(FunctionDecl Decl, string CsName)>? LookupLocalFunctions(string name) =>
        _localFunctions.TryGetValue(name, out var fnList) ? fnList : _parent?.LookupLocalFunctions(name);

    internal IReadOnlyList<(FunctionDecl Decl, string CsName)> GetLocalFunctionsInCurrentBlock(string name) =>
        _localFunctions.TryGetValue(name, out var list) ? list : [];

    internal bool HasLocalVarInCurrentBlock(string name) =>
        _declaredTypes.ContainsKey(name);

    internal bool HasLocalFunctionInCurrentBlock(string name) =>
        _localFunctions.ContainsKey(name);

    public string? LookupLocalType(string name) =>
        LookupLocalShardType(name)?.ToSymbolName();

    internal void SetLocal(string name, ShardType type, bool isVar = false, bool isInner = false, bool isMemberField = false)
    {
        _declaredTypes[name] = type;
        _narrowedTypes.Remove(name);
        _isVarBindings[name] = isVar;
        _isInnerBindings[name] = isInner;
        _isMemberField[name] = isMemberField;
        SyncLegacyLocal(name, type);
    }

    internal bool IsVarBinding(string name) =>
        _isVarBindings.TryGetValue(name, out var isVar) ? isVar : _parent?.IsVarBinding(name) ?? false;

    internal bool IsInnerBinding(string name) =>
        _isInnerBindings.TryGetValue(name, out var isInner) ? isInner : _parent?.IsInnerBinding(name) ?? false;

    internal bool IsMemberField(string name) =>
        _isMemberField.TryGetValue(name, out var isField) ? isField : _parent?.IsMemberField(name) ?? false;

    internal void SetNarrowed(string name, ShardType type)
    {
        _narrowedTypes[name] = type;
        SyncLegacyLocal(name, type);
    }

    internal ShardType? LookupLocalShardType(string name) =>
        LookupLocalShardTypeCore(name, crossedTestBoundary: false, crossedFunctionBoundary: false);

    private ShardType? LookupLocalShardTypeCore(string name, bool crossedTestBoundary, bool crossedFunctionBoundary)
    {
        ShardType? found = null;
        if (!crossedFunctionBoundary && _narrowedTypes.TryGetValue(name, out var narrowed))
            found = narrowed;
        else if (_declaredTypes.TryGetValue(name, out var declared))
            found = declared;
        else if (Locals.TryGetValue(name, out var legacyName))
            found = ShardType.FromExternalName(legacyName);

        if (found is not null)
            return crossedTestBoundary ? found.AsReadOnly() : found;

        if (_parent is null)
            return null;

        return _parent.LookupLocalShardTypeCore(
            name,
            crossedTestBoundary || _immutBoundary != ImmutBoundaryKind.None,
            crossedFunctionBoundary || _blockOuterVarNarrowing);
    }

    internal bool IsOuterToTestBoundary(string name) =>
        GetOuterImmutBoundary(name) == ImmutBoundaryKind.Test;

    internal ImmutBoundaryKind GetOuterImmutBoundary(string name)
    {
        if (_declaredTypes.ContainsKey(name) || Locals.ContainsKey(name))
            return ImmutBoundaryKind.None;

        if (_immutBoundary != ImmutBoundaryKind.None)
            return _immutBoundary;

        return _parent?.GetOuterImmutBoundary(name) ?? ImmutBoundaryKind.None;
    }

    internal ShardType? LookupDeclaredShardType(string name)
    {
        if (_declaredTypes.TryGetValue(name, out var declared))
            return declared;

        if (!_narrowedTypes.ContainsKey(name) && Locals.TryGetValue(name, out var legacyName))
            return ShardType.FromExternalName(legacyName);

        return _parent?.LookupDeclaredShardType(name);
    }

    internal bool IsNarrowed(string name) =>
        LookupLocalShardType(name) is { } current
        && LookupDeclaredShardType(name) is { } declared
        && !Equals(current, declared);

    private void SyncLegacyLocal(string name, ShardType type)
    {
        if (type.ToSymbolName() is string symbolName)
            Locals[name] = symbolName;
        else
            Locals.Remove(name);
    }
}
