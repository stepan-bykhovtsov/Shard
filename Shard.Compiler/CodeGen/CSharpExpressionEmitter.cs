using System.Globalization;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics;

namespace Shard.Compiler.CodeGen;

public sealed class CSharpExpressionEmitter(ITypeMapper typeMapper) : IExpressionEmitter
{
    private static readonly HashSet<string> ComparisonOperators =
        ["==", "!=", "<", "<=", ">", ">=", "&&", "||"];

    private readonly CSharpStringEmitter _stringEmitter = new();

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
            if (scope.Methods.TryGetValue(fnId.Name, out var methodDecl))
                return EmitFunctionCall(methodDecl, args, scope, qualifier: null);
            if (symbols.Functions.TryGetValue(fnId.Name, out var fnDecl))
                return EmitFunctionCall(fnDecl, args, scope, scope.IsMemberScope ? "global::ShardApp.Program." : null);
        }

        if (call.Callee is MemberAccessExpr ma)
            return EmitMemberCall(ma, loweredMemberTarget ?? Emit(ma.Target, scope, symbols), args, scope, symbols);

        if (call.Callee is StaticAccessExpr sa)
            return EmitStaticCall(sa, args, scope, symbols);

        return $"{Emit(call.Callee, scope, symbols)}({string.Join(", ", args)})";
    }

    internal static string MapBinaryOperator(string op) => op == "?:" ? "??" : op;

    private string EmitCore(Expr expr, EmitterScope scope, ISymbolTable symbols, bool allowNarrowing) => expr switch
    {
        IntLiteralExpr or DoubleLiteralExpr or BoolLiteralExpr or NullLiteralExpr or StringLiteralExpr
            => EmitLiteral(expr),
        InterpolatedStringExpr interp => EmitInterpolatedString(interp, scope, symbols),
        IdentifierExpr id => ResolveIdentifier(id, scope, symbols, allowNarrowing),
        ErrorVarExpr => scope.LookupLocal("error")?.CsExpression ?? "error",
        MemberAccessExpr ma => EmitMemberAccess(ma, scope, symbols),
        TypedObjectInitExpr init => EmitTypedObjectInit(init, scope, symbols),
        CallExpr call => EmitCallWithArgs(call, null, [.. call.Arguments.Select(a => Emit(a, scope, symbols))], scope, symbols),
        IndexExpr idx => $"{Emit(idx.Target, scope, symbols)}[{Emit(idx.Index, scope, symbols)}]",
        _ => EmitOperatorExpr(expr, scope, symbols)
    };

    private string EmitLiteral(Expr expr) => expr switch
    {
        IntLiteralExpr i => i.Value.ToString(),
        DoubleLiteralExpr d => d.Value.ToString(CultureInfo.InvariantCulture),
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

        return $"{Emit(ma.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(ma.MemberName)}";
    }

    private string EmitOperatorExpr(Expr expr, EmitterScope scope, ISymbolTable symbols) => expr switch
    {
        UnaryExpr un => $"{un.Operator}{Emit(un.Operand, scope, symbols)}",
        PostfixUnaryExpr post => $"{EmitUnnarrowed(post.Operand, scope, symbols)}{post.Operator}",
        BinaryExpr bin => $"({Emit(bin.Left, scope, symbols)} {MapBinaryOperator(bin.Operator)} {Emit(bin.Right, scope, symbols)})",
        IsExpr isExpr => $"{EmitUnnarrowed(isExpr.Target, scope, symbols)} {(isExpr.IsNegated ? "is not" : "is")} {EmitIsTypePattern(isExpr.TypeOrNull, symbols)}",
        AsExpr asExpr => $"(({typeMapper.MapType(asExpr.TargetType, symbols)})({Emit(asExpr.Target, scope, symbols)}))",
        _ => throw new NotSupportedException($"Unsupported expression in emitter: {expr.GetType().Name}")
    };

    private string? InferCompoundType(Expr expr, EmitterScope scope, ISymbolTable symbols) => expr switch
    {
        IdentifierExpr id => InferIdentifierType(id.Name, scope),
        ErrorVarExpr => scope.LookupLocal("error")?.TypeName,
        MemberAccessExpr ma => InferMemberType(ma, scope, symbols),
        CallExpr call => InferCallType(call, scope, symbols),
        UnaryExpr un => un.Operator == "!" ? "bool" : InferType(un.Operand, scope, symbols),
        PostfixUnaryExpr post => InferType(post.Operand, scope, symbols),
        BinaryExpr bin => InferBinaryType(bin, scope, symbols),
        OrElseExpr oe => symbols.GetOrElseResolution(oe)?.ValueType.ToSymbolName(),
        BlockExpr be => be.ResultExpr is not null ? InferType(be.ResultExpr, scope, symbols) : "void",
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

    private string EmitInterpolatedString(InterpolatedStringExpr interp, EmitterScope scope, ISymbolTable symbols) =>
        "$\"" + string.Concat(interp.Parts.Select(p => p switch
        {
            TextPart t => typeMapper.EscapeStringLiteral(t.Text).Replace("{", "{{").Replace("}", "}}"),
            ExprPart e => $"{{{Emit(e.Expression, scope, symbols)}}}",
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
        var fields = init.Fields.Select(f => $"{typeMapper.EscapeIdentifier(f.Field)} = {Emit(f.Value, scope, symbols)}");
        return $"new {typeCs} {{ {string.Join(", ", fields)} }}";
    }

    private string EmitImplConstruction(ImplRefExpr implRef, List<string> args, EmitterScope scope, ISymbolTable symbols)
    {
        string key = SymbolTable.ImplKey(implRef.ImplName, implRef.InterfaceType.Name);
        if (symbols.Implementations.TryGetValue(key, out var implDecl))
            AppendCapabilityArgs(implDecl.UsesDependencies, args, scope);

        string className = typeMapper.GetImplClassName(implRef.ImplName, implRef.InterfaceType.Name);
        var rawTypeArgs = (implRef.TypeArgs ?? implRef.InterfaceType.TypeArgs).OfType<TypeRefArg>().ToList();
        string typeArgsSuffix = rawTypeArgs.Count > 0
            ? $"<{string.Join(", ", rawTypeArgs.Select(a => typeMapper.MapType(a.Type, symbols)))}>"
            : "";
        return $"new {className}{typeArgsSuffix}({string.Join(", ", args)})";
    }

    private string EmitFunctionCall(FunctionDecl fnDecl, List<string> args, EmitterScope scope, string? qualifier)
    {
        AppendCapabilityArgs(fnDecl.WithCapabilities, args, scope);
        return $"{qualifier}{typeMapper.EscapeIdentifier(fnDecl.Name)}({string.Join(", ", args)})";
    }

    private string EmitMemberCall(MemberAccessExpr ma, string targetCs, List<string> args, EmitterScope scope, ISymbolTable symbols)
    {
        string? targetType = InferType(ma.Target, scope, symbols);
        if (targetType == "string")
            return _stringEmitter.EmitInstanceCall(targetCs, ma.MemberName, args);

        if (targetType == "RawArray")
            return EmitRawArrayCall(targetCs, ma.MemberName, args);

        if (targetType is not null && symbols.FindMethod(targetType, ma.MemberName) is { } method)
            AppendCapabilityArgs(method.WithCapabilities, args, scope);

        return $"{targetCs}.{typeMapper.EscapeIdentifier(ma.MemberName)}({string.Join(", ", args)})";
    }

    private static string EmitRawArrayCall(string targetCs, string methodName, List<string> args) => methodName switch
    {
        "length" => $"({targetCs}).Length",
        "get" => $"({targetCs})[{args[0]}]",
        "set" => $"({targetCs})[{args[0]}] = {args[1]}",
        _ => throw new NotSupportedException($"Unsupported RawArray.{methodName} method.")
    };

    private string EmitStaticCall(StaticAccessExpr sa, List<string> args, EmitterScope scope, ISymbolTable symbols)
    {
        if (sa.Target is IdentifierExpr { Name: "String" })
            return _stringEmitter.EmitStaticCall(sa.MemberName, args);

        if (sa.Target is IdentifierExpr { Name: "RawArrays" })
            return EmitRawArraysCall(sa, args, symbols);

        if (sa.Target is IdentifierExpr libId && symbols.Libraries.TryGetValue(libId.Name, out var lib))
        {
            var method = lib.Members.OfType<MemberMethodDecl>().Select(m => m.Method).FirstOrDefault(m => m.Name == sa.MemberName);
            if (method is null && lib.InterfaceType is not null && lib.Members.OfType<DelegateAllDecl>().Any())
                method = symbols.FindMethod(lib.InterfaceType.Name, sa.MemberName);
            if (method is not null)
                AppendCapabilityArgs(method.WithCapabilities, args, scope);
            return $"{typeMapper.EscapeIdentifier(libId.Name)}.{typeMapper.EscapeIdentifier(sa.MemberName)}({string.Join(", ", args)})";
        }

        return $"{Emit(sa.Target, scope, symbols)}.{typeMapper.EscapeIdentifier(sa.MemberName)}({string.Join(", ", args)})";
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

    private void AppendCapabilityArgs(IReadOnlyList<CapabilityRequirement> requirements, List<string> args, EmitterScope scope)
    {
        foreach (var cap in requirements)
            args.Add(ResolveCapabilityVar(cap.Type.Name, scope));
    }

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
            ShardType.NamedType n when !n.IsNullable && CSharpTypeMapper.IsValueTypeName(n.Name) => $"({csExpr}).Value",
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
        StaticAccessExpr sa when sa.Target is IdentifierExpr libId && symbols.Libraries.TryGetValue(libId.Name, out var lib)
            => lib.Members.OfType<MemberMethodDecl>().Select(m => m.Method).FirstOrDefault(m => m.Name == sa.MemberName)?.ReturnType?.Name ?? "void",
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
