using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.CSharp;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Statements;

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
        var ifaceTypeRef = ParseAnonymousInterfaceRef(interfaceName);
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
            context,
            outerScope);

        string typeArgsSuffix = enclosingTypeParams is { Count: > 0 }
            ? $"<{string.Join(", ", enclosingTypeParams.Select(t => typeMapper.EscapeIdentifier(t.Name)))}>"
            : "";
        string args = string.Join(", ", captured.Select(c => c.CsArgExpr));
        return $"new {className}{typeArgsSuffix}({args})";
    }

    private static TypeRef ParseAnonymousInterfaceRef(string interfaceKey)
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
        EmissionContext context,
        EmitterScope? outerScope = null)
    {
        var sb = new StringBuilder();
        var classScope = CreateClassScope(typeParams, symbols, context, outerScope);
        string interfaceName = symbols.ResolveTypeRefName(interfaceType);
        string typeParamList = CSharpTypeMapper.FormatTypeParams(typeParams);
        string constraints = typeMapper.FormatTypeConstraintsOrEmpty(typeParams, symbols);

        sb.AppendLine($"internal sealed class {className}{typeParamList} : {typeMapper.MapType(interfaceType, symbols)}{constraints}");
        sb.AppendLine("{");

        var allCtorParams = EmitConstructorFields(sb, ctorParams, usesDeps, captured, classScope, symbols);
        var interfaceFields = symbols.GetAllInterfaceFields(interfaceName).ToList();
        EmitInterfaceProperties(sb, interfaceType, interfaceFields, members, classScope, symbols);

        var ctorInitLines = EmitOwnMembers(sb, className, interfaceName, interfaceFields, members, classScope, symbols, context);
        var delegateAll = EmitDelegateAllField(sb, interfaceType, members, ctorInitLines, classScope, symbols, context);

        EmitConstructor(sb, className, allCtorParams, ctorInitLines);
        RegisterMemberMethods(members, classScope);

        var explicitMethods = EmitExplicitMethods(sb, interfaceType, typeParams, members, classScope, symbols, context);
        EmitDelegatedMethods(sb, interfaceType, members, delegateAll, explicitMethods, classScope, symbols);

        sb.AppendLine("}");
        sb.AppendLine();
        targetSb.Append(sb);
    }

    private static EmitterScope CreateClassScope(
        IReadOnlyList<TypeParameter>? typeParams,
        ISymbolTable symbols,
        EmissionContext context,
        EmitterScope? outerScope = null)
    {
        var classScope = new EmitterScope { IsMemberScope = true, TypeParams = typeParams ?? [] };
        classScope.SeedAmbient(symbols);
        if (outerScope is not null)
        {
            foreach (var (name, entry) in outerScope.InheritedStaticMethods)
                classScope.InheritedStaticMethods[name] = entry;
            if (outerScope.EnclosingLibraryClassName is { } libClassName)
            {
                string qualifier = $"global::ShardApp.{libClassName}.";
                foreach (var (name, decl) in outerScope.Methods)
                    classScope.InheritedStaticMethods[name] = (decl, qualifier);
            }
        }
        if (context.Mode == Shard.Compiler.Pipeline.CompileMode.Test && symbols.FindBuiltinInterfaceKey("TestRunner") is { } testRunnerKey)
            classScope.SetCapability(symbols, testRunnerKey, "__ShardTests.Runner");
        return classScope;
    }

    private DelegateAllDecl? EmitDelegateAllField(
        StringBuilder sb,
        TypeRef interfaceType,
        IReadOnlyList<MemberDecl> members,
        List<string> ctorInitLines,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var delegateAll = members.OfType<DelegateAllDecl>().FirstOrDefault();
        if (delegateAll is not null)
        {
            sb.AppendLine($"    private readonly {typeMapper.MapType(interfaceType, symbols)} __delegate;");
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
            classScope.Locals[pName] = new LocalBinding(symbols.ResolveTypeRefName(p.Type), csName);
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
            string depName = dep.Alias ?? $"__uses_{CSharpTypeMapper.SanitizeCapabilityKey(capKey)}";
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
        TypeRef interfaceType,
        List<FieldDecl> interfaceFields,
        IReadOnlyList<MemberDecl> members,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        var explicitMemberFieldNames = members.OfType<MemberFieldDecl>().Select(m => m.Field.Name).ToHashSet();
        var ifaceTarget = ShardType.FromTypeRef(interfaceType, symbols);
        var fieldTypeMap = GenericTypeSubstitution.BuildMemberTypeMap(ifaceTarget, symbols);

        foreach (var ifaceField in interfaceFields)
        {
            string csName = typeMapper.EscapeIdentifier(ifaceField.Name);
            string resolvedType = symbols.ResolveTypeRefName(ifaceField.Type);
            var fullFieldType = ShardType.FromTypeRef(ifaceField.Type, symbols);
            if (fieldTypeMap is { Count: > 0 })
                fullFieldType = GenericTypeSubstitution.Substitute(fullFieldType, fieldTypeMap);
            var fieldBinding = new LocalBinding(resolvedType, csName, fullFieldType);
            classScope.Locals[ifaceField.Name] = fieldBinding;
            classScope.MemberFields[ifaceField.Name] = fieldBinding;
            if (!explicitMemberFieldNames.Contains(ifaceField.Name))
            {
                string csType = FormatDelegatedType(ifaceField.Type, fieldTypeMap, symbols);
                string setter = ifaceField.IsVar ? "set;" : "private set;";
                string defaultVal = typeMapper.DefaultValueFor(fullFieldType.ToSymbolName() ?? resolvedType);
                sb.AppendLine($"    public {csType} {csName} {{ get; {setter} }} = {defaultVal};");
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
        string csName = ifaceProp is null ? ResolveBackingFieldName(field.Name, methodNames) : typeMapper.EscapeIdentifier(field.Name);
        string resolvedFieldType = symbols.ResolveTypeRefName(field.Type);
        var fieldBinding = new LocalBinding(resolvedFieldType, csName, ShardType.FromTypeRef(field.Type, symbols));
        classScope.Locals[field.Name] = fieldBinding;
        classScope.MemberFields[field.Name] = fieldBinding;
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

        string csName = ResolveBackingFieldName(vd.Name, methodNames);
        var fullType = vd.ExplicitType is not null
            ? ShardType.FromTypeRef(vd.ExplicitType, symbols)
            : (vd.Initializer is not null ? symbols.GetExprType(vd.Initializer) : null);
        var fieldBinding = new LocalBinding(typeName, csName, fullType);
        classScope.Locals[vd.Name] = fieldBinding;
        classScope.MemberFields[vd.Name] = fieldBinding;
        string csType = vd.ExplicitType is not null
            ? typeMapper.MapType(vd.ExplicitType, symbols)
            : fullType is not null
                ? typeMapper.MapShardType(fullType, symbols)
                : typeMapper.MapTypeName(typeName, symbols);
        string ro = vd.IsVar ? "" : "readonly ";
        sb.AppendLine($"    private {ro}{csType} {csName} = {typeMapper.DefaultValueFor(typeName)};");

        if (vd.Initializer is not null)
            ctorInitLines.Add(EmitCtorInitAssignment($"this.{csName}", vd.Initializer, classScope, symbols, context));
    }

    private string ResolveBackingFieldName(string name, HashSet<string> methodNames) =>
        methodNames.Contains(name) ? $"__field_{name}" : typeMapper.EscapeIdentifier(name);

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
            sb.AppendLine(line.Contains('\n') ? line : $"        {line}");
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

            string csMethodName = typeMapper.GetEmittedMethodNameOrEscaped(reqMethod ?? mm.Method, symbols);
            if (reqMethod is not null && CSharpOptionBridgeEmitter.NeedsOptionBridge(reqMethod, mm.Method, symbols))
            {
                var methodIfaceMap = (implTypeParams is null or { Count: 0 })
                    ? GenericTypeSubstitution.BuildMemberTypeMap(ifaceTarget, symbols, reqMethod.Name, reqMethod)
                    : null;
                CSharpOptionBridgeEmitter.EmitOptionBridgedMethod(
                    sb, typeMapper, stmtEmitter, this, mm.Method, reqMethod, csMethodName, methodIfaceMap, classScope, symbols, context);
            }
            else
            {
                stmtEmitter.EmitFunction(sb, mm.Method, classScope, symbols, this, context, indent: 1, isStatic: false, isPublic: true, overrideName: csMethodName);
            }
        }
        return explicitContracts;
    }

    private void EmitDelegatedMethods(
        StringBuilder sb,
        TypeRef interfaceType,
        IReadOnlyList<MemberDecl> members,
        DelegateAllDecl? delegateAll,
        HashSet<FunctionDecl> explicitContracts,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        foreach (var dm in members.OfType<DelegateMemberDecl>())
        {
            string targetExpr = exprEmitter.Emit(dm.Target, classScope, symbols);
            EmitDelegatedInterfaceMethods(sb, dm.InterfaceType, targetExpr, explicitContracts, symbols);
        }

        if (delegateAll is not null)
            EmitDelegatedInterfaceMethods(sb, interfaceType, "__delegate", explicitContracts, symbols);
    }

    private void EmitDelegatedInterfaceMethods(
        StringBuilder sb,
        TypeRef interfaceType,
        string targetExpr,
        HashSet<FunctionDecl> explicitContracts,
        ISymbolTable symbols)
    {
        string interfaceName = symbols.ResolveTypeRefName(interfaceType);
        var ifaceTarget = ShardType.FromTypeRef(interfaceType, symbols);
        foreach (var method in symbols.GetAllInterfaceMethods(interfaceName))
        {
            if (explicitContracts.Add(method))
            {
                var memberMap = BuildDelegatedMethodTypeMap(ifaceTarget, method, symbols);
                EmitDelegatedProxyMethod(sb, method, targetExpr, memberMap, symbols);
            }
        }
    }

    private static IReadOnlyDictionary<string, ShardType>? BuildDelegatedMethodTypeMap(
        ShardType ifaceTarget,
        FunctionDecl method,
        ISymbolTable symbols)
    {
        var memberMap = GenericTypeSubstitution.BuildMemberTypeMap(ifaceTarget, symbols, method.Name, method);
        if (memberMap is null or { Count: 0 } || method.TypeParams is null or { Count: 0 })
            return memberMap;

        var filtered = new Dictionary<string, ShardType>(memberMap, StringComparer.Ordinal);
        foreach (var tp in method.TypeParams)
            filtered.Remove(tp.Name);
        return filtered;
    }

    private void EmitDelegatedProxyMethod(
        StringBuilder sb,
        FunctionDecl method,
        string targetExpr,
        IReadOnlyDictionary<string, ShardType>? memberMap,
        ISymbolTable symbols)
    {
        string ret = FormatDelegatedType(method.ReturnType, memberMap, symbols);
        string typeParams = CSharpTypeMapper.FormatTypeParams(method.TypeParams);
        string constraints = FormatDelegatedTypeConstraints(method.TypeParams, memberMap, symbols);
        string ps = FormatDelegatedMethodParams(method, memberMap, symbols);
        string callArgs = CSharpTypeMapper.FormatMethodCallArgs(method, typeMapper, symbols);
        string methodName = typeMapper.GetEmittedMethodNameOrEscaped(method, symbols);

        sb.AppendLine($"    public {ret} {methodName}{typeParams}({ps}){constraints} => {targetExpr}.{methodName}{typeParams}({callArgs});");
    }

    private string FormatDelegatedMethodParams(
        FunctionDecl fn,
        IReadOnlyDictionary<string, ShardType>? memberMap,
        ISymbolTable symbols)
    {
        var explicitParams = fn.Parameters
            .Select((p, idx) => $"{FormatDelegatedType(p.Type, memberMap, symbols)} {typeMapper.EscapeIdentifier(CSharpTypeMapper.GetParameterName(p, idx))}");
        var capParams = fn.WithCapabilities
            .Select(cap => $"{FormatDelegatedType(cap.Type, memberMap, symbols)} {typeMapper.EscapeIdentifier(CSharpTypeMapper.GetCapabilityParamName(cap, symbols))}");
        return string.Join(", ", explicitParams.Concat(capParams));
    }

    private string FormatDelegatedTypeConstraints(
        IReadOnlyList<TypeParameter>? typeParams,
        IReadOnlyDictionary<string, ShardType>? memberMap,
        ISymbolTable symbols)
    {
        if (typeParams is null or { Count: 0 })
            return "";
        if (memberMap is null or { Count: 0 })
            return typeMapper.FormatTypeConstraintsOrEmpty(typeParams, symbols);

        var parts = typeParams
            .Where(t => t.Constraint is not null)
            .Select(t => $" where {typeMapper.EscapeIdentifier(t.Name)} : {FormatDelegatedType(t.Constraint!, memberMap, symbols)}");
        return string.Concat(parts);
    }

    private string FormatDelegatedType(
        TypeRef? typeRef,
        IReadOnlyDictionary<string, ShardType>? memberMap,
        ISymbolTable symbols,
        bool ignoreErrorType = false)
    {
        if (typeRef is null)
            return "void";
        if (memberMap is null or { Count: 0 })
            return ignoreErrorType ? typeMapper.MapValueType(typeRef, symbols) : typeMapper.MapType(typeRef, symbols);

        if (!ignoreErrorType && typeRef.ErrorType is { } errRef)
        {
            string valCs = typeRef.Name == "void" && !typeRef.IsNullable && !typeRef.IsFunctionType
                ? "ShardUnit"
                : FormatDelegatedType(typeRef, memberMap, symbols, ignoreErrorType: true);
            string errCs = FormatDelegatedType(errRef, memberMap, symbols);
            return $"ShardResult<{valCs}, {errCs}>";
        }

        if (CSharpOptionHelper.IsTypeParamNullableRef(typeRef, symbols, ignoreErrorType)
            && memberMap.TryGetValue(typeRef.Name, out var bound))
        {
            return $"ShardOption<{typeMapper.MapShardType(bound, symbols)}>";
        }

        var shardType = ShardType.FromTypeRef(typeRef, symbols);
        if (ignoreErrorType && shardType is ShardType.ErrorUnionType eu)
            shardType = eu.ValueType;
        var substituted = GenericTypeSubstitution.Substitute(shardType, memberMap);
        return typeMapper.MapShardType(substituted, symbols);
    }
}
