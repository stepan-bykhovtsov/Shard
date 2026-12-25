using System.Globalization;
using System.Text;
using Shard.Compiler.Ast;
using Shard.Backend.CSharp;
using Shard.Backend.CSharp.Statements;
using Shard.Backend.CSharp.Types;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.CSharp.Expressions;

public sealed class CSharpExpressionEmitter : IExpressionEmitter
{
    private readonly ITypeMapper _typeMapper;
    private readonly CSharpStringEmitter _stringEmitter = new();
    private readonly CSharpExpressionTypeInferrer _typeInferrer = new();
    private readonly CSharpCallEmitter _callEmitter;

    public CSharpExpressionEmitter(ITypeMapper typeMapper)
    {
        _typeMapper = typeMapper;
        _callEmitter = new CSharpCallEmitter(typeMapper, _stringEmitter, this, _typeInferrer);
    }

    internal CSharpStatementEmitter? StatementEmitter { get; set; }
    internal IImplementationEmitter? ImplEmitter { get; set; }
    internal EmissionContext? ActiveContext { get; set; }

    public string Emit(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        EmitCore(expr, scope, symbols, allowNarrowing: true);

    internal string EmitUnnarrowed(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        EmitCore(expr, scope, symbols, allowNarrowing: false);

    public string? InferType(Expr expr, EmitterScope scope, ISymbolTable symbols) =>
        _typeInferrer.InferType(expr, scope, symbols);

    public string ResolveCapabilityVar(string interfaceName, EmitterScope scope) =>
        scope.FindProvider(interfaceName)?.CsVar
        ?? throw new InvalidOperationException($"Capability '{interfaceName}' is required but not available in current scope.");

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

    internal static string ResolveErrorTargetKey(Expr target, ISymbolTable symbols) => target switch
    {
        QualifiedRefExpr qr => symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
        IdentifierExpr errId => symbols.GetResolvedExprSymbol(errId) ?? errId.Name,
        _ => ""
    };

    internal static string MapBinaryOperator(string op) => op == "?:" ? "??" : op;

    internal static string FormatInterpolatedExpr(string csExpr, ShardType? exprType = null) => exprType switch
    {
        ShardType.NamedType { Depth: 0, Name: "bool" } => $"{{(({csExpr}) ? \"true\" : \"false\")}}",
        ShardType.NamedType { Depth: 1, Name: "bool" } => $"{{{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__FormatBool({csExpr})}}",
        ShardType.NamedType { Depth: 0, Name: "double" or "int" } => $"{{({csExpr}).ToString(global::System.Globalization.CultureInfo.InvariantCulture)}}",
        _ => csExpr.Contains(':') ? $"{{({csExpr})}}" : $"{{{csExpr}}}"
    };

    internal static bool NeedsInvariantInterpolatedWrapper(InterpolatedStringExpr interp, ISymbolTable symbols) =>
        interp.Parts.OfType<ExprPart>().Any(p => symbols.GetExprType(p.Expression) switch
        {
            ShardType.NamedType { Depth: 1, Name: "double" or "int" } => true,
            ShardType.UnknownType => true,
            _ => false
        });

    internal static string WrapInterpolatedString(string rawInterpolatedCs, InterpolatedStringExpr interp, ISymbolTable symbols) =>
        NeedsInvariantInterpolatedWrapper(interp, symbols)
            ? $"global::System.FormattableString.Invariant({rawInterpolatedCs})"
            : rawInterpolatedCs;

    internal string EmitIsTypePattern(Expr typeOrNull, ISymbolTable symbols) => typeOrNull switch
    {
        NullLiteralExpr => "null",
        QualifiedRefExpr qr => _typeMapper.MapTypeName(
            symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            symbols),
        IdentifierExpr id => _typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(id) ?? id.Name, symbols),
        MemberAccessExpr { Target: QualifiedRefExpr qErr } ma =>
            $"{_typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(qErr) ?? ModulePathHelper.CanonicalName(qErr.Namespace, qErr.Name), symbols)}.{_typeMapper.EscapeIdentifier(ma.MemberName)}",
        MemberAccessExpr { Target: IdentifierExpr errId } ma =>
            $"{_typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(errId) ?? errId.Name, symbols)}.{_typeMapper.EscapeIdentifier(ma.MemberName)}",
        _ => EmitCore(typeOrNull, new EmitterScope(), symbols, allowNarrowing: false)
    };

    internal string EmitCallWithArgs(
        CallExpr call,
        string? loweredMemberTarget,
        List<string> args,
        EmitterScope scope,
        ISymbolTable symbols) =>
        _callEmitter.EmitCallWithArgs(call, loweredMemberTarget, args, scope, symbols);

    internal string FormatZeroArgMemberCall(
        string targetCs,
        ShardType? targetShardType,
        string memberName,
        EmitterScope scope,
        ISymbolTable symbols) =>
        _callEmitter.FormatZeroArgMemberCall(targetCs, targetShardType, memberName, scope, symbols);

    internal bool IsRawArrayTarget(Expr target, EmitterScope scope, ISymbolTable symbols) =>
        (symbols.GetExprType(target)?.AsNonNullable().ToSymbolName() ?? InferType(target, scope, symbols)) is { } typeName
        && symbols.IsRawArrayName(typeName);

    internal string EmitPostfixWithArgs(PostfixUnaryExpr post, string operandCs, ISymbolTable symbols)
    {
        if (post.Operator == "!")
            return CSharpOptionHelper.FormatUnwrapNotNull(operandCs, symbols.GetExprType(post.Operand), symbols);

        return $"{operandCs}{post.Operator}";
    }

    internal string EmitIndexWithArgs(IndexExpr idx, string targetCs, string indexCs, EmitterScope scope, ISymbolTable symbols) =>
        IsRawArrayTarget(idx.Target, scope, symbols)
            ? $"({targetCs})[{indexCs}]"
            : _callEmitter.EmitResolvedMemberCall(null, idx.Target, targetCs, "get", [idx.Index], [indexCs], scope, symbols);

    internal string EmitIndexUnwrappedGet(IndexExpr idx, string targetCs, string indexCs, EmitterScope scope, ISymbolTable symbols)
    {
        string rawGet = EmitIndexWithArgs(idx, targetCs, indexCs, scope, symbols);
        var getType = symbols.GetExprType(idx) ?? _typeInferrer.ResolveIndexGetReturnType(idx, scope, symbols);
        if (getType is null || !getType.IsNullableType)
            return rawGet;
        return CSharpOptionHelper.FormatUnwrapNotNull(rawGet, getType, symbols);
    }

    internal string EmitIndexSetCall(
        IndexExpr idx,
        string targetCs,
        string indexCs,
        string valueCs,
        Expr? rawValue,
        EmitterScope scope,
        ISymbolTable symbols) =>
        IsRawArrayTarget(idx.Target, scope, symbols)
            ? $"({targetCs})[{indexCs}] = {valueCs}"
            : _callEmitter.EmitResolvedMemberCall(null, idx.Target, targetCs, "set", [idx.Index, rawValue], [indexCs, valueCs], scope, symbols);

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

        if (bin.Operator is "==" or "!=" && TryEmitCustomEquality(bin, leftCs, rightCs, scope, symbols, out string eqCs))
            return eqCs;

        string op = MapBinaryOperator(bin.Operator);
        if (bin.Operator is "+" or "-" or "*" or "/" or "%")
            return CSharpNumericEmitter.WrapSubIntExpr($"{leftCs} {op} {rightCs}", symbols.GetExprType(bin));

        return $"({leftCs} {op} {rightCs})";
    }

