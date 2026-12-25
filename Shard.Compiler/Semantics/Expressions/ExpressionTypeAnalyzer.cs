using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

public sealed class ExpressionTypeAnalyzer : IExpressionTypeAnalyzer
{
    private static readonly Dictionary<Type, Func<ExpressionTypeAnalyzer, Expr, SemanticScope, IDiagnosticSink, ShardType>> ExprAnalyzers = new()
    {
        [typeof(IntLiteralExpr)] = static (_, _, _, _) => ShardType.Named("int"),
        [typeof(DoubleLiteralExpr)] = static (_, _, _, _) => ShardType.Named("double"),
        [typeof(CharLiteralExpr)] = static (_, _, _, _) => ShardType.Named("char"),
        [typeof(BoolLiteralExpr)] = static (_, _, _, _) => ShardType.Named("bool"),
        [typeof(NullLiteralExpr)] = static (_, _, _, _) => ShardType.Null,
        [typeof(StringLiteralExpr)] = static (_, _, _, _) => ShardType.Named("string"),
        [typeof(InterpolatedStringExpr)] = static (self, e, s, d) => self._collectionsAndControl.AnalyzeInterpolatedString((InterpolatedStringExpr)e, s, d),
        [typeof(ArrayLiteralExpr)] = static (self, e, s, d) => self._collectionsAndControl.AnalyzeArrayLiteral((ArrayLiteralExpr)e, null, s, d),
        [typeof(IdentifierExpr)] = static (self, e, s, d) => self._access.AnalyzeIdentifier((IdentifierExpr)e, s, d),
        [typeof(QualifiedRefExpr)] = static (self, e, s, d) => self._access.AnalyzeQualifiedRef((QualifiedRefExpr)e, s, d),
        [typeof(GenericRefExpr)] = static (self, e, s, d) => self._access.AnalyzeGenericRefExpr((GenericRefExpr)e, s, d),
        [typeof(ErrorVarExpr)] = static (self, _, s, d) => self._collectionsAndControl.AnalyzeErrorVar(s, d),
        [typeof(ThisExpr)] = static (self, _, s, d) => self._access.AnalyzeThis(s, d),
        [typeof(ImplRefExpr)] = static (self, e, s, d) => self._access.AnalyzeImplRef((ImplRefExpr)e, s, d),
        [typeof(AnonImplExpr)] = static (self, e, s, d) => self._access.AnalyzeAnonImpl((AnonImplExpr)e, s, d),
        [typeof(AsExpr)] = static (self, e, s, d) => self._operators.AnalyzeAsExpr((AsExpr)e, s, d),
        [typeof(IsExpr)] = static (self, e, s, d) => self._operators.AnalyzeIsExpr((IsExpr)e, s, d),
        [typeof(MemberAccessExpr)] = static (self, e, s, d) => self._access.AnalyzeMemberAccess((MemberAccessExpr)e, s, d),
        [typeof(StaticAccessExpr)] = static (self, e, s, d) => self._staticAndObjectInit.AnalyzeStaticAccess((StaticAccessExpr)e, s, d),
        [typeof(TypedObjectInitExpr)] = static (self, e, s, d) => self._staticAndObjectInit.AnalyzeTypedObjectInit((TypedObjectInitExpr)e, s, d),
        [typeof(CallExpr)] = static (self, e, s, d) => self._callInference.AnalyzeCallWithExpected((CallExpr)e, null, s, d),
        [typeof(IndexExpr)] = static (self, e, s, d) => self._access.AnalyzeIndex((IndexExpr)e, s, d),
        [typeof(LambdaExpr)] = static (self, e, s, d) => self._collectionsAndControl.AnalyzeLambdaWithExpected((LambdaExpr)e, null, s, d),
        [typeof(UnaryExpr)] = static (self, e, s, d) => self._operators.AnalyzeUnary((UnaryExpr)e, s, d),
        [typeof(PostfixUnaryExpr)] = static (self, e, s, d) => self._operators.AnalyzePostfixUnary((PostfixUnaryExpr)e, s, d),
        [typeof(BinaryExpr)] = static (self, e, s, d) => self._operators.AnalyzeBinary((BinaryExpr)e, s, d),
        [typeof(ReturnExpr)] = static (self, e, s, d) => self._collectionsAndControl.AnalyzeReturnExpr((ReturnExpr)e, s, d),
        [typeof(OrElseExpr)] = static (self, e, s, d) => self._orElse.Analyze((OrElseExpr)e, s, d),
        [typeof(BlockExpr)] = static (self, e, s, d) => self._collectionsAndControl.AnalyzeBlockExpr((BlockExpr)e, null, s, d),
        [typeof(IfExpr)] = static (self, e, s, d) => self._collectionsAndControl.AnalyzeIfExpr((IfExpr)e, null, s, d),
    };

