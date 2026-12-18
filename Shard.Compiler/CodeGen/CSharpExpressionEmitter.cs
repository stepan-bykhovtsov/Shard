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
            ImplRefExpr implRef => SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name),
            AsExpr asExpr => asExpr.TargetType.Name,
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
        expr is CallExpr { Callee: IdentifierExpr { Name: "panic" } }
        && scope.LookupLocal("panic") is null
        && !scope.Methods.ContainsKey("panic")
        && !symbols.Functions.ContainsKey("panic");

    internal static string EmitPanicException(string argCs) =>
        $"new ShardPanicException(((object?)({argCs}))?.ToString() ?? \"panic\")";

    internal static bool IsErrorVariantMemberAccess(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols) =>
        ma.Target is IdentifierExpr errId
        && scope.LookupLocal(errId.Name) is null
        && symbols.Errors.ContainsKey(errId.Name);

    internal string EmitIsTypePattern(Expr typeOrNull, ISymbolTable symbols) => typeOrNull switch
    {
        NullLiteralExpr => "null",
        IdentifierExpr id => typeMapper.MapTypeName(id.Name, symbols),
        MemberAccessExpr { Target: IdentifierExpr errId } ma
            => $"{typeMapper.EscapeIdentifier(errId.Name)}.{typeMapper.EscapeIdentifier(ma.MemberName)}",
        _ => EmitCore(typeOrNull, new EmitterScope(), symbols, allowNarrowing: false)
    };

    internal string EmitCallWithArgs(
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
            var errId = (IdentifierExpr)errMa.Target;
            return $"new {typeMapper.EscapeIdentifier(errId.Name)}.{typeMapper.EscapeIdentifier(errMa.MemberName)}({string.Join(", ", args)})";
        }

        if (call.Callee is IdentifierExpr && symbols.GetExprType(call) is ShardType.ErrorVariantType bareVariant)
            return $"new {typeMapper.EscapeIdentifier(bareVariant.ErrorName)}.{typeMapper.EscapeIdentifier(bareVariant.VariantName)}({string.Join(", ", args)})";

        if (IsBuiltinPanicCall(call, scope, symbols))
            return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__ShardPanic<object>({(args.Count > 0 ? args[0] : "null")})";

        if (call.Callee is IdentifierExpr fnId)
        {
            var typeArgs = symbols.GetCallTypeArgs(call);
            if (scope.Methods.TryGetValue(fnId.Name, out var methodDecl))
                return EmitFunctionCall(methodDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols);
            if (symbols.Functions.TryGetValue(fnId.Name, out var fnDecl))
                return EmitFunctionCall(fnDecl, call.Arguments, args, scope, scope.IsMemberScope ? "global::ShardApp.Program." : null, typeArgs, symbols);
        }

        if (call.Callee is GenericRefExpr genRef)
        {
            var typeArgs = symbols.GetCallTypeArgs(call)
                ?? genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
            if (scope.Methods.TryGetValue(genRef.Name, out var methodDecl))
                return EmitFunctionCall(methodDecl, call.Arguments, args, scope, qualifier: null, typeArgs, symbols);
            if (symbols.Functions.TryGetValue(genRef.Name, out var fnDecl))
                return EmitFunctionCall(fnDecl, call.Arguments, args, scope, scope.IsMemberScope ? "global::ShardApp.Program." : null, typeArgs, symbols);
        }

        if (call.Callee is MemberAccessExpr ma)
            return EmitMemberCall(ma, loweredMemberTarget ?? Emit(ma.Target, scope, symbols), call.Arguments, args, scope, symbols);

        if (call.Callee is StaticAccessExpr sa)
            return EmitStaticCall(sa, call.Arguments, args, scope, symbols);

        return $"{Emit(call.Callee, scope, symbols)}({string.Join(", ", args)})";
    }

    internal static string MapBinaryOperator(string op) => op == "?:" ? "??" : op;

    private string EmitCore(Expr expr, EmitterScope scope, ISymbolTable symbols, bool allowNarrowing) => expr switch
    {
        IntLiteralExpr or DoubleLiteralExpr or CharLiteralExpr or BoolLiteralExpr or NullLiteralExpr or StringLiteralExpr
            => EmitLiteral(expr),
        InterpolatedStringExpr interp => EmitInterpolatedString(interp, scope, symbols),
        IdentifierExpr id => ResolveIdentifier(id, scope, symbols, allowNarrowing),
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
            var errId = (IdentifierExpr)ma.Target;
            return $"new {typeMapper.EscapeIdentifier(errId.Name)}.{typeMapper.EscapeIdentifier(ma.MemberName)}()";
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
        (symbols.GetExprType(target)?.AsNonNullable().ToSymbolName() ?? InferType(target, scope, symbols)) == "RawArray";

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

        return EmitResolvedMemberCall(idx.Target, targetCs, "get", [idx.Index], [indexCs], scope, symbols);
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
            targetType = constraint.Name;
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

        return EmitResolvedMemberCall(idx.Target, targetCs, "set", [idx.Index, rawValue], [indexCs, valueCs], scope, symbols);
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
        IdentifierExpr id => InferIdentifierType(id.Name, scope),
        GenericRefExpr gen => gen.Name,
        AnonImplExpr anon => anon.InterfaceType.Name,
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

    private static string? InferIdentifierType(string name, EmitterScope scope)
    {
        if (scope.LookupLocal(name) is { } binding)
            return binding.TypeName;
        return scope.FindProvider(name) is not null ? name : null;
    }

    private string? InferMemberType(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols)
    {
        string? targetType = InferType(ma.Target, scope, symbols);
        return targetType is not null ? symbols.ResolveMemberType(targetType, ma.MemberName) : null;
    }

    internal static string FormatInterpolatedExpr(string csExpr) =>
        csExpr.Contains(':') ? $"{{({csExpr})}}" : $"{{{csExpr}}}";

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
            IdentifierExpr id => typeMapper.MapTypeName(id.Name, symbols),
            GenericRefExpr gen => $"{typeMapper.MapTypeName(gen.Name, symbols)}<{string.Join(", ", gen.TypeArgs.OfType<TypeRefArg>().Select(a => typeMapper.MapType(a.Type, symbols)))}>",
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
        string key = SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name);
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

        string className = typeMapper.GetImplClassName(implRef.ImplName, implRef.InterfaceType.Name);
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
        ISymbolTable symbols)
    {
        var typeMap = fnDecl.TypeParams is { Count: > 0 } && typeArgs is { Count: > 0 }
            ? GenericTypeSubstitution.BuildTypeMap(fnDecl.TypeParams, typeArgs)
            : null;
        var convertedArgs = ConvertOptionArguments(fnDecl.Parameters, rawArgs, args, typeMap, symbols);
        AppendCapabilityArgs(fnDecl.WithCapabilities, convertedArgs, scope, symbols, typeMap);
        string typeArgSuffix = typeArgs is { Count: > 0 }
            ? $"<{string.Join(", ", typeArgs.Select(t => typeMapper.MapShardType(t, symbols)))}>"
            : "";
        string callCs = $"{qualifier}{typeMapper.EscapeIdentifier(fnDecl.Name)}{typeArgSuffix}({string.Join(", ", convertedArgs)})";
        return typeMap is { Count: > 0 }
            ? MaybeUnwrapOption(callCs, fnDecl.ReturnType, typeMap, symbols)
            : callCs;
    }

    private string EmitMemberCall(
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

        if (targetType == "RawArray")
            return EmitRawArrayCall(ma.Target, targetCs, ma.MemberName, rawArgs, args, symbols);

        return EmitResolvedMemberCall(ma.Target, targetCs, ma.MemberName, rawArgs, args, scope, symbols);
    }

    internal string FormatZeroArgMemberCall(
        string targetCs,
        ShardType? targetShardType,
        string memberName,
        EmitterScope scope,
        ISymbolTable symbols) =>
        EmitResolvedMemberCallCore(
            targetCs,
            targetShardType?.ToSymbolName(),
            targetShardType,
            memberName,
            [],
            [],
            scope,
            symbols);

    private string EmitResolvedMemberCall(
        Expr targetExpr,
        string targetCs,
        string memberName,
        IReadOnlyList<Expr?> rawArgs,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols) =>
        EmitResolvedMemberCallCore(
            targetCs,
            InferType(targetExpr, scope, symbols),
            symbols.GetExprType(targetExpr),
            memberName,
            rawArgs,
            args,
            scope,
            symbols);

    private string EmitResolvedMemberCallCore(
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
            targetType = constraint.Name;
            targetShardType = ShardType.FromTypeRef(constraint, symbols);
        }

        FunctionDecl? method = targetType is not null ? symbols.FindMethod(targetType, memberName) : null;
        FunctionDecl? contractMethod = method;
        ShardType? mapTarget = targetShardType;
        if (targetShardType is ShardType.ImplType implTarget && symbols.GetAllInterfaceMethods(implTarget.InterfaceName).FirstOrDefault(m => m.Name == memberName) is { } ifaceMethod)
        {
            contractMethod = ifaceMethod;
            if (symbols.Implementations.TryGetValue(SymbolTable.ImplKey(implTarget.ImplName, implTarget.InterfaceName), out var implDecl)
                && (implDecl.TypeParams is null or { Count: 0 }))
            {
                mapTarget = ShardType.FromTypeRef(implDecl.InterfaceType, symbols);
            }
        }

        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(mapTarget, symbols, contractMethod?.Name);
        var convertedArgs = args;
        if (contractMethod is not null)
        {
            convertedArgs = ConvertOptionArguments(contractMethod.Parameters, rawArgs, args, typeMap, symbols);
            AppendCapabilityArgs((method ?? contractMethod).WithCapabilities, convertedArgs, scope, symbols, typeMap);
        }

        string callCs = $"{targetCs}.{typeMapper.EscapeIdentifier(memberName)}({string.Join(", ", convertedArgs)})";
        return contractMethod is not null && typeMap is { Count: > 0 }
            ? MaybeUnwrapOption(callCs, contractMethod.ReturnType, typeMap, symbols)
            : callCs;
    }

    internal static bool IsTypeParamNullableRef(TypeRef? typeRef, ISymbolTable symbols) =>
        typeRef is { IsNullable: true, TypeArgs.Count: 0 } && !symbols.IsKnownType(typeRef.Name);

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
            return $"{typeMapper.GetLibraryClassName(lib)}.{typeMapper.EscapeIdentifier(sa.MemberName)}";

        return $"{Emit(sa.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}";
    }

    private string EmitStaticCall(StaticAccessExpr sa, IReadOnlyList<Expr> rawArgs, List<string> args, EmitterScope scope, ISymbolTable symbols)
    {
        if (sa.Target is IdentifierExpr { Name: "String" })
            return _stringEmitter.EmitStaticCall(sa.MemberName, args);

        if (sa.Target is IdentifierExpr { Name: "RawArrays" })
            return EmitRawArraysCall(sa, args, symbols);

        if (symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib)
        {
            var method = symbols.FindLibraryMethod(lib, sa.MemberName);
            return EmitStaticMethodCall(typeMapper.GetLibraryClassName(lib), sa, method, rawArgs, args, scope, symbols);
        }

        if (sa.Target is IdentifierExpr ifaceId && symbols.Interfaces.TryGetValue(ifaceId.Name, out var libIface) && libIface.IsLibrary)
        {
            var method = symbols.FindMethod(libIface.Name, sa.MemberName);
            return EmitStaticMethodCall(typeMapper.EscapeIdentifier(ifaceId.Name), sa, method, rawArgs, args, scope, symbols);
        }

        return $"{Emit(sa.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}({string.Join(", ", args)})";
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
        string callCs = $"{targetCs}.{typeMapper.EscapeIdentifier(sa.MemberName)}{typeArgSuffix}({string.Join(", ", convertedArgs)})";
        return method is not null && typeMap is { Count: > 0 }
            ? MaybeUnwrapOption(callCs, method.ReturnType, typeMap, symbols)
            : callCs;
    }

    private string EmitRawArraysCall(StaticAccessExpr sa, List<string> args, ISymbolTable symbols)
    {
        var elemType = ResolveStaticTypeArg(sa, symbols);
        return sa.MemberName switch
        {
            "alloc" => $"new {typeMapper.MapShardType(elemType.AsNullable(), symbols)}[{args[0]}]",
            "filled" => $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__FillArray<{typeMapper.MapShardType(elemType, symbols)}>({args[0]}, {args[1]})",
            "copy" => $"global::System.Array.Copy({args[0]}, {args[1]}, {args[2]}, {args[3]}, {args[4]})",
            _ => throw new NotSupportedException($"Unsupported RawArrays::{sa.MemberName} method.")
        };
    }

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
        string capKey = ShardType.Named(genRef.Name, typeArgs: typeArgs).ToCapabilityKey();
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
            var capType = ShardType.FromTypeRef(cap.Type with { IsMutable = false, IsNullable = false }, symbols);
            if (typeMap is { Count: > 0 })
                capType = GenericTypeSubstitution.Substitute(capType, typeMap);
            string capKey = capType.ToCapabilityKey();

            if (scope.FindProvider(capKey) is { } direct)
            {
                args.Add(direct.CsVar);
                continue;
            }

            if (capType is ShardType.NamedType { Name: "Eq", TypeArgs: [ShardType innerArg] }
                && innerArg.IsNullableType
                && innerArg.AsNonNullable() is ShardType.NamedType innerNamed)
            {
                string baseKey = $"Eq<{innerNamed.ToCapabilityKey()}>";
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

    private string ResolveIdentifier(IdentifierExpr id, EmitterScope scope, ISymbolTable symbols, bool allowNarrowing)
    {
        if (scope.LookupLocal(id.Name) is { } binding)
            return allowNarrowing ? ApplyNarrowing(id, binding.CsExpression, symbols) : binding.CsExpression;

        if (scope.FindProvider(id.Name) is { } cap)
            return cap.CsVar;

        if (symbols.Errors.TryGetValue(id.Name, out var errDecl) && errDecl.Variants.Count == 0)
            return $"new {typeMapper.EscapeIdentifier(errDecl.Name)}()";

        if (symbols.GetExprType(id) is ShardType.ErrorVariantType bareVariant)
            return $"new {typeMapper.EscapeIdentifier(bareVariant.ErrorName)}.{typeMapper.EscapeIdentifier(bareVariant.VariantName)}()";

        if (symbols.Interfaces.ContainsKey(id.Name))
            throw new InvalidOperationException($"Capability '{id.Name}' is not available in the current scope.");

        return typeMapper.EscapeIdentifier(id.Name);
    }

    private string ApplyNarrowing(IdentifierExpr id, string csExpr, ISymbolTable symbols) =>
        symbols.GetNarrowedType(id) switch
        {
            ShardType.NamedType n when !n.IsNullable && (CSharpTypeMapper.IsValueTypeName(n.Name) || !symbols.IsKnownType(n.Name)) => $"({csExpr}).Value",
            ShardType.NamedType n when !n.IsNullable => $"{csExpr}!",
            ShardType.ImplType i when !i.IsNullable => $"{csExpr}!",
            ShardType.ErrorVariantType ev => $"(({typeMapper.EscapeIdentifier(ev.ErrorName)}.{typeMapper.EscapeIdentifier(ev.VariantName)}){csExpr})",
            _ => csExpr
        };

    private string? InferCallType(CallExpr call, EmitterScope scope, ISymbolTable symbols) => call.Callee switch
    {
        IdentifierExpr id when scope.Methods.TryGetValue(id.Name, out var m) => m.ReturnType?.Name ?? "void",
        IdentifierExpr id when symbols.Functions.TryGetValue(id.Name, out var fn) => fn.ReturnType?.Name ?? "void",
        MemberAccessExpr ma => InferType(ma.Target, scope, symbols) is string targetType
            ? symbols.FindMethod(targetType, ma.MemberName) is { } method
                ? method.ReturnType?.Name ?? "void"
                : null
            : null,
        StaticAccessExpr sa when symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib
            => symbols.FindLibraryMethod(lib, sa.MemberName)?.ReturnType?.Name ?? "void",
        _ => InferType(call.Callee, scope, symbols)
    };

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
