using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Semantics.Symbols;

namespace Shard.Backend.C.StdIntrinsics;

/// <summary>
/// Emits C11 host runtime shims for <c>std/env</c> (<c>Env</c> capability singleton).
/// </summary>
internal sealed class CEnvEmitter(CEmissionState state, CTypeEmitter types, CAmbientEmitter ambients)
{
    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public IrInterfaceDecl? FindEnvInterface() =>
        Ir.Interfaces.FirstOrDefault(i =>
            i.TypeArgs.Count == 0
            && IrMonomorphizer.IsStdEnvKey(i.BaseCanonicalKey)
            && ModulePathHelper.ShortName(i.BaseCanonicalKey) == "Env");

    public void EmitForwardDecls(StringBuilder sb)
    {
        var envIface = FindEnvInterface();
        if (envIface is null)
            return;

        sb.AppendLine("/* === std/env runtime shim declarations === */");
        sb.AppendLine($"extern {envIface.MangledName} sh_rt_env;");
        sb.AppendLine();
    }

    public void EmitShims(StringBuilder sb)
    {
        var envIface = FindEnvInterface();
        if (envIface is null)
            return;

        sb.AppendLine("/* === std/env runtime shims === */");
        sb.AppendLine("ShardRcHeader sh_rt_env_obj = SHARD_RC_HEADER_IMMORTAL;");

        var argsM = envIface.Methods.FirstOrDefault(m => m.MethodName == "args");
        if (argsM is not null)
            EmitEnvArgs(sb, argsM);

        var progPathM = envIface.Methods.FirstOrDefault(m => m.MethodName == "programPath");
        if (progPathM is not null)
            sb.AppendLine("static ShardString* sh_rt_env_programPath(void* self) { (void)self; return shard_env_program_path(); }");

        var getM = envIface.Methods.FirstOrDefault(m => m.MethodName == "get");
        if (getM is not null)
            sb.AppendLine($"static {types.CType(getM.ReturnType)} sh_rt_env_get(void* self, ShardString* key) {{ (void)self; return shard_env_get(key); }}");

        var allM = envIface.Methods.FirstOrDefault(m => m.MethodName == "all");
        if (allM is not null)
            EmitEnvAll(sb, allM);

        var curDirM = envIface.Methods.FirstOrDefault(m => m.MethodName == "currentDir");
        if (curDirM is not null)
            sb.AppendLine("static ShardString* sh_rt_env_currentDir(void* self) { (void)self; return shard_env_current_dir(); }");

        var osM = envIface.Methods.FirstOrDefault(m => m.MethodName == "os");
        if (osM is not null)
            sb.AppendLine($"static {types.CType(osM.ReturnType)} sh_rt_env_os(void* self) {{ (void)self; return ({types.CType(osM.ReturnType)})shard_env_os(); }}");

        var archM = envIface.Methods.FirstOrDefault(m => m.MethodName == "arch");
        if (archM is not null)
            sb.AppendLine($"static {types.CType(archM.ReturnType)} sh_rt_env_arch(void* self) {{ (void)self; return ({types.CType(archM.ReturnType)})shard_env_arch(); }}");

        var methodMap = new Dictionary<string, string>
        {
            ["args"] = "sh_rt_env_args",
            ["programPath"] = "sh_rt_env_programPath",
            ["get"] = "sh_rt_env_get",
            ["all"] = "sh_rt_env_all",
            ["currentDir"] = "sh_rt_env_currentDir",
            ["os"] = "sh_rt_env_os",
            ["arch"] = "sh_rt_env_arch"
        };
        ShardCEmitter.EmitSimpleVTable(sb, envIface, types, "sh_rt_env_vt", methodMap);
        sb.AppendLine($"{envIface.MangledName} sh_rt_env = {{ (void*)&sh_rt_env_obj, &sh_rt_env_vt }};");
        sb.AppendLine();
    }

    private void EmitEnvArgs(StringBuilder sb, IrInterfaceMethodDecl argsM)
    {
        string retC = types.CType(argsM.ReturnType);
        if (argsM.ReturnType is not IrInterfaceType listIface)
        {
            sb.AppendLine($"static {retC} sh_rt_env_args(void* self) {{ (void)self; return {types.ZeroExpr(argsM.ReturnType)}; }}");
            return;
        }
        var addM = Ir.FindInterface(listIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "add");
        var ctorExpr = EmitEmptyListCtor(listIface);
        sb.AppendLine($"static {retC} sh_rt_env_args(void* self) {{");
        sb.AppendLine("    (void)self;");
        if (ctorExpr is null || addM is null)
        {
            sb.AppendLine($"    return {types.ZeroExpr(listIface)};");
        }
        else
        {
            sb.AppendLine($"    {retC} list = {ctorExpr};");
            sb.AppendLine("    int64_t n = shard_env_args_count();");
            sb.AppendLine("    for (int64_t i = 0; i < n; i++) {");
            sb.AppendLine("        ShardString* s = shard_env_arg_at(i);");
            sb.AppendLine($"        list.vtable->{addM.MangledSlotName}(list.data, s);");
            sb.AppendLine("        shard_str_release(s);");
            sb.AppendLine("    }");
            sb.AppendLine("    return list;");
        }
        sb.AppendLine("}");
    }

