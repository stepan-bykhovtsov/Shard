using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Calls;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Expressions;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Statements;

public sealed class StatementAnalyzer : IStatementAnalyzer
{
    private static readonly Dictionary<Type, Action<StatementAnalyzer, Stmt, SemanticScope, IDiagnosticSink>> StatementAnalyzers = new()
    {
        [typeof(BlockStmt)] = static (self, st, sc, d) => self.AnalyzeBlock((BlockStmt)st, sc, d),
        [typeof(UseStmt)] = static (self, st, sc, d) => self._capabilities.AnalyzeUse((UseStmt)st, sc, d),
        [typeof(RevokeStmt)] = static (self, st, sc, d) => self._capabilities.AnalyzeRevoke((RevokeStmt)st, sc, d),
        [typeof(UselibStmt)] = static (self, st, sc, d) => self._capabilities.AnalyzeUselib((UselibStmt)st, sc, d),
        [typeof(VarDeclStmt)] = static (self, st, sc, d) => self.AnalyzeVarDecl((VarDeclStmt)st, sc, d),
        [typeof(AssignStmt)] = static (self, st, sc, d) => self.AnalyzeAssign((AssignStmt)st, sc, d),
        [typeof(IfStmt)] = static (self, st, sc, d) => self.AnalyzeIf((IfStmt)st, sc, d),
        [typeof(WhileStmt)] = static (self, st, sc, d) => self.AnalyzeWhile((WhileStmt)st, sc, d),
        [typeof(ForStmt)] = static (self, st, sc, d) => self.AnalyzeForRange((ForStmt)st, sc, d),
        [typeof(ForInStmt)] = static (self, st, sc, d) => self.AnalyzeForIn((ForInStmt)st, sc, d),
        [typeof(ForLoopStmt)] = static (self, st, sc, d) => self.AnalyzeForLoop((ForLoopStmt)st, sc, d),
        [typeof(ReturnStmt)] = static (self, st, sc, d) => self.AnalyzeReturn((ReturnStmt)st, sc, d),
        [typeof(BreakStmt)] = static (_, _, sc, d) => AnalyzeBreakOrContinue("break", sc, d),
        [typeof(ContinueStmt)] = static (_, _, sc, d) => AnalyzeBreakOrContinue("continue", sc, d),
        [typeof(LocalFunctionStmt)] = static (self, st, sc, d) => self.AnalyzeLocalFunction((LocalFunctionStmt)st, sc, d),
        [typeof(TestStmt)] = static (self, st, sc, d) => self.AnalyzeNestedTestStmt(((TestStmt)st).Test, sc, d),
        [typeof(ExprStmt)] = static (self, st, sc, d) => self.AnalyzeExprStmt((ExprStmt)st, sc, d),
    };

    private readonly ISymbolTable _symbols;
    private readonly IExpressionTypeAnalyzer _expressions;
    private readonly Lazy<IImplementationAnalyzer> _implementations;
    private readonly CapabilityStatementAnalyzer _capabilities;

    public StatementAnalyzer(
        ISymbolTable symbols,
        IExpressionTypeAnalyzer expressions,
        Lazy<IImplementationAnalyzer> implementations)
    {
        _symbols = symbols;
        _expressions = expressions;
        _implementations = implementations;
        _capabilities = new CapabilityStatementAnalyzer(symbols, expressions, implementations);
    }

    public void AnalyzeBlock(BlockStmt block, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        var scope = parentScope.CreateChild();
        foreach (var stmt in block.Statements)
            AnalyzeStatement(stmt, scope, diagnostics);
    }

    public void AnalyzeStatement(Stmt stmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (!StatementAnalyzers.TryGetValue(stmt.GetType(), out var handler))
            return;

        int prevLine = diagnostics.CurrentLine;
        int line = AstSourceMap.GetLine(stmt);
        if (line > 0)
            diagnostics.CurrentLine = line;
        try
        {
            handler(this, stmt, scope, diagnostics);
        }
        finally
        {
            diagnostics.CurrentLine = prevLine;
        }
    }

