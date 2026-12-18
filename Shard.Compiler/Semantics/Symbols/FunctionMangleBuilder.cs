using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Symbols;

/// <summary>
/// Computes C# disambiguation and overload mangling metadata for functions, interface methods,
/// libraries, and implementations.
/// </summary>
internal static class FunctionMangleBuilder
{
    public static void Rebuild(
        SymbolTable symbols,
        IReadOnlyDictionary<string, List<FunctionDecl>> functionOverloads,
        Dictionary<FunctionDecl, FunctionMangleInfo> mangleInfos)
    {
        mangleInfos.Clear();
        AssignOverloadIndices(functionOverloads.Values, disambigOwner: null, mangleInfos);
        AssignInterfaceMethodMangles(symbols, mangleInfos);
        AssignLibraryMethodMangles(symbols, mangleInfos);
        AssignImplementationMethodMangles(symbols, mangleInfos);
    }

    private static void AssignOverloadIndices(
        IEnumerable<List<FunctionDecl>> groups,
        string? disambigOwner,
        Dictionary<FunctionDecl, FunctionMangleInfo> mangleInfos)
    {
        foreach (var list in groups)
        {
            if (list.Count <= 1)
                continue;
            for (int i = 0; i < list.Count; i++)
                mangleInfos[list[i]] = new FunctionMangleInfo(i, disambigOwner);
        }
    }

    private static void AssignInterfaceMethodMangles(
        SymbolTable symbols,
        Dictionary<FunctionDecl, FunctionMangleInfo> mangleInfos)
    {
        foreach (var (ifaceKey, iface) in symbols.Interfaces)
        {
            var baseMethodNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var baseRef in iface.BaseInterfaces)
            {
                foreach (var baseMethod in symbols.GetAllInterfaceMethods(symbols.ResolveTypeRefName(baseRef)))
                    baseMethodNames.Add(baseMethod.Name);
            }

            foreach (var group in iface.Members.OfType<MemberMethodDecl>().Select(m => m.Method).GroupBy(m => m.Name))
            {
                var methods = group.ToList();
                bool hasBaseCollision = baseMethodNames.Contains(group.Key);
                if (!hasBaseCollision && methods.Count <= 1)
                    continue;

                string? disambig = hasBaseCollision ? ifaceKey : null;
                for (int i = 0; i < methods.Count; i++)
                    mangleInfos[methods[i]] = new FunctionMangleInfo(i, disambig);
            }
        }
    }

    private static void AssignLibraryMethodMangles(
        SymbolTable symbols,
        Dictionary<FunctionDecl, FunctionMangleInfo> mangleInfos)
    {
        foreach (var lib in symbols.Libraries.Values)
        {
            var ownMethods = lib.Members.OfType<MemberMethodDecl>().Select(m => m.Method);
            if (lib.InterfaceType is null)
            {
                AssignOverloadIndices(ownMethods.GroupBy(m => m.Name).Select(g => g.ToList()), null, mangleInfos);
                continue;
            }

            string ifaceKey = symbols.ResolveTypeRefName(lib.InterfaceType);
            var ifaceMethods = symbols.GetAllInterfaceMethods(ifaceKey).ToList();
            RegisterImplementingClassMangleInfos(symbols, ownMethods, ifaceMethods, ifaceTarget: null, mangleInfos);
        }
    }

    private static void AssignImplementationMethodMangles(
        SymbolTable symbols,
        Dictionary<FunctionDecl, FunctionMangleInfo> mangleInfos)
    {
        foreach (var impl in symbols.Implementations.Values)
        {
            string ifaceKey = symbols.ResolveTypeRefName(impl.InterfaceType);
            var ifaceTarget = ShardType.FromTypeRef(impl.InterfaceType, symbols);
            var ifaceMethods = symbols.GetAllInterfaceMethods(ifaceKey).ToList();
            RegisterImplementingClassMangleInfos(
                symbols,
                impl.Members.OfType<MemberMethodDecl>().Select(m => m.Method),
                ifaceMethods,
                ifaceTarget,
                mangleInfos);
        }
    }

    private static void RegisterImplementingClassMangleInfos(
        SymbolTable symbols,
        IEnumerable<FunctionDecl> ownMethods,
        List<FunctionDecl> ifaceMethods,
        ShardType? ifaceTarget,
        Dictionary<FunctionDecl, FunctionMangleInfo> mangleInfos)
    {
        var ifaceNames = ifaceMethods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var extraByName = new Dictionary<string, List<FunctionDecl>>(StringComparer.Ordinal);

        foreach (var method in ownMethods)
        {
            var matchedReq = ifaceMethods.FirstOrDefault(req =>
                OverloadResolver.MatchesInterfaceContractForOptionalTarget(method, req, ifaceTarget, symbols));
            if (matchedReq is not null)
            {
                if (mangleInfos.TryGetValue(matchedReq, out var info))
                    mangleInfos[method] = info;
                continue;
            }

            if (!extraByName.TryGetValue(method.Name, out var extraList))
            {
                extraList = [];
                extraByName[method.Name] = extraList;
            }
            extraList.Add(method);
        }

        foreach (var (name, extras) in extraByName)
        {
            if (!ifaceNames.Contains(name) && extras.Count <= 1)
                continue;
            for (int i = 0; i < extras.Count; i++)
                mangleInfos[extras[i]] = new FunctionMangleInfo(i, "__extra");
        }
    }
}
