using Shard.Compiler.Ast;
using Shard.Backend.CSharp;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Expressions;

internal sealed class CSharpCallEmitter(
    ITypeMapper typeMapper,
    CSharpStringEmitter stringEmitter,
    CSharpExpressionEmitter exprEmitter,
    CSharpExpressionTypeInferrer typeInferrer)
{
    public string EmitCallWithArgs(
        CallExpr call,
        string? loweredMemberTarget,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        string callCs = EmitCallWithArgsCore(call, loweredMemberTarget, args, scope, symbols);
        if (!ShouldTrackCompilerCallArgs(call, scope, symbols))
            return callCs;

        string namesArrayCs = FormatCompilerStringArray(call.Arguments.Select(ExtractArgumentName));
        string exprsArrayCs = FormatCompilerStringArray(call.ArgumentExpressions ?? call.Arguments.Select(_ => ""));
        bool isVoid = symbols.GetExprType(call) is ShardType.VoidType;
        return isVoid
            ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__WithCallArgsVoid({namesArrayCs}, {exprsArrayCs}, () => {{ {callCs}; }})"
            : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__WithCallArgs({namesArrayCs}, {exprsArrayCs}, () => {callCs})";
    }

    public string FormatZeroArgMemberCall(
        string targetCs,
        ShardType? targetShardType,
        string memberName,
        EmitterScope scope,
        ISymbolTable symbols) =>
        EmitResolvedMemberCallCore(
            call: null,
            targetCs,
            targetShardType?.ToSymbolName(),
            targetShardType,
            memberName,
            [],
            [],
            scope,
            symbols);

    public string EmitResolvedMemberCall(
        CallExpr? call,
        Expr targetExpr,
        string targetCs,
        string memberName,
        IReadOnlyList<Expr?> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols) =>
        EmitResolvedMemberCallCore(
            call,
            targetCs,
            typeInferrer.InferType(targetExpr, scope, symbols),
            symbols.GetExprType(targetExpr),
            memberName,
            rawArgs,
            args,
            scope,
            symbols);

    public void AppendCapabilityArgs(
        IReadOnlyList<CapabilityRequirement> requirements,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols,
        IReadOnlyDictionary<string, ShardType>? typeMap = null)
    {
        foreach (var cap in requirements)
        {
            var capType = ShardType.FromTypeRef(cap.Type, symbols).AsReadOnly().AsNonNullable();
            if (typeMap is { Count: > 0 })
                capType = GenericTypeSubstitution.Substitute(capType, typeMap);
            string capKey = capType.ToCapabilityKey();

            if (scope.FindProvider(capKey) is { } direct)
            {
                args.Add(direct.CsVar);
                continue;
            }

            if (TryFormatNullablePolicyCapabilityArg(capType, scope, symbols, out string nullableArg))
            {
                args.Add(nullableArg);
                continue;
            }

            args.Add(exprEmitter.ResolveCapabilityVar(capKey, scope));
        }
    }

    internal bool TryFormatNullablePolicyCapabilityArg(
        ShardType capType,
        EmitterScope scope,
        ISymbolTable symbols,
        out string argCs)
    {
        argCs = "";
        if (capType is not ShardType.NamedType { Name: var capName, TypeArgs: [ShardType innerArg] })
            return false;

        string shortCap = ModulePathHelper.ShortName(capName);
        if (shortCap is not ("Eq" or "Hash" or "Display")
            || !innerArg.IsNullableType)
        {
            return false;
        }

        var unwrapped = innerArg.UnwrapOptional();
        var innerCapType = ShardType.Named(capName, typeArgs: [unwrapped]);
        string baseKey = innerCapType.ToCapabilityKey();
        string capVar;
        if (scope.FindProvider(baseKey) is { } directInner)
            capVar = directInner.CsVar;
        else if (TryFormatNullablePolicyCapabilityArg(innerCapType, scope, symbols, out string nestedInner))
            capVar = nestedInner;
        else
            capVar = exprEmitter.ResolveCapabilityVar(baseKey, scope);

        string unwrappedCs = typeMapper.MapShardType(unwrapped, symbols);
        string adapterPrefix = shortCap switch
        {
            "Eq" => "__NullableEq",
            "Hash" => "__NullableHash",
            _ => "__NullableDisplay"
        };
        argCs = CSharpOptionHelper.IsOptionRepresented(innerArg, symbols)
            ? $"new {adapterPrefix}Option<{unwrappedCs}>({capVar})"
            : CSharpOptionHelper.IsValueType(unwrapped)
                ? $"new {adapterPrefix}Val<{unwrappedCs}>({capVar})"
                : $"new {adapterPrefix}Ref<{unwrappedCs}>({capVar})";
        return true;
    }

    private string EmitCallWithArgsCore(
        CallExpr call,
        string? loweredMemberTarget,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        if (call.Callee is ImplRefExpr implRef)
            return EmitImplConstruction(implRef, args, scope, symbols);

        if (call.Callee is MemberAccessExpr errMa && CSharpExpressionEmitter.IsErrorVariantMemberAccess(errMa, scope, symbols))
        {
            string errKey = CSharpExpressionEmitter.ResolveErrorTargetKey(errMa.Target, symbols);
            return $"new {typeMapper.MapTypeName(errKey, symbols)}.{typeMapper.EscapeIdentifier(errMa.MemberName)}({string.Join(", ", args)})";
        }

        if (call.Callee is IdentifierExpr && symbols.GetExprType(call) is ShardType.ErrorVariantType bareVariant)
            return $"new {typeMapper.MapTypeName(bareVariant.ErrorName, symbols)}.{typeMapper.EscapeIdentifier(bareVariant.VariantName)}({string.Join(", ", args)})";

        if (CSharpExpressionEmitter.IsBuiltinPanicCall(call, scope, symbols))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ShardPanic<object>({(args.Count > 0 ? args[0] : "null")})";

        if (TryEmitNamedOrQualifiedCall(call, args, scope, symbols, out string namedCallCs))
            return namedCallCs;

        if (call.Callee is MemberAccessExpr ma)
            return EmitMemberCall(call, ma, loweredMemberTarget ?? exprEmitter.Emit(ma.Target, scope, symbols), call.Arguments, args, scope, symbols);

        if (call.Callee is StaticAccessExpr sa)
            return EmitStaticCall(call, sa, call.Arguments, args, scope, symbols);

        return $"{exprEmitter.Emit(call.Callee, scope, symbols)}({string.Join(", ", args)})";
    }

    private bool TryEmitNamedOrQualifiedCall(
        CallExpr call,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols,
        out string callCs)
    {
        callCs = "";
        switch (call.Callee)
        {
            case IdentifierExpr fnId:
                return TryEmitLocalOrScopedOrTopLevelCall(
                    call, fnId, fnId.Name, ns: null, symbols.GetCallTypeArgs(call), args, scope, symbols, out callCs);

            case GenericRefExpr genRef:
            {
                var typeArgs = symbols.GetCallTypeArgs(call)
                    ?? genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
                return TryEmitLocalOrScopedOrTopLevelCall(
                    call, genRef, genRef.Name, genRef.Namespace, typeArgs, args, scope, symbols, out callCs);
            }

            case QualifiedRefExpr qrCallee:
            {
                string fnKey = symbols.GetResolvedExprSymbol(qrCallee)
                    ?? ModulePathHelper.CanonicalName(qrCallee.Namespace, qrCallee.Name);
                if (!symbols.Functions.TryGetValue(fnKey, out var fnDecl))
                    return false;

                var targetDecl = symbols.GetResolvedCallTarget(call) ?? fnDecl;
                callCs = EmitFunctionCall(
                    targetDecl, call.Arguments, args, scope,
                    scope.IsMemberScope ? "global::ShardApp.Program." : null,
                    symbols.GetCallTypeArgs(call), symbols, fnKey);
                return true;
            }

            default:
                return false;
        }
    }

    private bool TryEmitLocalOrScopedOrTopLevelCall(
        CallExpr call,
        Expr calleeExpr,
        string name,
        string? ns,
        IReadOnlyList<ShardType>? typeArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols,
        out string callCs)
    {
        callCs = "";
        var resolvedTarget = symbols.GetResolvedCallTarget(call);

        if (ns is null && scope.LookupLocalFunction(name) is { } localFn)
        {
            var targetDecl = resolvedTarget ?? localFn.Decl;
            string csLocal = symbols.GetLocalFunctionCsName(targetDecl) ?? localFn.CsName;
            callCs = EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols, overrideCsName: csLocal);
            return true;
        }

        if (ns is null && scope.Methods.TryGetValue(name, out var methodDecl))
        {
            var targetDecl = resolvedTarget ?? methodDecl;
            string csMethod = typeMapper.GetEmittedMethodNameOrEscaped(targetDecl, symbols);
            callCs = EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols, overrideCsName: csMethod);
            return true;
        }

        if (ns is null && scope.InheritedStaticMethods.TryGetValue(name, out var inheritedStatic))
        {
            var targetDecl = resolvedTarget ?? inheritedStatic.Decl;
            string csMethod = typeMapper.GetEmittedMethodNameOrEscaped(targetDecl, symbols);
            callCs = EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: inheritedStatic.Qualifier, typeArgs, symbols, overrideCsName: csMethod);
            return true;
        }

        if (ns is null && symbols.GetResolvedUsedLibraryKey(calleeExpr) is { } usedLibKey)
        {
            callCs = EmitUsedLibraryCall(usedLibKey, name, call, typeArgs, args, scope, symbols);
            return true;
        }

        string fnKey = symbols.GetResolvedExprSymbol(calleeExpr)
            ?? (ns is not null ? ModulePathHelper.CanonicalName(ns, name) : name);
        if (symbols.Functions.TryGetValue(fnKey, out var fnDecl))
        {
            var targetDecl = resolvedTarget ?? fnDecl;
            callCs = EmitFunctionCall(
                targetDecl, call.Arguments, args, scope,
                scope.IsMemberScope ? "global::ShardApp.Program." : null,
                typeArgs, symbols, fnKey);
            return true;
        }

        return false;
    }

    private string EmitImplConstruction(ImplRefExpr implRef, List<string> args, EmitterScope scope, ISymbolTable symbols)
    {
        string key = symbols.GetResolvedExprSymbol(implRef)
            ?? SymbolTable.ImplKey(implRef.ImplName, symbols.ResolveTypeRefName(implRef.InterfaceType));
        var implDecl = symbols.Implementations.GetValueOrDefault(key);
        var rawTypeArgs = implDecl?.TypeParams is { Count: > 0 }
            ? (implRef.TypeArgs ?? implRef.InterfaceType.TypeArgs).OfType<TypeRefArg>().ToList()
            : [];
        if (implDecl is not null)
        {
            var resolvedTypeArgs = rawTypeArgs.Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
            var typeMap = implDecl.TypeParams is { Count: > 0 } && resolvedTypeArgs.Count == implDecl.TypeParams.Count
                ? GenericTypeSubstitution.BuildTypeMap(implDecl.TypeParams, resolvedTypeArgs)
                : null;
            AppendCapabilityArgs(implDecl.UsesDependencies, args, scope, symbols, typeMap);
        }

        string className = SymbolTable.TryParseImplKey(key, out var parsedKey)
            ? typeMapper.GetImplClassName(parsedKey.ImplName, parsedKey.IfaceName)
            : typeMapper.GetImplClassName(implRef.ImplName, symbols.ResolveTypeRefName(implRef.InterfaceType));
        string typeArgsSuffix = rawTypeArgs.Count > 0
            ? $"<{string.Join(", ", rawTypeArgs.Select(a => typeMapper.MapType(a.Type, symbols)))}>"
            : "";
        return $"new {className}{typeArgsSuffix}({string.Join(", ", args)})";
    }

    private string EmitFunctionCall(
        FunctionDecl fnDecl,
        IReadOnlyList<Expr> rawArgs,
        List<string> args,
        EmitterScope scope,
        string? qualifier,
        IReadOnlyList<ShardType>? typeArgs,
        ISymbolTable symbols,
        string? canonicalFnKey = null,
        string? overrideCsName = null)
    {
        var typeMap = fnDecl.TypeParams is { Count: > 0 } && typeArgs is { Count: > 0 }
            ? GenericTypeSubstitution.BuildTypeMap(fnDecl.TypeParams, typeArgs)
            : null;
        string csFnName = overrideCsName
            ?? (canonicalFnKey is not null
                ? typeMapper.GetEmittedTopLevelFunctionNameOrMapped(fnDecl, canonicalFnKey, symbols)
                : typeMapper.GetEmittedMethodNameOrEscaped(fnDecl, symbols));
        return FormatMethodInvocation($"{qualifier}{csFnName}", fnDecl, fnDecl, rawArgs, args, typeArgs, typeMap, scope, symbols);
    }

    private string EmitMemberCall(
        CallExpr call,
        MemberAccessExpr ma,
        string targetCs,
        IReadOnlyList<Expr> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        string? targetType = typeInferrer.InferType(ma.Target, scope, symbols);
        if (targetType is not null && symbols.IsRawArrayName(targetType))
            return EmitRawArrayCall(ma.Target, targetCs, ma.MemberName, rawArgs, args, symbols);

        return EmitResolvedMemberCall(call, ma.Target, targetCs, ma.MemberName, rawArgs, args, scope, symbols);
    }

    private string EmitResolvedMemberCallCore(
        CallExpr? call,
        string targetCs,
        string? targetType,
        ShardType? targetShardType,
        string memberName,
        IReadOnlyList<Expr?> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        if (targetType == "string")
            return stringEmitter.EmitInstanceCall(targetCs, memberName, args, symbols, exprEmitter);

        if (targetType is not null && NumericBuiltins.TryResolveConversion(targetType, memberName, out _))
            return CSharpNumericEmitter.EmitConversionCall(targetType, targetCs, memberName);

        if (targetType is not null && scope.TypeParams.FirstOrDefault(tp => tp.Name == targetType)?.Constraint is { } constraint)
        {
            targetType = symbols.ResolveTypeRefName(constraint);
            targetShardType = ShardType.FromTypeRef(constraint, symbols);
        }

        FunctionDecl? method = (call is not null ? symbols.GetResolvedCallTarget(call) : null)
            ?? (targetType is not null ? symbols.FindMethod(targetType, memberName) : null);
        var (contractMethod, mapTarget) = ResolveContractMethodAndMapTarget(method, targetShardType, symbols);

        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(mapTarget, symbols, contractMethod?.Name, contractMethod);
        var methodTypeArgs = call is not null ? symbols.GetCallTypeArgs(call) : null;
        if (methodTypeArgs is { Count: > 0 } && contractMethod?.TypeParams is { Count: > 0 } mTp)
        {
            typeMap = typeMap is not null ? new Dictionary<string, ShardType>(typeMap) : new Dictionary<string, ShardType>();
            for (int i = 0; i < Math.Min(mTp.Count, methodTypeArgs.Count); i++)
                typeMap[mTp[i].Name] = methodTypeArgs[i];
        }

        string csMemberName = method is not null
            ? typeMapper.GetEmittedMethodNameOrEscaped(method, symbols)
            : typeMapper.EscapeIdentifier(memberName);
        return FormatMethodInvocation(
            $"{targetCs}.{csMemberName}",
            contractMethod,
            method ?? contractMethod,
            rawArgs,
            args,
            methodTypeArgs,
            typeMap,
            scope,
            symbols);
    }

    private static (FunctionDecl? ContractMethod, ShardType? MapTarget) ResolveContractMethodAndMapTarget(
        FunctionDecl? method,
        ShardType? targetShardType,
        ISymbolTable symbols)
    {
        if (targetShardType is not ShardType.ImplType implTarget || method is null)
            return (method, targetShardType);

        string implKey = SymbolTable.ImplKey(implTarget.ImplName, implTarget.InterfaceName);
        var implIfaceTarget = ShardType.FromTypeRef(
            symbols.Implementations.GetValueOrDefault(implKey)?.InterfaceType
                ?? new TypeRef(implTarget.InterfaceName, []),
            symbols);

        var ifaceMethod = symbols.GetAllInterfaceMethods(implTarget.InterfaceName)
            .FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForTarget(method, m, implIfaceTarget, symbols));
        if (ifaceMethod is null)
            return (method, targetShardType);

        ShardType? mapTarget = targetShardType;
        if (symbols.Implementations.TryGetValue(implKey, out var implDecl)
            && implDecl.TypeParams is null or { Count: 0 })
        {
            mapTarget = ShardType.FromTypeRef(implDecl.InterfaceType, symbols);
        }

        return (ifaceMethod, mapTarget);
    }

    private string FormatMethodInvocation(
        string targetAndName,
        FunctionDecl? signatureMethod,
        FunctionDecl? capabilitySourceMethod,
        IReadOnlyList<Expr?> rawArgs,
        List<string> args,
        IReadOnlyList<ShardType>? typeArgs,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        var convertedArgs = signatureMethod is not null
            ? CSharpOptionHelper.ConvertOptionArguments(typeMapper, signatureMethod.Parameters, rawArgs, args, typeMap, symbols)
            : args;
        if (capabilitySourceMethod is not null)
            AppendCapabilityArgs(capabilitySourceMethod.WithCapabilities, convertedArgs, scope, symbols, typeMap);

        string typeArgSuffix = typeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", typeArgs.Select(t => typeMapper.MapShardType(t, symbols)))}>"
            : "";
        string callCs = $"{targetAndName}{typeArgSuffix}({string.Join(", ", convertedArgs)})";
        return signatureMethod is not null && typeMap is { Count: > 0 }
            ? CSharpOptionHelper.MaybeUnwrapOption(callCs, signatureMethod.ReturnType, typeMap, symbols)
            : callCs;
    }

    private string EmitRawArrayCall(
        Expr targetExpr,
        string targetCs,
        string methodName,
        IReadOnlyList<Expr> rawArgs,
        List<string> args,
        ISymbolTable symbols)
    {
        if (methodName == "set"
            && rawArgs.Count >= 2
            && rawArgs[1] is NullLiteralExpr
            && symbols.GetExprType(targetExpr)?.AsNonNullable() is ShardType.NamedType { TypeArgs: [var elemType] }
            && CSharpOptionHelper.IsOptionRepresented(elemType, symbols))
        {
            string valCs = $"{typeMapper.MapShardType(elemType, symbols)}.None";
            return $"({targetCs})[{args[0]}] = {valCs}";
        }

        return methodName switch
        {
            "length" => $"({targetCs}).Length",
            "get" => $"({targetCs})[{args[0]}]",
            "set" => $"({targetCs})[{args[0]}] = {args[1]}",
            _ => throw new NotSupportedException($"Unsupported RawArray.{methodName} method.")
        };
    }

    private string EmitStaticCall(
        CallExpr call,
        StaticAccessExpr sa,
        IReadOnlyList<Expr> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        string? targetResolved = ResolveStaticTargetSymbol(sa, symbols);

        if (targetResolved is not null && symbols.IsStringLibraryName(targetResolved))
            return stringEmitter.EmitStaticCall(sa.MemberName, args, symbols, exprEmitter);

        if (targetResolved is not null && ModulePathHelper.ShortName(targetResolved) == "Math"
            && (!symbols.Libraries.TryGetValue(targetResolved, out var mathLib) || mathLib.Members.OfType<MemberMethodDecl>().All(m => m.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } })))
        {
            bool isIntArg = rawArgs.Count > 0 && typeInferrer.InferType(rawArgs[0], scope, symbols) == "int";
            return CSharpNumericEmitter.EmitStaticCallSafe(sa.MemberName, args, isIntArg);
        }

        if (targetResolved is not null && (symbols.IsRawArrayName(targetResolved) || symbols.IsRawArraysName(targetResolved)))
            return EmitRawArrayLibraryCall(sa.MemberName, ResolveStaticTypeArg(sa, symbols), args, symbols);

        if (symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib)
        {
            var method = symbols.GetResolvedCallTarget(call) ?? symbols.FindLibraryMethod(lib, sa.MemberName);
            return EmitStaticMethodCall(typeMapper.GetLibraryClassName(lib, symbols), sa, method, rawArgs, args, scope, symbols);
        }

        if (targetResolved is not null && symbols.Interfaces.TryGetValue(targetResolved, out var libIface) && libIface.IsLibrary)
        {
            var method = symbols.GetResolvedCallTarget(call) ?? symbols.FindMethod(targetResolved, sa.MemberName);
            return EmitStaticMethodCall(typeMapper.MapTypeName(targetResolved, symbols), sa, method, rawArgs, args, scope, symbols);
        }

        return $"{exprEmitter.Emit(sa.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}({string.Join(", ", args)})";
    }

    private string EmitUsedLibraryCall(
        string usedLibKey,
        string methodName,
        CallExpr call,
        IReadOnlyList<ShardType>? typeArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        if (symbols.IsStringLibraryName(usedLibKey))
            return stringEmitter.EmitStaticCall(methodName, args, symbols, exprEmitter);

        if (ModulePathHelper.ShortName(usedLibKey) == "Math"
            && (!symbols.Libraries.TryGetValue(usedLibKey, out var mathLib) || mathLib.Members.OfType<MemberMethodDecl>().All(m => m.Method.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } })))
        {
            bool isIntArg = call.Arguments.Count > 0 && typeInferrer.InferType(call.Arguments[0], scope, symbols) == "int";
            return CSharpNumericEmitter.EmitStaticCallSafe(methodName, args, isIntArg);
        }

        if (symbols.IsRawArrayName(usedLibKey) || symbols.IsRawArraysName(usedLibKey))
        {
            var elemType = typeArgs is [var firstArg, ..] ? firstArg : ShardType.Unknown;
            return EmitRawArrayLibraryCall(methodName, elemType, args, symbols);
        }

        if (symbols.Libraries.TryGetValue(usedLibKey, out var usedLib))
        {
            var method = symbols.GetResolvedCallTarget(call) ?? symbols.FindLibraryMethod(usedLib, methodName);
            return EmitLibraryStaticMethodCall(typeMapper.GetLibraryClassName(usedLib, symbols), methodName, typeArgs, method, call.Arguments, args, scope, symbols);
        }

        return $"{typeMapper.EscapeIdentifier(methodName)}({string.Join(", ", args)})";
    }

    private string EmitStaticMethodCall(
        string targetCs,
        StaticAccessExpr sa,
        FunctionDecl? method,
        IReadOnlyList<Expr> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        var typeArgs = symbols.GetStaticCallTypeArgs(sa)
            ?? sa.TypeArgs?.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
        return EmitLibraryStaticMethodCall(targetCs, sa.MemberName, typeArgs, method, rawArgs, args, scope, symbols);
    }

    private string EmitLibraryStaticMethodCall(
        string targetCs,
        string memberName,
        IReadOnlyList<ShardType>? typeArgs,
        FunctionDecl? method,
        IReadOnlyList<Expr> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        var typeMap = method?.TypeParams is { Count: > 0 } tp && typeArgs is { Count: > 0 }
            ? GenericTypeSubstitution.BuildTypeMap(tp, typeArgs)
            : null;
        string csMemberName = method is not null
            ? typeMapper.GetEmittedMethodNameOrEscaped(method, symbols)
            : typeMapper.EscapeIdentifier(memberName);
        return FormatMethodInvocation($"{targetCs}.{csMemberName}", method, method, rawArgs, args, typeArgs, typeMap, scope, symbols);
    }

    private string EmitRawArrayLibraryCall(string memberName, ShardType elemType, List<string> args, ISymbolTable symbols) =>
        memberName switch
        {
            "alloc" => $"new {typeMapper.MapShardType(elemType.WrapOptional(), symbols)}[{args[0]}]",
            "filled" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__FillArray<{typeMapper.MapShardType(elemType, symbols)}>({args[0]}, {args[1]})",
            "copy" => $"global::System.Array.Copy({args[0]}, {args[1]}, {args[2]}, {args[3]}, {args[4]})",
            _ => throw new NotSupportedException($"Unsupported RawArray::{memberName} method.")
        };

    private static ShardType ResolveStaticTypeArg(StaticAccessExpr sa, ISymbolTable symbols)
    {
        if (symbols.GetStaticCallTypeArgs(sa) is [var resolved, ..])
            return resolved;

        if (sa.TypeArgs is [TypeRefArg arg, ..])
            return ShardType.FromTypeRef(arg.Type, symbols);

        return ShardType.Unknown;
    }

    private static string? ResolveStaticTargetSymbol(StaticAccessExpr sa, ISymbolTable symbols) =>
        symbols.GetResolvedExprSymbol(sa.Target)
        ?? sa.Target switch
        {
            IdentifierExpr id => id.Name,
            QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            _ => null
        };

    private bool ShouldTrackCompilerCallArgs(CallExpr call, EmitterScope scope, ISymbolTable symbols)
    {
        if (!symbols.UsedAmbientKeys.Any(k => ModulePathHelper.ShortName(k) == "Compiler"))
            return false;

        if (CSharpExpressionEmitter.IsBuiltinPanicCall(call, scope, symbols))
            return false;

        if (symbols.GetExprType(call) is ShardType.NeverType or ShardType.ErrorVariantType)
            return false;

        if (call.Callee is MemberAccessExpr ma)
            return !IsCompilerTrackingExcludedMemberTarget(ma, scope, symbols);

        if (call.Callee is StaticAccessExpr sa)
        {
            string? targetResolved = ResolveStaticTargetSymbol(sa, symbols);
            if (targetResolved is not null && IsIntrinsicLibraryKey(targetResolved, symbols))
                return false;
        }

        if (call.Callee is IdentifierExpr or GenericRefExpr
            && symbols.GetResolvedUsedLibraryKey(call.Callee) is { } usedLibKey
            && IsIntrinsicLibraryKey(usedLibKey, symbols))
        {
            return false;
        }

        return true;
    }

    private bool IsCompilerTrackingExcludedMemberTarget(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols)
    {
        if (CSharpExpressionEmitter.IsErrorVariantMemberAccess(ma, scope, symbols))
            return true;

        string? targetType = typeInferrer.InferType(ma.Target, scope, symbols);
        return targetType == "string"
            || (targetType is not null && NumericTypes.IsNumeric(targetType))
            || (targetType is not null && symbols.IsRawArrayName(targetType))
            || (targetType is not null && ModulePathHelper.ShortName(targetType) == "Compiler");
    }

    private static bool IsIntrinsicLibraryKey(string key, ISymbolTable symbols) =>
        symbols.IsStringLibraryName(key)
        || ModulePathHelper.ShortName(key) == "Math"
        || symbols.IsRawArrayName(key)
        || symbols.IsRawArraysName(key);

    private string FormatCompilerStringArray(IEnumerable<string> items)
    {
        var list = items.ToList();
        if (list.Count == 0)
            return "global::System.Array.Empty<string>()";
        return $"new string[] {{ {string.Join(", ", list.Select(s => $"\"{typeMapper.EscapeStringLiteral(s)}\""))} }}";
    }

    private static string ExtractArgumentName(Expr arg) => arg switch
    {
        IdentifierExpr id => id.Name,
        ThisExpr => "this",
        QualifiedRefExpr qr => qr.Name,
        MemberAccessExpr ma => ma.MemberName,
        StaticAccessExpr sa => sa.MemberName,
        _ => ""
    };
}
