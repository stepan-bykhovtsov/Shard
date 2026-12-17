using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

/// <summary>
/// Lexical semantic scope combining local variable types, visible member methods,
/// flow-narrowed smart-cast types, enclosing function context, and an <see cref="ICapabilityContainer"/>.
/// </summary>
public sealed class SemanticScope
{
    private readonly SemanticScope? _parent;
    private readonly Dictionary<string, ShardType> _declaredTypes = new();
    private readonly Dictionary<string, ShardType> _narrowedTypes = new();

    public Dictionary<string, string> Locals { get; } = new();
    public Dictionary<string, FunctionDecl> Methods { get; }
    public ICapabilityContainer Capabilities { get; }

    internal ShardType? CurrentFunctionReturnType { get; set; }
    internal ShardType? ErrorVarType { get; set; }

    public SemanticScope(ICapabilityContainer capabilities)
    {
        _parent = null;
        Methods = new();
        Capabilities = capabilities;
    }

    private SemanticScope(SemanticScope parent)
    {
        _parent = parent;
        Methods = new(parent.Methods);
        Capabilities = parent.Capabilities.Fork();
        CurrentFunctionReturnType = parent.CurrentFunctionReturnType;
        ErrorVarType = parent.ErrorVarType;
    }

    public SemanticScope CreateChild() => new(this);

    public string? LookupLocalType(string name) =>
        LookupLocalShardType(name)?.ToSymbolName();

    internal void SetLocal(string name, ShardType type)
    {
        _declaredTypes[name] = type;
        _narrowedTypes.Remove(name);
        SyncLegacyLocal(name, type);
    }

    internal void SetNarrowed(string name, ShardType type)
    {
        _narrowedTypes[name] = type;
        SyncLegacyLocal(name, type);
    }

    internal ShardType? LookupLocalShardType(string name)
    {
        if (_narrowedTypes.TryGetValue(name, out var narrowed))
            return narrowed;

        if (_declaredTypes.TryGetValue(name, out var declared))
            return declared;

        if (Locals.TryGetValue(name, out var legacyName))
            return ShardType.FromExternalName(legacyName);

        return _parent?.LookupLocalShardType(name);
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
