using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen;

/// <summary>
/// Maps a Shard local symbol to its Shard type name and the C# expression that evaluates it
/// (e.g., escaped local identifier or captured backing field).
/// </summary>
public sealed record LocalBinding(string TypeName, string CsExpression, ShardType? FullType = null);

/// <summary>
/// Active capability binding inside an <see cref="EmitterScope"/>.
/// </summary>
public sealed record EmittedCapabilityEntry(string Key, IReadOnlySet<string> Parts, string CsVar);

/// <summary>
/// Variable or capability captured from an outer scope into an anonymous implementation class.
/// </summary>
public sealed record CapturedVar(string ShardName, string TypeName, string CsArgExpr, string FieldName, ShardType? FullType = null);

/// <summary>
/// Lexical code-generation scope tracking local variable bindings, visible methods, and active capabilities.
/// </summary>
public sealed class EmitterScope(EmitterScope? parent = null)
{
    public TypeRef? CurrentReturnType { get; set; } = parent?.CurrentReturnType;
    public bool IsMemberScope { get; set; } = parent?.IsMemberScope ?? false;
    public string? EnclosingLibraryClassName { get; set; } = parent?.EnclosingLibraryClassName;
    public IReadOnlyList<TypeParameter> TypeParams { get; set; } = parent?.TypeParams ?? [];
    public Dictionary<string, LocalBinding> Locals { get; } = new();
    public Dictionary<string, LocalBinding> MemberFields { get; } = new();
    public Dictionary<string, FunctionDecl> Methods { get; } =
        parent is not null ? new(parent.Methods) : new();
    public Dictionary<string, (FunctionDecl Decl, string Qualifier)> InheritedStaticMethods { get; } =
        parent is not null ? new(parent.InheritedStaticMethods) : new();
    public Dictionary<string, (FunctionDecl Decl, string CsName)> LocalFunctions { get; } =
        parent is not null ? new(parent.LocalFunctions) : new();
    public List<EmittedCapabilityEntry> Capabilities { get; } =
        parent is not null ? new(parent.Capabilities) : new();
    private readonly Dictionary<string, string> _selectedLibraries = new();

    public (FunctionDecl Decl, string CsName)? LookupLocalFunction(string name) =>
        LocalFunctions.TryGetValue(name, out var fn) ? fn : null;

    public void SelectLibrary(string interfaceName, string libraryKey) =>
        _selectedLibraries[interfaceName] = libraryKey;

    public string? LookupSelectedLibrary(string interfaceName) =>
        _selectedLibraries.GetValueOrDefault(interfaceName) ?? parent?.LookupSelectedLibrary(interfaceName);

    public LocalBinding? LookupLocal(string name) =>
        Locals.TryGetValue(name, out var binding) ? binding : parent?.LookupLocal(name);

    public LocalBinding? LookupMemberField(string name) =>
        MemberFields.TryGetValue(name, out var binding) ? binding : parent?.LookupMemberField(name);

    public EmittedCapabilityEntry? FindProvider(string ifaceName) =>
        Capabilities.FirstOrDefault(e => e.Parts.Contains(ifaceName));

    public void SetCapability(ISymbolTable symbols, string key, string csVar)
    {
        var parts = symbols.GetInterfaceClosure(key).ToHashSet();
        Capabilities.RemoveAll(e => e.Key == key);
        Capabilities.Add(new EmittedCapabilityEntry(key, parts, csVar));
    }

    public void RevokeCapability(string key) =>
        Capabilities.RemoveAll(e => e.Key == key);

    public void SeedAmbient(ISymbolTable symbols)
    {
        foreach (var key in symbols.UsedAmbientKeys)
        {
            if (Capabilities.All(c => c.Key != key))
                SetCapability(symbols, key, $"{AmbientCapabilities.DefaultSingletonClassName(key)}.Instance");
        }
    }

    public Dictionary<string, LocalBinding> GetAllLocals()
    {
        var result = parent is not null ? parent.GetAllLocals() : new Dictionary<string, LocalBinding>();
        foreach (var (k, v) in Locals)
            result[k] = v;
        return result;
    }
}
