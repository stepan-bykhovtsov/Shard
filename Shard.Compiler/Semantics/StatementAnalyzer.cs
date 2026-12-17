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
        [typeof(VarDeclStmt)] = static (self, st, sc, d) => self.AnalyzeVarDecl((VarDeclStmt)st, sc, d),
        [typeof(AssignStmt)] = static (self, st, sc, d) => self.AnalyzeAssign((AssignStmt)st, sc, d),
        [typeof(IfStmt)] = static (self, st, sc, d) => self.AnalyzeIf((IfStmt)st, sc, d),
        [typeof(WhileStmt)] = static (self, st, sc, d) => self.AnalyzeWhile((WhileStmt)st, sc, d),
        [typeof(ForStmt)] = static (self, st, sc, d) => self.AnalyzeForRange((ForStmt)st, sc, d),
        [typeof(ForInStmt)] = static (self, st, sc, d) => self.AnalyzeForIn((ForInStmt)st, sc, d),
        [typeof(ForLoopStmt)] = static (self, st, sc, d) => self.AnalyzeForLoop((ForLoopStmt)st, sc, d),
        [typeof(ReturnStmt)] = static (self, st, sc, d) => self.AnalyzeReturn((ReturnStmt)st, sc, d),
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

        TypeCompatibility.ValidateTypeRef(varDecl.ExplicitType, symbols, diagnostics);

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

    private void ValidateAssignTargetMutability(Expr target, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (target is IdentifierExpr id && scope.LookupDeclaredShardType(id.Name) is not null)
        {
            if (!scope.IsVarBinding(id.Name))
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
        loopScope.SetLocal(forRange.VarName, ShardType.Named("int"));
        AnalyzeScopedStatement(forRange.Body, loopScope, diagnostics);
    }

    private void AnalyzeForIn(ForInStmt forIn, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var collType = expressions.AnalyzeShardType(forIn.Collection, scope, diagnostics);
        if (collType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot iterate over error union '{collType.DisplayName}'; handle the error with 'or' first.");
        else if (collType.IsNullableType)
            diagnostics.Error($"Cannot iterate over nullable value '{collType.DisplayName}'.");

        var loopScope = scope.CreateChild();
        var elemType = collType switch
        {
            ShardType.NamedType { Name: "RawArray", TypeArgs: [var innerType] } => innerType,
            ShardType.NamedType { Name: "string" } => ShardType.Named("char"),
            _ => ShardType.Unknown
        };
        loopScope.SetLocal(forIn.VarName, elemType);
        AnalyzeScopedStatement(forIn.Body, loopScope, diagnostics);
    }

    private void AnalyzeForLoop(ForLoopStmt forLoop, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var loopScope = scope.CreateChild();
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
        if (expressions is ExpressionTypeAnalyzer concrete)
        {
            ReturnValidator.AnalyzeReturnValue(ret.Value, scope.CurrentFunctionReturnType, concrete, symbols, scope, diagnostics);
            return;
        }

        if (ret.Value is not null)
            expressions.AnalyzeShardType(ret.Value, scope, diagnostics);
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
        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                revoke.TargetName,
                $"Cannot revoke library '{revoke.TargetName}'.",
                $"Cannot revoke unknown capability '{revoke.TargetName}'.",
                diagnostics))
            return;

        string capKey = revoke.TargetType is not null
            ? ShardType.CapabilityKey(revoke.TargetType, symbols)
            : revoke.TargetName;
        scope.Capabilities.TryRevoke(capKey, diagnostics.Error);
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
            GenericRefExpr gen => new TypeRef(gen.Name, gen.TypeArgs),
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
        string ifaceName = ifaceType.Name;
        if (!CapabilityValidation.TryValidateInterface(
                symbols,
                ifaceName,
                libraryMessage ?? $"Cannot instantiate library interface '{ifaceName}'.",
                unknownMessage ?? $"Unknown interface '{ifaceName}'.",
                diagnostics))
        {
            return null;
        }

        string capKey = ifaceName;
        var anonScope = scope.CreateChild();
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
            capKey = ShardType.Named(ifaceName, typeArgs: resolvedArgs).ToCapabilityKey();
        }

        implementations.AnalyzeMembers(
            $"anonymous:{capKey}",
            ifaceName,
            members,
            anonScope,
            diagnostics);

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
