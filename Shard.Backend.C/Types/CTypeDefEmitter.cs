using System.Text;
using Shard.Backend.C.Ir;

namespace Shard.Backend.C.Types;

/// <summary>
/// Emits C11 forward typedefs, interface fat pointers, function structs, topologically ordered
/// value structs, vtables, and heap RC struct definitions.
/// </summary>
internal sealed class CTypeDefEmitter(CEmissionState state, CTypeEmitter types)
{
    private IrProgram Ir => state.Ir;

    public void EmitForwardTypedefs(StringBuilder sb)
    {
        sb.AppendLine("/* === Forward typedefs === */");
        sb.AppendLine("typedef struct sh_unit { uint8_t _unused; } sh_unit;");
        sb.AppendLine("#define SHARD_UNIT ((sh_unit){ 0u })");
        sb.AppendLine();

        EmitTypedefLines(sb, Ir.DataTypes.Select(d => d.MangledName));
        EmitTypedefLines(sb, Ir.Unions.Select(u => u.MangledName));
        EmitTypedefLines(sb, Ir.Errors.Select(e => e.MangledName));
        foreach (var iface in Ir.Interfaces)
        {
            sb.AppendLine($"typedef struct {types.VTableTypeName(iface)} {types.VTableTypeName(iface)};");
            sb.AppendLine($"typedef struct {iface.MangledName} {iface.MangledName};");
        }
        EmitTypedefLines(sb, Ir.Implementations.Select(im => im.MangledName));
        EmitTypedefLines(sb, Ir.RawArrays.Select(arr => arr.MangledName));
        EmitTypedefLines(sb, Ir.Options.Where(o => !o.IsBareNullableRef).Select(o => o.MangledName));
        EmitTypedefLines(sb, Ir.Results.Select(r => r.MangledName));
        EmitTypedefLines(sb, Ir.FunctionTypes.Select(f => f.MangledName));
        EmitTypedefLines(sb, Ir.Lambdas.Select(l => l.MangledName));
        sb.AppendLine();
    }

    private static void EmitTypedefLines(StringBuilder sb, IEnumerable<string> names)
    {
        foreach (var name in names)
            sb.AppendLine($"typedef struct {name} {name};");
    }

    public void EmitAllStructAndVTableDefs(StringBuilder sb)
    {
        sb.AppendLine("/* === Interface fat pointers === */");
        foreach (var iface in Ir.Interfaces)
            sb.AppendLine($"struct {iface.MangledName} {{ void* data; const {types.VTableTypeName(iface)}* vtable; }};");
        sb.AppendLine();

        sb.AppendLine("/* === Function type representations === */");
        foreach (var fn in Ir.FunctionTypes)
        {
            var sigParams = new List<string> { "void*" };
            sigParams.AddRange(fn.ParamTypes.Select(types.CType));
            string fnPtrField = $"{types.CReturnType(fn.ReturnType)} (*fn)({string.Join(", ", sigParams)});";
            string lead = fn.IsScoped ? "void* env;" : "ShardRcHeader header;";
            sb.AppendLine($"struct {fn.MangledName} {{ {lead} {fnPtrField} }};");
        }
        sb.AppendLine();

        sb.AppendLine("/* === Value types (topologically ordered) === */");
        EmitValueTypesTopologically(sb);
        sb.AppendLine();

        sb.AppendLine("/* === Interface vtables === */");
        foreach (var iface in Ir.Interfaces)
            EmitVTableStruct(sb, iface);
        sb.AppendLine();

        EmitHeapRcStructs(sb);
    }

    private void EmitHeapRcStructs(StringBuilder sb)
    {
        sb.AppendLine("/* === Heap RC structs === */");
        foreach (var d in Ir.DataTypes)
        {
            sb.AppendLine($"struct {d.MangledName} {{");
            sb.AppendLine("    ShardRcHeader header;");
            foreach (var f in d.Fields)
                sb.AppendLine($"    {types.CType(f.Type)} {f.MangledName};");
            sb.AppendLine("};");
        }

        foreach (var u in Ir.Unions.Where(u => u.IsHeap))
            EmitTaggedStructDef(sb, u.MangledName, u.IsHeap, u.Variants.Count > 256 ? "uint16_t" : "uint8_t", u.Variants, emitEmptyPad: false);

        foreach (var arr in Ir.RawArrays)
        {
            sb.AppendLine($"struct {arr.MangledName} {{");
            sb.AppendLine("    ShardRcHeader header;");
            sb.AppendLine("    int64_t length;");
            sb.AppendLine($"    {types.CType(arr.ElementType)} data[];");
            sb.AppendLine("};");
        }

        foreach (var im in Ir.Implementations)
            EmitImplStructDef(sb, im);

        foreach (var lam in Ir.Lambdas)
            EmitLambdaStructDef(sb, lam);
        sb.AppendLine();
    }