    private void AnalyzeVarDecl(VarDeclStmt varDecl, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (varDecl.IsInner)
            diagnostics.Error($"Modifier 'inner' is not allowed on local variable '{varDecl.Name}'; it is only allowed on fields inside an implementation or anonymous 'use' block.");

        if (scope.HasLocalFunctionInCurrentBlock(varDecl.Name))
            diagnostics.Error($"Duplicate local name '{varDecl.Name}' in the same block.");

        var varType = MutabilityValidator.ResolveVarDeclType(varDecl, "variable", _expressions, _symbols, scope, diagnostics);
        scope.SetLocal(varDecl.Name, varType, isVar: varDecl.IsVar);
    }

    private void AnalyzeAssign(AssignStmt assign, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (assign.Target is IndexExpr targetIdx)
        {
            AnalyzeIndexAssign(targetIdx, assign.Operator, assign.Value, scope, diagnostics);
            return;
        }

        var targetType = _expressions.AnalyzeShardType(assign.Target, scope, diagnostics);
        var valueType = targetType is not ShardType.UnknownType
            ? _expressions.AnalyzeShardTypeWithExpected(assign.Value, targetType, scope, diagnostics)
            : _expressions.AnalyzeShardType(assign.Value, scope, diagnostics);

        MutabilityValidator.ValidateTargetMutation(assign.Target, _symbols, scope, diagnostics);

        if (assign.Operator != "=")
        {
            ValidateCompoundAssign(assign.Operator, targetType, valueType, diagnostics);
            return;
        }

        if (assign.Target is IdentifierExpr targetId && scope.LookupDeclaredShardType(targetId.Name) is { } declared)
        {
            ValidateAndUpdateLocalAssign(targetId.Name, declared, valueType, scope, diagnostics);
            return;
        }

        if (targetType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(valueType, targetType, _symbols))
            diagnostics.Error($"Cannot assign value of type '{valueType.DisplayName}' to '{targetType.DisplayName}'.");
    }

    private void AnalyzeIndexAssign(
        IndexExpr idx,
        string op,
        Expr valueExpr,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var targetType = _expressions.AnalyzeShardType(idx.Target, scope, diagnostics);
        var indexType = _expressions.AnalyzeShardType(idx.Index, scope, diagnostics);
        if (targetType is ShardType.ErrorUnionType || targetType.IsNullableType)
            diagnostics.Error($"Cannot index '{targetType.DisplayName}'.");
        if (indexType is ShardType.ErrorUnionType || indexType.IsNullableType)
            diagnostics.Error($"Index cannot be '{indexType.DisplayName}'.");

        if (targetType is not ShardType.UnknownType && !targetType.IsMutableType)
            diagnostics.Error($"Cannot modify element of read-only '{targetType.DisplayName}'.");

        if (targetType.AsNonNullable() is ShardType.NamedType { Name: var rawName, TypeArgs: [var rawElem] }
            && _symbols.IsRawArrayName(rawName))
        {
            AnalyzeRawArrayIndexAssign(op, rawElem, valueExpr, scope, diagnostics);
            return;
        }

        if (targetType.AsNonNullable().ToSymbolName() is not string rawTypeName)
        {
            _expressions.AnalyzeShardType(valueExpr, scope, diagnostics);
            return;
        }

        AnalyzeIndexerSetAssign(idx, op, targetType, indexType, rawTypeName, valueExpr, scope, diagnostics);
    }

    private void AnalyzeRawArrayIndexAssign(
        string op,
        ShardType rawElem,
        Expr valueExpr,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var rawValType = _expressions.AnalyzeShardTypeWithExpected(valueExpr, rawElem, scope, diagnostics);
        if (op == "=" && !TypeCompatibility.IsAssignable(rawValType, rawElem, _symbols))
            diagnostics.Error($"Cannot assign value of type '{rawValType.DisplayName}' to element of '{rawElem.DisplayName}'.");
        else if (op != "=")
            ValidateCompoundAssign(op, rawElem, rawValType, diagnostics);
    }

