using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Symbols;

/// <summary>
/// Resolves interface closures, transitive base interfaces, member fields/methods,
/// and overload lists across interfaces, implementations, libraries, and data types.
/// </summary>
internal sealed class SymbolHierarchyResolver(SymbolTable symbols)
{
    public IEnumerable<string> GetInterfaceClosure(string interfaceName)
    {
        var visited = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(interfaceName);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
                continue;
            yield return current;

            EnqueueBaseInterfaces(current, queue);
        }
    }

    public IEnumerable<string> GetAtomicParts(string interfaceName)
    {
        foreach (var part in GetInterfaceClosure(interfaceName))
        {
            string baseName = SymbolTable.StripGenericArgs(part);
            if (symbols.Interfaces.TryGetValue(baseName, out var decl) && decl.BaseInterfaces.Count == 0)
                yield return part;
        }
    }

    public bool CanCastUp(string sourceType, string targetType)
    {
        if (sourceType == targetType)
            return true;

        string targetBase = SymbolTable.StripGenericArgs(targetType);
        if (symbols.TryFindImplementation(sourceType, out var impl) && impl is not null)
            return GetInterfaceClosure(symbols.ResolveTypeRefName(impl.InterfaceType)).Select(SymbolTable.StripGenericArgs).Contains(targetBase);

        if (symbols.Interfaces.ContainsKey(sourceType) && symbols.Interfaces.ContainsKey(targetBase))
            return GetInterfaceClosure(sourceType).Select(SymbolTable.StripGenericArgs).Contains(targetBase);

        return false;
    }

    public IEnumerable<FunctionDecl> GetAllInterfaceMethods(string interfaceName)
    {
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ifaceName in GetInterfaceClosure(interfaceName))
        {
            if (!symbols.Interfaces.TryGetValue(SymbolTable.StripGenericArgs(ifaceName), out var iface))
                continue;

            foreach (var mm in iface.Members.OfType<MemberMethodDecl>())
            {
                string sigKey = OverloadResolver.BuildSignatureKey(mm.Method, symbols);
                if (seenSignatures.Add(sigKey))
                    yield return mm.Method;
            }
        }
    }

    public IEnumerable<FieldDecl> GetAllInterfaceFields(string interfaceName) =>
        GetAllInterfaceMembers(interfaceName, static m => (m as MemberFieldDecl)?.Field, static f => f.Name);

    public FieldDecl? FindField(string typeName, string fieldName) =>
        FindImplementationOrInterfaceMember(typeName, fieldName, static m => (m as MemberFieldDecl)?.Field, static f => f.Name)
        ?? FindDataField(typeName, fieldName)
        ?? (fieldName == "value" && symbols.Enums.TryGetValue(typeName, out var en) && en.ValueType is not null
            ? new FieldDecl(en.ValueType, "value")
            : null);

    public IReadOnlyList<FunctionDecl> GetMethodOverloads(string typeName, string methodName)
    {
        if (typeName == "string")
            return StringBuiltins.GetInstanceMethods(symbols).TryGetValue(methodName, out var sm) ? [sm] : [];

        if (typeName is "StringCursor" or "std/string#StringCursor")
            return StringBuiltins.GetCursorInstanceMethods.TryGetValue(methodName, out var cm) ? [cm] : [];

        if (symbols.Enums.ContainsKey(typeName))
            return EnumBuiltins.InstanceMethods.TryGetValue(methodName, out var em) ? [em] : [];

        if (NumericBuiltins.TryGetInstanceMethods(typeName, out var numMethods))
            return numMethods.TryGetValue(methodName, out var nm) ? [nm] : [];

        if (symbols.TryFindImplementation(typeName, out var impl) && impl is not null)
        {
            string ifaceKey = symbols.ResolveTypeRefName(impl.InterfaceType);
            var ifaceTarget = ShardType.FromTypeRef(impl.InterfaceType, symbols);
            var ifaceOverloads = GetAllInterfaceMethods(ifaceKey).Where(m => m.Name == methodName).ToList();
            var ownMethods = impl.Members.OfType<MemberMethodDecl>().Select(m => m.Method).Where(m => m.Name == methodName).ToList();

            return MergeOverloads(ownMethods, ifaceOverloads, delegateOverloads: null, ifaceTarget);
        }

        return GetAllInterfaceMethods(typeName).Where(m => m.Name == methodName).ToList();
    }

    public IReadOnlyList<FunctionDecl> GetLibraryMethodOverloads(LibraryDecl lib, string methodName) =>
        GetLibraryMethodOverloadsCore(lib, methodName, []);

    public string? ResolveMemberType(string typeName, string memberName)
    {
        if (FindField(typeName, memberName) is { } field)
            return symbols.ResolveTypeRefName(field.Type);

        if (symbols.FindMethod(typeName, memberName) is { } method)
            return method.ReturnType is not null ? symbols.ResolveTypeRefName(method.ReturnType) : "void";

        int dot = typeName.IndexOf('.');
        if (dot > 0 && ((ISymbolTable)symbols).FindErrorVariantField(typeName[..dot], typeName[(dot + 1)..], memberName) is { } errField)
            return symbols.ResolveTypeRefName(errField.Type);

        return null;
    }

    private List<FunctionDecl> GetLibraryMethodOverloadsCore(LibraryDecl lib, string methodName, HashSet<string> visited)
    {
        if (!visited.Add(symbols.GetCanonicalKey(lib)))
            return [];

        var ownMethods = lib.Members.OfType<MemberMethodDecl>().Select(m => m.Method).Where(m => m.Name == methodName).ToList();
        if (lib.InterfaceType is null)
            return ownMethods;

        string ifaceKey = symbols.ResolveTypeRefName(lib.InterfaceType);
        var ifaceOverloads = GetAllInterfaceMethods(ifaceKey).Where(m => m.Name == methodName).ToList();
        var delegateLib = ResolveDelegateLibrary(lib);
        var delOverloads = delegateLib is not null
            ? GetLibraryMethodOverloadsCore(delegateLib, methodName, visited)
            : null;

        return MergeOverloads(ownMethods, ifaceOverloads, delOverloads, ifaceTarget: null);
    }

    private LibraryDecl? ResolveDelegateLibrary(LibraryDecl lib)
    {
        if (lib.Members.OfType<DelegateAllDecl>().FirstOrDefault() is not { } del)
            return null;

        if (symbols.GetResolvedExprSymbol(del.Target) is { } delKey && symbols.Libraries.TryGetValue(delKey, out var resolvedDel))
            return resolvedDel;

        if (del.Target is ImplRefExpr targetRef)
            return ((ISymbolTable)symbols).FindLibrary(targetRef.ImplName, symbols.ResolveTypeRefName(targetRef.InterfaceType));

        return null;
    }

    private List<FunctionDecl> MergeOverloads(
        List<FunctionDecl> ownMethods,
        List<FunctionDecl> ifaceOverloads,
        List<FunctionDecl>? delegateOverloads,
        ShardType? ifaceTarget)
    {
        var result = new List<FunctionDecl>();
        var matchedOwn = new HashSet<FunctionDecl>(ReferenceEqualityComparer.Instance);

        foreach (var req in ifaceOverloads)
        {
            var own = ownMethods.FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForOptionalTarget(m, req, ifaceTarget, symbols));
            if (own is not null)
            {
                matchedOwn.Add(own);
                result.Add(own);
            }
            else if (delegateOverloads?.FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForOptionalTarget(m, req, ifaceTarget, symbols)) is { } delMatch)
            {
                result.Add(delMatch);
            }
            else
            {
                result.Add(req);
            }
        }

        foreach (var extra in ownMethods)
        {
            if (!matchedOwn.Contains(extra))
                result.Add(extra);
        }

        return result;
    }

    private void EnqueueBaseInterfaces(string interfaceKey, Queue<string> queue)
    {
        var (baseName, rawArgs) = SymbolTable.ParseGenericKey(interfaceKey);
        if (!symbols.Interfaces.TryGetValue(baseName, out var decl))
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
            return ShardType.CapabilityKey(baseRef, symbols);

        string resolvedBaseName = symbols.ResolveTypeRefName(baseRef);
        var formattedArgs = baseRef.TypeArgs
            .OfType<TypeRefArg>()
            .Select(a => SubstituteTypeRefText(a.Type, paramMap))
            .ToList();
        return formattedArgs.Count > 0
            ? $"{resolvedBaseName}<{string.Join(", ", formattedArgs)}>"
            : resolvedBaseName;
    }

    private string SubstituteTypeRefText(TypeRef tr, IReadOnlyDictionary<string, string> paramMap)
    {
        string resolvedName = symbols.ResolveTypeRefName(tr);
        if (tr.TypeArgs.Count == 0 && !tr.IsFunctionType && paramMap.TryGetValue(tr.Name, out var bound))
            return tr.IsNullable && !bound.EndsWith('?') ? bound + "?" : bound;

        if (tr.TypeArgs.Count == 0)
            return tr.IsNullable ? resolvedName + "?" : resolvedName;

        var args = tr.TypeArgs.OfType<TypeRefArg>().Select(a => SubstituteTypeRefText(a.Type, paramMap));
        return $"{resolvedName}<{string.Join(", ", args)}>{(tr.IsNullable ? "?" : "")}";
    }

    private IEnumerable<T> GetAllInterfaceMembers<T>(
        string interfaceName,
        Func<MemberDecl, T?> selector,
        Func<T, string> getName) where T : class
    {
        var seen = new HashSet<string>();
        foreach (var ifaceName in GetInterfaceClosure(interfaceName))
        {
            if (!symbols.Interfaces.TryGetValue(SymbolTable.StripGenericArgs(ifaceName), out var iface))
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
        if (symbols.TryFindImplementation(typeName, out var impl) && impl is not null)
        {
            var own = impl.Members
                .Select(selector)
                .FirstOrDefault(item => item is not null && getName(item) == memberName);
            return own ?? FindImplementationOrInterfaceMember(symbols.ResolveTypeRefName(impl.InterfaceType), memberName, selector, getName);
        }

        return GetAllInterfaceMembers(typeName, selector, getName)
            .FirstOrDefault(item => getName(item) == memberName);
    }

    private FieldDecl? FindDataField(string typeName, string fieldName) =>
        symbols.DataTypes.TryGetValue(typeName, out var data)
            ? data.Fields.FirstOrDefault(f => f.Name == fieldName)
            : null;
}
