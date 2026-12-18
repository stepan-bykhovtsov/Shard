using System.Globalization;
using System.Text;
using Shard.Compiler.Ast;
using Shard.Compiler.CodeGen;

namespace Shard.Cli;

public sealed class AstPrinter
{
    public string Print(CompilationUnit unit)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CompilationUnit ({unit.FilePath})");
        if (unit.Imports is { Count: > 0 } imports)
        {
            foreach (var imp in imports)
                PrintImport(sb, imp, 1);
        }
        foreach (var decl in unit.Declarations)
            PrintNode(sb, decl, 1);
        return sb.ToString();
    }

    private static void PrintImport(StringBuilder sb, ImportDecl imp, int indent)
    {
        if (imp.IsWildcard)
        {
            Line(sb, indent, $"Import {imp.Path}/*");
            return;
        }

        if (imp.SelectedFiles is { Count: > 0 } files)
        {
            var items = string.Join(", ", files.Select(f => f.Alias is not null ? $"{f.FileName} as {f.Alias}" : f.FileName));
            Line(sb, indent, $"Import {imp.Path} {{{items}}}");
            return;
        }

        var aliasPart = imp.Alias is not null ? $" as {imp.Alias}" : "";
        Line(sb, indent, $"Import {imp.Path}{aliasPart}");
    }

    private static void PrintNode(StringBuilder sb, AstNode node, int indent)
    {
        switch (node)
        {
            case TopLevelDecl decl:
                PrintDecl(sb, decl, indent);
                break;
            case MemberDecl member:
                PrintMemberDecl(sb, member, indent);
                break;
            case FieldDecl field:
                PrintField(sb, field, indent);
                break;
            case ErrorVariantDecl variant:
                PrintErrorVariant(sb, variant, indent);
                break;
            case FunctionBody body:
                PrintBody(sb, body, indent);
                break;
            case Stmt stmt:
                PrintStmt(sb, stmt, indent);
                break;
            case Expr expr:
                PrintExpr(sb, expr, indent);
                break;
            default:
                Line(sb, indent, $"[Unknown: {node.GetType().Name}]");
                break;
        }
    }

    private static void PrintDecl(StringBuilder sb, TopLevelDecl decl, int indent)
    {
        switch (decl)
        {
            case InterfaceDecl iface:
                PrintInterfaceDecl(sb, iface, indent);
                break;
            case LibraryDecl libDecl:
                PrintLibraryDecl(sb, libDecl, indent);
                break;
            case DataDecl data:
                Line(sb, indent, $"Data {data.Name}");
                PrintChildren(sb, data.Fields, indent + 1);
                break;
            case ErrorDecl errorDecl:
                PrintErrorDecl(sb, errorDecl, indent);
                break;
            case ImplementationDecl impl:
                PrintImplementationDecl(sb, impl, indent);
                break;
            case FunctionDecl fn:
                PrintFunctionDecl(sb, fn, indent);
                break;
            case TestDecl testDecl:
                PrintTestNode(sb, testDecl.Test, indent);
                break;
            case TopLevelUseDecl topUse:
                Line(sb, indent, "Use");
                PrintNode(sb, topUse.Target, indent + 1);
                break;
        }
    }

    private static void PrintInterfaceDecl(StringBuilder sb, InterfaceDecl iface, int indent)
    {
        var lib = iface.IsLibrary ? "library " : "";
        var bases = iface.BaseInterfaces.Count > 0
            ? " : " + string.Join(", ", iface.BaseInterfaces.Select(FormatType))
            : "";
        Line(sb, indent, $"{lib}Interface {iface.Name}{bases}");
        PrintChildren(sb, iface.Members, indent + 1);
    }

    private static void PrintLibraryDecl(StringBuilder sb, LibraryDecl libDecl, int indent)
    {
        var ifPart = libDecl.InterfaceType is not null ? ":" + FormatType(libDecl.InterfaceType) : "";
        Line(sb, indent, $"Library {libDecl.Name}{ifPart}");
        PrintChildren(sb, libDecl.Members, indent + 1);
    }

    private static void PrintImplementationDecl(StringBuilder sb, ImplementationDecl impl, int indent)
    {
        var ctor = impl.ConstructorParams.Count > 0 ? $"({FormatParams(impl.ConstructorParams)})" : "";
        var uses = impl.UsesDependencies.Count > 0 ? " uses " + FormatCaps(impl.UsesDependencies) : "";
        Line(sb, indent, $"Impl {impl.Name}:{FormatType(impl.InterfaceType)}{ctor}{uses}");
        PrintChildren(sb, impl.Members, indent + 1);
    }

    private static void PrintFunctionDecl(StringBuilder sb, FunctionDecl fn, int indent, bool isLocal = false)
    {
        var localPrefix = isLocal ? "Local" : "";
        var mutPrefix = fn.IsMutable ? "mut " : "";
        var withPart = fn.WithCapabilities.Count > 0 ? " with " + FormatCaps(fn.WithCapabilities) : "";
        var ret = fn.ReturnType is not null ? " -> " + FormatType(fn.ReturnType) : "";
        Line(sb, indent, $"{mutPrefix}{localPrefix}Fun {fn.Name}({FormatParams(fn.Parameters)}){withPart}{ret}");
        if (fn.Body is not null)
            PrintNode(sb, fn.Body, indent + 1);
    }

    private static void PrintTestNode(StringBuilder sb, TestNode test, int indent)
    {
        switch (test.Name)
        {
            case LiteralTestName lit:
                Line(sb, indent, "Test (literal)");
                PrintNode(sb, lit.NameExpr, indent + 1);
                break;
            case SourceTestName src:
                Line(sb, indent, $"Test \"{Escape(src.Text)}\" (source)");
                break;
        }
        PrintNode(sb, test.Body, indent + 1);
    }

    private static void PrintErrorDecl(StringBuilder sb, ErrorDecl errorDecl, int indent)
    {
        Line(sb, indent, $"Error {errorDecl.Name}");
        foreach (var variant in errorDecl.Variants)
            PrintErrorVariant(sb, variant, indent + 1);
    }

    private static void PrintErrorVariant(StringBuilder sb, ErrorVariantDecl variant, int indent)
    {
        var fields = variant.Fields.Count > 0 ? $"({FormatParams(variant.Fields)})" : "";
        Line(sb, indent, $"Variant {variant.Name}{fields}");
    }

    private static void PrintField(StringBuilder sb, FieldDecl field, int indent)
    {
        var innerPrefix = field.IsInner ? "inner " : "";
        var varPrefix = field.IsVar ? "var " : "";
        Line(sb, indent, $"Field {innerPrefix}{varPrefix}{FormatType(field.Type)} {field.Name}");
        if (field.Initializer is not null)
        {
            Line(sb, indent + 1, "=");
            PrintNode(sb, field.Initializer, indent + 2);
        }
    }

    private static void PrintMemberDecl(StringBuilder sb, MemberDecl member, int indent)
    {
        switch (member)
        {
            case MemberFieldDecl mf:
                PrintNode(sb, mf.Field, indent);
                break;
            case MemberVarDecl mv:
                PrintNode(sb, mv.VarDecl, indent);
                break;
            case MemberMethodDecl mm:
                PrintNode(sb, mm.Method, indent);
                break;
            case MemberAssignDecl ma:
                Line(sb, indent, $"MemberAssign {ma.Name} =");
                PrintNode(sb, ma.Value, indent + 1);
                break;
            case DelegateAllDecl da:
                Line(sb, indent, "DelegateAll by");
                PrintNode(sb, da.Target, indent + 1);
                break;
            case DelegateMemberDecl dm:
                Line(sb, indent, $"DelegateMember {FormatType(dm.InterfaceType)} by");
                PrintNode(sb, dm.Target, indent + 1);
                break;
        }
    }

    private static void PrintBody(StringBuilder sb, FunctionBody body, int indent)
    {
        switch (body)
        {
            case BlockBody bb:
                PrintNode(sb, bb.Block, indent);
                break;
            case ExpressionBody eb:
                Line(sb, indent, "= ExprBody");
                PrintNode(sb, eb.Expression, indent + 1);
                break;
            case DelegatedBody db:
                Line(sb, indent, "by DelegatedBody");
                PrintNode(sb, db.Target, indent + 1);
                break;
        }
    }

    private static void PrintStmt(StringBuilder sb, Stmt stmt, int indent)
    {
        switch (stmt)
        {
            case BlockStmt block:
                Line(sb, indent, "Block");
                PrintChildren(sb, block.Statements, indent + 1);
                break;
            case VarDeclStmt varDecl:
                PrintVarDeclStmt(sb, varDecl, indent);
                break;
            case UseStmt useStmt:
                PrintUseStmt(sb, useStmt, indent);
                break;
            case RevokeStmt revoke:
                Line(sb, indent, $"Revoke {(revoke.TargetType is not null ? FormatType(revoke.TargetType) : revoke.TargetName)}");
                break;
            case SelectStmt selectStmt:
                Line(sb, indent, "Select");
                PrintNode(sb, selectStmt.Target, indent + 1);
                break;
            case AssignStmt assign:
                Line(sb, indent, $"Assign '{assign.Operator}'");
                PrintNode(sb, assign.Target, indent + 1);
                PrintNode(sb, assign.Value, indent + 1);
                break;
            case ExprStmt exprStmt:
                Line(sb, indent, "ExprStmt");
                PrintNode(sb, exprStmt.Expression, indent + 1);
                break;
            case LocalFunctionStmt localFn:
                PrintFunctionDecl(sb, localFn.Function, indent, isLocal: true);
                break;
            case TestStmt testStmt:
                PrintTestNode(sb, testStmt.Test, indent);
                break;
            default:
                PrintControlOrJumpStmt(sb, stmt, indent);
                break;
        }
    }

    private static void PrintVarDeclStmt(StringBuilder sb, VarDeclStmt varDecl, int indent)
    {
        var innerPrefix = varDecl.IsInner ? "inner " : "";
        var prefix = varDecl.IsVar ? "var" : "val";
        var mutPrefix = varDecl.ExplicitType is null && varDecl.IsMutable ? " mut" : "";
        var kind = varDecl.ExplicitType is not null
            ? $"{innerPrefix}{prefix} {FormatType(varDecl.ExplicitType)}"
            : $"{innerPrefix}{prefix}{mutPrefix}";
        Line(sb, indent, $"VarDecl {kind} {varDecl.Name}");
        if (varDecl.Initializer is not null)
            PrintNode(sb, varDecl.Initializer, indent + 1);
    }

    private static void PrintUseStmt(StringBuilder sb, UseStmt useStmt, int indent)
    {
        Line(sb, indent, "Use");
        PrintNode(sb, useStmt.Target, indent + 1);
        if (useStmt.AnonymousImplMembers is not null)
        {
            Line(sb, indent + 1, "AnonymousImpl");
            PrintChildren(sb, useStmt.AnonymousImplMembers, indent + 2);
        }
    }

    private static void PrintControlOrJumpStmt(StringBuilder sb, Stmt stmt, int indent)
    {
        switch (stmt)
        {
            case IfStmt ifStmt:
                Line(sb, indent, "If");
                PrintNode(sb, ifStmt.Condition, indent + 1);
                Line(sb, indent + 1, "Then");
                PrintNode(sb, ifStmt.ThenBranch, indent + 2);
                if (ifStmt.ElseBranch is not null)
                {
                    Line(sb, indent + 1, "Else");
                    PrintNode(sb, ifStmt.ElseBranch, indent + 2);
                }
                break;
            case WhileStmt whileStmt:
                Line(sb, indent, "While");
                PrintNode(sb, whileStmt.Condition, indent + 1);
                PrintNode(sb, whileStmt.Body, indent + 1);
                break;
            case ForStmt forStmt:
                Line(sb, indent, $"For {forStmt.VarName} =");
                PrintNode(sb, forStmt.Range, indent + 1);
                PrintNode(sb, forStmt.Body, indent + 1);
                break;
            case ForInStmt forIn:
                Line(sb, indent, $"For {forIn.VarName} in");
                PrintNode(sb, forIn.Collection, indent + 1);
                PrintNode(sb, forIn.Body, indent + 1);
                break;
            case ForLoopStmt forLoop:
                PrintForLoopStmt(sb, forLoop, indent);
                break;
            default:
                PrintJumpOrLeafStmt(sb, stmt, indent);
                break;
        }
    }

    private static void PrintForLoopStmt(StringBuilder sb, ForLoopStmt forLoop, int indent)
    {
        Line(sb, indent, "ForLoop");
        if (forLoop.Init is not null) { Line(sb, indent + 1, "Init:"); PrintNode(sb, forLoop.Init, indent + 2); }
        if (forLoop.Condition is not null) { Line(sb, indent + 1, "Cond:"); PrintNode(sb, forLoop.Condition, indent + 2); }
        if (forLoop.Step is not null) { Line(sb, indent + 1, "Step:"); PrintNode(sb, forLoop.Step, indent + 2); }
        PrintNode(sb, forLoop.Body, indent + 1);
    }

    private static void PrintJumpOrLeafStmt(StringBuilder sb, Stmt stmt, int indent)
    {
        switch (stmt)
        {
            case ReturnStmt retStmt:
                Line(sb, indent, "Return");
                if (retStmt.Value is not null) PrintNode(sb, retStmt.Value, indent + 1);
                break;
            case BreakStmt:
                Line(sb, indent, "Break");
                break;
            case ContinueStmt:
                Line(sb, indent, "Continue");
                break;
            case PlaceholderStmt:
                Line(sb, indent, "...");
                break;
            default:
                Line(sb, indent, $"[Unknown: {stmt.GetType().Name}]");
                break;
        }
    }

    private static void PrintExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case IdentifierExpr or QualifiedRefExpr or ErrorVarExpr or IntLiteralExpr or DoubleLiteralExpr or CharLiteralExpr or BoolLiteralExpr or NullLiteralExpr or StringLiteralExpr:
                PrintSimpleLiteralOrId(sb, expr, indent);
                break;
            case InterpolatedStringExpr or ArrayLiteralExpr or GenericRefExpr or ImplRefExpr or AnonImplExpr or BlockExpr or IfExpr:
                PrintAggregateOrRefExpr(sb, expr, indent);
                break;
            case MemberAccessExpr or StaticAccessExpr or TypedObjectInitExpr or IndexExpr or CallExpr or LambdaExpr:
                PrintAccessOrCallExpr(sb, expr, indent);
                break;
            default:
                PrintOperatorExpr(sb, expr, indent);
                break;
        }
    }

    private static void PrintSimpleLiteralOrId(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case IdentifierExpr id: Line(sb, indent, $"Id({id.Name})"); break;
            case QualifiedRefExpr q: Line(sb, indent, $"QualifiedId({q.Namespace}#{q.Name})"); break;
            case ErrorVarExpr: Line(sb, indent, "ErrorVar"); break;
            case IntLiteralExpr num: Line(sb, indent, $"Int({num.Value})"); break;
            case DoubleLiteralExpr dbl: Line(sb, indent, $"Double({dbl.Value.ToString(CultureInfo.InvariantCulture)})"); break;
            case CharLiteralExpr ch: Line(sb, indent, $"Char('{Escape(ch.Value.ToString())}')"); break;
            case BoolLiteralExpr b: Line(sb, indent, $"Bool({b.Value})"); break;
            case NullLiteralExpr: Line(sb, indent, "Null"); break;
            case StringLiteralExpr str: Line(sb, indent, $"String(\"{Escape(str.Value)}\")"); break;
        }
    }

    private static void PrintAggregateOrRefExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case InterpolatedStringExpr interp:
                PrintInterpolatedString(sb, interp, indent);
                break;
            case ArrayLiteralExpr arr:
                Line(sb, indent, "Array");
                PrintChildren(sb, arr.Elements, indent + 1);
                break;
            case GenericRefExpr gen:
                var genPrefix = gen.Namespace is not null ? $"{gen.Namespace}#" : "";
                Line(sb, indent, $"Generic {genPrefix}{gen.Name}<{string.Join(", ", gen.TypeArgs.Select(FormatTypeArg))}>");
                break;
            case ImplRefExpr implRef:
                var implPrefix = implRef.Namespace is not null ? $"{implRef.Namespace}#" : "";
                Line(sb, indent, $"ImplRef {implPrefix}{implRef.ImplName}:{FormatType(implRef.InterfaceType)}");
                break;
            case AnonImplExpr anonImpl:
                Line(sb, indent, $"AnonImpl {FormatType(anonImpl.InterfaceType)}");
                break;
            case BlockExpr blockExpr:
                PrintBlockExpr(sb, blockExpr, indent);
                break;
            case IfExpr ifExpr:
                Line(sb, indent, "IfExpr");
                PrintChildren(sb, [ifExpr.Condition, ifExpr.ThenBranch, ifExpr.ElseBranch], indent + 1);
                break;
        }
    }

    private static void PrintBlockExpr(StringBuilder sb, BlockExpr blockExpr, int indent)
    {
        Line(sb, indent, "BlockExpr");
        PrintChildren(sb, blockExpr.Statements, indent + 1);
        if (blockExpr.ResultExpr is not null)
        {
            Line(sb, indent + 1, "Result:");
            PrintNode(sb, blockExpr.ResultExpr, indent + 2);
        }
    }

    private static void PrintInterpolatedString(StringBuilder sb, InterpolatedStringExpr interp, int indent)
    {
        Line(sb, indent, "InterpolatedString");
        foreach (var part in interp.Parts)
        {
            if (part is TextPart t)
            {
                Line(sb, indent + 1, $"Text(\"{Escape(t.Text)}\")");
            }
            else if (part is ExprPart e)
            {
                Line(sb, indent + 1, "Expr");
                PrintNode(sb, e.Expression, indent + 2);
            }
        }
    }

    private static void PrintAccessOrCallExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case MemberAccessExpr ma:
                Line(sb, indent, $"MemberAccess .{ma.MemberName}");
                PrintNode(sb, ma.Target, indent + 1);
                break;
            case StaticAccessExpr sa:
                Line(sb, indent, $"StaticAccess ::{sa.MemberName}");
                PrintNode(sb, sa.Target, indent + 1);
                break;
            case TypedObjectInitExpr toi:
                Line(sb, indent, "TypedObjectInit");
                PrintNode(sb, toi.TypeTarget, indent + 1);
                foreach (var (field, value) in toi.Fields)
                {
                    Line(sb, indent + 1, $"{field} =");
                    PrintNode(sb, value, indent + 2);
                }
                break;
            case IndexExpr idx:
                Line(sb, indent, "Index");
                PrintNode(sb, idx.Target, indent + 1);
                PrintNode(sb, idx.Index, indent + 1);
                break;
            case CallExpr call:
                PrintCallExpr(sb, call, indent);
                break;
            case LambdaExpr lambda:
                var ps = lambda.Parameters.Count > 0 ? $" {string.Join(", ", lambda.Parameters)} ->" : "";
                Line(sb, indent, $"Lambda{{{ps}");
                PrintChildren(sb, lambda.Body, indent + 1);
                Line(sb, indent, "}");
                break;
        }
    }

    private static void PrintCallExpr(StringBuilder sb, CallExpr call, int indent)
    {
        Line(sb, indent, "Call");
        PrintNode(sb, call.Callee, indent + 1);
        if (call.Arguments.Count > 0)
        {
            Line(sb, indent + 1, "Args:");
            PrintChildren(sb, call.Arguments, indent + 2);
        }
    }

    private static void PrintOperatorExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case UnaryExpr un:
                Line(sb, indent, $"Unary '{un.Operator}'");
                PrintNode(sb, un.Operand, indent + 1);
                break;
            case PostfixUnaryExpr post:
                Line(sb, indent, $"Postfix '{post.Operator}'");
                PrintNode(sb, post.Operand, indent + 1);
                break;
            case BinaryExpr bin:
                Line(sb, indent, $"Binary '{bin.Operator}'");
                PrintNode(sb, bin.Left, indent + 1);
                PrintNode(sb, bin.Right, indent + 1);
                break;
            case IsExpr isExpr:
                Line(sb, indent, isExpr.IsNegated ? "IsNot" : "Is");
                PrintNode(sb, isExpr.Target, indent + 1);
                PrintNode(sb, isExpr.TypeOrNull, indent + 1);
                break;
            case ReturnExpr retExpr:
                Line(sb, indent, "ReturnExpr");
                if (retExpr.Value is not null) PrintNode(sb, retExpr.Value, indent + 1);
                break;
            case AsExpr asExpr:
                Line(sb, indent, $"As {FormatType(asExpr.TargetType)}");
                PrintNode(sb, asExpr.Target, indent + 1);
                break;
            case OrElseExpr orElse:
                Line(sb, indent, "OrElse");
                PrintNode(sb, orElse.Target, indent + 1);
                PrintNode(sb, orElse.Handler, indent + 1);
                break;
            default:
                Line(sb, indent, $"[Unknown: {expr.GetType().Name}]");
                break;
        }
    }

    private static void PrintChildren<TNode>(StringBuilder sb, IEnumerable<TNode> children, int indent)
        where TNode : AstNode
    {
        foreach (var child in children)
            PrintNode(sb, child, indent);
    }

    private static void Line(StringBuilder sb, int indent, string text)
    {
        sb.Append(' ', indent * 2);
        sb.AppendLine(text);
    }

    private static string FormatType(TypeRef t)
    {
        if (t.IsFunctionType)
        {
            var fnParams = string.Join(", ", t.FunctionParamTypes!.Select(FormatType));
            var fnRet = FormatType(t.FunctionReturnType!);
            var fnCore = $"({fnParams}) -> {fnRet}";
            if (t.IsNullable) fnCore = $"({fnCore})?";
            return t.ErrorType is not null ? $"{fnCore} or {FormatType(t.ErrorType)}" : fnCore;
        }
        var mut = t.IsMutable ? "mut " : "";
        var ns = t.Namespace is not null ? $"{t.Namespace}#" : "";
        var args = t.TypeArgs.Count > 0 ? $"<{string.Join(", ", t.TypeArgs.Select(FormatTypeArg))}>" : "";
        var nul = t.IsNullable ? "?" : "";
        var err = t.ErrorType is not null ? $" or {FormatType(t.ErrorType)}" : "";
        return $"{mut}{ns}{t.Name}{args}{nul}{err}";
    }

    private static string FormatTypeArg(TypeArg arg) => arg switch
    {
        IntTypeArg i => i.Value.ToString(),
        TypeRefArg tr => FormatType(tr.Type),
        _ => "?"
    };

    private static string FormatParams(List<Parameter> ps) =>
        string.Join(", ", ps.Select(p => p.Name is null ? FormatType(p.Type) : $"{FormatType(p.Type)} {p.Name}"));

    private static string FormatCaps(List<CapabilityRequirement> caps) =>
        string.Join(", ", caps.Select(c => c.Alias is null ? FormatType(c.Type) : $"{FormatType(c.Type)} {c.Alias}"));

    private static string Escape(string s) => CSharpTypeMapper.EscapeString(s);
}