    private void AnalyzeIndexerSetAssign(
        IndexExpr idx,
        string op,
        ShardType targetType,
        ShardType indexType,
        string rawTypeName,
        Expr valueExpr,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var (typeName, effectiveTarget) = ExpressionTypeAnalyzer.ResolveEffectiveTarget(targetType, rawTypeName, scope, _symbols);
        var setMethod = _symbols.FindMethod(typeName, "set");
        if (setMethod is null || setMethod.Parameters.Count != 2)
        {
            _expressions.AnalyzeShardType(valueExpr, scope, diagnostics);
            diagnostics.Error($"Type '{typeName}' does not support index assignment (missing 2-parameter 'set' method).");
            return;
        }

        var setMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols, "set");
        var keyType = SubstituteType(setMethod.Parameters[0].Type, setMap);
        var elemType = SubstituteType(setMethod.Parameters[1].Type, setMap);

        if (idx.Index is IntLiteralExpr or UnaryExpr { Operator: "-", Operand: IntLiteralExpr } && keyType is not ShardType.UnknownType)
            indexType = _expressions.AnalyzeShardTypeWithExpected(idx.Index, keyType, scope, diagnostics);

        if (indexType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(indexType, keyType, _symbols))
            diagnostics.Error($"Indexer 'set' on '{typeName}' expects key '{keyType.DisplayName}', got '{indexType.DisplayName}'.");

        _expressions.CheckRequiredCapabilities(setMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, setMap);

        var valType = _expressions.AnalyzeShardTypeWithExpected(valueExpr, elemType, scope, diagnostics);

        if (op == "=")
        {
            if (elemType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(valType, elemType, _symbols))
                diagnostics.Error($"Cannot assign value of type '{valType.DisplayName}' to indexed element of '{elemType.DisplayName}'.");
            return;
        }

