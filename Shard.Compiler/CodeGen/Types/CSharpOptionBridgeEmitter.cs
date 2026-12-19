using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Types;

internal static class CSharpOptionBridgeEmitter
{
    public static bool NeedsOptionBridge(FunctionDecl reqMethod, FunctionDecl implMethod, ISymbolTable symbols)
    {
        if (CSharpOptionHelper.IsTypeParamNullableRef(reqMethod.ReturnType, symbols)
            && !CSharpOptionHelper.IsTypeParamNullableRef(implMethod.ReturnType, symbols))
        {
            return true;
        }

        int pCount = Math.Min(reqMethod.Parameters.Count, implMethod.Parameters.Count);
        for (int i = 0; i < pCount; i++)
        {
            if (CSharpOptionHelper.IsTypeParamNullableRef(reqMethod.Parameters[i].Type, symbols)
                && !CSharpOptionHelper.IsTypeParamNullableRef(implMethod.Parameters[i].Type, symbols))
            {
                return true;
            }
        }

        return false;
    }

    public static void EmitOptionBridgedMethod(
        StringBuilder sb,
        ITypeMapper typeMapper,
        IStatementEmitter stmtEmitter,
        IImplementationEmitter implEmitter,
        FunctionDecl implMethod,
        FunctionDecl reqMethod,
        string csPublicName,
        IReadOnlyDictionary<string, ShardType>? ifaceMap,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        string rawPublic = csPublicName.StartsWith('@') ? csPublicName[1..] : csPublicName;
        string innerName = $"__impl_{rawPublic}";
        stmtEmitter.EmitFunction(sb, implMethod, classScope, symbols, implEmitter, context, indent: 1, isStatic: false, isPublic: false, overrideName: innerName);

        var (sigParams, callArgs) = BuildBridgeSignatureAndArgs(typeMapper, implMethod, reqMethod, ifaceMap, symbols);

        string retCs = typeMapper.MapType(implMethod.ReturnType, symbols);
        bool bridgeRet = CSharpOptionHelper.IsTypeParamNullableRef(reqMethod.ReturnType, symbols)
            && !CSharpOptionHelper.IsTypeParamNullableRef(implMethod.ReturnType, symbols);
        ShardType? boundRet = null;
        if (bridgeRet && ifaceMap is not null && ifaceMap.TryGetValue(reqMethod.ReturnType!.Name, out boundRet))
            retCs = $"ShardOption<{typeMapper.MapShardType(boundRet, symbols)}>";

        string callExpr = $"{innerName}({string.Join(", ", callArgs)})";
        if (bridgeRet && boundRet is not null)
            callExpr = CSharpOptionHelper.WrapToOption(callExpr, boundRet);

        bool isVoid = implMethod.ReturnType is null
            || (implMethod.ReturnType.Name == "void" && !implMethod.ReturnType.IsNullable && implMethod.ReturnType.ErrorType is null);
        string finalRet = isVoid ? "void" : retCs;
        sb.AppendLine($"    public {finalRet} {csPublicName}({string.Join(", ", sigParams)}) => {callExpr};");
        sb.AppendLine();
    }

    private static (List<string> SigParams, List<string> CallArgs) BuildBridgeSignatureAndArgs(
        ITypeMapper typeMapper,
        FunctionDecl implMethod,
        FunctionDecl reqMethod,
        IReadOnlyDictionary<string, ShardType>? ifaceMap,
        ISymbolTable symbols)
    {
        var sigParams = new List<string>(implMethod.Parameters.Count + implMethod.WithCapabilities.Count);
        var callArgs = new List<string>(implMethod.Parameters.Count + implMethod.WithCapabilities.Count);

        for (int i = 0; i < implMethod.Parameters.Count; i++)
        {
            var p = implMethod.Parameters[i];
            string pName = typeMapper.EscapeIdentifier(CSharpTypeMapper.GetParameterName(p, i));
            bool bridgeParam = i < reqMethod.Parameters.Count
                && CSharpOptionHelper.IsTypeParamNullableRef(reqMethod.Parameters[i].Type, symbols)
                && !CSharpOptionHelper.IsTypeParamNullableRef(p.Type, symbols);

            if (bridgeParam && ifaceMap is not null && ifaceMap.TryGetValue(reqMethod.Parameters[i].Type.Name, out var boundP))
            {
                sigParams.Add($"ShardOption<{typeMapper.MapShardType(boundP, symbols)}> {pName}");
                callArgs.Add(CSharpOptionHelper.UnwrapFromOption(pName, boundP));
            }
            else
            {
                sigParams.Add($"{typeMapper.MapType(p.Type, symbols)} {pName}");
                callArgs.Add(pName);
            }
        }

        foreach (var cap in implMethod.WithCapabilities)
        {
            string capName = typeMapper.EscapeIdentifier(CSharpTypeMapper.GetCapabilityParamName(cap, symbols));
            sigParams.Add($"{typeMapper.MapType(cap.Type, symbols)} {capName}");
            callArgs.Add(capName);
        }

        return (sigParams, callArgs);
    }
}