    private bool TryEmitCustomEquality(
        BinaryExpr bin,
        string leftCs,
        string rightCs,
        EmitterScope scope,
        ISymbolTable symbols,
        out string eqCs)
    {
        eqCs = "";
        if (bin.Left is NullLiteralExpr || bin.Right is NullLiteralExpr)
        {
            var leftT = symbols.GetExprType(bin.Left);
            var rightT = symbols.GetExprType(bin.Right);
            if (CSharpOptionHelper.IsOptionRepresented(leftT, symbols)
                || CSharpOptionHelper.IsOptionRepresented(rightT, symbols))
            {
                if (bin.Left is NullLiteralExpr && bin.Right is NullLiteralExpr)
                {
                    eqCs = bin.Operator == "==" ? "true" : "false";
                    return true;
                }

                string optCs = bin.Left is NullLiteralExpr ? rightCs : leftCs;
                eqCs = bin.Operator == "==" ? $"!({optCs}).HasValue" : $"({optCs}).HasValue";
                return true;
            }
        }

        if (symbols.GetEqualityResolution(bin) is not { } eqRes)
            return false;

        string capVar;
        if (scope.FindProvider(eqRes.CapabilityKey) is { } directEq)
        {
            capVar = directEq.CsVar;
        }
        else if (symbols.FindBuiltinInterfaceKey("Eq") is { } eqIface
            && _callEmitter.TryFormatNullablePolicyCapabilityArg(
                ShardType.Named(eqIface, typeArgs: [eqRes.OperandType]), scope, symbols, out string adaptedEq))
        {
            capVar = $"({adaptedEq})";
        }
        else
        {
            capVar = ResolveCapabilityVar(eqRes.CapabilityKey, scope);
        }
        var leftType = symbols.GetExprType(bin.Left);
        var rightType = symbols.GetExprType(bin.Right);
        bool anyNullable = (leftType?.IsNullableType ?? false) || (rightType?.IsNullableType ?? false);
        string eqCall = anyNullable
            ? CSharpOptionHelper.FormatNullableEqCall(leftCs, rightCs, capVar, leftType, rightType, eqRes.OperandType, symbols)
            : $"{capVar}.eq({leftCs}, {rightCs})";
        eqCs = bin.Operator == "==" ? eqCall : $"!({eqCall})";
        return true;
    }