        AnalyzeIndexerCompoundGet(idx, op, typeName, effectiveTarget, scope, diagnostics);
        ValidateCompoundAssign(op, elemType, valType, diagnostics);
    }

    private void AnalyzeIndexerCompoundGet(
        IndexExpr idx,
        string op,
        string typeName,
        ShardType effectiveTarget,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var getMethod = _symbols.FindMethod(typeName, "get");
        if (getMethod is null)
        {
            diagnostics.Error($"Compound index assignment '{op}' on '{typeName}' requires a 'get' method.");
            return;
        }

        var getMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, _symbols, "get");
        _expressions.CheckRequiredCapabilities(getMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, getMap);
        var getRet = SubstituteType(getMethod.ReturnType, getMap);
        (_symbols as SymbolTable)?.RecordExprType(idx, getRet);
    }

    private ShardType SubstituteType(TypeRef? typeRef, IReadOnlyDictionary<string, ShardType>? map)
    {
        var resolved = ShardType.FromTypeRef(typeRef, _symbols);
        return map is not null ? GenericTypeSubstitution.Substitute(resolved, map) : resolved;
    }

    private static void ValidateCompoundAssign(string op, ShardType targetType, ShardType valueType, IDiagnosticSink diagnostics)
    {
        if (targetType is ShardType.ErrorUnionType || valueType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use operator '{op}' on an error union; handle the error with 'or' first.");
        else if (targetType.IsNullableType || valueType.IsNullableType)
            diagnostics.Error($"Cannot use operator '{op}' on a nullable value.");
        else if (targetType is ShardType.NamedType tNamed
            && valueType is ShardType.NamedType vNamed
            && NumericTypes.IsNumeric(tNamed.Name)
            && NumericTypes.IsNumeric(vNamed.Name))
        {
            string tName = NumericTypes.Canonicalize(tNamed.Name);
            string vName = NumericTypes.Canonicalize(vNamed.Name);
            if (tName != vName && tName != "double")
                diagnostics.Error($"Cannot apply compound assignment '{op}' with '{valueType.DisplayName}' to '{targetType.DisplayName}'; convert explicitly.");
        }
    }

    private void ValidateAndUpdateLocalAssign(
        string name,
        ShardType declared,
        ShardType valueType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (!TypeCompatibility.IsAssignable(valueType, declared, _symbols))
        {
            diagnostics.Error($"Cannot assign value of type '{valueType.DisplayName}' to '{name}' of type '{declared.DisplayName}'.");
            return;
        }

        if (declared.IsNullableType)
            scope.SetNarrowed(name, valueType is ShardType.NullType || valueType.IsNullableType ? declared : valueType);
    }

    private void AnalyzeIf(IfStmt ifStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var condType = _expressions.AnalyzeShardType(ifStmt.Condition, scope, diagnostics);
        ValidateConditionType(condType, "if", diagnostics);

        var narrowings = FlowNarrowing.Collect(ifStmt.Condition, scope, _symbols);

        var thenScope = scope.CreateChild();
        FlowNarrowing.Apply(thenScope, narrowings.WhenTrue);
        ApplyIsPatternBindings(ifStmt.Condition, thenScope);
        AnalyzeScopedStatement(ifStmt.ThenBranch, thenScope, diagnostics);

        if (ifStmt.ElseBranch is not null)
        {
            var elseScope = scope.CreateChild();
            FlowNarrowing.Apply(elseScope, narrowings.WhenFalse);
            AnalyzeScopedStatement(ifStmt.ElseBranch, elseScope, diagnostics);
        }

        ApplyExitNarrowing(ifStmt, narrowings, scope);
    }

    private void ApplyExitNarrowing(IfStmt ifStmt, FlowNarrowing.NarrowingSet narrowings, SemanticScope scope)
    {
        bool thenExits = FlowNarrowing.AlwaysExits(ifStmt.ThenBranch, _symbols);
        bool elseExits = ifStmt.ElseBranch is not null && FlowNarrowing.AlwaysExits(ifStmt.ElseBranch, _symbols);

        if (thenExits && !elseExits)
            FlowNarrowing.Apply(scope, narrowings.WhenFalse);
        else if (elseExits && !thenExits)
            FlowNarrowing.Apply(scope, narrowings.WhenTrue);
    }

    private void ApplyIsPatternBindings(Expr condition, SemanticScope thenScope)
    {
        switch (condition)
        {
            case IsExpr { IsNegated: false } isExpr:
                foreach (var (name, type) in _symbols.GetIsPatternBindings(isExpr))
                    thenScope.SetLocal(name, type, isVar: false);
                break;
            case BinaryExpr { Operator: "&&" } andExpr:
                ApplyIsPatternBindings(andExpr.Left, thenScope);
                ApplyIsPatternBindings(andExpr.Right, thenScope);
                break;
        }
    }

    private void AnalyzeWhile(WhileStmt whileStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var condType = _expressions.AnalyzeShardType(whileStmt.Condition, scope, diagnostics);
        ValidateConditionType(condType, "while", diagnostics);

        var narrowings = FlowNarrowing.Collect(whileStmt.Condition, scope, _symbols);
        var bodyScope = scope.CreateChild();
        bodyScope.IsInsideLoop = true;
        FlowNarrowing.Apply(bodyScope, narrowings.WhenTrue);
        AnalyzeScopedStatement(whileStmt.Body, bodyScope, diagnostics);
    }

    private void AnalyzeForRange(ForStmt forRange, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (forRange.Range is BinaryExpr { Operator: ".." } range)
        {
            var leftType = _expressions.AnalyzeShardType(range.Left, scope, diagnostics);
            var rightType = _expressions.AnalyzeShardType(range.Right, scope, diagnostics);
            var intType = ShardType.Named("int");
            if (!TypeCompatibility.IsAssignable(leftType, intType, _symbols))
                diagnostics.Error($"Range start must be 'int', got '{leftType.DisplayName}'.");
            if (!TypeCompatibility.IsAssignable(rightType, intType, _symbols))
                diagnostics.Error($"Range end must be 'int', got '{rightType.DisplayName}'.");
        }
        else
        {
            diagnostics.Error("'for' range expression must use '..'.");
            _expressions.AnalyzeShardType(forRange.Range, scope, diagnostics);
        }

        var loopScope = scope.CreateChild();
        loopScope.IsInsideLoop = true;
        loopScope.SetLocal(forRange.VarName, ShardType.Named("int"));
        AnalyzeScopedStatement(forRange.Body, loopScope, diagnostics);
    }

    internal enum ForInKind { Invalid, CSharpForeach, IteratorCall, DirectIterator }

    internal sealed record ForInPlan(
        ForInKind Kind,
        ShardType ElementType,
        ShardType? IteratorType = null,
        FunctionDecl? IteratorMethod = null,
        IReadOnlyDictionary<string, ShardType>? IteratorTypeMap = null,
        FunctionDecl? HasNextMethod = null,
        FunctionDecl? NextMethod = null,
        IReadOnlyDictionary<string, ShardType>? NextTypeMap = null,
        string? ErrorMessage = null);

    internal static ForInPlan ResolveForInPlan(
        ShardType? collType,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols) =>
        ForInPlanResolver.Resolve(collType, lookupTypeParam, symbols);

    private void AnalyzeForIn(ForInStmt forIn, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var collType = _expressions.AnalyzeShardType(forIn.Collection, scope, diagnostics);
        var plan = ResolveForInPlan(collType, scope.LookupTypeParam, _symbols);
        if (plan.ErrorMessage is not null)
            diagnostics.Error(plan.ErrorMessage);

        if (plan.IteratorMethod is { WithCapabilities.Count: > 0 } iterMethod)
            _expressions.CheckRequiredCapabilities(iterMethod.WithCapabilities, scope, $"Method '{iterMethod.Name}'", diagnostics, plan.IteratorTypeMap);
        if (plan.HasNextMethod is { WithCapabilities.Count: > 0 } hasNextMethod)
            _expressions.CheckRequiredCapabilities(hasNextMethod.WithCapabilities, scope, $"Method '{hasNextMethod.Name}'", diagnostics, plan.NextTypeMap);
        if (plan.NextMethod is { WithCapabilities.Count: > 0 } nextMethod)
            _expressions.CheckRequiredCapabilities(nextMethod.WithCapabilities, scope, $"Method '{nextMethod.Name}'", diagnostics, plan.NextTypeMap);

        var loopScope = scope.CreateChild();
        loopScope.IsInsideLoop = true;
        loopScope.SetLocal(forIn.VarName, plan.ElementType);
        AnalyzeScopedStatement(forIn.Body, loopScope, diagnostics);
    }

    private void AnalyzeForLoop(ForLoopStmt forLoop, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var loopScope = scope.CreateChild();
        loopScope.IsInsideLoop = true;
        if (forLoop.Init is not null) AnalyzeStatement(forLoop.Init, loopScope, diagnostics);
        if (forLoop.Condition is not null)
        {
            var condType = _expressions.AnalyzeShardType(forLoop.Condition, loopScope, diagnostics);
            ValidateConditionType(condType, "for", diagnostics);
        }
        if (forLoop.Step is not null) AnalyzeStatement(forLoop.Step, loopScope, diagnostics);
        AnalyzeScopedStatement(forLoop.Body, loopScope, diagnostics);
    }

    private void AnalyzeReturn(ReturnStmt ret, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.IsInsideTest && ret.Value is not null)
        {
            _expressions.AnalyzeShardType(ret.Value, scope, diagnostics);
            diagnostics.Error("Cannot return a value from a 'test' block.");
            return;
        }

        if (_expressions is ExpressionTypeAnalyzer concrete)
        {
            ReturnValidator.AnalyzeReturnValue(ret.Value, scope.CurrentFunctionReturnType, concrete, _symbols, scope, diagnostics);
            return;
        }

        if (ret.Value is not null)
            _expressions.AnalyzeShardType(ret.Value, scope, diagnostics);
    }

    private static void AnalyzeBreakOrContinue(string keyword, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (!scope.IsInsideLoop)
            diagnostics.Error($"'{keyword}' is not allowed outside of a loop.");
    }

    private void AnalyzeLocalFunction(LocalFunctionStmt localFn, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var fn = localFn.Function;
        if (fn.IsMutable)
            diagnostics.Error($"Local function '{fn.Name}' cannot be declared 'mut'.");
        if (fn.Body is DelegatedBody)
            diagnostics.Error($"Local function '{fn.Name}' cannot use 'by' delegation.");
        if (fn.Body is null)
            diagnostics.Error($"Local function '{fn.Name}' must have a body.");

        if (scope.HasLocalVarInCurrentBlock(fn.Name))
            diagnostics.Error($"Duplicate local name '{fn.Name}' in the same block.");

        var existingOverloads = scope.GetLocalFunctionsInCurrentBlock(fn.Name);
        if (existingOverloads.Count > 0)
        {
            OverloadResolver.CheckOverloadDuplicateAndShadowing(
                existingOverloads.Select(e => e.Decl).ToList(),
                fn,
                "local block",
                _symbols,
                scope,
                diagnostics,
                out _);
        }

        string csName = (_symbols as SymbolTable)?.RegisterLocalFunctionName(localFn) ?? $"__local_{fn.Name}";
        scope.AddLocalFunction(fn, csName);

        var boundaryScope = scope.CreateFunctionBoundaryChild();
        _implementations.Value.AnalyzeFunction(fn, boundaryScope, diagnostics);
    }

    private void AnalyzeNestedTestStmt(TestNode test, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (!scope.IsInsideTest)
            diagnostics.Error("'test' is only allowed at top level or inside another 'test'.");

        AnalyzeTestNode(test, scope, diagnostics);
    }

    public void AnalyzeTestNode(TestNode test, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        int prevLine = diagnostics.CurrentLine;
        if (test.Span.Line > 0)
            diagnostics.CurrentLine = test.Span.Line;
        try
        {
            if (test.Name is LiteralTestName lit)
            {
                var nameType = _expressions.AnalyzeShardType(lit.NameExpr, parentScope, diagnostics);
                if (nameType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(nameType, ShardType.Named("string"), _symbols))
                    diagnostics.Error($"Test name must be 'string', got '{nameType.DisplayName}'.");
            }
            else if (test.Body is ExprStmt { Expression: StringLiteralExpr or InterpolatedStringExpr })
            {
                diagnostics.Warning("Test has a string literal expression without a body.");
            }

            var testScope = parentScope.CreateTestBoundaryChild();
            testScope.Capabilities.SeedTestRunner(_symbols);
            AnalyzeScopedStatement(test.Body, testScope, diagnostics);
        }
        finally
        {
            diagnostics.CurrentLine = prevLine;
        }
    }

    private void AnalyzeExprStmt(ExprStmt exprStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (exprStmt.Expression is SelectExpr selectExpr && _expressions is ExpressionTypeAnalyzer concrete)
        {
            var result = concrete.Selects.AnalyzeSelect(selectExpr, null, isStatement: true, scope, diagnostics);
            (_symbols as SymbolTable)?.RecordExprType(selectExpr, result);
            return;
        }
        _expressions.AnalyzeShardType(exprStmt.Expression, scope, diagnostics);
    }

    private void AnalyzeScopedStatement(Stmt stmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (stmt is BlockStmt block)
        {
            foreach (var inner in block.Statements)
                AnalyzeStatement(inner, scope, diagnostics);
            return;
        }

        AnalyzeStatement(stmt, scope, diagnostics);
    }

    private static void ValidateConditionType(ShardType condType, string stmtName, IDiagnosticSink diagnostics)
    {
        if (condType is ShardType.ErrorUnionType)
            diagnostics.Error($"Condition in '{stmtName}' cannot be an error union '{condType.DisplayName}'; handle the error with 'or' first.");
        else if (condType.IsNullableType)
            diagnostics.Error($"Condition in '{stmtName}' cannot be nullable ('{condType.DisplayName}').");
    }

    internal static string? AnalyzeAnonymousImpl(
        TypeRef ifaceType,
        List<MemberDecl> members,
        SemanticScope scope,
        ISymbolTable symbols,
        IImplementationAnalyzer implementations,
        IDiagnosticSink diagnostics,
        string? libraryMessage = null,
        string? unknownMessage = null) =>
        CapabilityStatementAnalyzer.AnalyzeAnonymousImpl(
            ifaceType,
            members,
            scope,
            symbols,
            implementations,
            diagnostics,
            libraryMessage,
            unknownMessage);

    internal static string ResolveExpressionUseCapabilityKey(ShardType targetType, string ifaceType, ISymbolTable symbols) =>
        CapabilityStatementAnalyzer.ResolveExpressionUseCapabilityKey(targetType, ifaceType, symbols);
}
