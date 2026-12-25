using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Capabilities;
using Shard.Compiler.Semantics.Statements;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.Semantics.Expressions;

/// <summary>
/// Analyzes type casts (<c>as</c>), type checks (<c>is</c>), unary/postfix operators,
/// equality/comparison/arithmetic binary operators, and short-circuit logical expressions.
/// </summary>
internal sealed class OperatorAndCastAnalyzer(
    ISymbolTable symbols,
    ExpressionTypeAnalyzer expressions,
    CapabilityCheckHelper capabilities)
{
    private static readonly HashSet<string> EqualityOperators = ["==", "!=", "===", "!=="];
    private static readonly HashSet<string> OrderingOperators = ["<", "<=", ">", ">="];

    public ShardType AnalyzeAsExpr(AsExpr asExpr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var sourceType = expressions.AnalyzeExpr(asExpr.Target, scope, diagnostics);
        TypeCompatibility.ValidateTypeRef(asExpr.TargetType, symbols, diagnostics, scope);
        string targetType = symbols.ResolveTypeRefName(asExpr.TargetType);

        if (scope.LookupTypeParam(targetType) is not null)
        {
            if (sourceType is ShardType.ErrorUnionType)
                diagnostics.Error($"Cannot cast error union '{sourceType.DisplayName}' with 'as'; handle the error with 'or' first.");
            return ShardType.FromTypeRef(asExpr.TargetType, symbols);
        }

        if (!symbols.IsKnownType(targetType))
        {
            diagnostics.Error($"Unknown target type '{asExpr.TargetType.Name}' in 'as' cast.");
            return ShardType.Named(targetType);
        }

        if (sourceType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot cast error union '{sourceType.DisplayName}' with 'as'; handle the error with 'or' first.");
        else if (sourceType is not ShardType.UnknownType && !sourceType.IsMutableType && asExpr.TargetType.IsMutable)
            diagnostics.Error($"Cannot cast read-only '{sourceType.DisplayName}' to mutable 'mut {targetType}' with 'as'.");
        else if (sourceType is not ShardType.UnknownType && !CanCastUp(sourceType, targetType))
            ReportInvalidCast(sourceType, targetType, diagnostics);

        return ShardType.FromTypeRef(asExpr.TargetType, symbols);
    }

    private void ReportInvalidCast(ShardType sourceType, string targetType, IDiagnosticSink diagnostics)
    {
        if (sourceType is ShardType.NamedType sNamed
            && symbols.Interfaces.ContainsKey(sNamed.Name)
            && symbols.Interfaces.ContainsKey(targetType))
        {
            diagnostics.Error($"Interface downcast from '{sNamed.Name}' to '{targetType}' is forbidden.");
            return;
        }

        diagnostics.Error($"Cannot cast '{sourceType.DisplayName}' to '{targetType}' with 'as'.");
    }

    public ShardType AnalyzeIsExpr(IsExpr isExpr, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var sourceType = expressions.AnalyzeExpr(isExpr.Target, scope, diagnostics);
        if (sourceType is ShardType.ErrorUnionType)
            diagnostics.Error($"Cannot use 'is' directly on error union '{sourceType.DisplayName}'; handle the error with 'or' first.");

        if (isExpr.TypeOrNull is NullLiteralExpr && isExpr.MatchPattern is null)
            return ShardType.Named("bool");

        if (isExpr.MatchPattern is not null)
            return expressions.MatchAndPatterns.AnalyzePatternIsExpr(isExpr, sourceType, scope, diagnostics);

        if (TryValidateErrorIsTarget(isExpr.TypeOrNull, sourceType, scope, diagnostics))
            return ShardType.Named("bool");

        if (TryValidateUnionOrEnumIsTarget(isExpr.TypeOrNull, sourceType, scope, diagnostics))
            return ShardType.Named("bool");

        string? ifaceTarget = isExpr.TypeOrNull switch
        {
            QualifiedRefExpr qIface => scope.UnitScope?.ResolveSymbol(qIface.Namespace, qIface.Name, SymbolKindFilter.Interface)
                ?? ModulePathHelper.CanonicalName(qIface.Namespace, qIface.Name),
            IdentifierExpr typeId => scope.UnitScope?.ResolveSymbol(null, typeId.Name, SymbolKindFilter.Interface)
                ?? typeId.Name,
            _ => null
        };
        if (ifaceTarget is not null && symbols.Interfaces.ContainsKey(ifaceTarget))
        {
            diagnostics.Error($"Operator 'is' is forbidden for interfaces ('{ifaceTarget}'); it is only allowed for 'data' types, errors, and 'null'.");
            return ShardType.Named("bool");
        }

        if (IsInterfaceOrImplType(sourceType))
            diagnostics.Error($"Operator 'is' cannot be used on interface type '{sourceType.DisplayName}'.");

        return ShardType.Named("bool");
    }

    private bool TryValidateErrorIsTarget(Expr typeOrNull, ShardType sourceType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (typeOrNull is MemberAccessExpr ma)
        {
            string? resolvedErr = FlowNarrowing.ResolveErrorKey(ma.Target, scope, symbols, fallbackToCanonical: true);
            if (resolvedErr is not null && symbols.Errors.TryGetValue(resolvedErr, out var errDecl))
            {
                (symbols as SymbolTable)?.RecordResolvedExprSymbol(ma.Target, resolvedErr);
                if (errDecl.Variants.All(v => v.Name != ma.MemberName))
                    diagnostics.Error($"Error type '{errDecl.Name}' does not contain variant '{ma.MemberName}'.");
                else
                    ValidateErrorSourceCompatibility(sourceType, resolvedErr, $"{resolvedErr}.{ma.MemberName}", diagnostics);
                return true;
            }
        }

        string? directErr = FlowNarrowing.ResolveErrorKey(typeOrNull, scope, symbols, fallbackToCanonical: true);
        if (directErr is not null && symbols.Errors.ContainsKey(directErr))
        {
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(typeOrNull, directErr);
            ValidateErrorSourceCompatibility(sourceType, directErr, directErr, diagnostics);
            return true;
        }

        return false;
    }

    private bool TryValidateUnionOrEnumIsTarget(Expr typeOrNull, ShardType sourceType, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (typeOrNull is not MemberAccessExpr ma)
            return false;

        string? key = ma.Target switch
        {
            QualifiedRefExpr qr => scope.UnitScope?.ResolveSymbol(qr.Namespace, qr.Name, SymbolKindFilter.Type)
                ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name),
            IdentifierExpr id => scope.UnitScope?.ResolveSymbol(null, id.Name, SymbolKindFilter.Type)
                ?? id.Name,
            _ => null
        };
        if (key is null)
            return false;

        if (symbols.Unions.TryGetValue(key, out var uDecl))
        {
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(ma.Target, key);
            if (uDecl.Variants.All(v => v.Name != ma.MemberName))
                diagnostics.Error($"Union '{uDecl.Name}' does not contain variant '{ma.MemberName}'.");
            else if (sourceType is not ShardType.UnknownType && (sourceType.AsNonNullable() is not ShardType.NamedType sn || sn.Name != key))
                diagnostics.Error($"Cannot check '{sourceType.DisplayName} is {uDecl.Name}.{ma.MemberName}'.");
            return true;
        }

        if (symbols.Enums.TryGetValue(key, out var eDecl))
        {
            (symbols as SymbolTable)?.RecordResolvedExprSymbol(ma.Target, key);
            if (eDecl.Variants.All(v => v.Name != ma.MemberName))
                diagnostics.Error($"Enum '{eDecl.Name}' does not contain variant '{ma.MemberName}'.");
            else if (sourceType is not ShardType.UnknownType && (sourceType.AsNonNullable() is not ShardType.NamedType sn || sn.Name != key))
                diagnostics.Error($"Cannot check '{sourceType.DisplayName} is {eDecl.Name}.{ma.MemberName}'.");
            return true;
        }

        return false;
    }

    private static void ValidateErrorSourceCompatibility(
        ShardType sourceType,
        string expectedErrorName,
        string targetDisplay,
        IDiagnosticSink diagnostics)
    {
        bool compatible = sourceType switch
        {
            ShardType.UnknownType => true,
            ShardType.ErrorFamilyType ef => ef.Name == expectedErrorName,
            ShardType.ErrorVariantType ev => ev.ErrorName == expectedErrorName,
            _ => false
        };

        if (!compatible)
            diagnostics.Error($"Cannot check '{sourceType.DisplayName} is {targetDisplay}'.");
    }

    public ShardType AnalyzeUnary(UnaryExpr un, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var opType = expressions.AnalyzeExpr(un.Operand, scope, diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(opType, $"unary '{un.Operator}'", diagnostics);
        if (un.Operator == "-" && opType is ShardType.NamedType negNamed && NumericTypes.IsUnsignedInteger(negNamed.Name))
        {
            diagnostics.Error($"Cannot apply unary '-' to unsigned type '{opType.DisplayName}'.");
            return opType;
        }
        return un.Operator == "!" ? ShardType.Named("bool") : opType;
    }

    public ShardType AnalyzePostfixUnary(PostfixUnaryExpr post, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (post.Operator == "!")
            return AnalyzeNullUnwrap(post.Operand, scope, diagnostics);

        var incType = expressions.AnalyzeExpr(post.Operand, scope, diagnostics);
        if (post.Operand is IndexExpr idx)
            return ValidatePostfixIndexMutation(idx, post.Operator, incType, scope, diagnostics);

        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(incType, $"operator '{post.Operator}'", diagnostics);
        MutabilityValidator.ValidateTargetMutation(post.Operand, symbols, scope, diagnostics);
        return incType;
    }

    private ShardType AnalyzeNullUnwrap(Expr operand, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var opType = expressions.AnalyzeExpr(operand, scope, diagnostics);
        if (opType is ShardType.ErrorUnionType)
        {
            diagnostics.Error($"Cannot apply postfix '!' to error union '{opType.DisplayName}'; handle the error with 'or' (e.g. 'or panic(...)').");
            return ShardType.Unknown;
        }
        if (opType is ShardType.NullType)
        {
            diagnostics.Error("Cannot unwrap 'null' literal with '!'.");
            return ShardType.Never;
        }
        if (opType is not ShardType.UnknownType && !opType.IsNullableType)
            diagnostics.Error($"Operator '!' requires a nullable value, got '{opType.DisplayName}'.");
        return opType.UnwrapOptional();
    }

    private ShardType ValidatePostfixIndexMutation(
        IndexExpr idx,
        string op,
        ShardType readType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        var targetType = symbols.GetExprType(idx.Target) ?? ShardType.Unknown;
        var indexType = symbols.GetExprType(idx.Index) ?? ShardType.Unknown;
        if (targetType is ShardType.UnknownType)
            return readType;

        if (!targetType.IsMutableType)
            diagnostics.Error($"Cannot use '{op}' on index of read-only '{targetType.DisplayName}'.");

        if (targetType.AsNonNullable() is ShardType.NamedType { Name: var rawName }
            && symbols.IsRawArrayName(rawName))
        {
            ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(readType, $"operator '{op}'", diagnostics);
            ValidateNumericElement(readType, op, diagnostics);
            return readType;
        }

        if (targetType.AsNonNullable().ToSymbolName() is not string rawTypeName)
            return ShardType.Unknown;

        var (typeName, effectiveTarget) = ExpressionTypeAnalyzer.ResolveEffectiveTarget(targetType, rawTypeName, scope, symbols);
        var setMethod = symbols.FindMethod(typeName, "set");
        if (setMethod is null || setMethod.Parameters.Count != 2)
        {
            diagnostics.Error($"Cannot use '{op}' on '{typeName}[...]': missing 2-parameter 'set' method.");
            return ShardType.Unknown;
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

        capabilities.CheckRequiredCapabilities(setMethod.WithCapabilities, scope, $"Indexer '{typeName}[...]'", diagnostics, setMap);
        ValidateNumericElement(elemType, op, diagnostics);
        return elemType;
    }

    private static void ValidateNumericElement(ShardType elemType, string op, IDiagnosticSink diagnostics)
    {
        if (elemType is ShardType.UnknownType)
            return;
        if (elemType.IsNullableType || elemType is not ShardType.NamedType named || !NumericTypes.IsNumeric(named.Name))
            diagnostics.Error($"Operator '{op}' requires a non-nullable numeric element, got '{elemType.DisplayName}'.");
    }

    public ShardType AnalyzeBinary(BinaryExpr bin, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        if (bin.Operator == "&&") return AnalyzeLogical(bin, isAnd: true, scope, diagnostics);
        if (bin.Operator == "||") return AnalyzeLogical(bin, isAnd: false, scope, diagnostics);

        var leftType = expressions.AnalyzeExpr(bin.Left, scope, diagnostics);
        ShardType? rightExpected = bin.Operator == "?:" && leftType is not ShardType.UnknownType and not ShardType.NullType
            ? leftType.AsNonNullable()
            : IsIntLiteralLike(bin.Right) && IsIntegerType(leftType)
                ? leftType
                : null;
        var rightType = rightExpected is not null
            ? expressions.AnalyzeExprWithExpected(bin.Right, rightExpected, scope, diagnostics)
            : expressions.AnalyzeExpr(bin.Right, scope, diagnostics);
        if (IsIntLiteralLike(bin.Left) && IsIntegerType(rightType))
            leftType = expressions.AnalyzeExprWithExpected(bin.Left, rightType, scope, diagnostics);

        if (bin.Operator == "..")
        {
            diagnostics.Error("Range operator '..' can only be used inside 'for (i = start..end)' loops and 'match' patterns.");
            return ShardType.Unknown;
        }

        if (bin.Operator == "?:")
            return TypeCompatibility.ResolveElvisType(leftType, rightType, symbols, diagnostics);

        if (EqualityOperators.Contains(bin.Operator))
            return AnalyzeEqualityBinary(bin, leftType, rightType, scope, diagnostics);

        return AnalyzeNonNullBinary(bin.Operator, leftType, rightType, diagnostics);
    }

    private ShardType AnalyzeEqualityBinary(
        BinaryExpr bin,
        ShardType leftType,
        ShardType rightType,
        SemanticScope scope,
        IDiagnosticSink diagnostics)
    {
        string op = bin.Operator;
        ExpressionTypeAnalyzer.RejectErrorUnion(leftType, op, diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnion(rightType, op, diagnostics);

        if (op is "===" or "!==")
        {
            if (IsValuePrimitive(leftType) || IsValuePrimitive(rightType))
                diagnostics.Error($"Reference equality '{op}' cannot be used on primitive value types.");
            else
                ValidateEqualityOperandCompatibility(op, leftType, rightType, diagnostics);
            return ShardType.Named("bool");
        }

        if (bin.Left is NullLiteralExpr || bin.Right is NullLiteralExpr || leftType is ShardType.NullType || rightType is ShardType.NullType)
            return ShardType.Named("bool");

        ValidateEqualityOperandCompatibility(op, leftType, rightType, diagnostics);

        var operandType = leftType is ShardType.UnknownType
            ? rightType
            : rightType is ShardType.UnknownType
                ? leftType
                : (leftType.NullableDepth >= rightType.NullableDepth ? leftType : rightType);
        var baseOperand = LiftErrorVariantToFamily(operandType.UnwrapOptional().AsReadOnly());
        if (baseOperand is ShardType.UnknownType || symbols.FindBuiltinInterfaceKey("Eq") is not { } eqIfaceKey)
            return ShardType.Named("bool");

        string eqKey = $"{eqIfaceKey}<{baseOperand.ToCapabilityKeyWithNullability()}>";
        var eqShard = ShardType.Named(eqIfaceKey, typeArgs: [baseOperand]);
        var provider = capabilities.FindOrSeedCapabilityForShardType(eqShard, eqKey, scope);
        if (provider is not null)
        {
            capabilities.MarkRead(provider);
            (symbols as SymbolTable)?.RecordEqualityResolution(bin, new EqualityResolution(eqKey, baseOperand));
        }
        else
        {
            string reason = scope.Capabilities.WasRevoked(eqKey) ? "was revoked" : "is not active";
            diagnostics.Error($"Operator '{op}' for type '{baseOperand.DisplayName}' requires capability '{eqKey}', which {reason} (use '===' for reference equality).");
        }

        return ShardType.Named("bool");
    }

    private void ValidateEqualityOperandCompatibility(
        string op,
        ShardType leftType,
        ShardType rightType,
        IDiagnosticSink diagnostics)
    {
        if (leftType is ShardType.UnknownType or ShardType.NullType
            || rightType is ShardType.UnknownType or ShardType.NullType)
        {
            return;
        }

        var lBase = LiftErrorVariantToFamily(leftType.AsNonNullable().AsReadOnly());
        var rBase = LiftErrorVariantToFamily(rightType.AsNonNullable().AsReadOnly());
        if (!TypeCompatibility.IsAssignable(lBase, rBase, symbols)
            && !TypeCompatibility.IsAssignable(rBase, lBase, symbols))
        {
            diagnostics.Error($"Cannot compare '{leftType.DisplayName}' and '{rightType.DisplayName}' with '{op}'.");
        }
    }

    private static ShardType AnalyzeNonNullBinary(
        string op,
        ShardType leftType,
        ShardType rightType,
        IDiagnosticSink diagnostics)
    {
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(leftType, $"operator '{op}'", diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(rightType, $"operator '{op}'", diagnostics);

        bool leftIsNum = IsNumericType(leftType);
        bool rightIsNum = IsNumericType(rightType);

        if (OrderingOperators.Contains(op))
        {
            if (leftIsNum && rightIsNum && !AreBinaryNumericTypesCompatible(leftType, rightType))
                diagnostics.Error($"Cannot compare '{leftType.DisplayName}' and '{rightType.DisplayName}' with '{op}'; convert explicitly.");
            return ShardType.Named("bool");
        }

        if (leftIsNum && rightIsNum)
        {
            if (!AreBinaryNumericTypesCompatible(leftType, rightType))
            {
                diagnostics.Error($"Cannot apply operator '{op}' to '{leftType.DisplayName}' and '{rightType.DisplayName}'; convert explicitly.");
                return ShardType.Unknown;
            }
            if (IsNamedType(leftType, "double") || IsNamedType(rightType, "double"))
                return ShardType.Named("double");
            return leftType;
        }

        if (IsNamedType(leftType, "double") || IsNamedType(rightType, "double"))
            return ShardType.Named("double");

        return leftType is not ShardType.UnknownType ? leftType : rightType;
    }

    private static bool AreBinaryNumericTypesCompatible(ShardType left, ShardType right)
    {
        if (left is not ShardType.NamedType l || right is not ShardType.NamedType r)
            return true;
        string lName = NumericTypes.Canonicalize(l.Name);
        string rName = NumericTypes.Canonicalize(r.Name);
        if (lName == rName)
            return true;
        // Preserve existing (integer, double) -> double promotion; forbid implicit int8..64 / signed<->unsigned mixing.
        return lName == "double" || rName == "double";
    }

    private static bool IsNumericType(ShardType type) =>
        type is ShardType.NamedType named && NumericTypes.IsNumeric(named.Name);

    private static bool IsIntegerType(ShardType type) =>
        type is ShardType.NamedType { TypeArgs: null or { Count: 0 } } named && NumericTypes.IsInteger(named.Name);

    private static bool IsIntLiteralLike(Expr expr) =>
        expr is IntLiteralExpr or UnaryExpr { Operator: "-", Operand: IntLiteralExpr };

    private ShardType AnalyzeLogical(BinaryExpr bin, bool isAnd, SemanticScope scope, IDiagnosticSink diagnostics)
    {
        var leftType = expressions.AnalyzeExpr(bin.Left, scope, diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(leftType, $"operator '{bin.Operator}'", diagnostics);

        var narrowings = FlowNarrowing.Collect(bin.Left, scope, symbols);
        var rightScope = scope.CreateChild();
        FlowNarrowing.Apply(rightScope, isAnd ? narrowings.WhenTrue : narrowings.WhenFalse);

        var rightType = expressions.AnalyzeExpr(bin.Right, rightScope, diagnostics);
        ExpressionTypeAnalyzer.RejectErrorUnionOrNullable(rightType, $"operator '{bin.Operator}'", diagnostics);
        return ShardType.Named("bool");
    }

    private bool CanCastUp(ShardType sourceType, string targetType) =>
        sourceType.ToSymbolName() is string sourceName && symbols.CanCastUp(sourceName, targetType);

    private bool IsInterfaceOrImplType(ShardType type) =>
        type is ShardType.ImplType
        || (type is ShardType.NamedType named && symbols.Interfaces.ContainsKey(named.Name));

    private static ShardType LiftErrorVariantToFamily(ShardType type) =>
        type is ShardType.ErrorVariantType variant ? ShardType.ErrorType(variant.ErrorName) : type;

    private static bool IsValuePrimitive(ShardType type) =>
        type.AsNonNullable() is ShardType.NamedType named && NumericTypes.IsValuePrimitive(named.Name);

    private static bool IsNamedType(ShardType type, string name) =>
        type is ShardType.NamedType named && named.Name == name;
}
