using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Single entry point orchestrating all C11 backend IR passes:
/// Monomorphizer -> EscapeAnalyzer -> CyclicAnalyzer -> Transitive Effect (UsesCompiler / MayPanic / UsesUnwind) propagation.
/// </summary>
public static class IrPassRunner
{
    public static IrProgram Build(ISymbolTable symbols, CompileOptions? options = null)
    {
        var effectiveOptions = options ?? new CompileOptions();
        var program = IrMonomorphizer.Run(symbols, effectiveOptions);
        IrEscapeAnalyzer.Run(program, symbols);
        IrCyclicAnalyzer.Run(program, symbols);
        PropagateEffects(program);
        return program;
    }

    private static void PropagateEffects(IrProgram program)
    {
        // Seed direct flags collected during monomorphization.
        foreach (var (node, isCompiler) in program.DirectCompilerUsers)
        {
            if (isCompiler)
                SetUsesCompiler(node, true);
        }

        foreach (var (node, mayPanic) in program.DirectPanicSites)
        {
            if (mayPanic)
                SetMayPanic(node, true);
        }

        // Fixed-point propagation across call edges, interface <-> impl vtable ABI edges, and delegates.
        bool changed = true;
        while (changed)
        {
            changed = false;

            // 1. Call edges: callee -> caller.
            foreach (var (caller, callees) in program.DirectCalls)
            {
                bool callerCompiler = GetUsesCompiler(caller);
                bool callerPanic = GetMayPanic(caller);

                foreach (var callee in callees)
                {
                    if (!callerCompiler && GetUsesCompiler(callee))
                    {
                        SetUsesCompiler(caller, true);
                        callerCompiler = true;
                        changed = true;
                    }
                    if (!callerPanic && GetMayPanic(callee))
                    {
                        SetMayPanic(caller, true);
                        callerPanic = true;
                        changed = true;
                    }
                }
            }

            // 2. Interface <-> Impl sync:
            //    If ANY impl implementing an interface method (or generic slot) uses Compiler,
            //    mark the interface slot AND every sibling impl method implementing it UsesCompiler = true
            //    so every vtable function pointer shares an identical C11 signature.
            //    MayPanic propagates impl -> interface (callers only need unwind if any target may panic).
            foreach (var impl in program.Implementations)
            {
                foreach (var ifaceKey in GetReachableInterfaceKeys(program, impl.InterfaceKey))
                {
                    var iface = program.FindInterface(ifaceKey);
                    if (iface is null)
                        continue;

                    foreach (var implMethod in impl.Methods)
                    {
                        if (implMethod.GenericSlotId is { } slotId)
                        {
                            var slot = iface.GenericSlots.FirstOrDefault(s => s.SlotId == slotId);
                            if (slot is null)
                                continue;

                            if (SyncCompilerAbi(implMethod, slot))
                                changed = true;
                            if (implMethod.MayPanic && !slot.MayPanic)
                            {
                                slot.MayPanic = true;
                                changed = true;
                            }
                            continue;
                        }

                        var ifaceMethod = iface.Methods.FirstOrDefault(m =>
                            (implMethod.InterfaceMethodDecl is not null && ReferenceEquals(m.Decl, implMethod.InterfaceMethodDecl))
                            || m.MethodName == implMethod.MethodName && m.Parameters.Count == implMethod.Parameters.Count);
                        if (ifaceMethod is null)
                            continue;

                        if (SyncCompilerAbi(implMethod, ifaceMethod))
                            changed = true;
                        if (implMethod.MayPanic && !ifaceMethod.MayPanic)
                        {
                            ifaceMethod.MayPanic = true;
                            changed = true;
                        }
                    }
                }

                // Propagate method flags onto owning anonymous impl / tests as summary metadata.
                bool implCompiler = impl.Methods.Any(m => m.UsesCompiler);
                if (implCompiler && !impl.UsesCompiler)
                {
                    impl.UsesCompiler = true;
                    changed = true;
                }
                bool implPanic = impl.Methods.Any(m => m.MayPanic);
                if (implPanic && !impl.MayPanic)
                {
                    impl.MayPanic = true;
                    changed = true;
                }
            }
        }

        program.UsesCompiler = program.Functions.Any(f => f.UsesCompiler)
            || program.Implementations.Any(i => i.UsesCompiler)
            || program.Interfaces.Any(i => i.UsesCompiler)
            || program.Lambdas.Any(l => l.UsesCompiler)
            || program.Tests.Any(t => t.UsesCompiler);

        if (program.Mode == CompileMode.Test || program.UsesConcurrency)
            program.UsesUnwind = true;
    }