    private void EmitImplStructDef(StringBuilder sb, IrImplDecl im)
    {
        sb.AppendLine($"struct {im.MangledName} {{");
        sb.AppendLine("    ShardRcHeader header;");
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cap in im.UsesCaps)
        {
            if (emitted.Add(cap.MangledName))
                sb.AppendLine($"    {types.CType(cap.InterfaceType)} {cap.MangledName};");
        }
        foreach (var cv in im.CapturedVars)
        {
            if (emitted.Add(cv.FieldName))
                sb.AppendLine($"    {(cv.ByRef ? $"{types.CType(cv.Type)}*" : types.CType(cv.Type))} {cv.FieldName};");
        }
        foreach (var del in im.Delegates)
        {
            if (del.InterfaceType is null)
                continue;
            string delField = del.IsDelegateAll ? "sh_delegate" : $"sh_del_{IrMangler.MangleSegment(del.InterfaceType.CanonicalKey)}";
            if (emitted.Add(delField))
                sb.AppendLine($"    {types.CType(del.InterfaceType)} {delField};");
        }
        foreach (var f in im.Fields)
        {
            if (emitted.Add(f.MangledName))
                sb.AppendLine($"    {types.CType(f.Type)} {f.MangledName};");
        }
        sb.AppendLine("};");
    }

    private void EmitLambdaStructDef(StringBuilder sb, IrLambdaDecl lam)
    {
        sb.AppendLine($"struct {lam.MangledName} {{");
        bool anyField = false;
        if (!lam.IsScoped)
        {
            var sigParams = new List<string> { "void*" };
            sigParams.AddRange(lam.FunctionType.ParamTypes.Select(types.CType));
            sb.AppendLine("    ShardRcHeader header;");
            sb.AppendLine($"    {types.CReturnType(lam.FunctionType.ReturnType)} (*fn)({string.Join(", ", sigParams)});");
            anyField = true;
        }
        foreach (var cv in lam.CapturedVars)
        {
            sb.AppendLine($"    {(cv.ByRef ? $"{types.CType(cv.Type)}*" : types.CType(cv.Type))} {cv.FieldName};");
            anyField = true;
        }
        if (!anyField)
            sb.AppendLine("    uint8_t _unused;");
        sb.AppendLine("};");
    }

    private void EmitTaggedStructDef(
        StringBuilder sb,
        string mangledName,
        bool hasRcHeader,
        string tagType,
        IReadOnlyList<IrErrorVariant> variants,
        bool emitEmptyPad)
    {
        sb.AppendLine($"struct {mangledName} {{");
        if (hasRcHeader)
            sb.AppendLine("    ShardRcHeader header;");
        sb.AppendLine($"    {tagType} tag;");
        if (variants.Any(v => v.Fields.Count > 0))
        {
            sb.AppendLine("    union {");
            foreach (var v in variants.Where(v => v.Fields.Count > 0))
            {
                sb.AppendLine("        struct {");
                foreach (var f in v.Fields)
                    sb.AppendLine($"            {types.CType(f.Type)} {f.MangledName};");
                sb.AppendLine($"        }} {v.MangledName};");
            }
            sb.AppendLine("    } u;");
        }
        else if (emitEmptyPad)
        {
            sb.AppendLine("    uint8_t _unused;");
        }
        sb.AppendLine("};");
    }

    private void EmitValueTypesTopologically(StringBuilder sb)
    {
        var nodes = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var u in Ir.Unions.Where(u => !u.IsHeap)) nodes[u.MangledName] = u;
        foreach (var e in Ir.Errors) nodes[e.MangledName] = e;
        foreach (var opt in Ir.Options.Where(o => !o.IsBareNullableRef)) nodes[opt.MangledName] = opt;
        foreach (var res in Ir.Results) nodes[res.MangledName] = res;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in nodes.Keys)
            VisitValueType(key, nodes, visited, visiting, sb);
    }

    private void VisitValueType(
        string key,
        Dictionary<string, object> nodes,
        HashSet<string> visited,
        HashSet<string> visiting,
        StringBuilder sb)
    {
        if (visited.Contains(key) || !visiting.Add(key))
            return;

        switch (nodes[key])
        {
            case IrUnionDecl u:
                VisitVariantDeps(u.Variants, nodes, visited, visiting, sb);
                EmitTaggedStructDef(sb, u.MangledName, hasRcHeader: false, u.Variants.Count > 256 ? "uint16_t" : "uint8_t", u.Variants, emitEmptyPad: false);
                break;
            case IrErrorDecl e:
                VisitVariantDeps(e.Variants, nodes, visited, visiting, sb);
                EmitTaggedStructDef(sb, e.MangledName, hasRcHeader: false, "int32_t", e.Variants, emitEmptyPad: true);
                break;
            case IrOptionType opt:
                VisitDepType(opt.InnerType, nodes, visited, visiting, sb);
                sb.AppendLine($"struct {opt.MangledName} {{ bool has_value; {types.CType(opt.InnerType)} value; }};");
                break;
            case IrResultType res:
                VisitDepType(res.ValueType, nodes, visited, visiting, sb);
                VisitDepType(res.ErrorType, nodes, visited, visiting, sb);
                sb.AppendLine($"struct {res.MangledName} {{ bool is_ok; {types.CType(res.ValueType)} value; {types.CType(res.ErrorType)} error; }};");
                break;
        }
        visiting.Remove(key);
        visited.Add(key);
    }

    private void VisitVariantDeps(
        IReadOnlyList<IrErrorVariant> variants,
        Dictionary<string, object> nodes,
        HashSet<string> visited,
        HashSet<string> visiting,
        StringBuilder sb)
    {
        foreach (var v in variants)
        {
            foreach (var f in v.Fields)
                VisitDepType(f.Type, nodes, visited, visiting, sb);
        }
    }

    private void VisitDepType(
        IrType t,
        Dictionary<string, object> nodes,
        HashSet<string> visited,
        HashSet<string> visiting,
        StringBuilder sb)
    {
        string? depKey = t switch
        {
            IrUnionType { IsHeap: false } fu => fu.MangledName,
            IrErrorFamilyType e => e.MangledName,
            IrOptionType { IsBareNullableRef: false } o => o.MangledName,
            IrResultType r => r.MangledName,
            _ => null
        };
        if (depKey is not null && nodes.ContainsKey(depKey))
            VisitValueType(depKey, nodes, visited, visiting, sb);
    }

    private void EmitVTableStruct(StringBuilder sb, IrInterfaceDecl iface)
    {
        sb.AppendLine($"struct {types.VTableTypeName(iface)} {{");
        bool any = false;
        foreach (var b in iface.BaseInterfaces)
        {
            if (Ir.FindInterface(b.CanonicalKey) is { } bDecl)
            {
                sb.AppendLine($"    const {types.VTableTypeName(bDecl)}* base_{bDecl.MangledName};");
                any = true;
            }
        }
        foreach (var f in iface.Fields)
        {
            sb.AppendLine($"    {types.CType(f.Type)} (*{f.GetterSlotName})(void* self);");
            if (f.IsVar && f.SetterSlotName is not null)
                sb.AppendLine($"    void (*{f.SetterSlotName})(void* self, {types.CType(f.Type)} value);");
            any = true;
        }
        foreach (var m in iface.Methods)
        {
            var sig = BuildMethodSlotParamTypes(m.Parameters, m.CapParams, m.UsesCompiler);
            sb.AppendLine($"    {types.CReturnType(m.ReturnType)} (*{m.MangledSlotName})({string.Join(", ", sig)});");
            any = true;
        }
        // In modular Phase 1, modules see ONLY the fixed non-generic vtable prefix so adding
        // new generic slots in downstream modules never invalidates compiled .o/.a layouts.
        if (state.Modular?.IsModule != true)
        {
            foreach (var s in iface.GenericSlots)
            {
                var sig = BuildMethodSlotParamTypes(s.Parameters, s.CapParams, s.UsesCompiler);
                sb.AppendLine($"    {types.CReturnType(s.ReturnType)} (*{s.MangledSlotName})({string.Join(", ", sig)});");
                any = true;
            }
        }
        if (!any)
            sb.AppendLine("    uint8_t _unused;");
        sb.AppendLine("};");
    }

    public List<string> BuildMethodSlotParamTypes(
        IReadOnlyList<IrParam> parameters,
        IReadOnlyList<IrCapParam> caps,
        bool usesCompiler)
    {
        var list = new List<string> { "void*" };
        foreach (var p in parameters)
            list.Add(types.CType(p.Type));
        foreach (var c in caps)
            list.Add(types.CType(c.InterfaceType));
        if (usesCompiler)
        {
            list.Add("const char* const*");
            list.Add("const char* const*");
            list.Add("int64_t");
        }
        return list;
    }
}
