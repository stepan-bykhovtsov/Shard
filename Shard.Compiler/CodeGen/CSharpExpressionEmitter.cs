using System.Globalization;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpExpressionEmitter(ITypeMapper typeMapper) : IExpressionEmitter
{
    private static readonly HashSet<string> ComparisonOperators =
        ["==", "!=", "===", "!==", "<", "<=", ">", ">=", "&&", "||"];

    private readonly CSharpStringEmitter _stringEmitter = new();

    internal CSharpStatementEmitter? StatementEmitter { get; set; }
    internal IImplementationEmitter? ImplEmitter { get; set; }
    internal EmissionContext? ActiveContext { get; set; }

    public string Emit(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        EmitCore(expr, scope, symbols, allowNarrowing: true);

    internal string EmitUnnarrowed(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        EmitCore(expr, scope, symbols, allowNarrowing: false);

    public string? InferType(Expr expr, EmitterScope scope, ISymbolTable symbols)
    {
        if (symbols.GetExprType(expr) is { } recorded
            && recorded is not ShardType.UnknownType and not ShardType.NullType and not ShardType.NeverType
            && recorded.AsNonNullable().ToSymbolName() is { } symbolName)
        {
            return symbolName;
        }

        return expr switch
        {
            IntLiteralExpr => "int",
            DoubleLiteralExpr => "double",
            CharLiteralExpr => "char",
            BoolLiteralExpr => "bool",
            NullLiteralExpr => "null",
            StringLiteralExpr or InterpolatedStringExpr => "string",
            ImplRefExpr implRef => symbols.GetResolvedExprSymbol(implRef)
                ?? SymbolTable.ImplKey(implRef.ImplName, symbols.ResolveTypeRefName(implRef.InterfaceType)),
            AsExpr asExpr => symbols.ResolveTypeRefName(asExpr.TargetType),
            IsExpr => "bool",
            _ => InferCompoundType(expr, scope, symbols)
        };
    }

    public string ResolveCapabilityVar(string interfaceName, EmitterScope scope)
    {
        if (scope.FindProvider(interfaceName) is { } cap)
            return cap.CsVar;

        throw new InvalidOperationException($"Capability '{interfaceName}' is required but not available in current scope.");
    }

    internal static bool IsBuiltinPanicCall(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        expr is CallExpr { Callee: IdentifierExpr { Name: "panic" } fnId }
        && scope.LookupLocal("panic") is null
        && scope.LookupLocalFunction("panic") is null
        && !scope.Methods.ContainsKey("panic")
        && symbols.GetResolvedExprSymbol(fnId) is null
        && !symbols.Functions.ContainsKey("panic");

    internal static string EmitPanicException(string argCs) =>
        $"new ShardPanicException(((object?)({argCs}))?.ToString() ?? \"panic\")";

    internal static bool IsErrorVariantMemberAccess(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols)
    {
        if (ma.Target is QualifiedRefExpr qr)
        {
            string key = symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
            return symbols.Errors.ContainsKey(key);
        }

        if (ma.Target is IdentifierExpr errId && scope.LookupLocal(errId.Name) is null)
        {
            string key = symbols.GetResolvedExprSymbol(errId) ?? errId.Name;
            return symbols.Errors.ContainsKey(key);
        }

        return false;
    }

    internal string EmitIsTypePattern(Expr typeOrNull, ISymbolTable symbols) => typeOrNull switch
    {
        NullLiteralExpr => "null",
        QualifiedRefExpr qr => typeMapper.MapTypeName(
            symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            symbols),
        IdentifierExpr id => typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(id) ?? id.Name, symbols),
        MemberAccessExpr { Target: QualifiedRefExpr qErr } ma =>
            $"{typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(qErr) ?? ModulePathHelper.CanonicalName(qErr.Namespace, qErr.Name), symbols)}.{typeMapper.EscapeIdentifier(ma.MemberName)}",
        MemberAccessExpr { Target: IdentifierExpr errId } ma =>
            $"{typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(errId) ?? errId.Name, symbols)}.{typeMapper.EscapeIdentifier(ma.MemberName)}",
        _ => EmitCore(typeOrNull, new EmitterScope(), symbols, allowNarrowing: false)
    };

    internal string EmitCallWithArgs(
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
        QualifiedRefExpr qr => qr.Name,
        MemberAccessExpr ma => ma.MemberName,
        StaticAccessExpr sa => sa.MemberName,
        _ => ""
    };

    private static bool HasCompilerAmbientUsage(ISymbolTable symbols) =>
        symbols.UsedAmbientKeys.Any(k => ModulePathHelper.ShortName(k) == "Compiler");

    private bool ShouldTrackCompilerCallArgs(CallExpr call, EmitterScope scope, ISymbolTable symbols)
    {
        if (!HasCompilerAmbientUsage(symbols))
            return false;

        if (IsBuiltinPanicCall(call, scope, symbols))
            return false;

        var exprType = symbols.GetExprType(call);
        if (exprType is ShardType.NeverType or ShardType.ErrorVariantType)
            return false;

        if (call.Callee is MemberAccessExpr ma)
        {
            if (IsErrorVariantMemberAccess(ma, scope, symbols))
                return false;

            string? targetType = InferType(ma.Target, scope, symbols);
            if (targetType == "string")
                return false;
            if (targetType is not null && symbols.IsRawArrayName(targetType))
                return false;
            if (targetType is not null && ModulePathHelper.ShortName(targetType) == "Compiler")
                return false;
        }

        if (call.Callee is StaticAccessExpr sa)
        {
            string? targetResolved = symbols.GetResolvedExprSymbol(sa.Target)
                ?? sa.Target switch
                {
                    IdentifierExpr id => id.Name,
                    QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                    _ => null
                };
            if (targetResolved is not null
                && (symbols.IsStringLibraryName(targetResolved)
                    || symbols.IsRawArrayName(targetResolved)
                    || symbols.IsRawArraysName(targetResolved)))
            {
                return false;
            }
        }

        if (call.Callee is IdentifierExpr or GenericRefExpr
            && symbols.GetResolvedUsedLibraryKey(call.Callee) is { } usedLibKey
            && (symbols.IsStringLibraryName(usedLibKey)
                || symbols.IsRawArrayName(usedLibKey)
                || symbols.IsRawArraysName(usedLibKey)))
        {
            return false;
        }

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

        if (call.Callee is MemberAccessExpr errMa && IsErrorVariantMemberAccess(errMa, scope, symbols))
        {
            string errKey = errMa.Target switch
            {
                QualifiedRefExpr qr => symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                IdentifierExpr errId => symbols.GetResolvedExprSymbol(errId) ?? errId.Name,
                _ => ""
            };
            return $"new {typeMapper.MapTypeName(errKey, symbols)}.{typeMapper.EscapeIdentifier(errMa.MemberName)}({string.Join(", ", args)})";
        }

        if (call.Callee is IdentifierExpr && symbols.GetExprType(call) is ShardType.ErrorVariantType bareVariant)
            return $"new {typeMapper.MapTypeName(bareVariant.ErrorName, symbols)}.{typeMapper.EscapeIdentifier(bareVariant.VariantName)}({string.Join(", ", args)})";

        if (IsBuiltinPanicCall(call, scope, symbols))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ShardPanic<object>({(args.Count > 0 ? args[0] : "null")})";

        if (call.Callee is IdentifierExpr fnId)
        {
            var typeArgs = symbols.GetCallTypeArgs(call);
            var resolvedTarget = symbols.GetResolvedCallTarget(call);
            if (scope.LookupLocalFunction(fnId.Name) is { } localFn)
            {
                var targetDecl = resolvedTarget ?? localFn.Decl;
                string csLocal = symbols.GetLocalFunctionCsName(targetDecl) ?? localFn.CsName;
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols, overrideCsName: csLocal);
            }
            if (scope.Methods.TryGetValue(fnId.Name, out var methodDecl))
            {
                var targetDecl = resolvedTarget ?? methodDecl;
                string csMethod = typeMapper is CSharpTypeMapper tmMethod
                    ? tmMethod.GetEmittedMethodName(targetDecl, symbols)
                    : typeMapper.EscapeIdentifier(targetDecl.Name);
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols, overrideCsName: csMethod);
            }
            if (symbols.GetResolvedUsedLibraryKey(fnId) is { } usedLibKey)
                return EmitUsedLibraryCall(usedLibKey, fnId.Name, call, typeArgs, args, scope, symbols);
            string fnKey = symbols.GetResolvedExprSymbol(fnId) ?? fnId.Name;
            if (symbols.Functions.TryGetValue(fnKey, out var fnDecl))
            {
                var targetDecl = resolvedTarget ?? fnDecl;
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, scope.IsMemberScope ? "global::ShardApp.Program." : null, typeArgs, symbols, fnKey);
            }
        }

        if (call.Callee is QualifiedRefExpr qrCallee)
        {
            var typeArgs = symbols.GetCallTypeArgs(call);
            var resolvedTarget = symbols.GetResolvedCallTarget(call);
            string fnKey = symbols.GetResolvedExprSymbol(qrCallee) ?? ModulePathHelper.CanonicalName(qrCallee.Namespace, qrCallee.Name);
            if (symbols.Functions.TryGetValue(fnKey, out var fnDecl))
            {
                var targetDecl = resolvedTarget ?? fnDecl;
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, scope.IsMemberScope ? "global::ShardApp.Program." : null, typeArgs, symbols, fnKey);
            }
        }

        if (call.Callee is GenericRefExpr genRef)
        {
            var typeArgs = symbols.GetCallTypeArgs(call)
                ?? genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
            var resolvedTarget = symbols.GetResolvedCallTarget(call);
            if (genRef.Namespace is null && scope.LookupLocalFunction(genRef.Name) is { } localFn)
            {
                var targetDecl = resolvedTarget ?? localFn.Decl;
                string csLocal = symbols.GetLocalFunctionCsName(targetDecl) ?? localFn.CsName;
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols, overrideCsName: csLocal);
            }
            if (genRef.Namespace is null && scope.Methods.TryGetValue(genRef.Name, out var methodDecl))
            {
                var targetDecl = resolvedTarget ?? methodDecl;
                string csMethod = typeMapper is CSharpTypeMapper tmMethod
                    ? tmMethod.GetEmittedMethodName(targetDecl, symbols)
                    : typeMapper.EscapeIdentifier(targetDecl.Name);
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols, overrideCsName: csMethod);
            }
            if (genRef.Namespace is null && symbols.GetResolvedUsedLibraryKey(genRef) is { } usedLibKey)
                return EmitUsedLibraryCall(usedLibKey, genRef.Name, call, typeArgs, args, scope, symbols);
            string fnKey = symbols.GetResolvedExprSymbol(genRef)
                ?? (genRef.Namespace is not null ? ModulePathHelper.CanonicalName(genRef.Namespace, genRef.Name) : genRef.Name);
            if (symbols.Functions.TryGetValue(fnKey, out var fnDecl))
            {
                var targetDecl = resolvedTarget ?? fnDecl;
                return EmitFunctionCall(targetDecl, call.Arguments, args, scope, scope.IsMemberScope ? "global::ShardApp.Program." : null, typeArgs, symbols, fnKey);
            }
        }

        if (call.Callee is MemberAccessExpr ma)
            return EmitMemberCall(call, ma, loweredMemberTarget ?? Emit(ma.Target, scope, symbols), call.Arguments, args, scope, symbols);

        if (call.Callee is StaticAccessExpr sa)
            return EmitStaticCall(call, sa, call.Arguments, args, scope, symbols);

        return $"{Emit(call.Callee, scope, symbols)}({string.Join(", ", args)})";
    }

    internal static string MapBinaryOperator(string op) => op == "?:" ? "??" : op;

    private string EmitCore(Expr expr, EmitterScope scope, ISymbolTable symbols, bool allowNarrowing) => expr switch
    {
        IntLiteralExpr or DoubleLiteralExpr or CharLiteralExpr or BoolLiteralExpr or NullLiteralExpr or StringLiteralExpr
            => EmitLiteral(expr),
        InterpolatedStringExpr interp => EmitInterpolatedString(interp, scope, symbols),
        ArrayLiteralExpr arr => EmitArrayLiteralWithArgs(arr, [.. arr.Elements.Select(e => Emit(e, scope, symbols))], symbols),
        IdentifierExpr id => ResolveIdentifier(id, scope, symbols, allowNarrowing),
        QualifiedRefExpr qr => ResolveQualifiedRef(qr, scope, symbols),
        GenericRefExpr genRef => ResolveGenericRef(genRef, scope, symbols),
        ErrorVarExpr => scope.LookupLocal("error")?.CsExpression ?? "error",
        MemberAccessExpr ma => EmitMemberAccess(ma, scope, symbols),
        StaticAccessExpr sa => EmitStaticAccess(sa, scope, symbols),
        TypedObjectInitExpr init => EmitTypedObjectInit(init, scope, symbols),
        CallExpr call => EmitCallWithArgs(call, null, [.. call.Arguments.Select(a => Emit(a, scope, symbols))], scope, symbols),
        IndexExpr idx => EmitIndexWithArgs(idx, Emit(idx.Target, scope, symbols), Emit(idx.Index, scope, symbols), scope, symbols),
        LambdaExpr lambda => EmitLambda(lambda, scope, symbols, ActiveContext ?? new EmissionContext()),
        AnonImplExpr anon => EmitAnonImpl(anon, scope, symbols, ActiveContext ?? new EmissionContext()),
        IfExpr ifExpr => EmitInlineIfExpr(ifExpr, scope, symbols),
        _ => EmitOperatorExpr(expr, scope, symbols)
    };

    private string EmitInlineIfExpr(IfExpr ifExpr, EmitterScope scope, ISymbolTable symbols)
    {
        var resultType = symbols.GetExprType(ifExpr);
        string condCs = Emit(ifExpr.Condition, scope, symbols);
        string thenCs = FormatInlineIfBranch(ifExpr.ThenBranch, resultType, scope, symbols);
        string elseCs = FormatInlineIfBranch(ifExpr.ElseBranch, resultType, scope, symbols);
        return $"({condCs} ? {thenCs} : {elseCs})";
    }

    private string FormatInlineIfBranch(Expr branch, ShardType? resultType, EmitterScope scope, ISymbolTable symbols)
    {
        if (branch is NullLiteralExpr && resultType is not null && resultType is not ShardType.UnknownType)
        {
            string csType = typeMapper.MapShardType(resultType, symbols);
            return IsTypeParamNullableShard(resultType, symbols)
                ? $"{csType}.None"
                : $"(({csType})null)";
        }

        string branchCs = Emit(branch, scope, symbols);
        if (resultType is not null && resultType is not ShardType.UnknownType
            && symbols.GetExprType(branch) is { } branchType && branchType != resultType)
        {
            string targetCs = typeMapper.MapShardType(resultType, symbols);
            return $"(({targetCs})({branchCs}))";
        }
        return branchCs;
    }

    internal string EmitAnonImpl(
        AnonImplExpr anon,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        if (ImplEmitter is null)
            throw new InvalidOperationException("Implementation emitter is required to emit anonymous implementation expressions.");
        string capKey = ShardType.CapabilityKey(anon.InterfaceType, symbols);
        return ImplEmitter.EmitAnonymous(capKey, anon.Members, scope, symbols, context);
    }

    internal string EmitLambda(
        LambdaExpr lambda,
        EmitterScope scope,
        ISymbolTable symbols,
        EmissionContext context)
    {
        var fnType = symbols.GetExprType(lambda) as ShardType.FunctionType;
        var paramList = new List<string>(lambda.Parameters.Count);
        var lambdaScope = new EmitterScope(scope);
        var retType = fnType?.ReturnType ?? ShardType.Void;
        lambdaScope.CurrentReturnType = ExpressionTypeAnalyzer.TypeRefFromShardType(retType);

        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            string pName = lambda.Parameters[i];
            var pType = fnType is not null && i < fnType.ParamTypes.Count ? fnType.ParamTypes[i] : ShardType.Unknown;
            string csType = typeMapper.MapShardType(pType, symbols);
            string csName = typeMapper.EscapeIdentifier(pName);
            paramList.Add($"{csType} {csName}");
            lambdaScope.Locals[pName] = new LocalBinding(pType.ToSymbolName() ?? "unknown", csName);
        }

        var bodySb = new System.Text.StringBuilder();
        StatementEmitter?.EmitLambdaBody(bodySb, lambda, retType, lambdaScope, symbols, context, indent: 1);
        string bodyText = bodySb.ToString().TrimEnd('\r', '\n');
        return bodyText.Length == 0
            ? $"({string.Join(", ", paramList)}) => {{ }}"
            : $"({string.Join(", ", paramList)}) =>\n{{\n{bodyText}\n}}";
    }

    private string EmitLiteral(Expr expr) => expr switch
    {
        IntLiteralExpr i => i.Value.ToString(),
        DoubleLiteralExpr d => d.Value.ToString(CultureInfo.InvariantCulture),
        CharLiteralExpr c => $"'{EscapeCharLiteral(c.Value)}'",
        BoolLiteralExpr b => b.Value ? "true" : "false",
        NullLiteralExpr => "null",
        StringLiteralExpr s => $"\"{typeMapper.EscapeStringLiteral(s.Value)}\"",
        _ => throw new NotSupportedException($"Unsupported literal expression: {expr.GetType().Name}")
    };

    private string EmitMemberAccess(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols)
    {
        if (IsErrorVariantMemberAccess(ma, scope, symbols))
        {
            string errKey = ma.Target switch
            {
                QualifiedRefExpr qr => symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                IdentifierExpr errId => symbols.GetResolvedExprSymbol(errId) ?? errId.Name,
                _ => ""
            };
            return $"new {typeMapper.MapTypeName(errKey, symbols)}.{typeMapper.EscapeIdentifier(ma.MemberName)}()";
        }

        string accessCs = $"{Emit(ma.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(ma.MemberName)}";
        var targetShardType = symbols.GetExprType(ma.Target);
        if (targetShardType?.ToSymbolName() is string typeName
            && symbols.FindField(typeName, ma.MemberName) is { } field
            && BuildTargetTypeMap(targetShardType, symbols) is { Count: > 0 } typeMap)
        {
            return MaybeUnwrapOption(accessCs, field.Type, typeMap, symbols);
        }
        return accessCs;
    }

    private string EmitOperatorExpr(Expr expr, EmitterScope scope, ISymbolTable symbols) => expr switch
    {
        UnaryExpr un => $"{un.Operator}{Emit(un.Operand, scope, symbols)}",
        PostfixUnaryExpr post => EmitPostfixWithArgs(
            post,
            post.Operand is IdentifierExpr
                ? EmitUnnarrowed(post.Operand, scope, symbols)
                : post.Operand is IndexExpr postIdx && IsRawArrayTarget(postIdx.Target, scope, symbols)
                    ? $"({Emit(postIdx.Target, scope, symbols)})[{Emit(postIdx.Index, scope, symbols)}]"
                    : Emit(post.Operand, scope, symbols),
            symbols),
        BinaryExpr bin => EmitBinaryWithArgs(bin, Emit(bin.Left, scope, symbols), Emit(bin.Right, scope, symbols), scope, symbols),
        IsExpr isExpr when isExpr.TypeOrNull is NullLiteralExpr && IsTypeParamNullableShard(symbols.GetExprType(isExpr.Target), symbols)
            => $"{(isExpr.IsNegated ? "" : "!")}({EmitUnnarrowed(isExpr.Target, scope, symbols)}).HasValue",
        IsExpr isExpr => $"{EmitUnnarrowed(isExpr.Target, scope, symbols)} {(isExpr.IsNegated ? "is not" : "is")} {EmitIsTypePattern(isExpr.TypeOrNull, symbols)}",
        AsExpr asExpr => $"(({typeMapper.MapType(asExpr.TargetType, symbols)})({Emit(asExpr.Target, scope, symbols)}))",
        _ => throw new NotSupportedException($"Unsupported expression in emitter: {expr.GetType().Name}")
    };

    internal bool IsRawArrayTarget(Expr target, EmitterScope scope, ISymbolTable symbols) =>
        (symbols.GetExprType(target)?.AsNonNullable().ToSymbolName() ?? InferType(target, scope, symbols)) is { } typeName
        && symbols.IsRawArrayName(typeName);

    internal string EmitPostfixWithArgs(PostfixUnaryExpr post, string operandCs, ISymbolTable symbols)
    {
        if (post.Operator == "!")
            return EmitUnwrapNotNull(operandCs, symbols.GetExprType(post.Operand), symbols);

        if (post.Operator == "!!")
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOk({operandCs})";

        return $"{operandCs}{post.Operator}";
    }

    internal static string EmitUnwrapNotNull(string csExpr, ShardType? operandType, ISymbolTable symbols)
    {
        if (IsTypeParamNullableShard(operandType, symbols))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapNotNullOption({csExpr})";

        if (operandType?.AsNonNullable() is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapNotNullVal({csExpr})";

        return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapNotNullRef({csExpr})";
    }

    internal string EmitIndexWithArgs(IndexExpr idx, string targetCs, string indexCs, EmitterScope scope, ISymbolTable symbols)
    {
        if (IsRawArrayTarget(idx.Target, scope, symbols))
            return $"({targetCs})[{indexCs}]";

        return EmitResolvedMemberCall(null, idx.Target, targetCs, "get", [idx.Index], [indexCs], scope, symbols);
    }

    internal string EmitIndexUnwrappedGet(IndexExpr idx, string targetCs, string indexCs, EmitterScope scope, ISymbolTable symbols)
    {
        string rawGet = EmitIndexWithArgs(idx, targetCs, indexCs, scope, symbols);
        var getType = symbols.GetExprType(idx) ?? ResolveIndexGetReturnType(idx, scope, symbols);
        if (getType is null || !getType.IsNullableType)
            return rawGet;
        return EmitUnwrapNotNull(rawGet, getType, symbols);
    }

    private ShardType? ResolveIndexGetReturnType(IndexExpr idx, EmitterScope scope, ISymbolTable symbols)
    {
        string? targetType = InferType(idx.Target, scope, symbols);
        var targetShardType = symbols.GetExprType(idx.Target);
        if (targetType is not null && scope.TypeParams.FirstOrDefault(tp => tp.Name == targetType)?.Constraint is { } constraint)
        {
            targetType = symbols.ResolveTypeRefName(constraint);
            targetShardType = ShardType.FromTypeRef(constraint, symbols);
        }
        var getMethod = targetType is not null ? symbols.FindMethod(targetType, "get") : null;
        if (getMethod is null)
            return null;
        var ret = ShardType.FromTypeRef(getMethod.ReturnType, symbols);
        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(targetShardType, symbols, getMethod.Name);
        return typeMap is not null ? GenericTypeSubstitution.Substitute(ret, typeMap) : ret;
    }

    internal string EmitIndexSetCall(
        IndexExpr idx,
        string targetCs,
        string indexCs,
        string valueCs,
        Expr? rawValue,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        if (IsRawArrayTarget(idx.Target, scope, symbols))
            return $"({targetCs})[{indexCs}] = {valueCs}";

        return EmitResolvedMemberCall(null, idx.Target, targetCs, "set", [idx.Index, rawValue], [indexCs, valueCs], scope, symbols);
    }

    internal string EmitBinaryWithArgs(
        BinaryExpr bin,
        string leftCs,
        string rightCs,
        EmitterScope scope,
        ISymbolTable symbols)
    {
        if (bin.Operator is "===" or "!==")
        {
            string eq = $"global::System.Object.ReferenceEquals({leftCs}, {rightCs})";
            return bin.Operator == "===" ? eq : $"!{eq}";
        }

        if (bin.Operator is "==" or "!=")
        {
            if (bin.Left is NullLiteralExpr || bin.Right is NullLiteralExpr)
            {
                var leftT = symbols.GetExprType(bin.Left);
                var rightT = symbols.GetExprType(bin.Right);
                if (IsTypeParamNullableShard(leftT, symbols) || IsTypeParamNullableShard(rightT, symbols))
                {
                    if (bin.Left is NullLiteralExpr && bin.Right is NullLiteralExpr)
                        return bin.Operator == "==" ? "true" : "false";
                    string optCs = bin.Left is NullLiteralExpr ? rightCs : leftCs;
                    return bin.Operator == "==" ? $"!({optCs}).HasValue" : $"({optCs}).HasValue";
                }
            }

            if (symbols.GetEqualityResolution(bin) is { } eqRes)
            {
                string capVar = ResolveCapabilityVar(eqRes.CapabilityKey, scope);
                var leftType = symbols.GetExprType(bin.Left);
                var rightType = symbols.GetExprType(bin.Right);
                bool anyNullable = (leftType?.IsNullableType ?? false) || (rightType?.IsNullableType ?? false);
                string eqCall;
                if (anyNullable)
                {
                    if (IsTypeParamNullableShard(leftType, symbols) || IsTypeParamNullableShard(rightType, symbols))
                        eqCall = $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__EqNullableOption({leftCs}, {rightCs}, {capVar}.eq)";
                    else if (eqRes.OperandType is ShardType.NamedType n && CSharpTypeMapper.IsValueTypeName(n.Name))
                        eqCall = $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__EqNullableVal({leftCs}, {rightCs}, {capVar}.eq)";
                    else
                        eqCall = $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__EqNullableRef({leftCs}, {rightCs}, {capVar}.eq)";
                }
                else
                {
                    eqCall = $"{capVar}.eq({leftCs}, {rightCs})";
                }
                return bin.Operator == "==" ? eqCall : $"!({eqCall})";
            }
        }

        return $"({leftCs} {MapBinaryOperator(bin.Operator)} {rightCs})";
    }

    private string? InferCompoundType(Expr expr, EmitterScope scope, ISymbolTable symbols) => expr switch
    {
        IdentifierExpr id => InferIdentifierType(id, scope, symbols),
        QualifiedRefExpr qr => symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
        GenericRefExpr gen => symbols.GetResolvedExprSymbol(gen) ?? gen.Name,
        AnonImplExpr anon => symbols.ResolveTypeRefName(anon.InterfaceType),
        ArrayLiteralExpr arr => symbols.GetExprType(arr)?.AsNonNullable().ToSymbolName(),
        ErrorVarExpr => scope.LookupLocal("error")?.TypeName,
        MemberAccessExpr ma => InferMemberType(ma, scope, symbols),
        StaticAccessExpr sa => symbols.GetExprType(sa)?.ToSymbolName(),
        CallExpr call => InferCallType(call, scope, symbols),
        UnaryExpr un => un.Operator == "!" ? "bool" : InferType(un.Operand, scope, symbols),
        PostfixUnaryExpr post => InferType(post.Operand, scope, symbols),
        BinaryExpr bin => InferBinaryType(bin, scope, symbols),
        OrElseExpr oe => symbols.GetOrElseResolution(oe)?.ValueType.ToSymbolName(),
        BlockExpr be => be.ResultExpr is not null ? InferType(be.ResultExpr, scope, symbols) : "void",
        IfExpr ie => InferType(ie.ThenBranch, scope, symbols) ?? InferType(ie.ElseBranch, scope, symbols),
        _ => null
    };

    private static string? InferIdentifierType(IdentifierExpr id, EmitterScope scope, ISymbolTable symbols)
    {
        if (scope.LookupLocal(id.Name) is { } binding)
            return binding.TypeName;
        string key = symbols.GetResolvedExprSymbol(id) ?? id.Name;
        return scope.FindProvider(key) is not null ? key : null;
    }

    private string? InferMemberType(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols)
    {
        string? targetType = InferType(ma.Target, scope, symbols);
        return targetType is not null ? symbols.ResolveMemberType(targetType, ma.MemberName) : null;
    }

    internal static string FormatInterpolatedExpr(string csExpr) =>
        csExpr.Contains(':') ? $"{{({csExpr})}}" : $"{{{csExpr}}}";

    internal string EmitArrayLiteralWithArgs(ArrayLiteralExpr arr, List<string> elemCsList, ISymbolTable symbols)
    {
        var elemShard = (symbols.GetExprType(arr)?.AsNonNullable() as ShardType.NamedType)?.TypeArgs?.FirstOrDefault() ?? ShardType.Unknown;
        string csElemType = typeMapper.MapShardType(elemShard, symbols);
        if (elemCsList.Count == 0)
            return $"new {csElemType}[0]";

        bool isOptionElem = IsTypeParamNullableShard(elemShard, symbols);
        var items = new List<string>(elemCsList.Count);
        for (int i = 0; i < elemCsList.Count; i++)
        {
            string itemCs = isOptionElem && arr.Elements[i] is NullLiteralExpr
                ? $"{csElemType}.None"
                : elemCsList[i];
            items.Add(itemCs);
        }
        return $"new {csElemType}[] {{ {string.Join(", ", items)} }}";
    }

    private string EmitInterpolatedString(InterpolatedStringExpr interp, EmitterScope scope, ISymbolTable symbols) =>
        "$\"" + string.Concat(interp.Parts.Select(p => p switch
        {
            TextPart t => typeMapper.EscapeStringLiteral(t.Text).Replace("{", "{{").Replace("}", "}}"),
            ExprPart e => FormatInterpolatedExpr(Emit(e.Expression, scope, symbols)),
            _ => ""
        })) + "\"";

    private string EmitTypedObjectInit(TypedObjectInitExpr init, EmitterScope scope, ISymbolTable symbols)
    {
        string typeCs = init.TypeTarget switch
        {
            IdentifierExpr id => typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(id) ?? id.Name, symbols),
            QualifiedRefExpr qr => typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name), symbols),
            GenericRefExpr gen => $"{typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(gen) ?? gen.Name, symbols)}<{string.Join(", ", gen.TypeArgs.OfType<TypeRefArg>().Select(a => typeMapper.MapType(a.Type, symbols)))}>",
            _ => "object"
        };
        var targetType = symbols.GetExprType(init);
        var typeMap = BuildTargetTypeMap(targetType, symbols);
        string? dataName = targetType?.ToSymbolName();
        var fields = init.Fields.Select(f =>
        {
            string valCs = Emit(f.Value, scope, symbols);
            if (dataName is not null && typeMap is { Count: > 0 } && symbols.FindField(dataName, f.Field) is { } fieldDecl)
                valCs = ConvertOptionValue(fieldDecl.Type, f.Value, valCs, typeMap, symbols);
            return $"{typeMapper.EscapeIdentifier(f.Field)} = {valCs}";
        });
        return $"new {typeCs} {{ {string.Join(", ", fields)} }}";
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
        var convertedArgs = ConvertOptionArguments(fnDecl.Parameters, rawArgs, args, typeMap, symbols);
        AppendCapabilityArgs(fnDecl.WithCapabilities, convertedArgs, scope, symbols, typeMap);
        string typeArgSuffix = typeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", typeArgs.Select(t => typeMapper.MapShardType(t, symbols)))}>"
            : "";
        string csFnName = overrideCsName
            ?? (canonicalFnKey is not null
                ? (typeMapper is CSharpTypeMapper tmFn
                    ? tmFn.GetEmittedTopLevelFunctionName(fnDecl, canonicalFnKey, symbols)
                    : typeMapper.MapFunctionName(canonicalFnKey))
                : (typeMapper is CSharpTypeMapper tmMethod
                    ? tmMethod.GetEmittedMethodName(fnDecl, symbols)
                    : typeMapper.EscapeIdentifier(fnDecl.Name)));
        string callCs = $"{qualifier}{csFnName}{typeArgSuffix}({string.Join(", ", convertedArgs)})";
        return typeMap is { Count: > 0 }
            ? MaybeUnwrapOption(callCs, fnDecl.ReturnType, typeMap, symbols)
            : callCs;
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
        string? targetType = InferType(ma.Target, scope, symbols);
        if (targetType == "string")
            return _stringEmitter.EmitInstanceCall(targetCs, ma.MemberName, args);

        if (targetType is not null && symbols.IsRawArrayName(targetType))
            return EmitRawArrayCall(ma.Target, targetCs, ma.MemberName, rawArgs, args, symbols);

        return EmitResolvedMemberCall(call, ma.Target, targetCs, ma.MemberName, rawArgs, args, scope, symbols);
    }

    internal string FormatZeroArgMemberCall(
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

    private string EmitResolvedMemberCall(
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
            InferType(targetExpr, scope, symbols),
            symbols.GetExprType(targetExpr),
            memberName,
            rawArgs,
            args,
            scope,
            symbols);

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
        if (targetType is not null && scope.TypeParams.FirstOrDefault(tp => tp.Name == targetType)?.Constraint is { } constraint)
        {
            targetType = symbols.ResolveTypeRefName(constraint);
            targetShardType = ShardType.FromTypeRef(constraint, symbols);
        }

        FunctionDecl? method = (call is not null ? symbols.GetResolvedCallTarget(call) : null)
            ?? (targetType is not null ? symbols.FindMethod(targetType, memberName) : null);
        FunctionDecl? contractMethod = method;
        ShardType? mapTarget = targetShardType;
        if (targetShardType is ShardType.ImplType implTarget && method is not null)
        {
            var implIfaceTarget = ShardType.FromTypeRef(
                symbols.Implementations.GetValueOrDefault(SymbolTable.ImplKey(implTarget.ImplName, implTarget.InterfaceName))?.InterfaceType
                    ?? new TypeRef(implTarget.InterfaceName, []),
                symbols);
            if (symbols.GetAllInterfaceMethods(implTarget.InterfaceName)
                    .FirstOrDefault(m => OverloadResolver.MatchesInterfaceContractForTarget(method, m, implIfaceTarget, symbols)) is { } ifaceMethod)
            {
                contractMethod = ifaceMethod;
                if (symbols.Implementations.TryGetValue(SymbolTable.ImplKey(implTarget.ImplName, implTarget.InterfaceName), out var implDecl)
                    && (implDecl.TypeParams is null or { Count: 0 }))
                {
                    mapTarget = ShardType.FromTypeRef(implDecl.InterfaceType, symbols);
                }
            }
        }

        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(mapTarget, symbols, contractMethod?.Name, contractMethod);
        var methodTypeArgs = call is not null ? symbols.GetCallTypeArgs(call) : null;
        if (methodTypeArgs is { Count: > 0 } && contractMethod?.TypeParams is { Count: > 0 } mTp)
        {
            typeMap = typeMap is not null ? new Dictionary<string, ShardType>(typeMap) : new Dictionary<string, ShardType>();
            for (int i = 0; i < Math.Min(mTp.Count, methodTypeArgs.Count); i++)
                typeMap[mTp[i].Name] = methodTypeArgs[i];
        }

        var convertedArgs = args;
        if (contractMethod is not null)
        {
            convertedArgs = ConvertOptionArguments(contractMethod.Parameters, rawArgs, args, typeMap, symbols);
            AppendCapabilityArgs((method ?? contractMethod).WithCapabilities, convertedArgs, scope, symbols, typeMap);
        }

        string csMemberName = method is not null && typeMapper is CSharpTypeMapper tmMember
            ? tmMember.GetEmittedMethodName(method, symbols)
            : typeMapper.EscapeIdentifier(memberName);
        string typeArgSuffix = methodTypeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", methodTypeArgs.Select(t => typeMapper.MapShardType(t, symbols)))}>"
            : "";
        string callCs = $"{targetCs}.{csMemberName}{typeArgSuffix}({string.Join(", ", convertedArgs)})";
        return contractMethod is not null && typeMap is { Count: > 0 }
            ? MaybeUnwrapOption(callCs, contractMethod.ReturnType, typeMap, symbols)
            : callCs;
    }

    internal static bool IsTypeParamNullableRef(TypeRef? typeRef, ISymbolTable symbols) =>
        typeRef is { IsNullable: true, TypeArgs.Count: 0 } && !symbols.IsKnownType(symbols.ResolveTypeRefName(typeRef));

    internal static bool IsTypeParamNullableShard(ShardType? type, ISymbolTable symbols) =>
        type is ShardType.NamedType { IsNullable: true, TypeArgs: null or { Count: 0 } } n && !symbols.IsKnownType(n.Name);

    private static IReadOnlyDictionary<string, ShardType>? BuildTargetTypeMap(ShardType? targetType, ISymbolTable symbols) =>
        GenericTypeSubstitution.BuildMemberTypeMap(targetType, symbols);

    private string MaybeUnwrapOption(
        string csExpr,
        TypeRef? unsubstitutedType,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols)
    {
        if (!IsTypeParamNullableRef(unsubstitutedType, symbols))
            return csExpr;
        if (!typeMap.TryGetValue(unsubstitutedType!.Name, out var boundType))
            return csExpr;
        if (boundType is ShardType.NamedType bn && !symbols.IsKnownType(bn.Name))
            return csExpr;

        if (boundType.IsNullableType)
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionIdentity({csExpr})";
        if (boundType is ShardType.NamedType v && CSharpTypeMapper.IsValueTypeName(v.Name))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionVal({csExpr})";
        return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__UnwrapOptionRef({csExpr})";
    }

    private List<string> ConvertOptionArguments(
        IReadOnlyList<Parameter> parameters,
        IReadOnlyList<Expr?> rawArgs,
        List<string> args,
        IReadOnlyDictionary<string, ShardType>? typeMap,
        ISymbolTable symbols)
    {
        var result = new List<string>(args);
        if (typeMap is null || typeMap.Count == 0)
            return result;

        int count = Math.Min(parameters.Count, Math.Min(rawArgs.Count, result.Count));
        for (int i = 0; i < count; i++)
            result[i] = ConvertOptionValue(parameters[i].Type, rawArgs[i], result[i], typeMap, symbols);
        return result;
    }

    private string ConvertOptionValue(
        TypeRef targetType,
        Expr? rawArg,
        string csArg,
        IReadOnlyDictionary<string, ShardType> typeMap,
        ISymbolTable symbols)
    {
        if (!IsTypeParamNullableRef(targetType, symbols))
            return csArg;
        if (!typeMap.TryGetValue(targetType.Name, out var boundType))
            return csArg;
        if (boundType is ShardType.NamedType bn && !symbols.IsKnownType(bn.Name))
            return csArg;

        string boundCs = typeMapper.MapShardType(boundType, symbols);
        if (rawArg is NullLiteralExpr)
            return $"ShardOption<{boundCs}>.None";

        var argShard = rawArg is not null ? symbols.GetExprType(rawArg) : null;
        if (argShard is not null && argShard.IsNullableType && !boundType.IsNullableType)
        {
            return boundType is ShardType.NamedType v && CSharpTypeMapper.IsValueTypeName(v.Name)
                ? $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionVal({csArg})"
                : $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ToOptionRef({csArg})";
        }

        return $"ShardOption<{boundCs}>.Some({csArg})";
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
            && IsTypeParamNullableShard(elemType, symbols))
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

    private string EmitStaticAccess(StaticAccessExpr sa, EmitterScope scope, ISymbolTable symbols)
    {
        if (symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib)
            return $"{typeMapper.GetLibraryClassName(lib, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}";

        return $"{Emit(sa.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}";
    }

    private string EmitStaticCall(CallExpr call, StaticAccessExpr sa, IReadOnlyList<Expr> rawArgs, List<string> args, EmitterScope scope, ISymbolTable symbols)
    {
        string? targetResolved = symbols.GetResolvedExprSymbol(sa.Target)
            ?? sa.Target switch
            {
                IdentifierExpr id => id.Name,
                QualifiedRefExpr qr => ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
                _ => null
            };

        if (targetResolved is not null && symbols.IsStringLibraryName(targetResolved))
            return _stringEmitter.EmitStaticCall(sa.MemberName, args);

        if (targetResolved is not null && (symbols.IsRawArrayName(targetResolved) || symbols.IsRawArraysName(targetResolved)))
            return EmitRawArraysCall(sa, args, symbols);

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

        return $"{Emit(sa.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}({string.Join(", ", args)})";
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
            return _stringEmitter.EmitStaticCall(methodName, args);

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
        var convertedArgs = method is not null
            ? ConvertOptionArguments(method.Parameters, rawArgs, args, typeMap, symbols)
            : args;
        if (method is not null)
            AppendCapabilityArgs(method.WithCapabilities, convertedArgs, scope, symbols, typeMap);

        string typeArgSuffix = typeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", typeArgs.Select(t => typeMapper.MapShardType(t, symbols)))}>"
            : "";
        string csMemberName = method is not null && typeMapper is CSharpTypeMapper tmMethod
            ? tmMethod.GetEmittedMethodName(method, symbols)
            : typeMapper.EscapeIdentifier(memberName);
        string callCs = $"{targetCs}.{csMemberName}{typeArgSuffix}({string.Join(", ", convertedArgs)})";
        return method is not null && typeMap is { Count: > 0 }
            ? MaybeUnwrapOption(callCs, method.ReturnType, typeMap, symbols)
            : callCs;
    }

    private string EmitRawArraysCall(StaticAccessExpr sa, List<string> args, ISymbolTable symbols) =>
        EmitRawArrayLibraryCall(sa.MemberName, ResolveStaticTypeArg(sa, symbols), args, symbols);

    private string EmitRawArrayLibraryCall(string memberName, ShardType elemType, List<string> args, ISymbolTable symbols) =>
        memberName switch
        {
            "alloc" => $"new {typeMapper.MapShardType(elemType.AsNullable(), symbols)}[{args[0]}]",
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

    private string ResolveGenericRef(GenericRefExpr genRef, EmitterScope scope, ISymbolTable symbols)
    {
        var typeArgs = genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
        string baseName = symbols.GetResolvedExprSymbol(genRef)
            ?? (genRef.Namespace is not null ? ModulePathHelper.CanonicalName(genRef.Namespace, genRef.Name) : genRef.Name);
        string capKey = ShardType.Named(baseName, typeArgs: typeArgs).ToCapabilityKey();
        if (scope.FindProvider(capKey) is { } cap)
            return cap.CsVar;

        throw new InvalidOperationException($"Capability '{capKey}' is not available in the current scope.");
    }

    private void AppendCapabilityArgs(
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

            if (capType is ShardType.NamedType { Name: var eqName, TypeArgs: [ShardType innerArg] }
                && ModulePathHelper.ShortName(eqName) == "Eq"
                && innerArg.IsNullableType
                && innerArg.AsNonNullable() is ShardType.NamedType innerNamed)
            {
                string baseKey = $"{eqName}<{innerNamed.ToCapabilityKey()}>";
                string capVar = ResolveCapabilityVar(baseKey, scope);
                string nonNullCs = typeMapper.MapShardType(innerNamed, symbols);
                if (innerNamed.Name is "int" or "double" or "bool" or "char" || CSharpTypeMapper.IsValueTypeName(innerNamed.Name))
                    args.Add($"new __NullableEqVal<{nonNullCs}>({capVar})");
                else
                    args.Add($"new __NullableEqRef<{nonNullCs}>({capVar})");
                continue;
            }

            args.Add(ResolveCapabilityVar(capKey, scope));
        }
    }

    private static string EscapeCharLiteral(char value) => value switch
    {
        '\\' => "\\\\",
        '\'' => "\\'",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        '\0' => "\\0",
        _ => value.ToString()
    };

    private string ResolveQualifiedRef(QualifiedRefExpr qr, EmitterScope scope, ISymbolTable symbols)
    {
        string key = symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
        if (scope.FindProvider(key) is { } cap)
            return cap.CsVar;

        if (symbols.Errors.TryGetValue(key, out var errDecl) && errDecl.Variants.Count == 0)
            return $"new {typeMapper.MapTypeName(key, symbols)}()";

        if (symbols.Interfaces.ContainsKey(key))
            throw new InvalidOperationException($"Capability '{key}' is not available in the current scope.");

        return typeMapper.MapTypeName(key, symbols);
    }

    private string ResolveIdentifier(IdentifierExpr id, EmitterScope scope, ISymbolTable symbols, bool allowNarrowing)
    {
        if (scope.LookupLocal(id.Name) is { } binding)
            return allowNarrowing ? ApplyNarrowing(id, binding.CsExpression, symbols) : binding.CsExpression;

        string key = symbols.GetResolvedExprSymbol(id) ?? id.Name;
        if (scope.FindProvider(key) is { } cap)
            return cap.CsVar;

        if (symbols.Errors.TryGetValue(key, out var errDecl) && errDecl.Variants.Count == 0)
            return $"new {typeMapper.MapTypeName(key, symbols)}()";

        if (symbols.GetExprType(id) is ShardType.ErrorVariantType bareVariant)
            return $"new {typeMapper.MapTypeName(bareVariant.ErrorName, symbols)}.{typeMapper.EscapeIdentifier(bareVariant.VariantName)}()";

        if (symbols.Interfaces.ContainsKey(key))
            throw new InvalidOperationException($"Capability '{key}' is not available in the current scope.");

        return typeMapper.EscapeIdentifier(id.Name);
    }

    private string ApplyNarrowing(IdentifierExpr id, string csExpr, ISymbolTable symbols) =>
        symbols.GetNarrowedType(id) switch
        {
            ShardType.NamedType n when !n.IsNullable && (CSharpTypeMapper.IsValueTypeName(n.Name) || !symbols.IsKnownType(n.Name)) => $"({csExpr}).Value",
            ShardType.NamedType n when !n.IsNullable => $"{csExpr}!",
            ShardType.ImplType i when !i.IsNullable => $"{csExpr}!",
            ShardType.ErrorVariantType ev => $"(({typeMapper.MapTypeName(ev.ErrorName, symbols)}.{typeMapper.EscapeIdentifier(ev.VariantName)}){csExpr})",
            _ => csExpr
        };

    private string? InferCallType(CallExpr call, EmitterScope scope, ISymbolTable symbols)
    {
        if (symbols.GetResolvedCallTarget(call) is { } resolvedTarget)
            return resolvedTarget.ReturnType is not null ? symbols.ResolveTypeRefName(resolvedTarget.ReturnType) : "void";

        return call.Callee switch
    {
        IdentifierExpr id when scope.Methods.TryGetValue(id.Name, out var m)
            => m.ReturnType is not null ? symbols.ResolveTypeRefName(m.ReturnType) : "void",
        IdentifierExpr id when symbols.Functions.TryGetValue(symbols.GetResolvedExprSymbol(id) ?? id.Name, out var fn)
            => fn.ReturnType is not null ? symbols.ResolveTypeRefName(fn.ReturnType) : "void",
        QualifiedRefExpr qr when symbols.Functions.TryGetValue(symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name), out var qfn)
            => qfn.ReturnType is not null ? symbols.ResolveTypeRefName(qfn.ReturnType) : "void",
        MemberAccessExpr ma => InferType(ma.Target, scope, symbols) is string targetType
            ? symbols.FindMethod(targetType, ma.MemberName) is { } method
                ? (method.ReturnType is not null ? symbols.ResolveTypeRefName(method.ReturnType) : "void")
                : null
            : null,
        StaticAccessExpr sa when symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib
            => symbols.FindLibraryMethod(lib, sa.MemberName)?.ReturnType is { } libRet
                ? symbols.ResolveTypeRefName(libRet)
                : "void",
        _ => InferType(call.Callee, scope, symbols)
    };
    }

    private string? InferBinaryType(BinaryExpr bin, EmitterScope scope, ISymbolTable symbols)
    {
        if (ComparisonOperators.Contains(bin.Operator))
            return "bool";

        string? leftType = InferType(bin.Left, scope, symbols);
        string? rightType = InferType(bin.Right, scope, symbols);

        if (bin.Operator == "?:")
            return leftType is not null && leftType != "null" ? leftType : rightType;

        if (leftType == "double" || rightType == "double")
            return "double";

        return leftType ?? rightType;
    }
}