    private static bool SyncCompilerAbi(IrImplMethodDecl implMethod, IrInterfaceMethodDecl ifaceMethod)
    {
        if (implMethod.UsesCompiler == ifaceMethod.UsesCompiler)
            return false;
        implMethod.UsesCompiler = true;
        ifaceMethod.UsesCompiler = true;
        return true;
    }

    private static bool SyncCompilerAbi(IrImplMethodDecl implMethod, IrGenericSlot slot)
    {
        if (implMethod.UsesCompiler == slot.UsesCompiler)
            return false;
        implMethod.UsesCompiler = true;
        slot.UsesCompiler = true;
        return true;
    }

    private static IEnumerable<string> GetReachableInterfaceKeys(IrProgram program, string rootKey)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(rootKey);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!visited.Add(cur))
                continue;
            yield return cur;
            if (program.FindInterface(cur) is { } iface)
            {
                foreach (var baseIface in iface.BaseInterfaces)
                    queue.Enqueue(baseIface.CanonicalKey);
            }
        }
    }

    private static bool GetUsesCompiler(object node) => node switch
    {
        IrFunctionDecl fn => fn.UsesCompiler,
        IrImplMethodDecl im => im.UsesCompiler,
        IrInterfaceMethodDecl ifm => ifm.UsesCompiler,
        IrGenericSlot s => s.UsesCompiler,
        IrImplDecl impl => impl.UsesCompiler,
        IrLambdaDecl lam => lam.UsesCompiler,
        IrTestEntry t => t.UsesCompiler,
        IrAmbientDecl a => a.UsesCompiler,
        _ => false
    };

    private static void SetUsesCompiler(object node, bool value)
    {
        switch (node)
        {
            case IrFunctionDecl fn: fn.UsesCompiler = value; break;
            case IrImplMethodDecl im: im.UsesCompiler = value; break;
            case IrInterfaceMethodDecl ifm: ifm.UsesCompiler = value; break;
            case IrGenericSlot s: s.UsesCompiler = value; break;
            case IrImplDecl impl: impl.UsesCompiler = value; break;
            case IrLambdaDecl lam: lam.UsesCompiler = value; break;
            case IrTestEntry t: t.UsesCompiler = value; break;
            case IrAmbientDecl a: a.UsesCompiler = value; break;
        }
    }

    private static bool GetMayPanic(object node) => node switch
    {
        IrFunctionDecl fn => fn.MayPanic,
        IrImplMethodDecl im => im.MayPanic,
        IrInterfaceMethodDecl ifm => ifm.MayPanic,
        IrGenericSlot s => s.MayPanic,
        IrImplDecl impl => impl.MayPanic,
        IrLambdaDecl lam => lam.MayPanic,
        IrTestEntry t => t.MayPanic,
        IrAmbientDecl a => a.MayPanic,
        _ => false
    };

    private static void SetMayPanic(object node, bool value)
    {
        switch (node)
        {
            case IrFunctionDecl fn: fn.MayPanic = value; break;
            case IrImplMethodDecl im: im.MayPanic = value; break;
            case IrInterfaceMethodDecl ifm: ifm.MayPanic = value; break;
            case IrGenericSlot s: s.MayPanic = value; break;
            case IrImplDecl impl: impl.MayPanic = value; break;
            case IrLambdaDecl lam: lam.MayPanic = value; break;
            case IrTestEntry t: t.MayPanic = value; break;
            case IrAmbientDecl a: a.MayPanic = value; break;
        }
    }
}