    private readonly ISymbolTable _symbols;
    private readonly OrElseAnalyzer _orElse;
    private readonly CapabilityCheckHelper _capabilities;
    private readonly ExpressionAccessAnalyzer _access;
    private readonly StaticAndObjectInitAnalyzer _staticAndObjectInit;
    private readonly CallExpressionAnalyzer _calls;
    private readonly CallInferenceAnalyzer _callInference;
    private readonly OperatorAndCastAnalyzer _operators;
    private readonly CollectionAndControlExprAnalyzer _collectionsAndControl;
    internal MatchAndPatternAnalyzer MatchAndPatterns { get; }
    internal SelectExprAnalyzer Selects { get; }

    internal IStatementAnalyzer? Statements { get; set; }
    internal IImplementationAnalyzer? Implementations { get; set; }

    public ExpressionTypeAnalyzer(ISymbolTable symbols)
    {
        _symbols = symbols;
        _orElse = new OrElseAnalyzer(symbols, this);
        _capabilities = new CapabilityCheckHelper(symbols);
        _access = new ExpressionAccessAnalyzer(symbols, this, _capabilities);
        _staticAndObjectInit = new StaticAndObjectInitAnalyzer(symbols, this);
        _calls = new CallExpressionAnalyzer(symbols, this, _access, _staticAndObjectInit, _capabilities);
        _callInference = new CallInferenceAnalyzer(symbols, this, _access, _staticAndObjectInit, _calls);
        _operators = new OperatorAndCastAnalyzer(symbols, this, _capabilities);
        _collectionsAndControl = new CollectionAndControlExprAnalyzer(symbols, this);
        MatchAndPatterns = new MatchAndPatternAnalyzer(symbols, this);
        Selects = new SelectExprAnalyzer(symbols, this, _capabilities);
    }

