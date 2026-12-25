using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C;

internal sealed class CImplAndLambdaEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CCallEmitter calls,
    CExpressionEmitter exprs,
    CStatementEmitter stmts)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    private static IReadOnlyList<IrImplMethodDecl> DeduplicateImplMethods(IrImplDecl im)
    {
        var byName = new Dictionary<string, IrImplMethodDecl>(StringComparer.Ordinal);
        foreach (var m in im.Methods)
        {
            if (!byName.TryGetValue(m.MangledName, out var existing) || (existing.IsDelegated && !m.IsDelegated))
                byName[m.MangledName] = m;
        }
        return byName.Values.ToList();
    }

    public static IrImplDecl? SelectMatchingImpl(IReadOnlyList<IrImplDecl> candidates, CEmitterScope scope)
    {
        if (candidates.Count == 0)
            return null;
        if (candidates.Count == 1)
            return candidates[0];
        if (scope.EnclosingImpl is { } encImpl)
        {
            var byImplKey = candidates.FirstOrDefault(c => c.EnclosingImplKey == encImpl.CanonicalKey);
            if (byImplKey is not null)
                return byImplKey;
        }
        if (scope.EnclosingThisType is { } encThis)
        {
            var byThis = candidates.FirstOrDefault(c => c.EnclosingThisType is not null && c.EnclosingThisType.Equals(encThis));
            if (byThis is not null)
                return byThis;
        }
        if (scope.TypeMap.Count > 0)
        {
            var byMap = candidates.FirstOrDefault(c => scope.TypeMap.All(kv => c.TypeMap.TryGetValue(kv.Key, out var cv) && cv.Equals(kv.Value)));
            if (byMap is not null)
                return byMap;
        }
        return candidates[0];
    }

    private static IrLambdaDecl? SelectMatchingLambda(IReadOnlyList<IrLambdaDecl> candidates, CEmitterScope scope, IrType? expectedType)
    {
        if (candidates.Count == 0)
            return null;
        if (candidates.Count == 1)
            return candidates[0];
        if (scope.EnclosingThisType is { } encThis)
        {
            var byThis = candidates.Where(c => c.EnclosingThisType is not null && c.EnclosingThisType.Equals(encThis)).ToList();
            if (byThis.Count == 1)
                return byThis[0];
            if (byThis.Count > 1)
                candidates = byThis;
        }
        if (expectedType is IrFunctionType expFt)
        {
            var bySig = candidates.FirstOrDefault(c => c.FunctionType.ReturnType.Equals(expFt.ReturnType) && IrType.TypeListEquals(c.FunctionType.ParamTypes, expFt.ParamTypes));
            if (bySig is not null)
                return bySig;
        }
        return candidates[0];
    }

    public void EmitImplForwardDecls(StringBuilder sb)
    {
        sb.AppendLine("/* === Implementation forward declarations === */");
        foreach (var im in Ir.Implementations)
        {
            if (!(im.IsScoped && im.IsAnonymous))
            {
                var ctorSig = BuildCtorSignature(im);
                sb.AppendLine($"{ctorSig};");
            }

            foreach (var m in DeduplicateImplMethods(im))
                sb.AppendLine($"{BuildImplMethodSignature(im, m)};");

            var ownIface = Ir.FindInterface(im.InterfaceType.CanonicalKey);
            if (ownIface is not null)
            {
                foreach (var f in ownIface.Fields)
                {
                    sb.AppendLine($"{types.CType(f.Type)} {im.MangledName}_get_{f.Name}(void* sh_self);");
                    if (f.IsVar && f.SetterSlotName is not null)
                        sb.AppendLine($"void {im.MangledName}_set_{f.Name}(void* sh_self, {types.CType(f.Type)} sh_val);");
                }
                sb.AppendLine($"extern const {types.VTableTypeName(ownIface)} {types.GetImplVTableName(im, ownIface)};");
            }

            // Transitive base sub-vtables for O(1) upcasts
            foreach (var baseIface in CollectAllBaseInterfaces(im.InterfaceType.CanonicalKey))
            {
                if (baseIface.CanonicalKey == im.InterfaceType.CanonicalKey)
                    continue;
                sb.AppendLine($"extern const {types.VTableTypeName(baseIface)} {types.GetImplVTableName(im, baseIface)};");
            }
        }
        sb.AppendLine();
    }

    public void EmitAllImpls(StringBuilder sb)
    {
        sb.AppendLine("/* === Implementation constructors, methods, and vtables === */");
        foreach (var im in Ir.Implementations)
        {
            // Named impls (even IsScoped like Default:ActionExpectation!) MUST allocate on RC heap so returning them never dangles!
            if (!(im.IsScoped && im.IsAnonymous))
                EmitNamedImplCtor(sb, im);

            foreach (var m in DeduplicateImplMethods(im))
                EmitImplMethod(sb, im, m);

            EmitImplFieldAccessorsAndVTables(sb, im);
        }
        sb.AppendLine();
    }

    private string BuildCtorSignature(IrImplDecl im)
    {
        var sig = new List<string>();
        foreach (var p in im.CtorParams)
            sig.Add($"{types.CType(p.Type)} {p.MangledName}");
        foreach (var c in im.UsesCaps)
            sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
        return $"{im.MangledName}* {im.MangledName}_new({(sig.Count == 0 ? "void" : string.Join(", ", sig))})";
    }

    private void EmitNamedImplCtor(StringBuilder sb, IrImplDecl im)
    {
        sb.AppendLine($"{BuildCtorSignature(im)} {{");
        sb.AppendLine($"    {im.MangledName}* sh_self = SHARD_ALLOC({im.MangledName}, &{types.TypeInfoName(im.MangledName)});");
        var scope = new CEmitterScope(null, 0)
        {
            TypeMap = im.TypeMap,
            EnclosingImpl = im,
            EnclosingThisType = new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName),
            EnclosingThisCExpr = "sh_self"
        };
        var fnState = new CFunctionState
        {
            CurrentReturnType = new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName),
            UnwindEnabled = Ir.UsesUnwind
        };

        foreach (var p in im.CtorParams)
        {
            scope.Locals[p.Name] = new CLocalVar(p.Name, p.MangledName, p.Type, false, false, p.IsMutable);
            sb.AppendLine($"    (void){p.MangledName};");
        }
        foreach (var c in im.UsesCaps)
        {
            types.EmitRetainStmt(sb, c.MangledName, c.InterfaceType, 1);
            sb.AppendLine($"    sh_self->{c.MangledName} = {c.MangledName};");
            scope.AddCapability(new CCapEntry(c.CapabilityKey, ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey), c.InterfaceType, c.Alias, $"sh_self->{c.MangledName}", c.IsMutable));
            if (c.Alias is not null)
                scope.Locals[c.Alias] = new CLocalVar(c.Alias, $"sh_self->{c.MangledName}", c.InterfaceType, false, false, c.IsMutable);
        }

        // Initialize delegates
        foreach (var del in im.Delegates)
        {
            if (del.InterfaceType is null) continue;
            string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
            var val = exprs.EmitExpr(del.TargetExpr, sb, scope, fnState, 1, del.InterfaceType);
            val = types.EmitConvert(sb, fnState, val, del.InterfaceType, 1);
            val = types.EnsureOwned(sb, fnState, val, 1);
            sb.AppendLine($"    sh_self->{delField} = {val.Code};");
        }

        // Initialize fields in declaration order (handling MemberAssignDecl too)
        foreach (var member in im.Members)
        {
            if (member is MemberAssignDecl ma)
            {
                var f = im.Fields.FirstOrDefault(x => x.Name == ma.Name);
                if (f is null) continue;
                var val = exprs.EmitExpr(ma.Value, sb, scope, fnState, 1, f.Type);
                val = types.EmitConvert(sb, fnState, val, f.Type, 1);
                val = types.EnsureOwned(sb, fnState, val, 1);
                sb.AppendLine($"    sh_self->{f.MangledName} = {val.Code};");
            }
        }
        foreach (var f in im.Fields)
        {
            if (f.Initializer is null)
            {
                // Auto-bind matching ctor param if not assigned by MemberAssignDecl
                if (im.Members.OfType<MemberAssignDecl>().All(a => a.Name != f.Name)
                    && im.CtorParams.FirstOrDefault(p => p.Name == f.Name) is { } cp)
                {
                    var cv = types.EmitConvert(sb, fnState, new CExprResult(cp.MangledName, cp.Type, false), f.Type, 1);
                    cv = types.EnsureOwned(sb, fnState, cv, 1);
                    sb.AppendLine($"    sh_self->{f.MangledName} = {cv.Code};");
                }
                continue;
            }
            var val = exprs.EmitExpr(f.Initializer, sb, scope, fnState, 1, f.Type);
            val = types.EmitConvert(sb, fnState, val, f.Type, 1);
            val = types.EnsureOwned(sb, fnState, val, 1);
            sb.AppendLine($"    sh_self->{f.MangledName} = {val.Code};");
        }

        types.PopAndEmitCleanupReleases(sb, fnState, 0, 1);
        sb.AppendLine("    return sh_self;");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private string BuildImplMethodSignature(IrImplDecl im, IrImplMethodDecl m)
    {
        var sig = new List<string> { "void* sh_self_raw" };
        foreach (var p in m.Parameters)
            sig.Add($"{types.CType(p.Type)} {p.MangledName}");
        foreach (var c in m.CapParams)
            sig.Add($"{types.CType(c.InterfaceType)} {c.MangledName}");
        if (m.UsesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        _ = im;
        return $"{types.CReturnType(m.ReturnType)} {m.MangledName}({string.Join(", ", sig)})";
    }

    private void EmitImplMethod(StringBuilder sb, IrImplDecl im, IrImplMethodDecl m)
    {
        sb.AppendLine($"{BuildImplMethodSignature(im, m)} {{");
        sb.AppendLine($"    {im.MangledName}* sh_self = ({im.MangledName}*)sh_self_raw;");
        sb.AppendLine("    (void)sh_self;");

        if (m.IsDelegated && m.DelegateFieldName is not null)
        {
            var delSpec = im.Delegates.FirstOrDefault(d =>
                (d.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(d.InterfaceType!.CanonicalKey)}") == m.DelegateFieldName);
            var delIface = delSpec?.InterfaceType ?? im.InterfaceType;
            var delIfaceDecl = Ir.FindInterface(delIface.CanonicalKey);
            string? slotName = m.GenericSlotId is not null
                ? delIfaceDecl?.GenericSlots.FirstOrDefault(s => s.SlotId == m.GenericSlotId)?.MangledSlotName
                : delIfaceDecl?.Methods.FirstOrDefault(x => x.MethodName == m.MethodName && x.Parameters.Count == m.Parameters.Count)?.MangledSlotName;
            if (slotName is not null)
            {
                var args = new List<string> { $"sh_self->{m.DelegateFieldName}.data" };
                args.AddRange(m.Parameters.Select(p => p.MangledName));
                args.AddRange(m.CapParams.Select(c => c.MangledName));
                if (m.UsesCompiler)
                {
                    args.Add("sh_arg_names");
                    args.Add("sh_arg_exprs");
                    args.Add("sh_arg_count");
                }
                string callExpr = $"sh_self->{m.DelegateFieldName}.vtable->{slotName}({string.Join(", ", args)})";
                if (m.ReturnType is IrVoidType)
                    sb.AppendLine($"    {callExpr};");
                else
                    sb.AppendLine($"    return {callExpr};");
            }
            else if (m.ReturnType is not IrVoidType)
            {
                sb.AppendLine($"    return {types.ZeroExpr(m.ReturnType)};");
            }
            sb.AppendLine("}");
            sb.AppendLine();
            return;
        }

        var fnState = new CFunctionState
        {
            CurrentReturnType = m.ReturnType,
            CurrentResultErrorType = (m.ReturnType as IrResultType)?.ErrorType,
            UsesCompiler = m.UsesCompiler,
            UnwindEnabled = Ir.UsesUnwind,
            CurrentFunctionName = m.MangledName
        };

        var scope = new CEmitterScope(null, 0)
        {
            TypeMap = m.TypeMap,
            EnclosingImpl = im,
            EnclosingThisType = new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName),
            EnclosingThisCExpr = "sh_self",
            EnclosingLibrary = im.EnclosingLibraryKey is not null ? Ir.FindLibrary(im.EnclosingLibraryKey) : null
        };

        // Bind captured variables, UsesCaps, and method params/caps
        foreach (var cap in im.UsesCaps)
        {
            scope.AddCapability(new CCapEntry(cap.CapabilityKey, ModulePathHelper.ShortName(cap.InterfaceType.BaseCanonicalKey), cap.InterfaceType, cap.Alias, $"sh_self->{cap.MangledName}", cap.IsMutable));
            if (cap.Alias is not null)
                scope.Locals[cap.Alias] = new CLocalVar(cap.Alias, $"sh_self->{cap.MangledName}", cap.InterfaceType, false, false, cap.IsMutable);
        }
        foreach (var cv in im.CapturedVars)
        {
            if (cv.IsThisCapture)
                continue;
            if (cv.IsCapability)
                scope.AddCapability(new CCapEntry(cv.SourceName, ModulePathHelper.ShortName(cv.Type.CanonicalKey), (IrInterfaceType)cv.Type, null, $"sh_self->{cv.FieldName}", cv.IsMutable));
            else
                scope.Locals[cv.SourceName] = new CLocalVar(cv.SourceName, $"sh_self->{cv.FieldName}", cv.Type, cv.ByRef, cv.ByRef, cv.IsMutable);
        }
        foreach (var p in m.Parameters)
        {
            scope.Locals[p.Name] = new CLocalVar(p.Name, p.MangledName, p.Type, false, false, p.IsMutable);
            sb.AppendLine($"    (void){p.MangledName};");
        }
        foreach (var c in m.CapParams)
        {
            scope.AddCapability(new CCapEntry(c.CapabilityKey, ModulePathHelper.ShortName(c.InterfaceType.BaseCanonicalKey), c.InterfaceType, c.Alias, c.MangledName, c.IsMutable));
            if (c.Alias is not null)
                scope.Locals[c.Alias] = new CLocalVar(c.Alias, c.MangledName, c.InterfaceType, false, false, c.IsMutable);
            sb.AppendLine($"    (void){c.MangledName};");
        }
        if (m.UsesCompiler)
            sb.AppendLine("    (void)sh_arg_names; (void)sh_arg_exprs; (void)sh_arg_count;");

        if (m.Decl.Body is not null)
            stmts.EmitBodyCore(sb, m.Decl.Body, m.ReturnType, scope, fnState, 1, m.Decl, m.Parameters);
        else if (m.ReturnType is not IrVoidType)
            sb.AppendLine($"    return {types.ZeroExpr(m.ReturnType)};");

        sb.AppendLine("}");
        sb.AppendLine();
    }

    private void EmitImplFieldAccessorsAndVTables(StringBuilder sb, IrImplDecl im)
    {
        var ownIface = Ir.FindInterface(im.InterfaceType.CanonicalKey);
        if (ownIface is null)
            return;

        foreach (var f in ownIface.Fields)
        {
            var implField = im.Fields.FirstOrDefault(x => x.Name == f.Name);
            sb.AppendLine($"{types.CType(f.Type)} {im.MangledName}_get_{f.Name}(void* sh_self_raw) {{");
            sb.AppendLine($"    {im.MangledName}* sh_self = ({im.MangledName}*)sh_self_raw;");
            if (implField is not null)
            {
                if (f.Type.ContainsRef)
                {
                    sb.AppendLine($"    {types.CType(f.Type)} sh_v = sh_self->{implField.MangledName};");
                    types.EmitRetainStmt(sb, "sh_v", f.Type, 1);
                    sb.AppendLine("    return sh_v;");
                }
                else
                {
                    sb.AppendLine($"    return sh_self->{implField.MangledName};");
                }
            }
            else
            {
                sb.AppendLine("    (void)sh_self;");
                sb.AppendLine($"    return {types.ZeroExpr(f.Type)};");
            }
            sb.AppendLine("}");

            if (f.IsVar && f.SetterSlotName is not null)
            {
                sb.AppendLine($"void {im.MangledName}_set_{f.Name}(void* sh_self_raw, {types.CType(f.Type)} sh_val) {{");
                sb.AppendLine($"    {im.MangledName}* sh_self = ({im.MangledName}*)sh_self_raw;");
                if (implField is not null)
                {
                    types.EmitRetainStmt(sb, "sh_val", f.Type, 1);
                    if (f.Type.ContainsRef)
                    {
                        sb.AppendLine($"    {types.CType(f.Type)} sh_old = sh_self->{implField.MangledName};");
                        sb.AppendLine($"    sh_self->{implField.MangledName} = sh_val;");
                        types.EmitReleaseStmt(sb, "sh_old", f.Type, 1);
                    }
                    else
                    {
                        sb.AppendLine($"    sh_self->{implField.MangledName} = sh_val;");
                    }
                }
                else
                {
                    sb.AppendLine("    (void)sh_self; (void)sh_val;");
                }
                sb.AppendLine("}");
            }
        }

        // Emit all base sub-vtables FIRST (in reverse topological order so base pointers are valid)
        var allIfaces = CollectAllBaseInterfaces(im.InterfaceType.CanonicalKey);
        foreach (var iface in allIfaces)
        {
            var inits = new List<string>();
            foreach (var b in iface.BaseInterfaces)
            {
                if (Ir.FindInterface(b.CanonicalKey) is { } bDecl)
                    inits.Add($"&{types.GetImplVTableName(im, bDecl)}");
            }
            foreach (var f in iface.Fields)
            {
                inits.Add($"{im.MangledName}_get_{f.Name}");
                if (f.IsVar && f.SetterSlotName is not null)
                    inits.Add($"{im.MangledName}_set_{f.Name}");
            }
            foreach (var m in iface.Methods)
            {
                var matched = FindImplMethodForInterfaceMethod(im, m);
                inits.Add(matched is not null ? GetAdapterOrDirect(im, matched, m.Parameters, m.CapParams, m.ReturnType, m.UsesCompiler, m.MangledSlotName) : "NULL");
            }
            foreach (var slot in iface.GenericSlots)
            {
                var matched = im.Methods.FirstOrDefault(x => x.GenericSlotId == slot.SlotId);
                inits.Add(matched is not null ? GetAdapterOrDirect(im, matched, slot.Parameters, slot.CapParams, slot.ReturnType, slot.UsesCompiler, slot.MangledSlotName) : "NULL");
            }
            if (inits.Count == 0)
                inits.Add("0u");

            sb.AppendLine($"const {types.VTableTypeName(iface)} {types.GetImplVTableName(im, iface)} = {{ {string.Join(", ", inits)} }};");
        }
    }

    private string GetAdapterOrDirect(
        IrImplDecl im,
        IrImplMethodDecl implM,
        IReadOnlyList<IrParam> slotParams,
        IReadOnlyList<IrCapParam> slotCaps,
        IrType slotRet,
        bool slotUsesCompiler,
        string slotName)
    {
        bool exactMatch = implM.ReturnType.Equals(slotRet)
            && implM.Parameters.Count == slotParams.Count
            && implM.Parameters.Zip(slotParams).All(p => p.First.Type.Equals(p.Second.Type))
            && implM.CapParams.Count == slotCaps.Count
            && implM.CapParams.Zip(slotCaps).All(p => p.First.InterfaceType.Equals(p.Second.InterfaceType))
            && implM.UsesCompiler == slotUsesCompiler;

        if (exactMatch)
            return implM.MangledName;

        // Emit thin ABI bridge adapter (e.g. Option<T> vs T or Impl* vs Interface fat ptr!)
        string adName = $"sh_adp_{im.MangledName}_{slotName}";
        if (!state.EmittedLocalFnDecls.Add(adName))
            return adName;

        var sig = new List<string> { "void* sh_self" };
        var args = new List<string> { "sh_self" };
        var body = new StringBuilder();
        var fState = new CFunctionState { CurrentReturnType = slotRet, UnwindEnabled = Ir.UsesUnwind };

        for (int i = 0; i < slotParams.Count; i++)
        {
            sig.Add($"{types.CType(slotParams[i].Type)} sh_p{i}");
            var conv = types.EmitConvert(body, fState, new CExprResult($"sh_p{i}", slotParams[i].Type, false), implM.Parameters[i].Type, 1, consumeOwnership: false);
            args.Add(conv.Code);
        }
        for (int i = 0; i < slotCaps.Count; i++)
        {
            sig.Add($"{types.CType(slotCaps[i].InterfaceType)} sh_c{i}");
            args.Add($"sh_c{i}");
        }
        if (slotUsesCompiler)
        {
            sig.Add("const char* const* sh_arg_names");
            sig.Add("const char* const* sh_arg_exprs");
            sig.Add("int64_t sh_arg_count");
        }
        if (implM.UsesCompiler)
        {
            args.Add(slotUsesCompiler ? "sh_arg_names" : "NULL");
            args.Add(slotUsesCompiler ? "sh_arg_exprs" : "NULL");
            args.Add(slotUsesCompiler ? "sh_arg_count" : "INT64_C(0)");
        }

        string sigStr = $"static {types.CReturnType(slotRet)} {adName}({string.Join(", ", sig)})";
        state.HoistedForwardDecls.AppendLine($"{sigStr};");
        var adSb = state.HoistedHelpers;
        adSb.AppendLine($"{sigStr} {{");
        adSb.Append(body);
        if (slotRet is IrVoidType)
        {
            adSb.AppendLine($"    {implM.MangledName}({string.Join(", ", args)});");
        }
        else
        {
            adSb.AppendLine($"    {types.CType(implM.ReturnType)} sh_r = {implM.MangledName}({string.Join(", ", args)});");
            var convRet = types.EmitConvert(adSb, fState, new CExprResult("sh_r", implM.ReturnType, implM.ReturnType.ContainsRef), slotRet, 1);
            adSb.AppendLine($"    return {convRet.Code};");
        }
        adSb.AppendLine("}");
        adSb.AppendLine();
        return adName;
    }

    private IrImplMethodDecl? FindImplMethodForInterfaceMethod(IrImplDecl im, IrInterfaceMethodDecl m)
    {
        var dedup = DeduplicateImplMethods(im);
        return dedup.FirstOrDefault(x => x.InterfaceMethodDecl is not null && ReferenceEquals(x.InterfaceMethodDecl, m.Decl))
            ?? dedup.FirstOrDefault(x => x.MethodName == m.MethodName
                && x.Parameters.Count == m.Parameters.Count
                && x.GenericSlotId is null
                && x.IsMutable == m.IsMutable
                && x.Parameters.Zip(m.Parameters).All(p => p.First.Type.Equals(p.Second.Type)))
            ?? dedup.FirstOrDefault(x => x.MethodName == m.MethodName && x.Parameters.Count == m.Parameters.Count && x.GenericSlotId is null && x.IsMutable == m.IsMutable);
    }

    private List<IrInterfaceDecl> CollectAllBaseInterfaces(string rootKey)
    {
        var result = new List<IrInterfaceDecl>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string key)
        {
            if (!visited.Add(key) || Ir.FindInterface(key) is not { } d)
                return;
            foreach (var b in d.BaseInterfaces)
                Visit(b.CanonicalKey);
            result.Add(d);
        }
        Visit(rootKey);
        return result;
    }

    public string EmitScopedStackImpl(StringBuilder sb, IrImplDecl im, CEmitterScope outerScope, CFunctionState fnState, int indent)
    {
        string varName = fnState.NextTemp("simp");
        CEmissionState.AppendLine(sb, indent, $"{im.MangledName} {varName} = {{ 0 }};");
        CEmissionState.AppendLine(sb, indent, $"atomic_init(&{varName}.header.strong_rc, INT64_C(1));");
        CEmissionState.AppendLine(sb, indent, $"atomic_init(&{varName}.header.weak_rc, INT64_C(1));");
        CEmissionState.AppendLine(sb, indent, $"{varName}.header.flags = SHARD_RC_IMMORTAL;");

        foreach (var cv in im.CapturedVars)
        {
            if (cv.IsThisCapture && outerScope.EnclosingThisCExpr is not null)
            {
                CEmissionState.AppendLine(sb, indent, $"{varName}.{cv.FieldName} = {outerScope.EnclosingThisCExpr};");
            }
            else if (cv.IsCapability)
            {
                string capExpr = calls.ResolveCapabilityExpr(cv.SourceName, (IrInterfaceType)cv.Type, outerScope, sb, fnState, indent);
                CEmissionState.AppendLine(sb, indent, $"{varName}.{cv.FieldName} = {capExpr};");
            }
            else if (outerScope.TryLookupLocal(cv.SourceName) is { } loc)
            {
                string srcExpr = loc.IsByRef ? (cv.ByRef ? loc.CName : $"(*{loc.CName})") : (cv.ByRef ? $"&{loc.CName}" : loc.CName);
                CEmissionState.AppendLine(sb, indent, $"{varName}.{cv.FieldName} = {srcExpr};");
            }
        }

        // Initialize own fields on stack impl
        var fieldScope = new CEmitterScope(outerScope, fnState.Cleanups.Count)
        {
            EnclosingImpl = im,
            EnclosingThisType = new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName),
            EnclosingThisCExpr = $"(&{varName})"
        };
        foreach (var f in im.Fields)
        {
            if (f.Initializer is null) continue;
            var val = exprs.EmitExpr(f.Initializer, sb, fieldScope, fnState, indent, f.Type);
            val = types.EmitConvert(sb, fnState, val, f.Type, indent);
            val = types.EnsureOwned(sb, fnState, val, indent);
            CEmissionState.AppendLine(sb, indent, $"{varName}.{f.MangledName} = {val.Code};");
        }
        return varName;
    }

    public CExprResult EmitAnonImplExpr(AnonImplExpr anon, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent)
    {
        var im = SelectMatchingImpl(Ir.FindAnonImpls(anon), scope);
        if (im is null)
            return new CExprResult("NULL", IrType.Null, false);
        var ifaceType = im.InterfaceType;

        if (im.IsScoped)
        {
            string stackVar = EmitScopedStackImpl(preamble, im, scope, fnState, indent);
            string vtExpr = types.GetImplVTableCastExpr(new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName), ifaceType);
            return new CExprResult($"(({ifaceType.MangledName}){{ (void*)&{stackVar}, {vtExpr} }})", ifaceType, false);
        }

        string objVar = fnState.NextTemp("aimpl");
        CEmissionState.AppendLine(preamble, indent, $"{im.MangledName}* {objVar} = SHARD_ALLOC({im.MangledName}, &{types.TypeInfoName(im.MangledName)});");
        foreach (var cv in im.CapturedVars)
        {
            if (cv.IsThisCapture && scope.EnclosingThisCExpr is not null)
            {
                types.EmitRetainStmt(preamble, scope.EnclosingThisCExpr, cv.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{objVar}->{cv.FieldName} = {scope.EnclosingThisCExpr};");
            }
            else if (cv.IsCapability)
            {
                string capExpr = calls.ResolveCapabilityExpr(cv.SourceName, (IrInterfaceType)cv.Type, scope, preamble, fnState, indent);
                types.EmitRetainStmt(preamble, capExpr, cv.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{objVar}->{cv.FieldName} = {capExpr};");
            }
            else if (scope.TryLookupLocal(cv.SourceName) is { } loc)
            {
                string srcExpr = loc.IsByRef ? $"(*{loc.CName})" : loc.CName;
                types.EmitRetainStmt(preamble, srcExpr, cv.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{objVar}->{cv.FieldName} = {srcExpr};");
            }
        }
        var fieldScope = new CEmitterScope(scope, fnState.Cleanups.Count)
        {
            EnclosingImpl = im,
            EnclosingThisType = new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName),
            EnclosingThisCExpr = objVar
        };
        foreach (var f in im.Fields)
        {
            if (f.Initializer is null) continue;
            var val = exprs.EmitExpr(f.Initializer, preamble, fieldScope, fnState, indent, f.Type);
            val = types.EmitConvert(preamble, fnState, val, f.Type, indent);
            val = types.EnsureOwned(preamble, fnState, val, indent);
            CEmissionState.AppendLine(preamble, indent, $"{objVar}->{f.MangledName} = {val.Code};");
        }

        string vt = types.GetImplVTableCastExpr(new IrImplType(im.ImplKey, im.TypeArgs, im.MangledName), ifaceType);
        return new CExprResult($"(({ifaceType.MangledName}){{ (void*){objVar}, {vt} }})", ifaceType, true);
    }

    public void EmitLambdaForwardDecls(StringBuilder sb)
    {
        if (Ir.Lambdas.Count == 0)
            return;
        sb.AppendLine("/* === Lambda forward declarations === */");
        foreach (var lam in Ir.Lambdas)
            sb.AppendLine($"{BuildLambdaSignature(lam)};");
        sb.AppendLine();
    }

    public void EmitAllLambdas(StringBuilder sb)
    {
        if (Ir.Lambdas.Count == 0)
            return;
        sb.AppendLine("/* === Lambda bodies === */");
        foreach (var lam in Ir.Lambdas)
        {
            sb.AppendLine($"{BuildLambdaSignature(lam)} {{");
            sb.AppendLine($"    {lam.MangledName}* sh_env = ({lam.MangledName}*)sh_env_raw;");
            sb.AppendLine("    (void)sh_env;");
            var scope = new CEmitterScope(null, 0) { TypeMap = lam.TypeMap };
            if (Ir.Mode == Shard.Compiler.Pipeline.CompileMode.Test && Symbols.FindBuiltinInterfaceKey("TestRunner") is { } trKey)
                scope.AddCapability(new CCapEntry(trKey, "TestRunner", IrTypeConverter.MakeInterface(trKey, []), null, "sh_rt_test_runner", true));
            foreach (var cv in lam.CapturedVars)
            {
                if (cv.IsThisCapture)
                {
                    scope.EnclosingThisType = cv.Type;
                    scope.EnclosingThisCExpr = $"sh_env->{cv.FieldName}";
                    if (cv.Type is IrImplType imT)
                        scope.EnclosingImpl = Ir.FindImplByMangled(imT.MangledName) ?? Ir.FindImpl(imT.CanonicalKey);
                }
                else if (cv.IsCapability)
                {
                    scope.AddCapability(new CCapEntry(cv.SourceName, ModulePathHelper.ShortName(cv.Type.CanonicalKey), (IrInterfaceType)cv.Type, null, $"sh_env->{cv.FieldName}", cv.IsMutable));
                }
                else
                {
                    scope.Locals[cv.SourceName] = new CLocalVar(cv.SourceName, $"sh_env->{cv.FieldName}", cv.Type, cv.ByRef, cv.ByRef, cv.IsMutable);
                }
            }
            for (int i = 0; i < lam.SourceExpr.Parameters.Count && i < lam.FunctionType.ParamTypes.Count; i++)
            {
                string pName = lam.SourceExpr.Parameters[i];
                string cParam = IrMangler.EscapeIdentifier(pName);
                scope.Locals[pName] = new CLocalVar(pName, cParam, lam.FunctionType.ParamTypes[i], false, false, false);
                sb.AppendLine($"    (void){cParam};");
            }
            var fState = new CFunctionState
            {
                CurrentReturnType = lam.FunctionType.ReturnType,
                CurrentResultErrorType = (lam.FunctionType.ReturnType as IrResultType)?.ErrorType,
                UsesCompiler = lam.UsesCompiler,
                UnwindEnabled = Ir.UsesUnwind,
                IsAsyncScopeLambda = Ir.AsyncScopeLambdas.Contains(lam.SourceExpr)
            };
            bool emittedTrailingReturn = false;
            for (int i = 0; i < lam.SourceExpr.Body.Count; i++)
            {
                var stmt = lam.SourceExpr.Body[i];
                if (i == lam.SourceExpr.Body.Count - 1
                    && stmt is ExprStmt tailExpr
                    && lam.FunctionType.ReturnType is not IrVoidType)
                {
                    stmts.EmitReturnStmt(sb, tailExpr.Expression, scope, fState, 1, isExplicitReturn: false);
                    emittedTrailingReturn = true;
                }
                else
                {
                    stmts.EmitStmt(sb, stmt, scope, fState, 1);
                }
            }
            if (!emittedTrailingReturn)
            {
                types.PopAndEmitCleanupReleases(sb, fState, 0, 1);
                if (lam.FunctionType.ReturnType is not IrVoidType)
                    sb.AppendLine($"    return {types.ZeroExpr(lam.FunctionType.ReturnType)};");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }

    private string BuildLambdaSignature(IrLambdaDecl lam)
    {
        var sig = new List<string> { "void* sh_env_raw" };
        for (int i = 0; i < lam.FunctionType.ParamTypes.Count; i++)
        {
            string pName = i < lam.SourceExpr.Parameters.Count ? IrMangler.EscapeIdentifier(lam.SourceExpr.Parameters[i]) : $"sh_p{i}";
            sig.Add($"{types.CType(lam.FunctionType.ParamTypes[i])} {pName}");
        }
        return $"{types.CReturnType(lam.FunctionType.ReturnType)} {lam.MangledName}_fn({string.Join(", ", sig)})";
    }

    public CExprResult EmitLambdaExpr(LambdaExpr expr, StringBuilder preamble, CEmitterScope scope, CFunctionState fnState, int indent, IrType? expectedType, bool allowScoped)
    {
        var lam = SelectMatchingLambda(Ir.FindLambdas(expr), scope, expectedType);
        if (lam is null)
            return new CExprResult(expectedType is not null ? types.ZeroExpr(expectedType) : "NULL", expectedType ?? IrType.Null, false);
        var ft = lam.FunctionType;
        _ = allowScoped;

        if (lam.IsScoped && expectedType is not IrFunctionType { IsScoped: false })
        {
            string envVar = fnState.NextTemp("lenv");
            CEmissionState.AppendLine(preamble, indent, $"{lam.MangledName} {envVar} = {{ 0 }};");
            foreach (var cv in lam.CapturedVars)
            {
                if (cv.IsThisCapture && scope.EnclosingThisCExpr is not null)
                    CEmissionState.AppendLine(preamble, indent, $"{envVar}.{cv.FieldName} = {scope.EnclosingThisCExpr};");
                else if (cv.IsCapability)
                    CEmissionState.AppendLine(preamble, indent, $"{envVar}.{cv.FieldName} = {calls.ResolveCapabilityExpr(cv.SourceName, (IrInterfaceType)cv.Type, scope, preamble, fnState, indent)};");
                else if (scope.TryLookupLocal(cv.SourceName) is { } loc)
                    CEmissionState.AppendLine(preamble, indent, $"{envVar}.{cv.FieldName} = {(loc.IsByRef ? (cv.ByRef ? loc.CName : $"(*{loc.CName})") : (cv.ByRef ? $"&{loc.CName}" : loc.CName))};");
            }
            return new CExprResult($"(({ft.MangledName}){{ (void*)&{envVar}, {lam.MangledName}_fn }})", ft, false);
        }

        string cloVar = fnState.NextTemp("clo");
        CEmissionState.AppendLine(preamble, indent, $"{lam.MangledName}* {cloVar} = SHARD_ALLOC({lam.MangledName}, &{types.TypeInfoName(lam.MangledName)});");
        CEmissionState.AppendLine(preamble, indent, $"{cloVar}->fn = {lam.MangledName}_fn;");
        foreach (var cv in lam.CapturedVars)
        {
            if (cv.IsThisCapture && scope.EnclosingThisCExpr is not null)
            {
                types.EmitRetainStmt(preamble, scope.EnclosingThisCExpr, cv.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{cloVar}->{cv.FieldName} = {scope.EnclosingThisCExpr};");
            }
            else if (cv.IsCapability)
            {
                string capExpr = calls.ResolveCapabilityExpr(cv.SourceName, (IrInterfaceType)cv.Type, scope, preamble, fnState, indent);
                types.EmitRetainStmt(preamble, capExpr, cv.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{cloVar}->{cv.FieldName} = {capExpr};");
            }
            else if (scope.TryLookupLocal(cv.SourceName) is { } loc)
            {
                string srcExpr = loc.IsByRef ? $"(*{loc.CName})" : loc.CName;
                types.EmitRetainStmt(preamble, srcExpr, cv.Type, indent);
                CEmissionState.AppendLine(preamble, indent, $"{cloVar}->{cv.FieldName} = {srcExpr};");
            }
        }
        return new CExprResult($"(({types.CType(ft)}){cloVar})", ft, true);
    }
}