    private void EmitEnvAll(StringBuilder sb, IrInterfaceMethodDecl allM)
    {
        string retC = types.CType(allM.ReturnType);
        if (allM.ReturnType is not IrInterfaceType mapIface)
        {
            sb.AppendLine($"static {retC} sh_rt_env_all(void* self) {{ (void)self; return {types.ZeroExpr(allM.ReturnType)}; }}");
            return;
        }
        var setM = Ir.FindInterface(mapIface.CanonicalKey)?.Methods.FirstOrDefault(m => m.MethodName == "set");
        var ctorExpr = EmitEmptyMapCtor(mapIface);
        sb.AppendLine($"static {retC} sh_rt_env_all(void* self) {{");
        sb.AppendLine("    (void)self;");
        if (ctorExpr is null || setM is null)
        {
            sb.AppendLine($"    return {types.ZeroExpr(mapIface)};");
        }
        else
        {
            sb.AppendLine($"    {retC} map = {ctorExpr};");
            sb.AppendLine("    ShardString** keys = NULL; ShardString** vals = NULL; int64_t count = 0;");
            sb.AppendLine("    shard_env_all(&keys, &vals, &count);");
            sb.AppendLine("    for (int64_t i = 0; i < count; i++) {");
            sb.AppendLine($"        map.vtable->{setM.MangledSlotName}(map.data, keys[i], vals[i]);");
            sb.AppendLine("        shard_str_release(keys[i]);");
            sb.AppendLine("        shard_str_release(vals[i]);");
            sb.AppendLine("    }");
            sb.AppendLine("    free(keys); free(vals);");
            sb.AppendLine("    return map;");
        }
        sb.AppendLine("}");
    }

    internal string? EmitEmptyListCtor(IrInterfaceType listIface)
    {
        var elemType = listIface.TypeArgs.Count == 1 ? listIface.TypeArgs[0] : IrType.String;
        string? libKey = Symbols.Libraries.Keys.FirstOrDefault(k =>
            Symbols.Libraries[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "List");
        var emptyFnDecl = libKey is not null && Symbols.Libraries.TryGetValue(libKey, out var listLibDecl)
            ? Symbols.FindLibraryMethod(listLibDecl, "empty")
            : null;
        var emptyIr = emptyFnDecl is not null ? Ir.FindFunction(emptyFnDecl, [elemType]) : null;
        if (emptyIr is not null && emptyIr.CapParams.Count == 0)
            return $"{emptyIr.MangledName}()";

        var arrImpl = Ir.FindImplsForInterface(listIface.CanonicalKey).FirstOrDefault(i => !i.IsAnonymous);
        if (arrImpl is not null && arrImpl.UsesCaps.Count == 0)
        {
            string vtExpr = types.GetImplVTableCastExpr(new IrImplType(arrImpl.ImplKey, arrImpl.TypeArgs, arrImpl.MangledName), listIface);
            return $"({listIface.MangledName}){{ (void*){arrImpl.MangledName}_new(), {vtExpr} }}";
        }
        return null;
    }

    private string? EmitEmptyMapCtor(IrInterfaceType mapIface)
    {
        if (mapIface.TypeArgs.Count != 2)
            return null;
        var keyT = mapIface.TypeArgs[0];
        var valT = mapIface.TypeArgs[1];

        string? libKey = Symbols.Libraries.Keys.FirstOrDefault(k =>
            Symbols.Libraries[k].InterfaceType is { } it
            && ModulePathHelper.ShortName(Symbols.ResolveTypeRefName(it)) == "Map");
        var emptyFnDecl = libKey is not null && Symbols.Libraries.TryGetValue(libKey, out var mapLibDecl)
            ? Symbols.FindLibraryMethod(mapLibDecl, "empty")
            : null;
        var emptyIr = emptyFnDecl is not null ? Ir.FindFunction(emptyFnDecl, [keyT, valT]) : null;
        if (emptyIr is not null)
        {
            var caps = emptyIr.CapParams.Select(c => ResolveAmbientArg(c.InterfaceType)).ToList();
            if (caps.All(c => c is not null))
                return $"{emptyIr.MangledName}({string.Join(", ", caps)})";
        }

        var mapImpl = Ir.FindImplsForInterface(mapIface.CanonicalKey).FirstOrDefault(i => !i.IsAnonymous);
        if (mapImpl is not null)
        {
            var caps = mapImpl.UsesCaps.Select(c => ResolveAmbientArg(c.InterfaceType)).ToList();
            if (caps.All(c => c is not null))
            {
                string vtExpr = types.GetImplVTableCastExpr(new IrImplType(mapImpl.ImplKey, mapImpl.TypeArgs, mapImpl.MangledName), mapIface);
                return $"({mapIface.MangledName}){{ (void*){mapImpl.MangledName}_new({string.Join(", ", caps)}), {vtExpr} }}";
            }
        }
        return null;
    }

    private string? ResolveAmbientArg(IrInterfaceType ifaceType) =>
        Ir.FindAmbient(ifaceType.CanonicalKey) is { } amb ? ambients.GetSingletonExpr(amb) : null;
}