    public string? Analyze(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeExpr(expr, scope, diagnostics).ToSymbolName();

    internal ShardType AnalyzeLambdaWithBoundary(
        LambdaExpr lambda,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics,
        ImmutBoundaryKind boundary)
    {
        var result = _collectionsAndControl.AnalyzeLambdaWithExpected(lambda, expectedType, scope, diagnostics, boundary);
        (_symbols as SymbolTable)?.RecordExprType(lambda, result);
        return result;
    }

    internal ShardType AnalyzeExpr(Expr expr, SemanticScope scope, IDiagnosticSink diagnostics) =>
        AnalyzeExprWithExpected(expr, null, scope, diagnostics);

    internal ShardType AnalyzeExprWithExpected(
        Expr expr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        int prevLine = diagnostics.CurrentLine;
        int line = AstSourceMap.GetLine(expr);
        if (line > 0)
            diagnostics.CurrentLine = line;
        try
        {
            var result = expr switch
            {
                IntLiteralExpr lit => NumericTypes.InferContextualIntLiteralType(lit, isNegated: false, expectedType) ?? ShardType.Named("int"),
                UnaryExpr { Operator: "-", Operand: IntLiteralExpr lit } negLit
                    when NumericTypes.InferContextualIntLiteralType(lit, isNegated: true, expectedType) is { } inferredNeg
                    => RecordNegatedLiteral(lit, inferredNeg),
                LambdaExpr lambda => _collectionsAndControl.AnalyzeLambdaWithExpected(lambda, expectedType, scope, diagnostics),
                ArrayLiteralExpr arr => _collectionsAndControl.AnalyzeArrayLiteral(arr, expectedType, scope, diagnostics),
                CallExpr call => _callInference.AnalyzeCallWithExpected(call, expectedType, scope, diagnostics),
                IfExpr ifExpr => _collectionsAndControl.AnalyzeIfExpr(ifExpr, expectedType, scope, diagnostics),
                BlockExpr blockExpr => _collectionsAndControl.AnalyzeBlockExpr(blockExpr, expectedType, scope, diagnostics),
                MatchExpr matchExpr => MatchAndPatterns.AnalyzeMatchExpr(matchExpr, expectedType, scope, diagnostics),
                SelectExpr selectExpr => Selects.AnalyzeSelect(selectExpr, expectedType, isStatement: false, scope, diagnostics),
                ContextualVariantExpr cv => MatchAndPatterns.AnalyzeContextualVariant(cv, expectedType, scope, diagnostics),
                TypedObjectInitExpr init when init.TypeTarget is StaticAccessExpr => _staticAndObjectInit.AnalyzeTypedObjectInit(init, expectedType, scope, diagnostics),
                _ when ExprAnalyzers.TryGetValue(expr.GetType(), out var handler) => handler(this, expr, scope, diagnostics),
                _ => ShardType.Unknown
            };
            (_symbols as SymbolTable)?.RecordExprType(expr, result);
            return result;
        }
        finally
        {
            diagnostics.CurrentLine = prevLine;
        }
    }

    private ShardType RecordNegatedLiteral(IntLiteralExpr lit, ShardType inferredType)
    {
        (_symbols as SymbolTable)?.RecordExprType(lit, inferredType);
        return inferredType;
    }

    public void CheckRequiredCapabilities(
        IReadOnlyList<CapabilityRequirement> requirements,
        SemanticScope scope,
        string ownerDisplay,
        IDiagnosticSink diagnostics,
        IReadOnlyDictionary<string, ShardType>? typeMap = null) =>
        _capabilities.CheckRequiredCapabilities(requirements, scope, ownerDisplay, diagnostics, typeMap);

    internal static (string TypeName, ShardType EffectiveTarget) ResolveEffectiveTarget(
        ShardType targetType,
        string typeName,
        SemanticScope scope,
        ISymbolTable symbols)
    {
        if (scope.LookupTypeParam(typeName) is { Constraint: { } constraintRef })
            return (symbols.ResolveTypeRefName(constraintRef), ShardType.FromTypeRef(constraintRef, symbols));
        if (symbols.IsRawArrayName(typeName) && symbols.FindBuiltinInterfaceKey("RawArray") is { } rawKey)
            return (rawKey, targetType);
        return (typeName, targetType);
    }

    internal static TypeRef TypeRefFromShardType(ShardType type) => type switch
    {
        ShardType.VoidType => new TypeRef("void", []),
        ShardType.NamedType n => new TypeRef(
            n.Name,
            n.TypeArgs?.Select(a => (TypeArg)new TypeRefArg(TypeRefFromShardType(a))).ToList() ?? [],
            n.IsNullable,
            n.IsMutable),
        ShardType.ImplType i => new TypeRef(
            SymbolTable.ImplKey(i.ImplName, i.InterfaceName),
            i.TypeArgs?.Select(a => (TypeArg)new TypeRefArg(TypeRefFromShardType(a))).ToList() ?? [],
            i.IsNullable,
            i.IsMutable),
        ShardType.ErrorFamilyType e => new TypeRef(e.Name, []),
        ShardType.ErrorUnionType u => TypeRefFromShardType(u.ValueType) with { ErrorType = new TypeRef(u.ErrorTypeName, []) },
        ShardType.FunctionType f => TypeRef.Function(
            f.ParamTypes.Select(TypeRefFromShardType).ToList(),
            TypeRefFromShardType(f.ReturnType),
            f.IsNullable),
        _ => new TypeRef("unknown", [])
    };

    internal static void RejectErrorUnion(ShardType type, string op, IDiagnosticSink diagnostics)
    {
        if (type is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use '{op}' directly on error union '{type.DisplayName}'; handle the error with 'or' first.");
    }

    internal static void RejectErrorUnionOrNullable(ShardType type, string context, IDiagnosticSink diagnostics)
    {
        if (type is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use {context} directly on error union '{type.DisplayName}'; handle the error with 'or' first.");
        else if (type.IsNullableType)
            diagnostics.Error($"Cannot use {context} directly on nullable type '{type.DisplayName}'.");
    }
}

internal static class ExpressionAnalyzerExtensions
{
    public static ShardType AnalyzeShardType(
        this IExpressionTypeAnalyzer expressions,
        Expr expr,
        SemanticScope scope,
        IDiagnosticSink diagnostics) =>
        expressions is ExpressionTypeAnalyzer concrete
            ? concrete.AnalyzeExpr(expr, scope, diagnostics)
            : ShardType.FromExternalName(expressions.Analyze(expr, scope, diagnostics));

    public static ShardType AnalyzeShardTypeWithExpected(
        this IExpressionTypeAnalyzer expressions,
        Expr expr,
        ShardType? expectedType,
        SemanticScope scope,
        IDiagnosticSink diagnostics) =>
        expressions is ExpressionTypeAnalyzer concrete
            ? concrete.AnalyzeExprWithExpected(expr, expectedType, scope, diagnostics)
            : ShardType.FromExternalName(expressions.Analyze(expr, scope, diagnostics));
}
