using System.Text;
using Shard.Backend.C.Ir;

namespace Shard.Backend.C.Types;

/// <summary>
/// Emits value conversions (option wrapping/unwrapping, impl-to-interface upcasts, base interface
/// vtable navigation, closure-to-scoped wrappers, result widening) and temp hoisting helpers.
/// </summary>
internal sealed class CTypeConversionEmitter(CEmissionState state, CTypeEmitter types)
{
    private IrProgram Ir => state.Ir;

    public CExprResult EmitConvert(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrType targetType,
        int indent,
        bool consumeOwnership = true)
    {
        if (targetType is IrVoidType)
            return DropToVoid(preamble, fnState, value, indent);

        if (value.Type is IrVoidType || string.IsNullOrEmpty(value.Code))
            return new CExprResult(types.ZeroExpr(targetType), targetType, false);

        if (value.Type.Equals(targetType))
            return consumeOwnership ? value : EnsureOwned(preamble, fnState, value, indent);

        if (value.Type is IrNullType)
            return new CExprResult(types.NullExpr(targetType), targetType, false);

        if (targetType is IrOptionType targetOpt)
            return EmitConvertToOption(preamble, fnState, value, targetOpt, indent, consumeOwnership);

        if (value.Type is IrOptionType srcOptUnwrap && srcOptUnwrap.InnerType.Equals(targetType))
            return UnwrapOptionToTarget(preamble, fnState, value, srcOptUnwrap, targetType, indent);

        if (value.Type is IrImplType srcImpl && targetType is IrInterfaceType dstIface)
            return ConvertImplToInterface(preamble, fnState, value, srcImpl, dstIface, indent);

        if (value.Type is IrInterfaceType srcIface && targetType is IrInterfaceType dstBaseIface)
            return UpcastInterface(preamble, fnState, value, srcIface, dstBaseIface, indent);

        if (value.Type is IrFunctionType { IsScoped: false } srcClo && targetType is IrFunctionType { IsScoped: true } dstFnPtr)
            return WrapClosureAsScoped(preamble, fnState, value, srcClo, dstFnPtr, indent);

        if (value.Type is IrResultType srcRes && targetType is IrResultType dstRes)
            return ConvertResult(preamble, fnState, value, srcRes, dstRes, indent);

        if (value.Type is IrPrimitiveType sp && targetType is IrPrimitiveType dp && sp.Kind != dp.Kind)
            return new CExprResult($"(({types.CType(targetType)})({value.Code}))", targetType, false);

        return new CExprResult(value.Code, targetType, value.IsOwned);
    }

