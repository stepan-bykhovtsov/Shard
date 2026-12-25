using Shard.Backend.C.Ir.EscapeAnalysis;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.Ir;

/// <summary>
/// Classifies <see cref="LambdaExpr"/>, <see cref="AnonImplExpr"/>, and <see cref="UseStmt"/> anonymous
/// implementations as <c>scoped</c> (stack fat pointer, zero RC) vs <c>capturing</c> (RC heap object).
/// Also collects whole-<c>this</c> and local captures, supports <c>Default:ActionExpectation</c> with a
/// scoped <c>action</c> field (design Open Question #1), and reports diagnostics when a capturing closure
/// attempts to mutate an outer local <c>var</c>.
/// </summary>
internal static class IrEscapeAnalyzer
{
    public static void Run(IrProgram program, ISymbolTable symbols)
    {
        EscapeMarker.MarkEscapingExpressions(program, symbols);
        ClassifyScopedness(program);
        CollectCapturesAndValidateMutations(program, symbols);
    }

    private static void ClassifyScopedness(IrProgram program)
    {
        foreach (var impl in program.Implementations)
            ClassifyImplScopedness(impl, program);

        foreach (var lambda in program.Lambdas)
            ClassifyLambdaScopedness(lambda, program);
    }

    private static void ClassifyImplScopedness(IrImplDecl impl, IrProgram program)
    {
        if (impl.IsUseStmtImpl)
        {
            impl.IsScoped = true;
            return;
        }

        if (IrMonomorphizer.IsDefaultActionExpectation(impl))
        {
            MarkActionExpectationScoped(impl, program);
            return;
        }

        if (impl.IsAnonymous)
        {
            bool escapes = impl.SourceAnonExpr is not null && program.EscapingNodes.Contains(impl.SourceAnonExpr);
            impl.IsScoped = !escapes;
        }
    }

    private static void MarkActionExpectationScoped(IrImplDecl impl, IrProgram program)
    {
        impl.IsScoped = true;
        impl.HasScopedFields = true;
        for (int i = 0; i < impl.CtorParams.Count; i++)
        {
            if (impl.CtorParams[i].Name == "action" && EnsureScopedFunctionType(impl.CtorParams[i].Type, program) is { } scoped)
                impl.CtorParams[i] = impl.CtorParams[i] with { Type = scoped };
        }
        foreach (var f in impl.Fields)
        {
            if (f.Name != "action")
                continue;
            f.IsScopedField = true;
            if (EnsureScopedFunctionType(f.Type, program) is { } scoped)
                f.Type = scoped;
        }
    }

    private static IrFunctionType? EnsureScopedFunctionType(IrType type, IrProgram program)
    {
        if (type is not IrFunctionType { IsScoped: false } ft)
            return null;
        var scopedFt = IrTypeConverter.MakeFunction(ft.ParamTypes, ft.ReturnType, isScoped: true);
        program.RegisterFunctionType(scopedFt);
        return scopedFt;
    }

    private static void ClassifyLambdaScopedness(IrLambdaDecl lambda, IrProgram program)
    {
        bool forcedScoped = program.RunCatchingPanicLambdas.Contains(lambda.SourceExpr)
            || program.ExpectActionLambdas.Contains(lambda.SourceExpr)
            || program.AsyncScopeLambdas.Contains(lambda.SourceExpr);
        bool forcedCapturing = program.SpawnLambdas.Contains(lambda.SourceExpr)
            || program.ThreadSpawnLambdas.Contains(lambda.SourceExpr);
        bool escapes = !forcedScoped && (forcedCapturing || program.EscapingNodes.Contains(lambda.SourceExpr));
        lambda.IsScoped = !escapes;

        if (lambda.FunctionType.IsScoped != lambda.IsScoped)
        {
            var updated = IrTypeConverter.MakeFunction(lambda.FunctionType.ParamTypes, lambda.FunctionType.ReturnType, lambda.IsScoped);
            lambda.FunctionType = updated;
            program.RegisterFunctionType(updated);
        }
    }

