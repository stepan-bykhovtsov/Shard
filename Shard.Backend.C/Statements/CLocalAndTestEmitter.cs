using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Statements;

/// <summary>
/// Emits capability statements (<c>use</c>/<c>revoke</c>/<c>uselib</c>), hoisted local functions
/// with stack capture environments, and root/nested <c>test</c> entries.
/// </summary>
internal sealed class CLocalAndTestEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CExpressionEmitter exprs,
    CStatementEmitter stmts)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public void EmitUseStmt(StringBuilder sb, UseStmt useStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (useStmt.AnonymousImplMembers is not null)
        {
            var irImpl = CImplAndLambdaEmitter.SelectMatchingImpl(Ir.FindUseStmtImpls(useStmt), scope);
            if (irImpl is null)
                return;
            string capVar = stmts.ImplEmitter.EmitScopedStackImpl(sb, irImpl, scope, fnState, indent);
            var ifaceType = irImpl.InterfaceType;
            string vtExpr = types.GetImplVTableCastExpr(new IrImplType(irImpl.ImplKey, irImpl.TypeArgs, irImpl.MangledName), ifaceType);
            string fatVar = fnState.NextTemp("use");
            CEmissionState.AppendLine(sb, indent, $"{types.CType(ifaceType)} {fatVar} = ({types.CType(ifaceType)}){{ (void*)&{capVar}, {vtExpr} }};");
            CEmissionState.AppendLine(sb, indent, $"(void){fatVar};");
            scope.AddCapability(new CCapEntry(ifaceType.CanonicalKey, ModulePathHelper.ShortName(ifaceType.BaseCanonicalKey), ifaceType, null, fatVar, IsMutable: true));
            return;
        }

        var targetVal = exprs.EmitExpr(useStmt.Target, sb, scope, fnState, indent);
        if (targetVal.Type is IrImplType implType
            && (Ir.FindImplByMangled(implType.MangledName) ?? Ir.FindImpl(implType.CanonicalKey)) is { } namedImpl)
        {
            targetVal = types.EmitConvert(sb, fnState, targetVal, namedImpl.InterfaceType, indent);
        }
        if (targetVal.Type is IrInterfaceType ifaceT)
        {
            string capVar = fnState.NextTemp("use");
            targetVal = types.EnsureOwned(sb, fnState, targetVal, indent);
            fnState.MarkCleanupMoved(targetVal.Code);
            CEmissionState.AppendLine(sb, indent, $"{types.CType(ifaceT)} {capVar} = {targetVal.Code};");
            fnState.PushCleanup(capVar, ifaceT, isTemp: false);
            CEmissionState.AppendLine(sb, indent, $"(void){capVar};");
            scope.AddCapability(new CCapEntry(ifaceT.CanonicalKey, ModulePathHelper.ShortName(ifaceT.BaseCanonicalKey), ifaceT, null, capVar, IsMutable: true));
        }
    }

    public void EmitRevokeStmt(RevokeStmt rev, CEmitterScope scope)
    {
        string key = rev.TargetType is not null ? Symbols.ResolveTypeRefName(rev.TargetType) : rev.TargetName;
        scope.AddCapability(new CCapEntry(key, ModulePathHelper.ShortName(key), IrTypeConverter.MakeInterface(key, []), null, "__REVOKED__", false));
    }

    public void EmitUselibStmt(UselibStmt sel, CEmitterScope scope)
    {
        string libKey = Symbols.GetResolvedUsedLibraryKey(sel.Target)
            ?? Symbols.GetResolvedExprSymbol(sel.Target)
            ?? sel.Target switch
            {
                IdentifierExpr id => id.Name,
                QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                _ => ""
            };
        if (Symbols.Libraries.TryGetValue(libKey, out var libDecl) && libDecl.InterfaceType is { } ifaceRef)
        {
            string ifaceKey = Symbols.ResolveTypeRefName(ifaceRef);
            scope.SelectedLibraries[ifaceKey] = libKey;
            scope.SelectedLibraries[ModulePathHelper.ShortName(ifaceKey)] = libKey;
        }
    }

    public void EmitLocalFunctionStmt(StringBuilder sb, LocalFunctionStmt lf, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        _ = fnState;
        var irFn = Ir.FindFunction(lf.Function);
        if (irFn is null)
            return;

        var captured = CollectScopeCaptures(scope);
        int id = state.NextLocalFnId();
        string cName = $"sh_lfn_{state.LocalFnPrefix}{id}_{IrMangler.MangleSegment(lf.Function.Name)}";
        var (envStructName, envVarName) = EmitCaptureEnv(sb, id, "l", captured, scope, indent);
        string sigStr = stmts.BuildFunctionSignature(irFn, cName, envStructName is not null ? $"{envStructName}* sh_env" : null);
        state.HoistedForwardDecls.AppendLine($"{sigStr};");

        var fnSb = new StringBuilder();
        var lState = new CFunctionState
        {
            CurrentReturnType = irFn.ReturnType,
            CurrentResultErrorType = (irFn.ReturnType as IrResultType)?.ErrorType,
            UsesCompiler = irFn.UsesCompiler,
            UnwindEnabled = Ir.UsesUnwind
        };
        var lScope = new CEmitterScope(null, 0) { TypeMap = irFn.TypeMap };
        BindCapturedScope(lScope, captured, envStructName is not null, "sh_env");

        var selfEntry = new CLocalFnEntry(lf.Function.Name, cName, irFn, envStructName is not null ? "__RAW__sh_env" : null, captured.Captures);
        var outerEntry = new CLocalFnEntry(lf.Function.Name, cName, irFn, envVarName, captured.Captures);
        lScope.LocalFunctions[lf.Function.Name] = selfEntry;
        lScope.LocalFunctionsByDecl[lf.Function] = selfEntry;
        scope.LocalFunctions[lf.Function.Name] = outerEntry;
        scope.LocalFunctionsByDecl[lf.Function] = outerEntry;

        fnSb.AppendLine($"{sigStr} {{");
        if (envStructName is not null)
            fnSb.AppendLine("    (void)sh_env;");
        stmts.BindParametersAndCapabilities(fnSb, irFn, lScope, registerAliasLocals: false);
        if (irFn.Decl.Body is not null)
            stmts.EmitBodyCore(fnSb, irFn.Decl.Body, irFn.ReturnType, lScope, lState, 1, irFn.Decl, irFn.Parameters);
        fnSb.AppendLine("}");
        fnSb.AppendLine();
        state.HoistedHelpers.Append(fnSb);
    }

    public void EmitRootTestEntry(StringBuilder sb, IrTestEntry test, int index)
    {
        var scope = new CEmitterScope(null, 0);
        AddTestRunnerCapability(scope);
        sb.AppendLine($"void sh_test_{index}(void* sh_env) {{");
        sb.AppendLine("    (void)sh_env;");
        var fnState = new CFunctionState { CurrentReturnType = IrType.Void, UnwindEnabled = true };
        EmitTestBody(sb, test.Body, scope, fnState, 1);
        types.PopAndEmitCleanupReleases(sb, fnState, 0, 1);
        sb.AppendLine("}");
        sb.AppendLine();
    }

    public void EmitNestedTestStmt(StringBuilder sb, TestStmt testStmt, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var test = testStmt.Test;
        string nameExpr = ResolveTestNameExpr(sb, test, scope, fnState, indent);
        string locLit = state.FormatCStringLiteral($"{test.Span.Line}");
        int id = state.NextLocalFnId();
        string fnName = $"sh_ntest_{state.LocalFnPrefix}{id}";

        var captured = CollectScopeCaptures(scope);
        var (envStruct, envVar) = EmitCaptureEnv(sb, id, "t", captured, scope, indent);
        string sig = $"void {fnName}(void* sh_env)";
        state.HoistedForwardDecls.AppendLine($"{sig};");

        var tSb = new StringBuilder();
        tSb.AppendLine($"{sig} {{");
        if (envStruct is not null)
        {
            tSb.AppendLine($"    {envStruct}* sh_e = ({envStruct}*)sh_env;");
            tSb.AppendLine("    (void)sh_e;");
        }
        else
        {
            tSb.AppendLine("    (void)sh_env;");
        }
        var innerScope = new CEmitterScope(null, 0);
        AddTestRunnerCapability(innerScope);
        BindCapturedScope(innerScope, captured, envStruct is not null, "sh_e");

        var tState = new CFunctionState { CurrentReturnType = IrType.Void, UnwindEnabled = true };
        EmitTestBody(tSb, test.Body, innerScope, tState, 1);
        types.PopAndEmitCleanupReleases(tSb, tState, 0, 1);
        tSb.AppendLine("}");
        tSb.AppendLine();
        state.HoistedHelpers.Append(tSb);

        CEmissionState.AppendLine(sb, indent, $"shard_tests_run({nameExpr}, {locLit}, {fnName}, {(envVar is not null ? $"&{envVar}" : "NULL")});");
    }

    private string ResolveTestNameExpr(StringBuilder sb, TestNode test, CEmitterScope scope, CFunctionState fnState, int indent) => test.Name switch
    {
        SourceTestName st => state.FormatCStringLiteral(st.Text),
        LiteralTestName lit => $"{exprs.EmitExpr(lit.NameExpr, sb, scope, fnState, indent, IrType.String).Code}->bytes",
        _ => "\"<test>\""
    };

    private void AddTestRunnerCapability(CEmitterScope scope)
    {
        if (Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
            scope.AddCapability(new CCapEntry(trKey, "TestRunner", IrTypeConverter.MakeInterface(trKey, []), null, "sh_rt_test_runner", true));
    }

    private void EmitTestBody(StringBuilder sb, Stmt body, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        if (body is ExprStmt exprStmt && Symbols.GetExprType(exprStmt.Expression) is ShardType.ErrorUnionType)
        {
            int start = fnState.Cleanups.Count;
            var res = exprs.EmitExpr(exprStmt.Expression, sb, scope, fnState, indent);
            string tmp = types.HoistToTemp(sb, fnState, res, indent);
            if (res.IsOwned && res.Type.ContainsRef)
                fnState.PushCleanup(tmp, res.Type, isTemp: true);
            if (res.Type is IrResultType)
            {
                CEmissionState.AppendLine(sb, indent, $"if (!({tmp}).is_ok) {{");
                CEmissionState.AppendLine(sb, indent + 1, "shard_panic_cstr(\"error union returned error\");");
                types.EmitCleanupReleases(sb, fnState, 0, indent + 1);
                CEmissionState.AppendLine(sb, indent + 1, "return;");
                CEmissionState.AppendLine(sb, indent, "}");
            }
            types.PopAndEmitCleanupReleases(sb, fnState, start, indent);
            return;
        }
        stmts.EmitStmtOrBlockStatements(sb, body, scope, fnState, indent);
    }

    private sealed record ScopeCaptureSet(
        List<IrCapturedVar> Captures,
        List<CLocalFnEntry> SiblingFns,
        List<CCapEntry> ForwardedCaps,
        List<(CCapEntry Entry, string FieldName)> CapturedCaps);

    private static ScopeCaptureSet CollectScopeCaptures(CEmitterScope scope)
    {
        var captures = new List<IrCapturedVar>();
        var siblingLocalFns = new List<CLocalFnEntry>();
        var forwardedCaps = new List<CCapEntry>();
        var capturedCaps = new List<(CCapEntry Entry, string FieldName)>();
        var seenCapKeys = new HashSet<string>(StringComparer.Ordinal);
        var revokedBaseNames = new HashSet<string>(StringComparer.Ordinal);
        for (var s = scope; s is not null; s = s.Parent)
        {
            foreach (var (name, loc) in s.Locals)
            {
                if (captures.Any(c => c.SourceName == name)) continue;
                bool byRef = loc.IsVar || loc.Type is IrStringCursorType;
                captures.Add(new IrCapturedVar(name, IrMangler.MangleFieldName(name), loc.Type, false, false, byRef, ByRef: byRef));
            }
            foreach (var (_, sib) in s.LocalFunctions)
                if (siblingLocalFns.All(x => x.Name != sib.Name)) siblingLocalFns.Add(sib);
            for (int i = s.Capabilities.Count - 1; i >= 0; i--)
            {
                var cap = s.Capabilities[i];
                if (!seenCapKeys.Add(cap.CapabilityKey) || revokedBaseNames.Contains(cap.BaseName))
                    continue;
                if (cap.CExpr == "__REVOKED__")
                {
                    revokedBaseNames.Add(cap.BaseName);
                    forwardedCaps.Add(cap);
                }
                else if (cap.CExpr.StartsWith("sh_rt_", StringComparison.Ordinal) || cap.CExpr.StartsWith("sh_amb_", StringComparison.Ordinal))
                {
                    forwardedCaps.Add(cap);
                }
                else
                {
                    capturedCaps.Add((cap, $"sh_cap_{capturedCaps.Count}"));
                }
            }
        }
        return new ScopeCaptureSet(captures, siblingLocalFns, forwardedCaps, capturedCaps);
    }

    private (string? EnvStruct, string? EnvVar) EmitCaptureEnv(
        StringBuilder sb,
        int id,
        string prefix,
        ScopeCaptureSet captured,
        CEmitterScope scope,
        int indent)
    {
        if (captured.Captures.Count == 0 && !captured.SiblingFns.Any(s => s.EnvCName is not null) && captured.CapturedCaps.Count == 0)
            return (null, null);

        string envStructName = $"sh_{prefix}env_{id}";
        string envVarName = $"sh_{prefix}envv_{id}";
        state.HoistedForwardDecls.AppendLine($"typedef struct {envStructName} {envStructName};");
        state.HoistedHelpers.AppendLine($"struct {envStructName} {{");
        foreach (var cv in captured.Captures)
            state.HoistedHelpers.AppendLine($"    {(cv.ByRef ? $"{types.CType(cv.Type)}*" : types.CType(cv.Type))} {cv.FieldName};");
        foreach (var (cap, fieldName) in captured.CapturedCaps)
            state.HoistedHelpers.AppendLine($"    {types.CType(cap.InterfaceType)} {fieldName};");
        foreach (var sib in captured.SiblingFns.Where(x => x.EnvCName is not null))
            state.HoistedHelpers.AppendLine($"    void* sh_senv_{IrMangler.MangleSegment(sib.Name)};");
        state.HoistedHelpers.AppendLine("};");

        CEmissionState.AppendLine(sb, indent, $"{envStructName} {envVarName} = {{ 0 }};");
        CEmissionState.AppendLine(sb, indent, $"(void){envVarName};");
        foreach (var cv in captured.Captures)
        {
            var loc = scope.TryLookupLocal(cv.SourceName)!;
            string srcExpr = loc.IsByRef ? (cv.ByRef ? loc.CName : $"(*{loc.CName})") : (cv.ByRef ? $"&{loc.CName}" : loc.CName);
            CEmissionState.AppendLine(sb, indent, $"{envVarName}.{cv.FieldName} = {srcExpr};");
        }
        foreach (var (cap, fieldName) in captured.CapturedCaps)
            CEmissionState.AppendLine(sb, indent, $"{envVarName}.{fieldName} = {cap.CExpr};");
        foreach (var sib in captured.SiblingFns.Where(x => x.EnvCName is not null))
        {
            string sibPtr = sib.EnvCName!.StartsWith("__RAW__", StringComparison.Ordinal) ? sib.EnvCName["__RAW__".Length..] : $"&{sib.EnvCName}";
            CEmissionState.AppendLine(sb, indent, $"{envVarName}.sh_senv_{IrMangler.MangleSegment(sib.Name)} = (void*){sibPtr};");
        }
        return (envStructName, envVarName);
    }

    private static void BindCapturedScope(CEmitterScope targetScope, ScopeCaptureSet captured, bool hasEnv, string envPtrExpr)
    {
        if (hasEnv)
        {
            foreach (var cv in captured.Captures)
                targetScope.Locals[cv.SourceName] = new CLocalVar(cv.SourceName, $"{envPtrExpr}->{cv.FieldName}", cv.Type, cv.IsMutable, cv.ByRef, cv.IsMutable);
        }
        foreach (var sib in captured.SiblingFns)
        {
            string? sibEnvRef = sib.EnvCName is not null ? $"{envPtrExpr}->sh_senv_{IrMangler.MangleSegment(sib.Name)}" : null;
            targetScope.LocalFunctions[sib.Name] = sib with { EnvCName = sibEnvRef is not null ? $"__RAW__{sibEnvRef}" : null };
        }
        for (int i = captured.ForwardedCaps.Count - 1; i >= 0; i--)
            targetScope.AddCapability(captured.ForwardedCaps[i]);
        for (int i = captured.CapturedCaps.Count - 1; i >= 0; i--)
        {
            var (cap, fieldName) = captured.CapturedCaps[i];
            targetScope.AddCapability(cap with { CExpr = $"{envPtrExpr}->{fieldName}" });
        }
    }
}