    internal string EmitArrayLiteralWithArgs(ArrayLiteralExpr arr, List<string> elemCsList, ISymbolTable symbols)
    {
        var arrShard = symbols.GetExprType(arr)?.AsNonNullable() as ShardType.NamedType;
        var elemShard = arrShard?.TypeArgs?.FirstOrDefault() ?? ShardType.Unknown;
        string csElemType = _typeMapper.MapShardType(elemShard, symbols);
        bool isRawArray = arrShard is null || symbols.IsRawArrayName(arrShard.Name);

        if (isRawArray)
        {
            if (elemCsList.Count == 0)
                return $"new {csElemType}[0]";

            var rawItems = FormatArrayLiteralItems(arr, elemCsList, elemShard, csElemType, symbols);
            return $"new {csElemType}[] {{ {string.Join(", ", rawItems)} }}";
        }

        string listLibCs = ResolveListLibraryClassName(arrShard!.Name, symbols);
        string emptyCall = $"{listLibCs}.empty<{csElemType}>()";
        if (elemCsList.Count == 0)
            return emptyCall;

        string addMethodCs = ResolveListAddMethodName(arrShard.Name, symbols);
        var items = FormatArrayLiteralItems(arr, elemCsList, elemShard, csElemType, symbols);
        return $"{CSharpRuntimeSupportEmitter.RuntimeHelperClass}.__MakeList(() => {emptyCall}, (__l, __x) => __l.{addMethodCs}(__x), new {csElemType}[] {{ {string.Join(", ", items)} }})";
    }

    private static List<string> FormatArrayLiteralItems(
        ArrayLiteralExpr arr,
        List<string> elemCsList,
        ShardType elemShard,
        string csElemType,
        ISymbolTable symbols)
    {
        bool isOptionElem = CSharpOptionHelper.IsOptionRepresented(elemShard, symbols);
        var items = new List<string>(elemCsList.Count);
        for (int i = 0; i < elemCsList.Count; i++)
        {
            items.Add(isOptionElem && arr.Elements[i] is NullLiteralExpr
                ? $"{csElemType}.None"
                : elemCsList[i]);
        }
        return items;
    }

    internal string ResolveListLibraryClassName(string listKey, ISymbolTable symbols)
    {
        string listShort = ModulePathHelper.ShortName(listKey);
        var listLib = symbols.Libraries.Values.FirstOrDefault(l =>
            l.InterfaceType is null && ModulePathHelper.ShortName(l.Name) == listShort
            && l.Members.OfType<MemberMethodDecl>().Any(m => m.Method.Name == "empty"));
        return listLib is not null ? _typeMapper.GetLibraryClassName(listLib, symbols) : listShort;
    }

    internal string ResolveListAddMethodName(string listKey, ISymbolTable symbols) =>
        ResolveListMethodName(listKey, "add", symbols);

