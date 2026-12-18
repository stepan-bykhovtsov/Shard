using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Compiler.CodeGen.Expressions;

internal sealed class CSharpExpressionTypeInferrer
{
    private static readonly HashSet<string> ComparisonOperators =
        ["==", "!=", "===", "!==", "<", "<=", ">", ">=", "&&", "||"];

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

    public ShardType? ResolveIndexGetReturnType(IndexExpr idx, EmitterScope scope, ISymbolTable symbols)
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

    private string? InferCallType(CallExpr call, EmitterScope scope, ISymbolTable symbols)
    {
        if (symbols.GetResolvedCallTarget(call) is { } resolvedTarget)
            return resolvedTarget.ReturnType is not null ? symbols.ResolveTypeRefName(resolvedTarget.ReturnType) : "void";

        return call.Callee switch
        {
            IdentifierExpr id when scope.Methods.TryGetValue(id.Name, out var m)
                => ReturnTypeName(m, symbols),
            IdentifierExpr id when symbols.Functions.TryGetValue(symbols.GetResolvedExprSymbol(id) ?? id.Name, out var fn)
                => ReturnTypeName(fn, symbols),
            QualifiedRefExpr qr when symbols.Functions.TryGetValue(
                    symbols.GetResolvedExprSymbol(qr) ?? ModulePathHelper.CanonicalName(qr.Namespace, qr.Name), out var qfn)
                => ReturnTypeName(qfn, symbols),
            MemberAccessExpr ma when InferType(ma.Target, scope, symbols) is string targetType
                && symbols.FindMethod(targetType, ma.MemberName) is { } method
                => ReturnTypeName(method, symbols),
            StaticAccessExpr sa when symbols.ResolveStaticLibrary(sa.Target, scope.LookupSelectedLibrary) is { } lib
                => symbols.FindLibraryMethod(lib, sa.MemberName)?.ReturnType is { } libRet
                    ? symbols.ResolveTypeRefName(libRet)
                    : "void",
            _ => InferType(call.Callee, scope, symbols)
        };
    }

    private static string ReturnTypeName(FunctionDecl fn, ISymbolTable symbols) =>
        fn.ReturnType is not null ? symbols.ResolveTypeRefName(fn.ReturnType) : "void";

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