    private static void CollectCapturesAndValidateMutations(IrProgram program, ISymbolTable symbols)
    {
        foreach (var impl in program.Implementations.Where(i => i.IsAnonymous))
        {
            var ownMembers = CollectOwnMemberNames(impl.Members);
            var (capturesThis, mutatesOuterVar) = ScanAndPopulateOwner(
                impl,
                impl.CapturedVars,
                ownMembers,
                impl.EnclosingThisType,
                impl.IsScoped,
                impl.DisplayName,
                program,
                symbols,
                scanner =>
                {
                    foreach (var m in impl.Members)
                        scanner.ScanMember(m, ownMembers);
                });
            impl.CapturesThis = capturesThis;
            impl.MutatesCapturedVar = mutatesOuterVar;
        }

        foreach (var lambda in program.Lambdas)
        {
            var excluded = new HashSet<string>(lambda.SourceExpr.Parameters, StringComparer.Ordinal);
            var (capturesThis, mutatesOuterVar) = ScanAndPopulateOwner(
                lambda,
                lambda.CapturedVars,
                excluded,
                lambda.EnclosingThisType,
                lambda.IsScoped,
                lambda.MangledName,
                program,
                symbols,
                scanner =>
                {
                    foreach (var s in lambda.SourceExpr.Body)
                        scanner.ScanStmt(s, excluded);
                });
            lambda.CapturesThis = capturesThis;
            lambda.MutatesCapturedVar = mutatesOuterVar;
        }
    }