    internal string ResolveListMethodName(string listKey, string methodName, ISymbolTable symbols)
    {
        var method = symbols.FindMethod(listKey, methodName);
        return method is not null ? _typeMapper.GetEmittedMethodNameOrEscaped(method, symbols) : methodName;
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
            string csType = _typeMapper.MapShardType(pType, symbols);
            string csName = _typeMapper.EscapeIdentifier(pName);
            paramList.Add($"{csType} {csName}");
            lambdaScope.Locals[pName] = new LocalBinding(pType.ToSymbolName() ?? "unknown", csName);
        }

        var bodySb = new StringBuilder();
        StatementEmitter?.EmitLambdaBody(bodySb, lambda, retType, lambdaScope, symbols, context, indent: 1);
        string bodyText = bodySb.ToString().TrimEnd('\r', '\n');
        return bodyText.Length == 0
            ? $"({string.Join(", ", paramList)}) => {{ }}"
            : $"({string.Join(", ", paramList)}) =>\n{{\n{bodyText}\n}}";
    }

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
        ThisExpr => "this",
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
            string csType = _typeMapper.MapShardType(resultType, symbols);
            return CSharpOptionHelper.IsOptionRepresented(resultType, symbols)
                ? $"{csType}.None"
                : $"(({csType})null)";
        }

        string branchCs = Emit(branch, scope, symbols);
        if (resultType is not null && resultType is not ShardType.UnknownType
            && symbols.GetExprType(branch) is { } branchType && branchType != resultType)
        {
            string targetCs = _typeMapper.MapShardType(resultType, symbols);
            return $"(({targetCs})({branchCs}))";
        }
        return branchCs;
    }

    private string EmitLiteral(Expr expr) => expr switch
    {
        IntLiteralExpr i => i.RawText is not null ? $"{i.RawText}UL" : i.Value.ToString(),
        DoubleLiteralExpr d => d.Value.ToString(CultureInfo.InvariantCulture),
        CharLiteralExpr c => $"'{EscapeCharLiteral(c.Value)}'",
        BoolLiteralExpr b => b.Value ? "true" : "false",
        NullLiteralExpr => "null",
        StringLiteralExpr s => $"\"{_typeMapper.EscapeStringLiteral(s.Value)}\"",
        _ => throw new NotSupportedException($"Unsupported literal expression: {expr.GetType().Name}")
    };

    private string EmitMemberAccess(MemberAccessExpr ma, EmitterScope scope, ISymbolTable symbols)
    {
        if (IsErrorVariantMemberAccess(ma, scope, symbols))
        {
            string errKey = ResolveErrorTargetKey(ma.Target, symbols);
            return $"new {_typeMapper.MapTypeName(errKey, symbols)}.{_typeMapper.EscapeIdentifier(ma.MemberName)}()";
        }

        string memberCs = ma.Target is ThisExpr
            ? scope.LookupMemberField(ma.MemberName)?.CsExpression ?? _typeMapper.EscapeIdentifier(ma.MemberName)
            : _typeMapper.EscapeIdentifier(ma.MemberName);
        string accessCs = $"{Emit(ma.Target, scope, symbols)}.{memberCs}";
        return WrapMemberOptionAccess(ma, accessCs, symbols);
    }

    internal static string WrapMemberOptionAccess(MemberAccessExpr ma, string accessCs, ISymbolTable symbols)
    {
        var targetShardType = symbols.GetExprType(ma.Target);
        if (targetShardType?.ToSymbolName() is string typeName
            && symbols.FindField(typeName, ma.MemberName) is { } field
            && GenericTypeSubstitution.BuildMemberTypeMap(targetShardType, symbols) is { Count: > 0 } typeMap)
        {
            return CSharpOptionHelper.MaybeUnwrapOption(accessCs, field.Type, typeMap, symbols);
        }
        return accessCs;
    }

    private string EmitStaticAccess(StaticAccessExpr sa, EmitterScope scope, ISymbolTable symbols)
    {
        if (symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib)
            return $"{_typeMapper.GetLibraryClassName(lib, symbols)}.{_typeMapper.EscapeIdentifier(sa.MemberName)}";

        return $"{Emit(sa.Target, scope, symbols)}.{_typeMapper.EscapeIdentifier(sa.MemberName)}";
    }

    private string EmitOperatorExpr(Expr expr, EmitterScope scope, ISymbolTable symbols) => expr switch
    {
        UnaryExpr un => CSharpNumericEmitter.FormatUnary(un.Operator, Emit(un.Operand, scope, symbols), symbols.GetExprType(un)),
        PostfixUnaryExpr post => EmitPostfixWithArgs(post, EmitPostfixOperand(post.Operand, scope, symbols), symbols),
        BinaryExpr bin => EmitBinaryWithArgs(bin, Emit(bin.Left, scope, symbols), Emit(bin.Right, scope, symbols), scope, symbols),
        IsExpr isExpr when isExpr.TypeOrNull is NullLiteralExpr && CSharpOptionHelper.IsOptionRepresented(symbols.GetExprType(isExpr.Target), symbols)
            => $"{(isExpr.IsNegated ? "" : "!")}({EmitIsTarget(isExpr.Target, scope, symbols)}).HasValue",
        IsExpr isExpr => $"{EmitIsTarget(isExpr.Target, scope, symbols)} {(isExpr.IsNegated ? "is not" : "is")} {EmitIsTypePattern(isExpr.TypeOrNull, symbols)}",
        AsExpr asExpr => EmitAsWithArg(asExpr, Emit(asExpr.Target, scope, symbols), scope, symbols),
        _ => throw new NotSupportedException($"Unsupported expression in emitter: {expr.GetType().Name}")
    };

    internal string EmitAsWithArg(AsExpr asExpr, string targetCs, EmitterScope scope, ISymbolTable symbols)
    {
        string csTarget = _typeMapper.MapType(asExpr.TargetType, symbols);
        bool isTypeParam = asExpr.TargetType.TypeArgs.Count == 0
            && scope.TypeParams.Any(tp => tp.Name == asExpr.TargetType.Name);
        return isTypeParam
            ? $"(({csTarget})(object)({targetCs}))"
            : $"(({csTarget})({targetCs}))";
    }

    private string EmitPostfixOperand(Expr operand, EmitterScope scope, ISymbolTable symbols) => operand switch
    {
        IdentifierExpr => EmitUnnarrowed(operand, scope, symbols),
        IndexExpr postIdx when IsRawArrayTarget(postIdx.Target, scope, symbols)
            => $"({Emit(postIdx.Target, scope, symbols)})[{Emit(postIdx.Index, scope, symbols)}]",
        _ => Emit(operand, scope, symbols)
    };

    private string EmitInterpolatedString(InterpolatedStringExpr interp, EmitterScope scope, ISymbolTable symbols)
    {
        string raw = "$\"" + string.Concat(interp.Parts.Select(p => p switch
        {
            TextPart t => _typeMapper.EscapeStringLiteral(t.Text).Replace("{", "{{").Replace("}", "}}"),
            ExprPart e => FormatInterpolatedExpr(Emit(e.Expression, scope, symbols), symbols.GetExprType(e.Expression)),
            _ => ""
        })) + "\"";
        return WrapInterpolatedString(raw, interp, symbols);
    }

    private string EmitTypedObjectInit(TypedObjectInitExpr init, EmitterScope scope, ISymbolTable symbols)
    {
        string typeCs = init.TypeTarget switch
        {
            IdentifierExpr id => _typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(id) ?? id.Name, symbols),
            QualifiedRefExpr qr => _typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name), symbols),
            GenericRefExpr gen => $"{_typeMapper.MapTypeName(symbols.GetResolvedExprSymbol(gen) ?? gen.Name, symbols)}<{string.Join(", ", gen.TypeArgs.OfType<TypeRefArg>().Select(a => _typeMapper.MapType(a.Type, symbols)))}>",
            _ => "object"
        };
        var targetType = symbols.GetExprType(init);
        var typeMap = GenericTypeSubstitution.BuildMemberTypeMap(targetType, symbols);
        string? dataName = targetType?.ToSymbolName();
        var fields = init.Fields.Select(f =>
        {
            string valCs = Emit(f.Value, scope, symbols);
            if (dataName is not null && typeMap is { Count: > 0 } && symbols.FindField(dataName, f.Field) is { } fieldDecl)
                valCs = CSharpOptionHelper.ConvertOptionValue(_typeMapper, fieldDecl.Type, f.Value, valCs, typeMap, symbols);
            return $"{_typeMapper.EscapeIdentifier(f.Field)} = {valCs}";
        });
        return $"new {typeCs} {{ {string.Join(", ", fields)} }}";
    }

    private string ResolveGenericRef(GenericRefExpr genRef, EmitterScope scope, ISymbolTable symbols)
    {
        var typeArgs = genRef.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
        string baseName = symbols.GetResolvedExprSymbol(genRef)
            ?? (genRef.Namespace is not null ? ModulePathHelper.CanonicalName(genRef.Namespace, genRef.Name) : genRef.Name);
        string capKey = ShardType.Named(baseName, typeArgs: typeArgs).ToCapabilityKey();
        return scope.FindProvider(capKey)?.CsVar
            ?? throw new InvalidOperationException($"Capability '{capKey}' is not available in the current scope.");
    }

    private string ResolveQualifiedRef(QualifiedRefExpr qr, EmitterScope scope, ISymbolTable symbols)
    {
        string key = symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name);
        if (TryResolveGlobalSymbol(key, scope, symbols, out string resolved))
            return resolved;

        return _typeMapper.MapTypeName(key, symbols);
    }

    private string ResolveIdentifier(IdentifierExpr id, EmitterScope scope, ISymbolTable symbols, bool allowNarrowing)
    {
        if (scope.LookupLocal(id.Name) is { } binding)
            return allowNarrowing ? ApplyNarrowing(id, binding.CsExpression, binding.FullType, symbols) : binding.CsExpression;

        string key = symbols.GetResolvedExprSymbol(id) ?? id.Name;
        if (TryResolveGlobalSymbol(key, scope, symbols, out string resolved))
            return resolved;

        if (symbols.GetExprType(id) is ShardType.ErrorVariantType bareVariant)
            return $"new {_typeMapper.MapTypeName(bareVariant.ErrorName, symbols)}.{_typeMapper.EscapeIdentifier(bareVariant.VariantName)}()";

        return _typeMapper.EscapeIdentifier(id.Name);
    }

    private bool TryResolveGlobalSymbol(string key, EmitterScope scope, ISymbolTable symbols, out string csExpr)
    {
        if (scope.FindProvider(key) is { } cap)
        {
            csExpr = cap.CsVar;
            return true;
        }

        if (symbols.Errors.TryGetValue(key, out var errDecl) && errDecl.Variants.Count == 0)
        {
            csExpr = $"new {_typeMapper.MapTypeName(key, symbols)}()";
            return true;
        }

        if (symbols.Interfaces.ContainsKey(key))
            throw new InvalidOperationException($"Capability '{key}' is not available in the current scope.");

        csExpr = "";
        return false;
    }

    internal string EmitIsTarget(Expr target, EmitterScope scope, ISymbolTable symbols) =>
        target is IdentifierExpr id && symbols.GetNarrowedType(id) is { IsNullableType: true }
            ? Emit(target, scope, symbols)
            : EmitUnnarrowed(target, scope, symbols);

    private string ApplyNarrowing(IdentifierExpr id, string csExpr, ShardType? declaredType, ISymbolTable symbols)
    {
        var narrowed = symbols.GetNarrowedType(id);
        if (narrowed is null)
            return csExpr;

        if (narrowed is ShardType.ErrorVariantType ev)
            return $"(({_typeMapper.MapTypeName(ev.ErrorName, symbols)}.{_typeMapper.EscapeIdentifier(ev.VariantName)}){csExpr})";

        if (declaredType is not null && narrowed.NullableDepth < declaredType.NullableDepth)
        {
            var cur = declaredType;
            string result = csExpr;
            while (cur.NullableDepth > narrowed.NullableDepth)
            {
                bool useValue = CSharpOptionHelper.IsOptionRepresented(cur, symbols)
                    || (cur.NullableDepth == 1 && cur is ShardType.NamedType cn && CSharpTypeMapper.IsValueTypeName(cn.Name));
                result = useValue ? $"({result}).Value" : $"{result}!";
                cur = cur.UnwrapOptional();
            }
            return result;
        }

        return narrowed switch
        {
            ShardType.NamedType n when !n.IsNullable && (CSharpTypeMapper.IsValueTypeName(n.Name) || !symbols.IsKnownType(n.Name)) => $"({csExpr}).Value",
            ShardType.NamedType n when !n.IsNullable => $"{csExpr}!",
            ShardType.ImplType i when !i.IsNullable => $"{csExpr}!",
            _ => csExpr
        };
    }

    private static string EscapeCharLiteral(char value) => value switch
    {
        '\\' => "\\\\",
        '\'' => "\\'",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        '\b' => "\\b",
        '\f' => "\\f",
        '\0' => "\\0",
        _ => value.ToString()
    };
}
