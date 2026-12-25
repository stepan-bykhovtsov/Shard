using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Iterative Tarjan SCC + backward reachability analyzer classifying every heap type as
/// <c>is_cyclic</c> or <c>GREEN</c> (provably acyclic and unable to reach any cycle SCC).
/// </summary>
internal static class IrCyclicAnalyzer
{
    public static void Run(IrProgram program, ISymbolTable symbols)
    {
        var adj = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void EnsureNode(string id)
        {
            if (!adj.ContainsKey(id))
                adj[id] = new HashSet<string>(StringComparer.Ordinal);
        }

        // Register graph nodes: concrete Data, Error, non-scoped Impl, RawArray, Interface,
        // capturing FunctionType dispatch nodes, and capturing Lambda structs.
        foreach (var data in program.DataTypes)
            EnsureNode(data.MangledName);
        foreach (var u in program.Unions)
            EnsureNode(u.MangledName);
        foreach (var err in program.Errors)
            EnsureNode(err.MangledName);
        foreach (var impl in program.Implementations.Where(i => !i.IsScoped))
            EnsureNode(impl.MangledName);
        foreach (var arr in program.RawArrays)
            EnsureNode(arr.MangledName);
        foreach (var iface in program.Interfaces)
            EnsureNode(iface.MangledName);
        foreach (var fnType in program.FunctionTypes.Where(f => !f.IsScoped))
            EnsureNode(fnType.MangledName);
        foreach (var lam in program.Lambdas.Where(l => !l.IsScoped))
            EnsureNode(lam.MangledName);

        void AddEdge(string from, string to)
        {
            EnsureNode(from);
            EnsureNode(to);
            adj[from].Add(to);
        }

        void AddTypeEdges(string from, IrType type)
        {
            switch (type)
            {
                case IrPrimitiveType or IrUnitType or IrVoidType or IrNullType or IrStringType or IrStringCursorType or IrEnumType:
                    return;
                case IrUnionType u:
                    AddEdge(from, u.MangledName);
                    break;
                case IrFunctionType { IsScoped: true }:
                    return;
                case IrFunctionType { IsScoped: false } clo:
                    AddEdge(from, clo.MangledName);
                    break;
                case IrDataType d:
                    AddEdge(from, d.MangledName);
                    break;
                case IrErrorFamilyType e:
                    AddEdge(from, e.MangledName);
                    break;
                case IrImplType im:
                    AddEdge(from, im.MangledName);
                    break;
                case IrRawArrayType a:
                    AddEdge(from, a.MangledName);
                    break;
                case IrInterfaceType iface:
                    AddEdge(from, iface.MangledName);
                    break;
                case IrOptionType opt:
                    AddTypeEdges(from, opt.InnerType);
                    break;
                case IrResultType res:
                    AddTypeEdges(from, res.ValueType);
                    AddTypeEdges(from, res.ErrorType);
                    break;
            }
        }

        // Data strong-ref field edges (skip `weak` fields once AST supports `weak`).
        foreach (var data in program.DataTypes)
        {
            foreach (var field in data.Fields)
                AddTypeEdges(data.MangledName, field.Type);
        }

        // Union variant strong-ref edges (both flat and heap unions participate in GREEN reachability).
        foreach (var u in program.Unions)
        {
            foreach (var variant in u.Variants)
            {
                foreach (var field in variant.Fields)
                    AddTypeEdges(u.MangledName, field.Type);
            }
        }

        // Error variant strong-ref field edges.
        foreach (var err in program.Errors)
        {
            foreach (var variant in err.Variants)
            {
                foreach (var field in variant.Fields)
                    AddTypeEdges(err.MangledName, field.Type);
            }
        }

        // Non-scoped Impl strong-ref edges (ctor params, uses caps, fields, captured vars, delegates).
        foreach (var impl in program.Implementations.Where(i => !i.IsScoped))
        {
            foreach (var p in impl.CtorParams)
                AddTypeEdges(impl.MangledName, p.Type);
            foreach (var cap in impl.UsesCaps)
                AddTypeEdges(impl.MangledName, cap.InterfaceType);
            foreach (var field in impl.Fields.Where(f => !f.IsScopedField))
                AddTypeEdges(impl.MangledName, field.Type);
            foreach (var cv in impl.CapturedVars.Where(c => !c.ByRef))
                AddTypeEdges(impl.MangledName, cv.Type);
            foreach (var del in impl.Delegates)
            {
                if (del.InterfaceType is not null)
                    AddTypeEdges(impl.MangledName, del.InterfaceType);
            }
        }

        // RawArray strong-ref element edges.
        foreach (var arr in program.RawArrays)
            AddTypeEdges(arr.MangledName, arr.ElementType);

        // Interface -> every non-scoped concrete Impl implementing it (including via base interfaces).
        foreach (var iface in program.Interfaces)
        {
            foreach (var impl in program.FindImplsForInterface(iface.CanonicalKey))
            {
                if (!impl.IsScoped)
                    AddEdge(iface.MangledName, impl.MangledName);
            }
        }

        // Capturing FunctionType dispatch node -> every capturing Lambda of that type.
        foreach (var lam in program.Lambdas.Where(l => !l.IsScoped))
        {
            AddEdge(lam.FunctionType.MangledName, lam.MangledName);
            foreach (var cv in lam.CapturedVars.Where(c => !c.ByRef))
                AddTypeEdges(lam.MangledName, cv.Type);
        }

        // Iterative Tarjan SCC to avoid C# call-stack overflow on large programs.
        var cycleRoots = FindCycleRoots(adj);

        // Reverse reachability: any node that can reach a cycle-SCC MUST be marked cyclic
        // so GREEN nodes never point to cyclic nodes (preserving MarkGray/ScanBlack invariant).
        var revAdj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var node in adj.Keys)
            revAdj[node] = [];
        foreach (var (from, targets) in adj)
        {
            foreach (var to in targets)
                revAdj[to].Add(from);
        }

