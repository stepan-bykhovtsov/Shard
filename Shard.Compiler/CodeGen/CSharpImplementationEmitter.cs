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
        string className = typeMapper.GetImplClassName(impl.Name, impl.InterfaceType.Name);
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

        EmitImplementationClass(
            context.AnonymousClasses,
            className,
            new TypeRef(interfaceName, []),
            typeParams: null,
            ctorParams: [],
            usesDeps: [],
            captured: captured,
            members: members,
            symbols,
            context);

        string args = string.Join(", ", captured.Select(c => c.CsArgExpr));
        return $"new {className}({args})";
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
        var classScope = new EmitterScope { IsMemberScope = true };
        string interfaceName = interfaceType.Name;
        string typeParamList = CSharpTypeMapper.FormatTypeParams(typeParams);
        string constraints = typeMapper is CSharpTypeMapper tm ? tm.FormatTypeConstraints(typeParams, symbols) : "";

        sb.AppendLine($"internal sealed class {className}{typeParamList} : {typeMapper.MapType(interfaceType, symbols)}{constraints}");
        sb.AppendLine("{");

        var allCtorParams = EmitConstructorFields(sb, ctorParams, usesDeps, captured, classScope, symbols);
        var interfaceFields = symbols.GetAllInterfaceFields(interfaceName).ToList();
        EmitInterfaceProperties(sb, interfaceFields, members, classScope, symbols);

        var ctorInitLines = EmitOwnMembers(sb, className, interfaceFields, members, classScope, symbols);
        var delegateAll = EmitDelegateAllField(sb, interfaceName, members, ctorInitLines, classScope, symbols);

        EmitConstructor(sb, className, allCtorParams, ctorInitLines);
        RegisterMemberMethods(members, classScope);

        var explicitMethods = EmitExplicitMethods(sb, members, classScope, symbols, context);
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
        ISymbolTable symbols)
    {
        var delegateAll = members.OfType<DelegateAllDecl>().FirstOrDefault();
        if (delegateAll is not null)
        {
            sb.AppendLine($"    private readonly {typeMapper.EscapeIdentifier(interfaceName)} __delegate;");
            ctorInitLines.Add($"this.__delegate = {exprEmitter.Emit(delegateAll.Target, classScope, symbols)};");
        }
        return delegateAll;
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
            classScope.Locals[pName] = new LocalBinding(p.Type.Name, csName);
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
            string depName = dep.Alias ?? $"__uses_{dep.Type.Name}";
            string csType = typeMapper.MapType(dep.Type, symbols);
            string csName = typeMapper.EscapeIdentifier(depName);
            allCtorParams.Add((csType, csName));
            sb.AppendLine($"    private readonly {csType} {csName};");
            classScope.SetCapability(symbols, dep.Type.Name, csName);
            if (dep.Alias is not null)
                classScope.Locals[dep.Alias] = new LocalBinding(dep.Type.Name, csName);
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
            string csType = typeMapper.MapTypeName(cap.TypeName, symbols);
            allCtorParams.Add((csType, cap.FieldName));
            sb.AppendLine($"    private readonly {csType} {cap.FieldName};");
            if (symbols.Interfaces.ContainsKey(cap.ShardName))
                classScope.SetCapability(symbols, cap.ShardName, cap.FieldName);
            else
                classScope.Locals[cap.ShardName] = new LocalBinding(cap.TypeName, cap.FieldName);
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
            classScope.Locals[ifaceField.Name] = new LocalBinding(ifaceField.Type.Name, csName);
            if (!explicitMemberFieldNames.Contains(ifaceField.Name))
            {
                string csType = typeMapper.MapType(ifaceField.Type, symbols);
                string setter = ifaceField.IsVar ? "set;" : "private set;";
                sb.AppendLine($"    public {csType} {csName} {{ get; {setter} }} = {typeMapper.DefaultValueFor(ifaceField.Type.Name)};");
            }
        }
    }

    private List<string> EmitOwnMembers(
        StringBuilder sb,
        string className,
        List<FieldDecl> interfaceFields,
        IReadOnlyList<MemberDecl> members,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        var ctorInitLines = new List<string>();
        foreach (var member in members)
        {
            switch (member)
            {
                case MemberFieldDecl mf:
                    EmitMemberField(sb, mf.Field, interfaceFields, ctorInitLines, classScope, symbols);
                    break;
                case MemberVarDecl mv:
                    EmitMemberVar(sb, className, mv.VarDecl, ctorInitLines, classScope, symbols);
                    break;
                case MemberAssignDecl ma:
                    ctorInitLines.Add($"this.{typeMapper.EscapeIdentifier(ma.Name)} = {exprEmitter.Emit(ma.Value, classScope, symbols)};");
                    break;
            }
        }
        return ctorInitLines;
    }

    private void EmitMemberField(
        StringBuilder sb,
        FieldDecl field,
        List<FieldDecl> interfaceFields,
        List<string> ctorInitLines,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        string csName = typeMapper.EscapeIdentifier(field.Name);
        classScope.Locals[field.Name] = new LocalBinding(field.Type.Name, csName);
        var ifaceProp = interfaceFields.FirstOrDefault(x => x.Name == field.Name);
        string csType = typeMapper.MapType(field.Type, symbols);

        string setter = (ifaceProp?.IsVar ?? field.IsVar) ? "set;" : "private set;";
        sb.AppendLine(ifaceProp is not null
            ? $"    public {csType} {csName} {{ get; {setter} }} = {typeMapper.DefaultValueFor(field.Type.Name)};"
            : $"    private {csType} {csName} = {typeMapper.DefaultValueFor(field.Type.Name)};");

        if (field.Initializer is not null)
            ctorInitLines.Add($"this.{csName} = {exprEmitter.Emit(field.Initializer, classScope, symbols)};");
    }

    private void EmitMemberVar(
        StringBuilder sb,
        string className,
        VarDeclStmt vd,
        List<string> ctorInitLines,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        string? typeName = vd.ExplicitType?.Name
            ?? (vd.Initializer is not null ? exprEmitter.InferType(vd.Initializer, classScope, symbols) : null);
        if (typeName is null)
            throw new InvalidOperationException($"Cannot infer type for member '{vd.Name}' in '{className}'");

        string csName = typeMapper.EscapeIdentifier(vd.Name);
        classScope.Locals[vd.Name] = new LocalBinding(typeName, csName);
        string csType = vd.ExplicitType is not null
            ? typeMapper.MapType(vd.ExplicitType, symbols)
            : typeMapper.MapTypeName(typeName, symbols);
        string ro = vd.IsVar ? "" : "readonly ";
        sb.AppendLine($"    private {ro}{csType} {csName} = {typeMapper.DefaultValueFor(typeName)};");

        if (vd.Initializer is not null)
            ctorInitLines.Add($"this.{csName} = {exprEmitter.Emit(vd.Initializer, classScope, symbols)};");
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
            sb.AppendLine($"        {line}");
        sb.AppendLine("    }");
    }

    private HashSet<string> EmitExplicitMethods(
        StringBuilder sb,
        IReadOnlyList<MemberDecl> members,
        EmitterScope classScope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var explicitMethodNames = new HashSet<string>();
        foreach (var mm in members.OfType<MemberMethodDecl>())
        {
            explicitMethodNames.Add(mm.Method.Name);
            stmtEmitter.EmitFunction(sb, mm.Method, classScope, symbols, this, context, indent: 1, isStatic: false, isPublic: true);
        }
        return explicitMethodNames;
    }

    private void EmitDelegatedMethods(
        StringBuilder sb,
        string interfaceName,
        IReadOnlyList<MemberDecl> members,
        DelegateAllDecl? delegateAll,
        HashSet<string> explicitMethodNames,
        EmitterScope classScope,
        ISymbolTable symbols)
    {
        foreach (var dm in members.OfType<DelegateMemberDecl>())
        {
            string targetExpr = exprEmitter.Emit(dm.Target, classScope, symbols);
            EmitDelegatedInterfaceMethods(sb, dm.InterfaceType.Name, targetExpr, explicitMethodNames, symbols);
        }

        if (delegateAll is not null)
            EmitDelegatedInterfaceMethods(sb, interfaceName, "__delegate", explicitMethodNames, symbols);
    }

    private void EmitDelegatedInterfaceMethods(
        StringBuilder sb,
        string interfaceName,
        string targetExpr,
        HashSet<string> explicitMethodNames,
        ISymbolTable symbols)
    {
        foreach (var method in symbols.GetAllInterfaceMethods(interfaceName))
        {
            if (explicitMethodNames.Add(method.Name))
                EmitDelegatedProxyMethod(sb, method, targetExpr, symbols);
        }
    }

    private void EmitDelegatedProxyMethod(StringBuilder sb, FunctionDecl method, string targetExpr, ISymbolTable symbols)
    {
        string ret = typeMapper.MapType(method.ReturnType, symbols);
        string ps = typeMapper.FormatMethodParams(method, symbols);
        string callArgs = CSharpTypeMapper.FormatMethodCallArgs(method, typeMapper);
        string methodName = typeMapper.EscapeIdentifier(method.Name);

        sb.AppendLine($"    public {ret} {methodName}({ps}) => {targetExpr}.{methodName}({callArgs});");
    }
}