    private CExprResult DropToVoid(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent)
    {
        if (value.IsOwned && value.Type.ContainsRef && !string.IsNullOrEmpty(value.Code))
        {
            string tmp = fnState.NextTemp("drop");
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(value.Type)} {tmp} = {value.Code};");
            types.EmitReleaseStmt(preamble, tmp, value.Type, indent);
        }
        return new CExprResult("", IrType.Void, false);
    }

    private CExprResult EmitConvertToOption(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrOptionType targetOpt,
        int indent,
        bool consumeOwnership)
    {
        if (value.Type is IrOptionType srcOpt)
        {
            if (srcOpt.InnerType.Equals(targetOpt.InnerType))
            {
                if (srcOpt.IsBareNullableRef == targetOpt.IsBareNullableRef)
                    return value;
                return EmitOptionMapConvert(preamble, fnState, value, srcOpt, targetOpt, convertInner: false, indent);
            }
            if (value.Type.Equals(targetOpt.InnerType))
                return new CExprResult(types.FormatWrapOption(value.Code, targetOpt), targetOpt, value.IsOwned);
            return EmitOptionMapConvert(preamble, fnState, value, srcOpt, targetOpt, convertInner: true, indent);
        }

        var inner = value.Type.Equals(targetOpt.InnerType)
            ? value
            : EmitConvert(preamble, fnState, value, targetOpt.InnerType, indent, consumeOwnership);
        return new CExprResult(types.FormatWrapOption(inner.Code, targetOpt), targetOpt, inner.IsOwned);
    }

    private CExprResult EmitOptionMapConvert(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrOptionType srcOpt,
        IrOptionType targetOpt,
        bool convertInner,
        int indent)
    {
        string srcTmp = HoistToTemp(preamble, fnState, value, indent);
        string optTmp = fnState.NextTemp("opt");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(targetOpt)} {optTmp} = {types.NullExpr(targetOpt)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({types.IsNotNullExpr(srcTmp, srcOpt)}) {{");
        string innerExpr = types.FormatUnwrapOption(srcTmp, srcOpt);
        if (convertInner)
            innerExpr = EmitConvert(preamble, fnState, new CExprResult(innerExpr, srcOpt.InnerType, value.IsOwned), targetOpt.InnerType, indent + 1).Code;
        CEmissionState.AppendLine(preamble, indent + 1, $"{optTmp} = {types.FormatWrapOption(innerExpr, targetOpt)};");
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(optTmp, targetOpt, value.IsOwned);
    }

    private CExprResult UnwrapOptionToTarget(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrOptionType srcOpt,
        IrType targetType,
        int indent)
    {
        if (srcOpt.IsBareNullableRef)
            return new CExprResult(value.Code, targetType, value.IsOwned);
        string tmp = HoistToTemp(preamble, fnState, value, indent);
        return new CExprResult($"({tmp}.has_value ? {tmp}.value : {types.ZeroExpr(targetType)})", targetType, value.IsOwned);
    }

    private CExprResult ConvertImplToInterface(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrImplType srcImpl,
        IrInterfaceType dstIface,
        int indent)
    {
        string vtExpr = GetImplVTableCastExpr(srcImpl, dstIface);
        string tmp = HoistToTemp(preamble, fnState, value, indent);
        return new CExprResult($"(({dstIface.MangledName}){{ (void*){tmp}, ({tmp} != NULL ? {vtExpr} : NULL) }})", dstIface, value.IsOwned);
    }

    private CExprResult UpcastInterface(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrInterfaceType srcIface,
        IrInterfaceType dstBaseIface,
        int indent)
    {
        if (srcIface.CanonicalKey == dstBaseIface.CanonicalKey)
            return value;
        string tmp = HoistToTemp(preamble, fnState, value, indent);
        string basePtr = GetInterfaceUpcastVTableExpr(srcIface, dstBaseIface, $"{tmp}.vtable");
        return new CExprResult($"(({dstBaseIface.MangledName}){{ {tmp}.data, ({tmp}.vtable != NULL ? {basePtr} : NULL) }})", dstBaseIface, value.IsOwned);
    }

    private CExprResult WrapClosureAsScoped(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrFunctionType srcClo,
        IrFunctionType dstFnPtr,
        int indent)
    {
        string tmp = HoistToTemp(preamble, fnState, value, indent);
        string wrapper = GetClosureToScopedWrapper(srcClo, dstFnPtr);
        if (value.IsOwned)
            fnState.PushCleanup(tmp, srcClo, isTemp: true);
        return new CExprResult($"(({dstFnPtr.MangledName}){{ (void*){tmp}, ({tmp} != NULL ? {wrapper} : NULL) }})", dstFnPtr, false);
    }

    private CExprResult ConvertResult(
        StringBuilder preamble,
        CFunctionState fnState,
        CExprResult value,
        IrResultType srcRes,
        IrResultType dstRes,
        int indent)
    {
        if (srcRes.MangledName == dstRes.MangledName)
            return value;
        string srcTmp = HoistToTemp(preamble, fnState, value, indent);
        string dstTmp = fnState.NextTemp("res");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(dstRes)} {dstTmp} = {types.ZeroExpr(dstRes)};");
        CEmissionState.AppendLine(preamble, indent, $"if ({srcTmp}.is_ok) {{");
        var convVal = EmitConvert(preamble, fnState, new CExprResult($"{srcTmp}.value", srcRes.ValueType, value.IsOwned), dstRes.ValueType, indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.is_ok = true;");
        CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.value = {convVal.Code};");
        CEmissionState.AppendLine(preamble, indent, "} else {");
        var convErr = EmitConvert(preamble, fnState, new CExprResult($"{srcTmp}.error", srcRes.ErrorType, value.IsOwned), dstRes.ErrorType, indent + 1);
        CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.is_ok = false;");
        CEmissionState.AppendLine(preamble, indent + 1, $"{dstTmp}.error = {convErr.Code};");
        CEmissionState.AppendLine(preamble, indent, "}");
        return new CExprResult(dstTmp, dstRes, value.IsOwned);
    }

    public CExprResult EnsureOwned(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent)
    {
        if (value.IsOwned || !value.Type.ContainsRef)
            return value;
        string tmp = HoistToTemp(preamble, fnState, value, indent);
        types.EmitRetainStmt(preamble, tmp, value.Type, indent);
        return new CExprResult(tmp, value.Type, true);
    }

    public string HoistToTemp(StringBuilder preamble, CFunctionState fnState, CExprResult value, int indent)
    {
        if (value.Type is IrVoidType)
            return "";
        string tmp = fnState.NextTemp("v");
        CEmissionState.AppendLine(preamble, indent, $"{types.CType(value.Type)} {tmp} = {value.Code};");
        CEmissionState.AppendLine(preamble, indent, $"(void){tmp};");
        return tmp;
    }

    public string GetImplVTableCastExpr(IrImplType srcImpl, IrInterfaceType dstIface)
    {
        var implDecl = Ir.FindImplByMangled(srcImpl.MangledName);
        var ifaceDecl = Ir.FindInterface(dstIface.CanonicalKey);
        if (implDecl is not null && ifaceDecl is not null)
        {
            if (implDecl.InterfaceType.CanonicalKey == dstIface.CanonicalKey)
                return $"&{types.GetImplVTableName(implDecl, ifaceDecl)}";
            if (FindBaseInterfacePath(implDecl.InterfaceType.CanonicalKey, dstIface.CanonicalKey) is { } basePath)
            {
                var ownIfaceDecl = Ir.FindInterface(implDecl.InterfaceType.CanonicalKey)!;
                return WalkBasePath($"(&{types.GetImplVTableName(implDecl, ownIfaceDecl)})", basePath);
            }
        }
        return $"(&sh_vti_{srcImpl.MangledName}_{dstIface.MangledName})";
    }

    public string GetInterfaceUpcastVTableExpr(IrInterfaceType srcIface, IrInterfaceType dstBaseIface, string vtablePtrExpr)
    {
        if (srcIface.CanonicalKey == dstBaseIface.CanonicalKey)
            return vtablePtrExpr;
        if (FindBaseInterfacePath(srcIface.CanonicalKey, dstBaseIface.CanonicalKey) is { Count: >= 2 } path)
            return WalkBasePath(vtablePtrExpr, path);
        return $"({vtablePtrExpr})->base_{dstBaseIface.MangledName}";
    }

    private static string WalkBasePath(string rootExpr, List<IrInterfaceDecl> path)
    {
        string expr = rootExpr;
        for (int i = 1; i < path.Count; i++)
            expr = $"({expr})->base_{path[i].MangledName}";
        return expr;
    }

    public List<IrInterfaceDecl>? FindBaseInterfacePath(string startKey, string targetKey)
    {
        if (startKey == targetKey)
            return Ir.FindInterface(startKey) is { } s ? [s] : null;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<List<IrInterfaceDecl>>();
        if (Ir.FindInterface(startKey) is not { } root)
            return null;
        queue.Enqueue([root]);
        visited.Add(root.CanonicalKey);

        while (queue.Count > 0)
        {
            var path = queue.Dequeue();
            foreach (var b in path[^1].BaseInterfaces)
            {
                if (!visited.Add(b.CanonicalKey) || Ir.FindInterface(b.CanonicalKey) is not { } bDecl)
                    continue;
                var nextPath = new List<IrInterfaceDecl>(path) { bDecl };
                if (b.CanonicalKey == targetKey)
                    return nextPath;
                queue.Enqueue(nextPath);
            }
        }
        return null;
    }

    private string GetClosureToScopedWrapper(IrFunctionType srcClo, IrFunctionType dstFnPtr)
    {
        string fnName = $"sh_wrap_{srcClo.MangledName}_to_{dstFnPtr.MangledName}";
        if (!state.EmittedLocalFnDecls.Add(fnName))
            return fnName;

        var sb = state.HoistedHelpers;
        var paramDecls = new List<string> { "void* sh_env" };
        var callArgs = new List<string> { "sh_env" };
        for (int i = 0; i < dstFnPtr.ParamTypes.Count; i++)
        {
            paramDecls.Add($"{types.CType(dstFnPtr.ParamTypes[i])} sh_p{i}");
            callArgs.Add($"sh_p{i}");
        }
        sb.AppendLine($"static {types.CReturnType(dstFnPtr.ReturnType)} {fnName}({string.Join(", ", paramDecls)}) {{");
        sb.AppendLine($"    {types.CType(srcClo)} sh_c = ({types.CType(srcClo)})sh_env;");
        string retPrefix = dstFnPtr.ReturnType is IrVoidType ? "" : "return ";
        sb.AppendLine($"    {retPrefix}sh_c->fn({string.Join(", ", callArgs)});");
        sb.AppendLine("}");
        sb.AppendLine();
        state.HoistedForwardDecls.AppendLine($"static {types.CReturnType(dstFnPtr.ReturnType)} {fnName}({string.Join(", ", paramDecls)});");
        return fnName;
    }
}