        var cyclic = new HashSet<string>(cycleRoots, StringComparer.Ordinal);
        var queue = new Queue<string>(cycleRoots);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            foreach (var pred in revAdj[cur])
            {
                if (cyclic.Add(pred))
                    queue.Enqueue(pred);
            }
        }

        program.CyclicTypesSet.Clear();
        foreach (var name in cyclic)
            program.CyclicTypesSet.Add(name);

        foreach (var data in program.DataTypes)
            data.IsCyclic = cyclic.Contains(data.MangledName);
        foreach (var u in program.Unions)
            u.IsCyclic = u.IsHeap && cyclic.Contains(u.MangledName);
        foreach (var err in program.Errors)
            err.IsCyclic = cyclic.Contains(err.MangledName);
        foreach (var impl in program.Implementations)
            impl.IsCyclic = !impl.IsScoped && cyclic.Contains(impl.MangledName);
        foreach (var iface in program.Interfaces)
            iface.IsCyclic = cyclic.Contains(iface.MangledName);
        foreach (var lam in program.Lambdas)
            lam.IsCyclic = !lam.IsScoped && cyclic.Contains(lam.MangledName);

        // Ensure symbols parameter is validated for future `weak`/hierarchy queries.
        _ = symbols;
    }

    private static HashSet<string> FindCycleRoots(Dictionary<string, HashSet<string>> adj)
    {
        var index = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var tarjanStack = new Stack<string>();
        var cycleRoots = new HashSet<string>(StringComparer.Ordinal);

        var callStack = new Stack<(string Node, IEnumerator<string> Neighbors)>();

        foreach (var start in adj.Keys)
        {
            if (indices.ContainsKey(start))
                continue;

            indices[start] = lowLink[start] = index++;
            tarjanStack.Push(start);
            onStack.Add(start);
            callStack.Push((start, adj[start].GetEnumerator()));

            while (callStack.Count > 0)
            {
                var (v, it) = callStack.Peek();
                if (it.MoveNext())
                {
                    string w = it.Current;
                    if (!indices.ContainsKey(w))
                    {
                        indices[w] = lowLink[w] = index++;
                        tarjanStack.Push(w);
                        onStack.Add(w);
                        callStack.Push((w, adj[w].GetEnumerator()));
                    }
                    else if (onStack.Contains(w))
                    {
                        if (indices[w] < lowLink[v])
                            lowLink[v] = indices[w];
                    }
                }
                else
                {
                    it.Dispose();
                    callStack.Pop();
                    if (callStack.Count > 0)
                    {
                        string parent = callStack.Peek().Node;
                        if (lowLink[v] < lowLink[parent])
                            lowLink[parent] = lowLink[v];
                    }

                    if (lowLink[v] == indices[v])
                    {
                        var scc = new List<string>();
                        while (true)
                        {
                            string w = tarjanStack.Pop();
                            onStack.Remove(w);
                            scc.Add(w);
                            if (w == v)
                                break;
                        }

                        if (scc.Count > 1 || adj[v].Contains(v))
                        {
                            foreach (var member in scc)
                                cycleRoots.Add(member);
                        }
                    }
                }
            }
        }

        return cycleRoots;
    }
}