    private static HashSet<string> CollectOwnMemberNames(IReadOnlyList<MemberDecl> members)
    {
        var ownMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in members)
        {
            string? name = m switch
            {
                MemberFieldDecl mf => mf.Field.Name,
                MemberVarDecl mv => mv.VarDecl.Name,
                MemberMethodDecl mm => mm.Method.Name,
                _ => null
            };
            if (name is not null)
                ownMembers.Add(name);
        }
        return ownMembers;
    }

    private static (bool CapturesThis, bool MutatesOuterVar) ScanAndPopulateOwner(
        object owner,
        List<IrCapturedVar> target,
        HashSet<string> excluded,
        IrType? enclosingThisType,
        bool isScoped,
        string ownerDisplay,
        IrProgram program,
        ISymbolTable symbols,
        Action<IdUsageScanner> scan)
    {
        var outerLocals = program.EnclosingLocals.GetValueOrDefault(owner) ?? new Dictionary<string, IrScopeLocal>();
        var outerMembers = program.EnclosingImplMembers.GetValueOrDefault(owner) ?? new HashSet<string>();
        var outerCaps = program.EnclosingCapabilities.GetValueOrDefault(owner) ?? [];

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var usedCaps = new HashSet<string>(StringComparer.Ordinal);
        var mutatedIds = new HashSet<string>(StringComparer.Ordinal);
        bool usesThis = false;
        scan(new IdUsageScanner(symbols, usedIds, usedCaps, mutatedIds, () => usesThis = true));

        PopulateCaptures(
            target, usedIds, usedCaps, mutatedIds, usesThis, excluded,
            outerLocals, outerMembers, outerCaps, enclosingThisType, isScoped,
            out bool capturesThis, out bool mutatesOuterVar, program, symbols, ownerDisplay);
        return (capturesThis, mutatesOuterVar);
    }

    private static void PopulateCaptures(
        List<IrCapturedVar> target,
        HashSet<string> usedIds,
        HashSet<string> usedCaps,
        HashSet<string> mutatedIds,
        bool usesThis,
        HashSet<string> excluded,
        IReadOnlyDictionary<string, IrScopeLocal> outerLocals,
        IReadOnlySet<string> outerMembers,
        IReadOnlyList<IrCapParam> outerCaps,
        IrType? enclosingThisType,
        bool isScoped,
        out bool capturesThis,
        out bool mutatesOuterVar,
        IrProgram program,
        ISymbolTable symbols,
        string ownerDisplay)
    {
        capturesThis = false;
        mutatesOuterVar = false;
        var addedLocals = new HashSet<string>(StringComparer.Ordinal);
        var addedCaps = new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in usedIds)
        {
            if (excluded.Contains(id))
                continue;

            if (outerMembers.Contains(id) && enclosingThisType is not null)
            {
                usesThis = true;
                continue;
            }

            if (outerLocals.TryGetValue(id, out var local) && addedLocals.Add(id))
            {
                if (mutatedIds.Contains(id) && !isScoped && local.IsVar)
                {
                    mutatesOuterVar = true;
                    program.DiagnosticsList.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        $"[escape-analysis] Capturing closure '{ownerDisplay}' cannot mutate outer local variable '{id}'.",
                        RawMessage: $"Capturing closure '{ownerDisplay}' cannot mutate outer local variable '{id}'."));
                }

                target.Add(new IrCapturedVar(
                    SourceName: id,
                    FieldName: IrMangler.MangleFieldName(id),
                    Type: local.Type,
                    IsThisCapture: false,
                    IsCapability: false,
                    IsMutable: local.IsMutable || local.IsVar,
                    ByRef: isScoped && (local.IsVar || local.Type is IrStringCursorType)));
            }
            else
            {
                TryAddCapabilityCapture(target, addedCaps, outerCaps, id, symbols);
            }
        }

        foreach (var capId in usedCaps)
            TryAddCapabilityCapture(target, addedCaps, outerCaps, capId, symbols);

        if (usesThis && enclosingThisType is not null)
        {
            capturesThis = true;
            target.Insert(0, new IrCapturedVar(
                SourceName: "this",
                FieldName: "sh_this",
                Type: enclosingThisType,
                IsThisCapture: true,
                IsCapability: false,
                IsMutable: true,
                ByRef: false));
        }
    }

    private static void TryAddCapabilityCapture(
        List<IrCapturedVar> target,
        HashSet<string> addedCaps,
        IReadOnlyList<IrCapParam> outerCaps,
        string capId,
        ISymbolTable symbols)
    {
        if (FindMatchingCapability(outerCaps, capId, symbols) is not { } cap || !addedCaps.Add(cap.CapabilityKey))
            return;
        target.Add(new IrCapturedVar(
            SourceName: cap.CapabilityKey,
            FieldName: $"cap_{IrMangler.MangleSegment(cap.CapabilityKey)}",
            Type: cap.InterfaceType,
            IsThisCapture: false,
            IsCapability: true,
            IsMutable: cap.IsMutable,
            ByRef: false));
    }

    private static IrCapParam? FindMatchingCapability(
        IReadOnlyList<IrCapParam> outerCaps,
        string id,
        ISymbolTable symbols)
    {
        for (int i = outerCaps.Count - 1; i >= 0; i--)
        {
            var c = outerCaps[i];
            if (c.Alias == id || c.CapabilityKey == id || c.InterfaceType.BaseCanonicalKey == id
                || ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey) == id)
                return c;
        }
        string idShort = ModulePathHelper.ShortName(id);
        for (int i = outerCaps.Count - 1; i >= 0; i--)
        {
            if (HasTransitiveBase(outerCaps[i].InterfaceType.BaseCanonicalKey, id, idShort, symbols))
                return outerCaps[i];
        }
        return null;
    }

    private static bool HasTransitiveBase(string startKey, string id, string idShort, ISymbolTable symbols)
    {
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(startKey);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!visited.Add(cur) || !symbols.Interfaces.TryGetValue(cur, out var ifaceDecl))
                continue;
            foreach (var baseRef in ifaceDecl.BaseInterfaces)
            {
                string baseKey = symbols.ResolveTypeRefName(baseRef);
                if (baseKey == id || ModulePathHelper.ShortName(baseKey) == idShort)
                    return true;
                queue.Enqueue(baseKey);
            }
        }
        return false;
    }
}
