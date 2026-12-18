using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpImplementationEmitter(
    ITypeMapper typeMapper,
    IExpressionEmitter exprEmitter,
    IStatementEmitter stmtEmitter,
    ICaptureAnalyzer captureAnalyzer) : IImplementationEmitter
{
    public void EmitNamed(StringBuilder output, ImplementationDecl impl, ISymbolTable symbols, EmissionContext context)
    {
        string canonicalKey = symbols.GetCanonicalKey(impl);
        string className = SymbolTable.TryParseImplKey(canonicalKey, out var k)
            ? typeMapper.GetImplClassName(k.ImplName, k.IfaceName)
            : typeMapper.GetImplClassName(impl.Name, symbols.ResolveTypeRefName(impl.InterfaceType));
        EmitImplementationClass(
            output,
            className,
            impl.InterfaceType,
            impl.TypeParams,
            impl.ConstructorParams,
            impl.UsesDependencies,
            captured: [],
            impl.Members,
            symbols,
            context);
    }

    public string EmitAnonymous(
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        EmitterScope outerScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        string className = context.NextAnonymousClassName();
        var captured = captureAnalyzer.CollectCapturedVars(members, outerScope, symbols);
        var ifaceTypeRef = ParseAnonymousInterfaceRef(interfaceName, symbols);
        var enclosingTypeParams = outerScope.TypeParams.Count > 0 ? outerScope.TypeParams : null;

        EmitImplementationClass(
            context.AnonymousClasses,
            className,
            ifaceTypeRef,
            typeParams: enclosingTypeParams,
            ctorParams: [],
            usesDeps: [],
            captured: captured,
            members: members,
            symbols,
            context);

        string typeArgsSuffix = enclosingTypeParams is { Count: > 0 }
            ? $"<{string.Join(", ", enclosingTypeParams.Select(t => typeMapper.EscapeIdentifier(t.Name)))}>"
            : "";
        string args = string.Join(", ", captured.Select(c => c.CsArgExpr));
        return $"new {className}{typeArgsSuffix}({args})";
    }

    private static TypeRef ParseAnonymousInterfaceRef(string interfaceKey, ISymbolTable symbols)
    {
        var (name, args) = SymbolTable.ParseGenericKey(interfaceKey);
        if (args.Count == 0)
            return new TypeRef(name, []);

        var argRefs = args.Select(a => (TypeArg)new TypeRefArg(ParseSimpleTypeRef(a))).ToList();
        return new TypeRef(name, argRefs);
    }

    private static TypeRef ParseSimpleTypeRef(string text)
    {
        text = text.Trim();
        bool isNullable = text.EndsWith('?');
        string core = isNullable ? text[..^1] : text;
        var (name, args) = SymbolTable.ParseGenericKey(core);
        var argRefs = args.Select(a => (TypeArg)new TypeRefArg(ParseSimpleTypeRef(a))).ToList();
        return new TypeRef(name, argRefs, IsNullable: isNullable);
    }

    private void EmitImplementationClass(
        StringBuilder targetSb,
        string className,
        TypeRef interfaceType,
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyList<Parameter> ctorParams,
        IReadOnlyList<CapabilityRequirement> usesDeps,
        IReadOnlyList<CapturedVar> captured,
        IReadOnlyList<MemberDecl> members,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var sb = new StringBuilder();
        var classScope = new EmitterScope { IsMemberScope = true, TypeParams = typeParams ?? [] };
        foreach (var key in symbols.UsedAmbientKeys)
            classScope.SetCapability(symbols, key, $"{AmbientCapabilities.DefaultSingletonClassName(key)}.Instance");
        if (context.Mode == Pipeline.CompileMode.Test && symbols.FindBuiltinInterfaceKey("TestRunner") is { } testRunnerKey)
            classScope.SetCapability(symbols, testRunnerKey, "__ShardTests.Runner");
        string interfaceName = symbols.ResolveTypeRefName(interfaceType);
        string typeParamList = CSharpTypeMapper.FormatTypeParams(typeParams);
        string constraints = typeMapper is CSharpTypeMapper tm ? tm.FormatTypeConstraints(typeParams, symbols) : "";

        sb.AppendLine($"internal sealed class {className}{typeParamList} : {typeMapper.MapType(interfaceType, symbols)}{constraints}");
        sb.AppendLine("{");

        var allCtorParams = EmitConstructorFields(sb, ctorParams, usesDeps, captured, classScope, symbols);
        var interfaceFields = symbols.GetAllInterfaceFields(interfaceName).ToList();
        EmitInterfaceProperties(sb, interfaceFields, members, classScope, symbols);

        var ctorInitLines = EmitOwnMembers(sb, className, interfaceName, interfaceFields, members, classScope, symbols, context);
        var delegateAll = EmitDelegateAllField(sb, interfaceName, members, ctorInitLines, classScope, symbols, context);

        EmitConstructor(sb, className, allCtorParams, ctorInitLines);
        RegisterMemberMethods(members, classScope);

        var explicitMethods = EmitExplicitMethods(sb, interfaceType, typeParams, members, classScope, symbols, context);
        EmitDelegatedMethods(sb, interfaceName, members, delegateAll, explicitMethods, classScope, symbols);

        sb.AppendLine("}");
        sb.AppendLine();
        targetSb.Append(sb);
    }

    private DelegateAllDecl? EmitDelegateAllField(
        StringBuilder sb,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        List<string> ctorInitLines,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var delegateAll = members.OfType<DelegateAllDecl>().FirstOrDefault();
        if (delegateAll is not null)
        {
            sb.AppendLine($"    private readonly {typeMapper.MapTypeName(interfaceName, symbols)} __delegate;");
            ctorInitLines.Add(EmitCtorInitAssignment("this.__delegate", delegateAll.Target, classScope, symbols, context));
        }
        return delegateAll;
    }

    private string EmitCtorInitAssignment(
        string targetCs,
        Expr valueExpr,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        if (stmtEmitter is CSharpStatementEmitter concreteStmt)
        {
            var preamble = new StringBuilder();
            var lowered = concreteStmt.LowerExpression(valueExpr, preamble, classScope, symbols, context, indent: 2);
            return preamble.Length > 0
                ? $"{preamble}        {targetCs} = {lowered.CsExpr};"
                : $"{targetCs} = {lowered.CsExpr};";
        }
        return $"{targetCs} = {exprEmitter.Emit(valueExpr, classScope, symbols)};";
    }

    private static void RegisterMemberMethods(IReadOnlyList<MemberDecl> members, EmitterScope classScope)
    {
        foreach (var member in members.OfType<MemberMethodDecl>())
            classScope.Methods[member.Method.Name] = member.Method;
    }

    private List<(string CsType, string CsParamName)> EmitConstructorFields(
        StringBuilder sb,
        IReadOnlyList<Parameter> ctorParams,
        IReadOnlyList<CapabilityRequirement> usesDeps,
        IReadOnlyList<CapturedVar> captured,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        var allCtorParams = new List<(string CsType, string CsParamName)>();
        AddCtorParameters(sb, ctorParams, allCtorParams, classScope, symbols);
        AddUsesDependencies(sb, usesDeps, allCtorParams, classScope, symbols);
        AddCapturedFields(sb, captured, allCtorParams, classScope, symbols);
        return allCtorParams;
    }

    private void AddCtorParameters(
        StringBuilder sb,
        IReadOnlyList<Parameter> ctorParams,
        List<(string CsType, string CsParamName)> allCtorParams,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        for (int i = 0; i < ctorParams.Count; i++)
        {
            var p = ctorParams[i];
            string pName = CSharpTypeMapper.GetParameterName(p, allCtorParams.Count);
            string csType = typeMapper.MapType(p.Type, symbols);
            string csName = typeMapper.EscapeIdentifier(pName);
            allCtorParams.Add((csType, csName));
            sb.AppendLine($"    private readonly {csType} {csName};");
            string resolvedPType = symbols.ResolveTypeRefName(p.Type);
            classScope.Locals[pName] = new LocalBinding(resolvedPType, csName);
        }
    }

    private void AddUsesDependencies(
        StringBuilder sb,
        IReadOnlyList<CapabilityRequirement> usesDeps,
        List<(string CsType, string CsParamName)> allCtorParams,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        foreach (var dep in usesDeps)
        {
            string capKey = ShardType.CapabilityKey(dep.Type, symbols);
            string sanitized = CSharpTypeMapper.SanitizeCapabilityKey(capKey);
            string depName = dep.Alias ?? $"__uses_{sanitized}";
            string csType = typeMapper.MapType(dep.Type, symbols);
            string csName = typeMapper.EscapeIdentifier(depName);
            allCtorParams.Add((csType, csName));
            sb.AppendLine($"    private readonly {csType} {csName};");
            classScope.SetCapability(symbols, capKey, csName);
            if (dep.Alias is not null)
                classScope.Locals[dep.Alias] = new LocalBinding(symbols.ResolveTypeRefName(dep.Type), csName, ShardType.FromTypeRef(dep.Type, symbols));
        }
    }

    private void AddCapturedFields(
        StringBuilder sb,
        IReadOnlyList<CapturedVar> captured,
        List<(string CsType, string CsParamName)> allCtorParams,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        foreach (var cap in captured)
        {
            string csType = cap.FullType is not null
                ? typeMapper.MapShardType(cap.FullType, symbols)
                : CSharpAmbientDefaultsEmitter.MapKeyTypeToCSharp(cap.TypeName, symbols, typeMapper);
            allCtorParams.Add((csType, cap.FieldName));
            sb.AppendLine($"    private readonly {csType} {cap.FieldName};");
            if (symbols.Interfaces.ContainsKey(SymbolTable.StripGenericArgs(cap.ShardName)))
                classScope.SetCapability(symbols, cap.ShardName, cap.FieldName);
            else
                classScope.Locals[cap.ShardName] = new LocalBinding(cap.TypeName, cap.FieldName, cap.FullType);
        }
    }

    private void EmitInterfaceProperties(
        StringBuilder sb,
        List<FieldDecl> interfaceFields,
        IReadOnlyList<MemberDecl> members,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        var explicitMemberFieldNames = members.OfType<MemberFieldDecl>().Select(m => m.Field.Name).ToHashSet();

        foreach (var ifaceField in interfaceFields)
        {
            string csName = typeMapper.EscapeIdentifier(ifaceField.Name);
            string resolvedType = symbols.ResolveTypeRefName(ifaceField.Type);
            classScope.Locals[ifaceField.Name] = new LocalBinding(resolvedType, csName, ShardType.FromTypeRef(ifaceField.Type, symbols));
            if (!explicitMemberFieldNames.Contains(ifaceField.Name))
            {
                string csType = typeMapper.MapType(ifaceField.Type, symbols);
                string setter = ifaceField.IsVar ? "set;" : "private set;";
                sb.AppendLine($"    public {csType} {csName} {{ get; {setter} }} = {typeMapper.DefaultValueFor(resolvedType)};");
            }
        }
    }

    private List<string> EmitOwnMembers(
        StringBuilder sb,
        string className,
        string interfaceName,
        List<FieldDecl> interfaceFields,
        IReadOnlyList<MemberDecl> members,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var methodNames = members.OfType<MemberMethodDecl>()
            .Select(m => m.Method.Name)
            .Concat(symbols.GetAllInterfaceMethods(interfaceName).Select(m => m.Name))
            .ToHashSet();
        var ctorInitLines = new List<string>();
        foreach (var member in members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    EmitMemberField(sb, mf.Field, interfaceFields, methodNames, ctorInitLines, classScope, symbols, context);
                    break;
                case MemberVarDecl mv:
                    EmitMemberVar(sb, className, mv.VarDecl, methodNames, ctorInitLines, classScope, symbols, context);
                    break;
                case MemberAssignDecl ma:
                    ctorInitLines.Add(EmitCtorInitAssignment($"this.{typeMapper.EscapeIdentifier(ma.Name)}", ma.Value, classScope, symbols, context));
                    break;
            }
        }
        return ctorInitLines;
    }

    private void EmitMemberField(
        StringBuilder sb,
        FieldDecl field,
        List<FieldDecl> interfaceFields,
        HashSet<string> methodNames,
        List<string> ctorInitLines,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var ifaceProp = interfaceFields.FirstOrDefault(x => x.Name == field.Name);
        string csName = ifaceProp is null && methodNames.Contains(field.Name)
            ? $"__field_{field.Name}"
            : typeMapper.EscapeIdentifier(field.Name);
        string resolvedFieldType = symbols.ResolveTypeRefName(field.Type);
        classScope.Locals[field.Name] = new LocalBinding(resolvedFieldType, csName, ShardType.FromTypeRef(field.Type, symbols));
        string csType = typeMapper.MapType(field.Type, symbols);

        string setter = (ifaceProp?.IsVar ?? field.IsVar) ? "set;" : "private set;";
        sb.AppendLine(ifaceProp is not null
            ? $"    public {csType} {csName} {{ get; {setter} }} = {typeMapper.DefaultValueFor(resolvedFieldType)};"
            : $"    private {csType} {csName} = {typeMapper.DefaultValueFor(resolvedFieldType)};");

        if (field.Initializer is not null)
            ctorInitLines.Add(EmitCtorInitAssignment($"this.{csName}", field.Initializer, classScope, symbols, context));
    }

    private void EmitMemberVar(
        StringBuilder sb,
        string className,
        VarDeclStmt vd,
        HashSet<string> methodNames,
        List<string> ctorInitLines,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        string? typeName = vd.ExplicitType is not null
            ? symbols.ResolveTypeRefName(vd.ExplicitType)
            : (vd.Initializer is not null ? exprEmitter.InferType(vd.Initializer, classScope, symbols) : null);
        if (typeName is null)
            throw new InvalidOperationException($"Cannot infer type for member '{vd.Name}' in '{className}'");

        string csName = methodNames.Contains(vd.Name)
            ? $"__field_{vd.Name}"
            : typeMapper.EscapeIdentifier(vd.Name);
        var fullType = vd.ExplicitType is not null
            ? ShardType.FromTypeRef(vd.ExplicitType, symbols)
            : (vd.Initializer is not null ? symbols.GetExprType(vd.Initializer) : null);
        classScope.Locals[vd.Name] = new LocalBinding(typeName, csName, fullType);
        string csType = vd.ExplicitType is not null
            ? typeMapper.MapType(vd.ExplicitType, symbols)
            : typeMapper.MapTypeName(typeName, symbols);
        string ro = vd.IsVar ? "" : "readonly ";
        sb.AppendLine($"    private {ro}{csType} {csName} = {typeMapper.DefaultValueFor(typeName)};");

        if (vd.Initializer is not null)
            ctorInitLines.Add(EmitCtorInitAssignment($"this.{csName}", vd.Initializer, classScope, symbols, context));
    }

    private static void EmitConstructor(
        StringBuilder sb,
        string className,
        List<(string CsType, string CsParamName)> allCtorParams,
        List<string> ctorInitLines)
    {
        if (allCtorParams.Count == 0 && ctorInitLines.Count == 0)
            return;

        string sigParams = string.Join(", ", allCtorParams.Select(p => $"{p.CsType} {p.CsParamName}"));
        sb.AppendLine($"    public {className}({sigParams})");
        sb.AppendLine("    {");
        foreach (var (_, pName) in allCtorParams)
            sb.AppendLine($"        this.{pName} = {pName};");
        foreach (var line in ctorInitLines)
        {
            if (line.Contains('\n'))
                sb.AppendLine(line);
            else
                sb.AppendLine($"        {line}");
        }
        sb.AppendLine("    }");
    }

    private HashSet<FunctionDecl> EmitExplicitMethods(
        StringBuilder sb,
        TypeRef interfaceType,
        IReadOnlyList<TypeParameter>? implTypeParams,
        IReadOnlyList<MemberDecl> members,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var ifaceTarget = ShardType.FromTypeRef(interfaceType, symbols);
        string resolvedIfaceName = symbols.ResolveTypeRefName(interfaceType);
        var allIfaceMethods = symbols.GetAllInterfaceMethods(resolvedIfaceName).ToList();
        var explicitContracts = new HashSet<FunctionDecl>(ReferenceEqualityComparer.Instance);

        foreach (var mm in members.OfType<MemberMethodDecl>())
        {
            var reqMethod = allIfaceMethods.FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForTarget(mm.Method, m, ifaceTarget, symbols));
            if (reqMethod is not null)
                explicitContracts.Add(reqMethod);

            string csMethodName = typeMapper is CSharpTypeMapper tm
                ? tm.GetEmittedMethodName(reqMethod ?? mm.Method, symbols)
                : typeMapper.EscapeIdentifier(mm.Method.Name);

            if (reqMethod is not null && NeedsOptionBridge(reqMethod, mm.Method, symbols))
            {
                var methodIfaceMap = (implTypeParams is null or { Count: 0 })
                    ? GenericTypeSubstitution.BuildMemberTypeMap(ifaceTarget, symbols, reqMethod.Name, reqMethod)
                    : null;
                EmitOptionBridgedMethod(sb, mm.Method, reqMethod, csMethodName, methodIfaceMap, classScope, symbols, context);
            }
            else
            {
                stmtEmitter.EmitFunction(sb, mm.Method, classScope, symbols, this, context, indent: 1, isStatic: false, isPublic: true, overrideName: csMethodName);
            }
        }
        return explicitContracts;
    }

    private static bool NeedsOptionBridge(FunctionDecl reqMethod, FunctionDecl implMethod, ISymbolTable symbols)
    {
        if (CSharpExpressionEmitter.IsTypeParamNullableRef(reqMethod.ReturnType, symbols)
            && !CSharpExpressionEmitter.IsTypeParamNullableRef(implMethod.ReturnType, symbols))
            return true;

        int pCount = Math.Min(reqMethod.Parameters.Count, implMethod.Parameters.Count);
        for (int i = 0; i < pCount; i++)
        {
            if (CSharpExpressionEmitter.IsTypeParamNullableRef(reqMethod.Parameters[i].Type, symbols)
                && !CSharpExpressionEmitter.IsTypeParamNullableRef(implMethod.Parameters[i].Type, symbols))
                return true;
        }
        return false;
    }

    private void EmitOptionBridgedMethod(
        StringBuilder sb,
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
        stmtEmitter.EmitFunction(sb, implMethod, classScope, symbols, this, context, indent: 1, isStatic: false, isPublic: false, overrideName: innerName);

        var sigParams = new List<string>(implMethod.Parameters.Count + implMethod.WithCapabilities.Count);
        var callArgs = new List<string>(implMethod.Parameters.Count + implMethod.WithCapabilities.Count);

        for (int i = 0; i < implMethod.Parameters.Count; i++)
        {
            var p = implMethod.Parameters[i];
            string pName = typeMapper.EscapeIdentifier(CSharpTypeMapper.GetParameterName(p, i));
            bool bridgeParam = i < reqMethod.Parameters.Count
                && CSharpExpressionEmitter.IsTypeParamNullableRef(reqMethod.Parameters[i].Type, symbols)
                && !CSharpExpressionEmitter.IsTypeParamNullableRef(p.Type, symbols);

            if (bridgeParam && ifaceMap is not null && ifaceMap.TryGetValue(reqMethod.Parameters[i].Type.Name, out var boundP))
            {
                string boundCs = typeMapper.MapShardType(boundP, symbols);
                sigParams.Add($"ShardOption<{boundCs}> {pName}");
                callArgs.Add(WrapFromOption(pName, boundP));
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

        string retCs = typeMapper.MapType(implMethod.ReturnType, symbols);
        bool bridgeRet = CSharpExpressionEmitter.IsTypeParamNullableRef(reqMethod.ReturnType, symbols)
            && !CSharpExpressionEmitter.IsTypeParamNullableRef(implMethod.ReturnType, symbols);
        ShardType? boundRet = null;
        if (bridgeRet && ifaceMap is not null && ifaceMap.TryGetValue(reqMethod.ReturnType!.Name, out boundRet))
            retCs = $"ShardOption<{typeMapper.MapShardType(boundRet, symbols)}>";

        string callExpr = $"{innerName}({string.Join(", ", callArgs)})";
        if (bridgeRet && boundRet is not null)
            callExpr = WrapToOption(callExpr, boundRet);

        string pubName = csPublicName;
        if (implMethod.ReturnType is null || (implMethod.ReturnType.Name == "void" && !implMethod.ReturnType.IsNullable && implMethod.ReturnType.ErrorType is null))
            sb.AppendLine($"    public void {pubName}({string.Join(", ", sigParams)}) => {callExpr};");
        else
            sb.AppendLine($"    public {retCs} {pubName}({string.Join(", ", sigParams)}) => {callExpr};");
        sb.AppendLine();
    }

    private static string WrapToOption(string csExpr, ShardType boundType)
    {
        if (boundType.IsNullableType)
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionIdentity({csExpr})";
        if (boundType is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionVal({csExpr})";
        return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionRef({csExpr})";
    }

    private static string WrapFromOption(string csExpr, ShardType boundType)
    {
        if (boundType.IsNullableType)
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionIdentity({csExpr})";
        if (boundType is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionVal({csExpr})";
        return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionRef({csExpr})";
    }

    private void EmitDelegatedMethods(
        StringBuilder sb,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        DelegateAllDecl? delegateAll,
        HashSet<FunctionDecl> explicitContracts,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        foreach (var dm in members.OfType<DelegateMemberDecl>())
        {
            string targetExpr = exprEmitter.Emit(dm.Target, classScope, symbols);
            EmitDelegatedInterfaceMethods(sb, symbols.ResolveTypeRefName(dm.InterfaceType), targetExpr, explicitContracts, symbols);
        }

        if (delegateAll is not null)
            EmitDelegatedInterfaceMethods(sb, interfaceName, "__delegate", explicitContracts, symbols);
    }

    private void EmitDelegatedInterfaceMethods(
        StringBuilder sb,
        string interfaceName,
        string targetExpr,
        HashSet<FunctionDecl> explicitContracts,
        ISymbolTable symbols)
    {
        foreach (var method in symbols.GetAllInterfaceMethods(interfaceName))
        {
            if (explicitContracts.Add(method))
                EmitDelegatedProxyMethod(sb, method, targetExpr, symbols);
        }
    }

    private void EmitDelegatedProxyMethod(StringBuilder sb, FunctionDecl method, string targetExpr, ISymbolTable symbols)
    {
        string ret = typeMapper.MapType(method.ReturnType, symbols);
        string typeParams = CSharpTypeMapper.FormatTypeParams(method.TypeParams);
        string constraints = typeMapper is CSharpTypeMapper tm ? tm.FormatTypeConstraints(method.TypeParams, symbols) : "";
        string ps = typeMapper.FormatMethodParams(method, symbols);
        string callArgs = CSharpTypeMapper.FormatMethodCallArgs(method, typeMapper, symbols);
        string methodName = typeMapper is CSharpTypeMapper tmMethod
            ? tmMethod.GetEmittedMethodName(method, symbols)
            : typeMapper.EscapeIdentifier(method.Name);

        sb.AppendLine($"    public {ret} {methodName}{typeParams}({ps}){constraints} => {targetExpr}.{methodName}{typeParams}({callArgs});");
    }
}
