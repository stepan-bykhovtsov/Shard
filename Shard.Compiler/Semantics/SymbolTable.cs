using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class SymbolTable : ISymbolTable
{
    private readonly Dictionary<(string ImplName, string IfaceName), ImplementationDecl> _implementationsByKey = new();
    private readonly Dictionary<(string LibName, string IfaceName), LibraryDecl> _librariesByKey = new();

    public Dictionary<string, InterfaceDecl> Interfaces { get; } = new();
    public Dictionary<string, LibraryDecl> Libraries { get; } = new();
    public Dictionary<string, DataDecl> DataTypes { get; } = new();
    public Dictionary<string, FunctionDecl> Functions { get; } = new();
    public Dictionary<string, ImplementationDecl> Implementations { get; } = new();
    public Dictionary<string, ErrorDecl> Errors { get; } = new();
    public Dictionary<Expr, ShardType> ExprTypes { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<OrElseExpr, OrElseResolution> OrElseResolutions { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<IdentifierExpr, ShardType> NarrowedIdentifiers { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<StaticAccessExpr, IReadOnlyList<ShardType>> StaticCallTypeArgs { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<CallExpr, IReadOnlyList<ShardType>> CallTypeArgs { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<BinaryExpr, EqualityResolution> EqualityResolutions { get; } = new(ReferenceEqualityComparer.Instance);
    public HashSet<string> UsedAmbientKeys { get; } = new();

    IReadOnlyDictionary<string, InterfaceDecl> ISymbolTable.Interfaces => Interfaces;
    IReadOnlyDictionary<string, LibraryDecl> ISymbolTable.Libraries => Libraries;
    IReadOnlyDictionary<string, DataDecl> ISymbolTable.DataTypes => DataTypes;
    IReadOnlyDictionary<string, FunctionDecl> ISymbolTable.Functions => Functions;
    IReadOnlyDictionary<string, ImplementationDecl> ISymbolTable.Implementations => Implementations;
    IReadOnlyDictionary<string, ErrorDecl> ISymbolTable.Errors => Errors;
    IReadOnlyDictionary<Expr, ShardType> ISymbolTable.ExprTypes => ExprTypes;
    IReadOnlyDictionary<OrElseExpr, OrElseResolution> ISymbolTable.OrElseResolutions => OrElseResolutions;
    IReadOnlyDictionary<IdentifierExpr, ShardType> ISymbolTable.NarrowedIdentifiers => NarrowedIdentifiers;
    IReadOnlyDictionary<StaticAccessExpr, IReadOnlyList<ShardType>> ISymbolTable.StaticCallTypeArgs => StaticCallTypeArgs;
    IReadOnlyDictionary<CallExpr, IReadOnlyList<ShardType>> ISymbolTable.CallTypeArgs => CallTypeArgs;
    IReadOnlyDictionary<BinaryExpr, EqualityResolution> ISymbolTable.EqualityResolutions => EqualityResolutions;
    IReadOnlySet<string> ISymbolTable.UsedAmbientKeys => UsedAmbientKeys;

    private static readonly HashSet<string> Primitives = ["int", "double", "string", "bool", "char", "void"];

    public static string ImplKey(string implName, string interfaceName) => $"{implName}:{interfaceName}";

    public static string LibraryKey(LibraryDecl lib) =>
        lib.InterfaceType is not null ? ImplKey(lib.Name, lib.InterfaceType.Name) : lib.Name;

    internal static bool TryParseImplKey(string typeName, out (string ImplName, string IfaceName) key)
    {
        int colon = typeName.IndexOf(':');
        if (colon > 0 && colon < typeName.Length - 1 && typeName.IndexOf(':', colon + 1) < 0)
        {
            key = (typeName[..colon], typeName[(colon + 1)..]);
            return true;
        }

        key = default;
        return false;
    }

    internal bool TryGetImplementation(string implName, string ifaceName, out ImplementationDecl? impl) =>
        _implementationsByKey.TryGetValue((implName, ifaceName), out impl);

    internal void ClearSemanticResolutions()
    {
        ExprTypes.Clear();
        OrElseResolutions.Clear();
        NarrowedIdentifiers.Clear();
        StaticCallTypeArgs.Clear();
        CallTypeArgs.Clear();
        EqualityResolutions.Clear();
        UsedAmbientKeys.Clear();
    }

    internal void RecordExprType(Expr expr, ShardType type) => ExprTypes[expr] = type;

    internal void RecordOrElseResolution(OrElseExpr expr, OrElseResolution resolution) => OrElseResolutions[expr] = resolution;

    internal void RecordNarrowedIdentifier(IdentifierExpr id, ShardType narrowedType) => NarrowedIdentifiers[id] = narrowedType;

    internal void RecordStaticCallTypeArgs(StaticAccessExpr sa, IReadOnlyList<ShardType> typeArgs) => StaticCallTypeArgs[sa] = typeArgs;

    internal void RecordCallTypeArgs(CallExpr call, IReadOnlyList<ShardType> typeArgs) => CallTypeArgs[call] = typeArgs;

    internal void RecordEqualityResolution(BinaryExpr bin, EqualityResolution resolution) => EqualityResolutions[bin] = resolution;

    internal void RecordUsedAmbientKey(string key) => UsedAmbientKeys.Add(key);

    public void Register(CompilationUnit unit)
    {
        foreach (var decl in unit.Declarations)
        {
            switch (decl)
            {
                case InterfaceDecl iface:
                    Interfaces[iface.Name] = iface;
                    break;
                case LibraryDecl lib:
                    Libraries[LibraryKey(lib)] = lib;
                    if (lib.InterfaceType is { } libIface)
                        _librariesByKey[(lib.Name, libIface.Name)] = lib;
                    break;
                case DataDecl data:
                    DataTypes[data.Name] = data;
                    break;
                case ErrorDecl err:
                    Errors[err.Name] = err;
                    break;
                case FunctionDecl fn:
                    Functions[fn.Name] = fn;
                    break;
                case ImplementationDecl impl:
                    _implementationsByKey[(impl.Name, impl.InterfaceType.Name)] = impl;
                    Implementations[ImplKey(impl.Name, impl.InterfaceType.Name)] = impl;
                    break;
            }
        }
    }

    public bool IsKnownType(string typeName) =>
        Primitives.Contains(typeName)
        || Interfaces.ContainsKey(typeName)
        || DataTypes.ContainsKey(typeName)
        || Errors.ContainsKey(typeName)
        || TryFindImplementation(typeName, out _);

    public bool IsLibrary(string name) =>
        Libraries.ContainsKey(name)
        || (TryParseImplKey(name, out var libKey) && _librariesByKey.ContainsKey(libKey))
        || (Interfaces.TryGetValue(name, out var iface) && iface.IsLibrary);

    public string? GetImplementationInterface(string typeName) =>
        TryFindImplementation(typeName, out var impl) && impl is not null ? impl.InterfaceType.Name : null;

    // Returns the interface itself and all transitive base interfaces in breadth-first order.
    public IEnumerable<string> GetInterfaceClosure(string interfaceName)
    {
        var visited = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(interfaceName);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current)) continue;
            yield return current;

            EnqueueBaseInterfaces(current, queue);
        }
    }

    // Leaf interfaces in the closure that have no base interfaces of their own.
    public IEnumerable<string> GetAtomicParts(string interfaceName)
    {
        foreach (var part in GetInterfaceClosure(interfaceName))
        {
            string baseName = StripGenericArgs(part);
            if (Interfaces.TryGetValue(baseName, out var decl) && decl.BaseInterfaces.Count == 0)
                yield return part;
        }
    }

    internal static string StripGenericArgs(string key)
    {
        int lt = key.IndexOf('<');
        return lt > 0 ? key[..lt] : key;
    }

    internal static (string Name, List<string> Args) ParseGenericKey(string key)
    {
        int lt = key.IndexOf('<');
        if (lt <= 0 || !key.EndsWith('>'))
            return (key, []);

        string name = key[..lt];
        string inner = key[(lt + 1)..^1];
        var args = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c is '<' or '(') depth++;
            else if (c is '>' or ')') depth--;
            else if (c == ',' && depth == 0)
            {
                args.Add(inner[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < inner.Length)
            args.Add(inner[start..].Trim());
        return (name, args);
    }

    public bool CanCastUp(string sourceType, string targetType)
    {
        if (sourceType == targetType)
            return true;

        string targetBase = StripGenericArgs(targetType);
        if (TryFindImplementation(sourceType, out var impl) && impl is not null)
            return GetInterfaceClosure(impl.InterfaceType.Name).Select(StripGenericArgs).Contains(targetBase);

        if (Interfaces.ContainsKey(sourceType) && Interfaces.ContainsKey(targetBase))
            return GetInterfaceClosure(sourceType).Select(StripGenericArgs).Contains(targetBase);

        return false;
    }

    public IEnumerable<FunctionDecl> GetAllInterfaceMethods(string interfaceName) =>
        GetAllInterfaceMembers(interfaceName, static m => (m as MemberMethodDecl)?.Method, static f => f.Name);

    public IEnumerable<FieldDecl> GetAllInterfaceFields(string interfaceName) =>
        GetAllInterfaceMembers(interfaceName, static m => (m as MemberFieldDecl)?.Field, static f => f.Name);

    public FieldDecl? FindField(string typeName, string fieldName) =>
        FindImplementationOrInterfaceMember(typeName, fieldName, static m => (m as MemberFieldDecl)?.Field, static f => f.Name)
        ?? FindDataField(typeName, fieldName);

    public FunctionDecl? FindMethod(string typeName, string methodName) =>
        typeName == "string"
            ? StringBuiltins.InstanceMethods.GetValueOrDefault(methodName)
            : FindImplementationOrInterfaceMember(typeName, methodName, static m => (m as MemberMethodDecl)?.Method, static f => f.Name);

    public string? ResolveMemberType(string typeName, string memberName)
    {
        if (FindField(typeName, memberName) is { } field)
            return field.Type.Name;

        if (FindMethod(typeName, memberName) is { } method)
            return method.ReturnType?.Name ?? "void";

        int dot = typeName.IndexOf('.');
        if (dot > 0 && ((ISymbolTable)this).FindErrorVariantField(typeName[..dot], typeName[(dot + 1)..], memberName) is { } errField)
            return errField.Type.Name;

        return null;
    }

    private bool TryFindImplementation(string typeName, out ImplementationDecl? impl)
    {
        if (TryParseImplKey(typeName, out var tupleKey) && _implementationsByKey.TryGetValue(tupleKey, out impl))
            return true;

        return Implementations.TryGetValue(typeName, out impl);
    }

    private void EnqueueBaseInterfaces(string interfaceKey, Queue<string> queue)
    {
        var (baseName, rawArgs) = ParseGenericKey(interfaceKey);
        if (!Interfaces.TryGetValue(baseName, out var decl))
            return;

        Dictionary<string, string>? paramMap = null;
        if (decl.TypeParams is { Count: > 0 } typeParams && rawArgs.Count == typeParams.Count)
        {
            paramMap = new Dictionary<string, string>();
            for (int i = 0; i < typeParams.Count; i++)
                paramMap[typeParams[i].Name] = rawArgs[i];
        }

        foreach (var baseRef in decl.BaseInterfaces)
            queue.Enqueue(SubstituteBaseInterfaceKey(baseRef, paramMap));
    }

    private string SubstituteBaseInterfaceKey(TypeRef baseRef, IReadOnlyDictionary<string, string>? paramMap)
    {
        if (paramMap is null || baseRef.TypeArgs.Count == 0)
            return ShardType.CapabilityKey(baseRef, this);

        var formattedArgs = baseRef.TypeArgs
            .OfType<TypeRefArg>()
            .Select(a => SubstituteTypeRefText(a.Type, paramMap))
            .ToList();
        return formattedArgs.Count > 0
            ? $"{baseRef.Name}<{string.Join(", ", formattedArgs)}>"
            : baseRef.Name;
    }

    private static string SubstituteTypeRefText(TypeRef tr, IReadOnlyDictionary<string, string> paramMap)
    {
        if (tr.TypeArgs.Count == 0 && !tr.IsFunctionType && paramMap.TryGetValue(tr.Name, out var bound))
            return tr.IsNullable && !bound.EndsWith('?') ? bound + "?" : bound;

        if (tr.TypeArgs.Count == 0)
            return tr.IsNullable ? tr.Name + "?" : tr.Name;

        var args = tr.TypeArgs.OfType<TypeRefArg>().Select(a => SubstituteTypeRefText(a.Type, paramMap));
        return $"{tr.Name}<{string.Join(", ", args)}>{(tr.IsNullable ? "?" : "")}";
    }

    private IEnumerable<T> GetAllInterfaceMembers<T>(
        string interfaceName,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName) where T : class
    {
        var seen = new HashSet<string>();
        foreach (var ifaceName in GetInterfaceClosure(interfaceName))
        {
            if (!Interfaces.TryGetValue(StripGenericArgs(ifaceName), out var iface))
                continue;

            foreach (var item in SelectUniqueMembers(iface.Members, selector, getName, seen))
                yield return item;
        }
    }

    private static IEnumerable<T> SelectUniqueMembers<T>(
        IEnumerable<MemberDecl> members,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName,
        HashSet<string> seen) where T : class
    {
        foreach (var member in members)
        {
            if (selector(member) is { } item && seen.Add(getName(item)))
                yield return item;
        }
    }

    private T? FindImplementationOrInterfaceMember<T>(
        string typeName,
        string memberName,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName) where T : class
    {
        if (TryFindImplementation(typeName, out var impl) && impl is not null)
        {
            var own = impl.Members
                .Select(selector)
                .FirstOrDefault(item => item is not null && getName(item) == memberName);
            return own ?? FindImplementationOrInterfaceMember(impl.InterfaceType.Name, memberName, selector, getName);
        }

        return GetAllInterfaceMembers(typeName, selector, getName)
            .FirstOrDefault(item => getName(item) == memberName);
    }

    private FieldDecl? FindDataField(string typeName, string fieldName) =>
        DataTypes.TryGetValue(typeName, out var data)
            ? data.Fields.FirstOrDefault(f => f.Name == fieldName)
            : null;
}
