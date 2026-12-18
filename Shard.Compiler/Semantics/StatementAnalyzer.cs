using Shard.Compiler.Ast;

namespace Shard.Compiler.Semantics;

public sealed class StatementAnalyzer(
    ISymbolTable symbols,
    IExpressionTypeAnalyzer expressions,
    Lazy<IImplementationAnalyzer> implementations) : IStatementAnalyzer
{
    private static readonly Dictionary<Type, Action<StatementAnalyzer, Stmt, SemanticScope, IDiagnosticSink>> StatementAnalyzers = new()
    {
        [typeof(BlockStmt)] = static (self, st, sc, d) => self.AnalyzeBlock((BlockStmt)st, sc, d),
        [typeof(UseStmt)] = static (self, st, sc, d) => self.AnalyzeUseStmt((UseStmt)st, sc, d),
        [typeof(RevokeStmt)] = static (self, st, sc, d) => self.AnalyzeRevokeStmt((RevokeStmt)st, sc, d),
        [typeof(SelectStmt)] = static (self, st, sc, d) => self.AnalyzeSelectStmt((SelectStmt)st, sc, d),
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

    public void AnalyzeBlock(BlockStmt block, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        var scope = parentScope.CreateChild();
        foreach (var stmt in block.Statements)
            AnalyzeStatement(stmt, scope, diagnostics);
    }

    public void AnalyzeStatement(Stmt stmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (StatementAnalyzers.TryGetValue(stmt.GetType(), out var handler))
            handler(this, stmt, scope, diagnostics);
    }

    private void AnalyzeVarDecl(VarDeclStmt varDecl, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (varDecl.IsInner)
            diagnostics.Error($"Modifier 'inner' is not allowed on local variable '{varDecl.Name}'; it is only allowed on fields inside an implementation or anonymous 'use' block.");

        if (scope.HasLocalFunctionInCurrentBlock(varDecl.Name))
            diagnostics.Error($"Duplicate local name '{varDecl.Name}' in the same block.");

        TypeCompatibility.ValidateTypeRef(varDecl.ExplicitType, symbols, diagnostics, scope);

        if (varDecl.ExplicitType is null)
        {
            var initType = varDecl.Initializer is not null
                ? expressions.AnalyzeShardType(varDecl.Initializer, scope, diagnostics)
                : ShardType.Unknown;
            if (varDecl.IsMutable)
            {
                if (varDecl.Initializer is not null && initType is not ShardType.UnknownType && !initType.IsMutableType)
                    diagnostics.Error($"Cannot initialize 'mut' variable '{varDecl.Name}' with read-only value of type '{initType.DisplayName}'.");
                scope.SetLocal(varDecl.Name, initType.AsMutable(), isVar: varDecl.IsVar);
            }
            else
            {
                scope.SetLocal(varDecl.Name, initType.AsReadOnly(), isVar: varDecl.IsVar);
            }
            return;
        }

        var explicitType = ShardType.FromTypeRef(varDecl.ExplicitType, symbols);
        var explicitInitType = varDecl.Initializer is not null
            ? expressions.AnalyzeShardTypeWithExpected(varDecl.Initializer, explicitType, scope, diagnostics)
            : ShardType.Unknown;
        if (varDecl.Initializer is not null && !TypeCompatibility.IsAssignable(explicitInitType, explicitType, symbols))
            diagnostics.Error($"Cannot assign value of type '{explicitInitType.DisplayName}' to variable '{varDecl.Name}' of type '{explicitType.DisplayName}'.");

        scope.SetLocal(varDecl.Name, explicitType, isVar: varDecl.IsVar);
    }

    private void AnalyzeAssign(AssignStmt assign, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (assign.Target is IndexExpr targetIdx)
        {
            AnalyzeIndexAssign(targetIdx, assign.Operator, assign.Value, scope, diagnostics);
            return;
        }

        var targetType = expressions.AnalyzeShardType(assign.Target, scope, diagnostics);
        var valueType = assign.Operator == "=" && targetType is not ShardType.UnknownType
            ? expressions.AnalyzeShardTypeWithExpected(assign.Value, targetType, scope, diagnostics)
            : expressions.AnalyzeShardType(assign.Value, scope, diagnostics);

        ValidateAssignTargetMutability(assign.Target, scope, diagnostics);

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

        if (targetType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(valueType, targetType, symbols))
            diagnostics.Error($"Cannot assign value of type '{valueType.DisplayName}' to '{targetType.DisplayName}'.");
    }

    private void AnalyzeIndexAssign(
        IndexExpr idx,
        string op,
        Expr valueExpr,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var targetType = expressions.AnalyzeShardType(idx.Target, scope, diagnostics);
        var indexType = expressions.AnalyzeShardType(idx.Index, scope, diagnostics);
        if (targetType is ShardType.ErrorUnionType || targetType.IsNullableType)
            diagnostics.Error($"Cannot index '{targetType.DisplayName}'.");
        if (indexType is ShardType.ErrorUnionType || indexType.IsNullableType)
            diagnostics.Error($"Index cannot be '{indexType.DisplayName}'.");

        if (targetType is not ShardType.UnknownType && !targetType.IsMutableType)
            diagnostics.Error($"Cannot modify element of read-only '{targetType.DisplayName}'.");

        if (targetType.AsNonNullable() is ShardType.NamedType { Name: var rawName, TypeArgs: [var rawElem] }
            && symbols.IsRawArrayName(rawName))
        {
            var rawValType = op == "="
                ? expressions.AnalyzeShardTypeWithExpected(valueExpr, rawElem, scope, diagnostics)
                : expressions.AnalyzeShardType(valueExpr, scope, diagnostics);
            if (op == "=" && !TypeCompatibility.IsAssignable(rawValType, rawElem, symbols))
                diagnostics.Error($"Cannot assign value of type '{rawValType.DisplayName}' to element of '{rawElem.DisplayName}'.");
            else if (op != "=")
                ValidateCompoundAssign(op, rawElem, rawValType, diagnostics);
            return;
        }

        if (targetType.AsNonNullable().ToSymbolName() is not string rawTypeName)
        {
            expressions.AnalyzeShardType(valueExpr, scope, diagnostics);
            return;
        }

        var (typeName, effectiveTarget) = ExpressionTypeAnalyzer.ResolveEffectiveTarget(targetType, rawTypeName, scope, symbols);
        var setMethod = symbols.FindMethod(typeName, "set");
        if (setMethod is null || setMethod.Parameters.Count != 2)
        {
            expressions.AnalyzeShardType(valueExpr, scope, diagnostics);
            diagnostics.Error($"Type '{typeName}' does not support index assignment (missing 2-parameter 'set' method).");
            return;
        }

        var setMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, "set");
        var keyType = ShardType.FromTypeRef(setMethod.Parameters[0].Type, symbols);
        var elemType = ShardType.FromTypeRef(setMethod.Parameters[1].Type, symbols);
        if (setMap is not null)
        {
            keyType = GenericTypeSubstitution.Substitute(keyType, setMap);
            elemType = GenericTypeSubstitution.Substitute(elemType, setMap);
        }

        if (indexType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(indexType, keyType, symbols))
            diagnostics.Error($"Indexer 'set' on '{typeName}' expects key '{keyType.DisplayName}', got '{indexType.DisplayName}'.");

        expressions.CheckRequiredCapabilities(setMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, setMap);

        var valType = op == "="
            ? expressions.AnalyzeShardTypeWithExpected(valueExpr, elemType, scope, diagnostics)
            : expressions.AnalyzeShardType(valueExpr, scope, diagnostics);

        if (op == "=")
        {
            if (elemType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(valType, elemType, symbols))
                diagnostics.Error($"Cannot assign value of type '{valType.DisplayName}' to indexed element of '{elemType.DisplayName}'.");
            return;
        }

        var getMethod = symbols.FindMethod(typeName, "get");
        if (getMethod is null)
            diagnostics.Error($"Compound index assignment '{op}' on '{typeName}' requires a 'get' method.");
        else
        {
            var getMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, "get");
            expressions.CheckRequiredCapabilities(getMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, getMap);
            var getRet = ShardType.FromTypeRef(getMethod.ReturnType, symbols);
            if (getMap is not null)
                getRet = GenericTypeSubstitution.Substitute(getRet, getMap);
            (symbols as SymbolTable)?.RecordExprType(idx, getRet);
        }

        ValidateCompoundAssign(op, elemType, valType, diagnostics);
    }

    private void ValidateAssignTargetMutability(Expr target, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (target is IdentifierExpr id && scope.LookupDeclaredShardType(id.Name) is not null)
        {
            if (scope.IsOuterToTestBoundary(id.Name))
                diagnostics.Error($"Cannot modify outer variable '{id.Name}' inside 'test'.");
            else if (!scope.IsVarBinding(id.Name))
                diagnostics.Error($"Cannot reassign immutable 'val' binding '{id.Name}'.");
            else if (scope.IsInsideImpl && !scope.IsInsideMutableMethod && scope.IsMemberField(id.Name) && !scope.IsInnerBinding(id.Name))
                diagnostics.Error($"Cannot modify field '{id.Name}' inside non-mut method; mark the method 'mut fun' or the field 'inner'.");
            return;
        }

        if (target is MemberAccessExpr ma && symbols.GetExprType(ma.Target) is { } objType && objType is not ShardType.UnknownType)
        {
            if (objType.AsNonNullable().ToSymbolName() is string typeName)
            {
                var field = symbols.FindField(typeName, ma.MemberName);
                if (field is not null && !field.IsVar)
                    diagnostics.Error($"Cannot assign to immutable 'val' field '{ma.MemberName}' on '{typeName}'.");
            }

            if (!objType.IsMutableType)
                diagnostics.Error($"Cannot modify field '{ma.MemberName}' on read-only '{objType.DisplayName}'.");
        }
    }

    private static void ValidateCompoundAssign(string op, ShardType targetType, ShardType valueType, IDiagnosticSink diagnostics)
    {
        if (targetType is ShardType.ErrorUnionType || valueType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use operator '{op}' on an error union; handle the error with 'or' first.");
        else if (targetType.IsNullableType || valueType.IsNullableType)
            diagnostics.Error($"Cannot use operator '{op}' on a nullable value.");
    }

    private void ValidateAndUpdateLocalAssign(
        string name,
        ShardType declared,
        ShardType valueType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        if (!TypeCompatibility.IsAssignable(valueType, declared, symbols))
        {
            diagnostics.Error($"Cannot assign value of type '{valueType.DisplayName}' to '{name}' of type '{declared.DisplayName}'.");
            return;
        }

        if (declared.IsNullableType)
            scope.SetNarrowed(name, valueType is ShardType.NullType || valueType.IsNullableType ? declared : valueType);
    }

    private void AnalyzeIf(IfStmt ifStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var condType = expressions.AnalyzeShardType(ifStmt.Condition, scope, diagnostics);
        ValidateConditionType(condType, "if", diagnostics);

        var narrowings = FlowNarrowing.Collect(ifStmt.Condition, scope, symbols);

        var thenScope = scope.CreateChild();
        FlowNarrowing.Apply(thenScope, narrowings.WhenTrue);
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
        bool thenExits = FlowNarrowing.AlwaysExits(ifStmt.ThenBranch, symbols);
        bool elseExits = ifStmt.ElseBranch is not null && FlowNarrowing.AlwaysExits(ifStmt.ElseBranch, symbols);

        if (thenExits && !elseExits)
            FlowNarrowing.Apply(scope, narrowings.WhenFalse);
        else if (elseExits && !thenExits)
            FlowNarrowing.Apply(scope, narrowings.WhenTrue);
    }

    private void AnalyzeWhile(WhileStmt whileStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var condType = expressions.AnalyzeShardType(whileStmt.Condition, scope, diagnostics);
        ValidateConditionType(condType, "while", diagnostics);

        var narrowings = FlowNarrowing.Collect(whileStmt.Condition, scope, symbols);
        var bodyScope = scope.CreateChild();
        bodyScope.IsInsideLoop = true;
        FlowNarrowing.Apply(bodyScope, narrowings.WhenTrue);
        AnalyzeScopedStatement(whileStmt.Body, bodyScope, diagnostics);
    }

    private void AnalyzeForRange(ForStmt forRange, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (forRange.Range is BinaryExpr { Operator: ".." } range)
        {
            var leftType = expressions.AnalyzeShardType(range.Left, scope, diagnostics);
            var rightType = expressions.AnalyzeShardType(range.Right, scope, diagnostics);
            var intType = ShardType.Named("int");
            if (!TypeCompatibility.IsAssignable(leftType, intType, symbols))
                diagnostics.Error($"Range start must be 'int', got '{leftType.DisplayName}'.");
            if (!TypeCompatibility.IsAssignable(rightType, intType, symbols))
                diagnostics.Error($"Range end must be 'int', got '{rightType.DisplayName}'.");
        }
        else
        {
            diagnostics.Error("'for' range expression must use '..'.");
            expressions.AnalyzeShardType(forRange.Range, scope, diagnostics);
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
        ISymbolTable symbols)
    {
        if (collType is null or ShardType.UnknownType)
            return new(ForInKind.Invalid, ShardType.Unknown);

        if (collType is ShardType.ErrorUnionType)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Cannot iterate over error union '{collType.DisplayName}'; handle the error with 'or' first.");

        if (collType.IsNullableType)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Cannot iterate over nullable value '{collType.DisplayName}'.");

        if (collType is ShardType.NamedType { Name: var rawCollName, TypeArgs: [var innerType] }
            && symbols.IsRawArrayName(rawCollName))
            return new(ForInKind.CSharpForeach, innerType);

        if (collType is ShardType.NamedType { Name: "string" })
            return new(ForInKind.CSharpForeach, ShardType.Named("char"));

        if (collType.ToSymbolName() is not string rawTypeName)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Type '{collType.DisplayName}' is not iterable.");

        var (effectiveTypeName, effectiveTarget) = ResolveTargetWithTypeParams(collType, rawTypeName, lookupTypeParam, symbols);
        if (symbols.FindMethod(effectiveTypeName, "iterator") is { Parameters.Count: 0 } iteratorMethod)
        {
            if (iteratorMethod.IsMutable && !collType.IsMutableType)
                return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Cannot iterate over read-only '{collType.DisplayName}' because 'iterator()' is 'mut'.");

            var iterMap = GenericTypeSubstitution.BuildMemberTypeMap(effectiveTarget, symbols, "iterator");
            var iterType = ShardType.FromTypeRef(iteratorMethod.ReturnType, symbols);
            if (iterMap is not null)
                iterType = GenericTypeSubstitution.Substitute(iterType, iterMap);

            return ResolveIteratorMethods(
                ForInKind.IteratorCall,
                collType,
                iterType,
                iteratorMethod,
                iterMap,
                lookupTypeParam,
                symbols);
        }

        if (symbols.FindMethod(effectiveTypeName, "hasNext") is { Parameters.Count: 0 }
            && symbols.FindMethod(effectiveTypeName, "next") is { Parameters.Count: 0 })
        {
            return ResolveIteratorMethods(
                ForInKind.DirectIterator,
                collType,
                collType,
                null,
                null,
                lookupTypeParam,
                symbols);
        }

        return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Type '{collType.DisplayName}' is not iterable.");
    }

    private static ForInPlan ResolveIteratorMethods(
        ForInKind kind,
        ShardType collType,
        ShardType iterType,
        FunctionDecl? iteratorMethod,
        IReadOnlyDictionary<string, ShardType>? iterMap,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols)
    {
        if (iterType is ShardType.ErrorUnionType)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Iterator returned for '{collType.DisplayName}' cannot be an error union ('{iterType.DisplayName}').");

        if (iterType.IsNullableType)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Iterator returned for '{collType.DisplayName}' cannot be nullable ('{iterType.DisplayName}').");

        if (iterType.ToSymbolName() is not string rawIterName)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Type '{iterType.DisplayName}' is not a valid iterator.");

        var (iterTypeName, iterTarget) = ResolveTargetWithTypeParams(iterType, rawIterName, lookupTypeParam, symbols);
        var hasNextMethod = symbols.FindMethod(iterTypeName, "hasNext");
        var nextMethod = symbols.FindMethod(iterTypeName, "next");
        if (hasNextMethod is null || hasNextMethod.Parameters.Count != 0 || nextMethod is null || nextMethod.Parameters.Count != 0)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Iterator type '{iterType.DisplayName}' must declare parameterless 'hasNext()' and 'next()' methods.");

        if ((hasNextMethod.IsMutable || nextMethod.IsMutable) && !iterType.IsMutableType)
        {
            string reason = kind == ForInKind.DirectIterator
                ? $"Cannot iterate over read-only '{collType.DisplayName}' because 'next()' is 'mut'; mark it 'mut'."
                : $"Iterator '{iterType.DisplayName}' returned by '{collType.DisplayName}.iterator()' must be 'mut' because 'next()' is 'mut'.";
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: reason);
        }

        var hasNextMap = GenericTypeSubstitution.BuildMemberTypeMap(iterTarget, symbols, "hasNext");
        var hasNextRet = ShardType.FromTypeRef(hasNextMethod.ReturnType, symbols);
        if (hasNextMap is not null)
            hasNextRet = GenericTypeSubstitution.Substitute(hasNextRet, hasNextMap);
        if (hasNextRet is not ShardType.NamedType { Name: "bool", IsNullable: false })
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Method 'hasNext()' on '{iterType.DisplayName}' must return 'bool', got '{hasNextRet.DisplayName}'.");

        var nextMap = GenericTypeSubstitution.BuildMemberTypeMap(iterTarget, symbols, "next");
        var elemType = ShardType.FromTypeRef(nextMethod.ReturnType, symbols);
        if (nextMap is not null)
            elemType = GenericTypeSubstitution.Substitute(elemType, nextMap);
        if (elemType is ShardType.VoidType)
            return new(ForInKind.Invalid, ShardType.Unknown, ErrorMessage: $"Method 'next()' on '{iterType.DisplayName}' cannot return 'void'.");

        return new(kind, elemType, iterType, iteratorMethod, iterMap, hasNextMethod, nextMethod, nextMap);
    }

    private static (string TypeName, ShardType EffectiveTarget) ResolveTargetWithTypeParams(
        ShardType targetType,
        string rawTypeName,
        Func<string, TypeParameter?> lookupTypeParam,
        ISymbolTable symbols)
    {
        if (lookupTypeParam(rawTypeName) is { Constraint: { } constraintRef })
            return (symbols.ResolveTypeRefName(constraintRef), ShardType.FromTypeRef(constraintRef, symbols));
        return (rawTypeName, targetType);
    }

    private void AnalyzeForIn(ForInStmt forIn, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var collType = expressions.AnalyzeShardType(forIn.Collection, scope, diagnostics);
        var plan = ResolveForInPlan(collType, scope.LookupTypeParam, symbols);
        if (plan.ErrorMessage is not null)
            diagnostics.Error(plan.ErrorMessage);

        if (plan.IteratorMethod is { WithCapabilities.Count: > 0 } iterMethod)
            expressions.CheckRequiredCapabilities(iterMethod.WithCapabilities, scope, $"Method '{iterMethod.Name}'", diagnostics, plan.IteratorTypeMap);
        if (plan.HasNextMethod is { WithCapabilities.Count: > 0 } hasNextMethod)
            expressions.CheckRequiredCapabilities(hasNextMethod.WithCapabilities, scope, $"Method '{hasNextMethod.Name}'", diagnostics, plan.NextTypeMap);
        if (plan.NextMethod is { WithCapabilities.Count: > 0 } nextMethod)
            expressions.CheckRequiredCapabilities(nextMethod.WithCapabilities, scope, $"Method '{nextMethod.Name}'", diagnostics, plan.NextTypeMap);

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
            var condType = expressions.AnalyzeShardType(forLoop.Condition, loopScope, diagnostics);
            ValidateConditionType(condType, "for", diagnostics);
        }
        if (forLoop.Step is not null) AnalyzeStatement(forLoop.Step, loopScope, diagnostics);
        AnalyzeScopedStatement(forLoop.Body, loopScope, diagnostics);
    }

    private void AnalyzeReturn(ReturnStmt ret, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (scope.IsInsideTest && ret.Value is not null)
        {
            expressions.AnalyzeShardType(ret.Value, scope, diagnostics);
            diagnostics.Error("Cannot return a value from a 'test' block.");
            return;
        }

        if (expressions is ExpressionTypeAnalyzer concrete)
        {
            ReturnValidator.AnalyzeReturnValue(ret.Value, scope.CurrentFunctionReturnType, concrete, symbols, scope, diagnostics);
            return;
        }

        if (ret.Value is not null)
            expressions.AnalyzeShardType(ret.Value, scope, diagnostics);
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
                $"local block",
                symbols,
                scope,
                diagnostics,
                out _);
        }

        string csName = (symbols as SymbolTable)?.RegisterLocalFunctionName(localFn) ?? $"__local_{fn.Name}";
        scope.AddLocalFunction(fn, csName);

        var boundaryScope = scope.CreateFunctionBoundaryChild();
        implementations.Value.AnalyzeFunction(fn, boundaryScope, diagnostics);
    }

    private void AnalyzeNestedTestStmt(TestNode test, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (!scope.IsInsideTest)
            diagnostics.Error("'test' is only allowed at top level or inside another 'test'.");

        AnalyzeTestNode(test, scope, diagnostics);
    }

    public void AnalyzeTestNode(TestNode test, SemanticScope parentScope, IDiagnosticSink diagnostics)
    {
        if (test.Name is LiteralTestName lit)
        {
            var nameType = expressions.AnalyzeShardType(lit.NameExpr, parentScope, diagnostics);
            if (nameType is not ShardType.UnknownType && !TypeCompatibility.IsAssignable(nameType, ShardType.Named("string"), symbols))
                diagnostics.Error($"Test name must be 'string', got '{nameType.DisplayName}'.");
        }
        else if (test.Body is ExprStmt { Expression: StringLiteralExpr or InterpolatedStringExpr })
        {
            diagnostics.Warning("Test has a string literal expression without a body.");
        }

        var testScope = parentScope.CreateTestBoundaryChild();
        testScope.Capabilities.SeedTestRunner(symbols);
        AnalyzeScopedStatement(test.Body, testScope, diagnostics);
    }

    private void AnalyzeExprStmt(ExprStmt exprStmt, SemanticScope scope, IDiagnosticSink diagnostics) =>
        expressions.AnalyzeShardType(exprStmt.Expression, scope, diagnostics);

    private void AnalyzeScopedStatement(Stmt stmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (stmt is BlockStmt block)
        {
            foreach (var inner in block.Statements)
                AnalyzeStatement(inner, scope, diagnostics);
        }
        else
        {
            AnalyzeStatement(stmt, scope, diagnostics);
        }
    }

    private static void ValidateConditionType(ShardType condType, string stmtName, IDiagnosticSink diagnostics)
    {
        if (condType is ShardType.ErrorUnionType)
            diagnostics.Error($"Condition in '{stmtName}' cannot be an error union '{condType.DisplayName}'; handle the error with 'or' first.");
        else if (condType.IsNullableType)
            diagnostics.Error($"Condition in '{stmtName}' cannot be nullable ('{condType.DisplayName}').");
    }

    private void AnalyzeRevokeStmt(RevokeStmt revoke, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        string targetIfaceName = revoke.TargetName;
        if (revoke.TargetType is not null)
        {
            TypeCompatibility.ValidateTypeRef(revoke.TargetType, symbols, diagnostics, scope);
            targetIfaceName = symbols.ResolveTypeRefName(revoke.TargetType);
        }
        else if (scope.UnitScope is { } unitScope)
        {
            targetIfaceName = unitScope.ResolveSymbol(null, revoke.TargetName, SymbolKindFilter.Interface, diagnostics)
                ?? revoke.TargetName;
        }

        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                targetIfaceName,
                $"Cannot revoke library '{revoke.TargetName}'.",
                $"Cannot revoke unknown capability '{revoke.TargetName}'.",
                diagnostics))
            return;

        string capKey = revoke.TargetType is not null
            ? ShardType.CapabilityKey(revoke.TargetType, symbols)
            : targetIfaceName;
        scope.Capabilities.TryRevoke(capKey, diagnostics.Error);
    }

    private void AnalyzeSelectStmt(SelectStmt selectStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        switch (selectStmt.Target)
        {
            case ImplRefExpr implRef:
            {
                string? resolvedLibKey = scope.UnitScope?.ResolveImplKey(
                    implRef.Namespace,
                    implRef.ImplName,
                    implRef.InterfaceType,
                    isLibrary: true,
                    scope,
                    diagnostics);

                if (resolvedLibKey is null && (implRef.Namespace is null || implRef.InterfaceType.Namespace is not null))
                    TypeCompatibility.ValidateTypeRef(implRef.InterfaceType, symbols, diagnostics, scope);

                string resolvedIfaceName = symbols.ResolveTypeRefName(implRef.InterfaceType);
                string libKey = resolvedLibKey ?? SymbolTable.ImplKey(implRef.ImplName, resolvedIfaceName);

                if (resolvedLibKey is not null && symbols.Libraries.ContainsKey(resolvedLibKey))
                {
                    if (implRef.TypeArgs is { Count: > 0 } || implRef.InterfaceType.TypeArgs.Count > 0)
                        diagnostics.Error($"Library '{libKey}' cannot take generic type arguments in 'select'.");
                    (symbols as SymbolTable)?.RecordExprType(implRef, ShardType.Named(libKey));
                    (symbols as SymbolTable)?.RecordResolvedExprSymbol(implRef, libKey);
                    string actualIface = symbols.ResolveTypeRefName(symbols.Libraries[resolvedLibKey].InterfaceType!);
                    scope.SelectLibrary(actualIface, libKey);
                }
                else if (symbols.FindLibrary(implRef.ImplName, resolvedIfaceName) is not null)
                {
                    if (implRef.TypeArgs is { Count: > 0 } || implRef.InterfaceType.TypeArgs.Count > 0)
                        diagnostics.Error($"Library '{libKey}' cannot take generic type arguments in 'select'.");
                    (symbols as SymbolTable)?.RecordExprType(implRef, ShardType.Named(libKey));
                    (symbols as SymbolTable)?.RecordResolvedExprSymbol(implRef, libKey);
                    scope.SelectLibrary(resolvedIfaceName, libKey);
                }
                else
                {
                    string? implMatchKey = scope.UnitScope?.ResolveImplKey(
                        implRef.Namespace,
                        implRef.ImplName,
                        implRef.InterfaceType,
                        isLibrary: false,
                        scope,
                        null) ?? libKey;
                    if (symbols.Implementations.ContainsKey(implMatchKey))
                    {
                        diagnostics.Error($"'{implMatchKey}' is an interface implementation, not a library; 'select' expects a 'library' implementing a 'library interface'.");
                    }
                    else if (symbols.Interfaces.TryGetValue(resolvedIfaceName, out var iface) && !iface.IsLibrary)
                    {
                        diagnostics.Error($"Cannot 'select' non-library interface '{iface.Name}'.");
                    }
                    else
                    {
                        diagnostics.Error($"Unknown library '{libKey}'.");
                    }
                }
                break;
            }

            case QualifiedRefExpr qr:
            {
                string? symKey = scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Any, diagnostics);
                if (symKey is not null && symbols.Interfaces.TryGetValue(symKey, out var iface) && iface.IsLibrary)
                    diagnostics.Error($"Cannot 'select' library interface '{qr.Name}' directly; specify a library implementation like '<Name>:{qr.Name}'.");
                else if (symKey is not null && symbols.Libraries.ContainsKey(symKey))
                    diagnostics.Error($"Library '{qr.Name}' does not implement a 'library interface' and cannot be used with 'select'.");
                else
                    diagnostics.Error("'select' expects a '<Name>:<LibraryInterface>' library.");
                break;
            }

            case IdentifierExpr id when (scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Interface) ?? id.Name) is var ifaceKey
                && symbols.Interfaces.TryGetValue(ifaceKey, out var iface) && iface.IsLibrary:
                diagnostics.Error($"Cannot 'select' library interface '{id.Name}' directly; specify a library implementation like '<Name>:{id.Name}'.");
                break;

            case IdentifierExpr id when (scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Library) ?? id.Name) is var libKey
                && symbols.FindLibrary(libKey) is not null:
                diagnostics.Error($"Library '{id.Name}' does not implement a 'library interface' and cannot be used with 'select'.");
                break;

            default:
                diagnostics.Error("'select' expects a '<Name>:<LibraryInterface>' library.");
                break;
        }
    }

    private void AnalyzeUseStmt(UseStmt useStmt, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (useStmt.AnonymousImplMembers is not null)
            AnalyzeAnonymousUse(useStmt.Target, useStmt.AnonymousImplMembers, scope, diagnostics);
        else
            AnalyzeExpressionUse(useStmt.Target, scope, diagnostics);
    }

    private void AnalyzeAnonymousUse(
        Expr target,
        List<MemberDecl> members,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var ifaceType = target switch
        {
            IdentifierExpr id => new TypeRef(id.Name, []),
            QualifiedRefExpr qr => new TypeRef(qr.Name, [], Namespace: qr.Namespace),
            GenericRefExpr gen => new TypeRef(gen.Name, gen.TypeArgs, Namespace: gen.Namespace),
            _ => null
        };
        if (ifaceType is null)
        {
            diagnostics.Error("'use Interface { ... }' requires a valid interface name.");
            return;
        }

        string? capKey = AnalyzeAnonymousImpl(
            ifaceType,
            members,
            scope,
            symbols,
            implementations.Value,
            diagnostics,
            $"Cannot 'use' library interface '{ifaceType.Name}'.",
            "'use Interface { ... }' requires a valid interface name.");
        if (capKey is null)
            return;

        (symbols as SymbolTable)?.RecordResolvedExprSymbol(target, capKey);
        scope.Capabilities.TryUse(symbols, capKey, isMutable: true, diagnostics.Error, diagnostics.Warning);
    }

    internal static string? AnalyzeAnonymousImpl(
        TypeRef ifaceType,
        List<MemberDecl> members,
        SemanticScope scope,
        ISymbolTable symbols,
        IImplementationAnalyzer implementations,
        IDiagnosticSink diagnostics,
        string? libraryMessage = null,
        string? unknownMessage = null)
    {
        TypeCompatibility.ValidateTypeRef(ifaceType, symbols, diagnostics, scope);
        string ifaceName = symbols.ResolveTypeRefName(ifaceType);
        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                ifaceName,
                libraryMessage ?? $"Cannot instantiate library interface '{ifaceType.Name}'.",
                unknownMessage ?? $"Unknown interface '{ifaceType.Name}'.",
                diagnostics))
        {
            return null;
        }

        string capKey = ifaceName;
        var anonScope = scope.CreateChild();
        ShardType? anonTarget = null;
        if (ifaceType.TypeArgs.Count > 0 && symbols.Interfaces.TryGetValue(ifaceName, out var ifaceDecl))
        {
            var resolvedArgs = ifaceType.TypeArgs.OfType<TypeRefArg>().Select(a => ShardType.FromTypeRef(a.Type, symbols)).ToList();
            if (ifaceDecl.TypeParams is { Count: > 0 } tp)
            {
                if (resolvedArgs.Count != tp.Count)
                    diagnostics.Error($"Interface '{ifaceName}' expects {tp.Count} type argument(s), got {resolvedArgs.Count}.");
                else
                    GenericTypeSubstitution.ValidateConstraints(tp, resolvedArgs, symbols, diagnostics, $"anonymous '{ifaceName}'");
            }
            anonTarget = ShardType.Named(ifaceName, typeArgs: resolvedArgs);
            capKey = anonTarget.ToCapabilityKey();
        }

        if (implementations is ImplementationAnalyzer concreteImpl)
        {
            concreteImpl.AnalyzeMembers(
                $"anonymous:{capKey}",
                ifaceName,
                members,
                anonScope,
                diagnostics,
                usesDependencies: null,
                ifaceTarget: anonTarget);
        }
        else
        {
            implementations.AnalyzeMembers(
                $"anonymous:{capKey}",
                ifaceName,
                members,
                anonScope,
                diagnostics);
        }

        return capKey;
    }

    private void AnalyzeExpressionUse(Expr target, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var targetType = expressions.AnalyzeShardType(target, scope, diagnostics);
        if (targetType is ShardType.ErrorUnionType)
        {
            diagnostics.Error($"Cannot 'use' error union '{targetType.DisplayName}'; handle the error with 'or' first.");
            return;
        }

        if (targetType.IsNullableType)
        {
            diagnostics.Error($"Cannot 'use' nullable value '{targetType.DisplayName}'.");
            return;
        }

        if (targetType.ToSymbolName() is not string targetTypeName)
            return;

        string ifaceType = targetType is ShardType.ImplType impl
            ? impl.InterfaceName
            : symbols.GetImplementationInterface(targetTypeName) ?? targetTypeName;

        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                ifaceType,
                $"Cannot 'use' library '{ifaceType}'.",
                $"'use' expects an interface implementation, got '{targetType.DisplayName}'.",
                diagnostics))
            return;

        string capKey = ResolveExpressionUseCapabilityKey(targetType, ifaceType, symbols);
        scope.Capabilities.TryUse(symbols, capKey, isMutable: targetType.IsMutableType, diagnostics.Error, diagnostics.Warning);
    }

    internal static string ResolveExpressionUseCapabilityKey(ShardType targetType, string ifaceType, ISymbolTable symbols)
    {
        if (targetType is ShardType.NamedType n && n.Name == ifaceType)
            return n.ToCapabilityKey();

        if (targetType is ShardType.ImplType impl
            && symbols.Implementations.TryGetValue(SymbolTable.ImplKey(impl.ImplName, impl.InterfaceName), out var implDecl))
        {
            if (impl.TypeArgs is { Count: > 0 } implArgs && implDecl.TypeParams is { Count: > 0 } implParams)
            {
                var typeMap = GenericTypeSubstitution.BuildTypeMap(implParams, implArgs);
                var ifaceArgs = implDecl.InterfaceType.TypeArgs
                    .OfType<TypeRefArg>()
                    .Select(a => GenericTypeSubstitution.Substitute(ShardType.FromTypeRef(a.Type, symbols), typeMap))
                    .ToList();
                return ShardType.Named(ifaceType, typeArgs: ifaceArgs).ToCapabilityKey();
            }
            return ShardType.CapabilityKey(implDecl.InterfaceType, symbols);
        }

        return ifaceType;
    }
}
