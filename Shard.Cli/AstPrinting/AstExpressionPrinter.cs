using System.Globalization;
using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Cli.AstPrinting;

internal static class AstExpressionPrinter
{
    public static void PrintExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case IdentifierExpr or QualifiedRefExpr or ErrorVarExpr or ThisExpr or IntLiteralExpr or DoubleLiteralExpr or CharLiteralExpr or BoolLiteralExpr or NullLiteralExpr or StringLiteralExpr:
                PrintSimpleLiteralOrId(sb, expr, indent);
                break;
            case InterpolatedStringExpr or ArrayLiteralExpr or GenericRefExpr or ImplRefExpr or AnonImplExpr or BlockExpr or IfExpr or MatchExpr or SelectExpr or ContextualVariantExpr:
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
        var line = expr switch
        {
            IdentifierExpr id => $"Id({id.Name})",
            QualifiedRefExpr q => $"QualifiedId({q.Namespace}#{q.Name})",
            ErrorVarExpr => "ErrorVar",
            ThisExpr => "This",
            IntLiteralExpr num => $"Int({num.Value})",
            DoubleLiteralExpr dbl => $"Double({dbl.Value.ToString(CultureInfo.InvariantCulture)})",
            CharLiteralExpr ch => $"Char('{AstFormatHelpers.Escape(ch.Value.ToString())}')",
            BoolLiteralExpr b => $"Bool({b.Value})",
            NullLiteralExpr => "Null",
            StringLiteralExpr str => $"String(\"{AstFormatHelpers.Escape(str.Value)}\")",
            _ => $"[Unknown: {expr.GetType().Name}]"
        };
        AstFormatHelpers.Line(sb, indent, line);
    }

    private static void PrintAggregateOrRefExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case InterpolatedStringExpr interp:
                PrintInterpolatedString(sb, interp, indent);
                break;
            case ArrayLiteralExpr arr:
                AstFormatHelpers.Line(sb, indent, "Array");
                AstFormatHelpers.PrintChildren(sb, arr.Elements, indent + 1);
                break;
            case GenericRefExpr gen:
                var genPrefix = AstFormatHelpers.FormatNamespacePrefix(gen.Namespace);
                AstFormatHelpers.Line(sb, indent, $"Generic {genPrefix}{gen.Name}<{string.Join(", ", gen.TypeArgs.Select(AstFormatHelpers.FormatTypeArg))}>");
                break;
            case ImplRefExpr implRef:
                var implPrefix = AstFormatHelpers.FormatNamespacePrefix(implRef.Namespace);
                AstFormatHelpers.Line(sb, indent, $"ImplRef {implPrefix}{implRef.ImplName}:{AstFormatHelpers.FormatType(implRef.InterfaceType)}");
                break;
            case AnonImplExpr anonImpl:
                AstFormatHelpers.Line(sb, indent, $"AnonImpl {AstFormatHelpers.FormatType(anonImpl.InterfaceType)}");
                break;
            case BlockExpr blockExpr:
                PrintBlockExpr(sb, blockExpr, indent);
                break;
            case IfExpr ifExpr:
                AstFormatHelpers.Line(sb, indent, "IfExpr");
                AstFormatHelpers.PrintChildren(sb, [ifExpr.Condition, ifExpr.ThenBranch, ifExpr.ElseBranch], indent + 1);
                break;
            case MatchExpr matchExpr:
                AstFormatHelpers.Line(sb, indent, $"MatchExpr ({matchExpr.Scrutinees.Count})");
                AstFormatHelpers.PrintChildren(sb, matchExpr.Scrutinees, indent + 1);
                foreach (var arm in matchExpr.Arms)
                {
                    AstFormatHelpers.Line(sb, indent + 1, $"Arm {arm.Pattern}");
                    if (arm.Guard is not null) AstPrinter.PrintNode(sb, arm.Guard, indent + 2);
                    AstPrinter.PrintNode(sb, arm.Body, indent + 2);
                }
                break;
            case ContextualVariantExpr cv:
                AstFormatHelpers.Line(sb, indent, $"ContextualVariant .{cv.VariantName}");
                break;
            case SelectExpr selectExpr:
                PrintSelectExpr(sb, selectExpr, indent);
                break;
        }
    }

    private static void PrintSelectExpr(StringBuilder sb, SelectExpr selectExpr, int indent)
    {
        AstFormatHelpers.Line(sb, indent, $"SelectExpr ({selectExpr.Arms.Count})");
        foreach (var arm in selectExpr.Arms)
        {
            switch (arm)
            {
                case SelectRecvArm r:
                    AstFormatHelpers.Line(sb, indent + 1, r.BindingName is null ? "Recv" : $"Recv {r.BindingName}");
                    AstPrinter.PrintNode(sb, r.ChannelExpr, indent + 2);
                    break;
                case SelectSendArm s:
                    AstFormatHelpers.Line(sb, indent + 1, "Send");
                    AstPrinter.PrintNode(sb, s.ChannelExpr, indent + 2);
                    AstPrinter.PrintNode(sb, s.ValueExpr, indent + 2);
                    break;
                case SelectAfterArm a:
                    AstFormatHelpers.Line(sb, indent + 1, "After");
                    AstPrinter.PrintNode(sb, a.DurationExpr, indent + 2);
                    break;
                case SelectCancelledArm:
                    AstFormatHelpers.Line(sb, indent + 1, "Cancelled");
                    break;
                case SelectElseArm:
                    AstFormatHelpers.Line(sb, indent + 1, "Else");
                    break;
            }
            if (arm.BodyExpr is not null)
                AstPrinter.PrintNode(sb, arm.BodyExpr, indent + 2);
            else if (arm.BodyStmt is not null)
                AstPrinter.PrintNode(sb, arm.BodyStmt, indent + 2);
        }
    }

    private static void PrintBlockExpr(StringBuilder sb, BlockExpr blockExpr, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "BlockExpr");
        AstFormatHelpers.PrintChildren(sb, blockExpr.Statements, indent + 1);
        if (blockExpr.ResultExpr is null)
            return;

        AstFormatHelpers.Line(sb, indent + 1, "Result:");
        AstPrinter.PrintNode(sb, blockExpr.ResultExpr, indent + 2);
    }

    private static void PrintInterpolatedString(StringBuilder sb, InterpolatedStringExpr interp, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "InterpolatedString");
        foreach (var part in interp.Parts)
        {
            switch (part)
            {
                case TextPart t:
                    AstFormatHelpers.Line(sb, indent + 1, $"Text(\"{AstFormatHelpers.Escape(t.Text)}\")");
                    break;
                case ExprPart e:
                    AstFormatHelpers.Line(sb, indent + 1, "Expr");
                    AstPrinter.PrintNode(sb, e.Expression, indent + 2);
                    break;
            }
        }
    }

    private static void PrintAccessOrCallExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case MemberAccessExpr ma:
                AstFormatHelpers.Line(sb, indent, $"MemberAccess .{ma.MemberName}");
                AstPrinter.PrintNode(sb, ma.Target, indent + 1);
                break;
            case StaticAccessExpr sa:
                AstFormatHelpers.Line(sb, indent, $"StaticAccess ::{sa.MemberName}");
                AstPrinter.PrintNode(sb, sa.Target, indent + 1);
                break;
            case TypedObjectInitExpr toi:
                PrintTypedObjectInit(sb, toi, indent);
                break;
            case IndexExpr idx:
                AstFormatHelpers.Line(sb, indent, "Index");
                AstPrinter.PrintNode(sb, idx.Target, indent + 1);
                AstPrinter.PrintNode(sb, idx.Index, indent + 1);
                break;
            case CallExpr call:
                PrintCallExpr(sb, call, indent);
                break;
            case LambdaExpr lambda:
                PrintLambdaExpr(sb, lambda, indent);
                break;
        }
    }

    private static void PrintTypedObjectInit(StringBuilder sb, TypedObjectInitExpr toi, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "TypedObjectInit");
        AstPrinter.PrintNode(sb, toi.TypeTarget, indent + 1);
        foreach (var (field, value) in toi.Fields)
        {
            AstFormatHelpers.Line(sb, indent + 1, $"{field} =");
            AstPrinter.PrintNode(sb, value, indent + 2);
        }
    }

    private static void PrintCallExpr(StringBuilder sb, CallExpr call, int indent)
    {
        AstFormatHelpers.Line(sb, indent, "Call");
        AstPrinter.PrintNode(sb, call.Callee, indent + 1);
        if (call.Arguments.Count == 0)
            return;

        AstFormatHelpers.Line(sb, indent + 1, "Args:");
        AstFormatHelpers.PrintChildren(sb, call.Arguments, indent + 2);
    }

    private static void PrintLambdaExpr(StringBuilder sb, LambdaExpr lambda, int indent)
    {
        var ps = lambda.Parameters.Count > 0 ? $" {string.Join(", ", lambda.Parameters)} ->" : "";
        AstFormatHelpers.Line(sb, indent, $"Lambda{{{ps}");
        AstFormatHelpers.PrintChildren(sb, lambda.Body, indent + 1);
        AstFormatHelpers.Line(sb, indent, "}");
    }

    private static void PrintOperatorExpr(StringBuilder sb, Expr expr, int indent)
    {
        switch (expr)
        {
            case UnaryExpr un:
                AstFormatHelpers.Line(sb, indent, $"Unary '{un.Operator}'");
                AstPrinter.PrintNode(sb, un.Operand, indent + 1);
                break;
            case PostfixUnaryExpr post:
                AstFormatHelpers.Line(sb, indent, $"Postfix '{post.Operator}'");
                AstPrinter.PrintNode(sb, post.Operand, indent + 1);
                break;
            case BinaryExpr bin:
                AstFormatHelpers.Line(sb, indent, $"Binary '{bin.Operator}'");
                AstPrinter.PrintNode(sb, bin.Left, indent + 1);
                AstPrinter.PrintNode(sb, bin.Right, indent + 1);
                break;
            case IsExpr isExpr:
                AstFormatHelpers.Line(sb, indent, isExpr.IsNegated ? "IsNot" : "Is");
                AstPrinter.PrintNode(sb, isExpr.Target, indent + 1);
                AstPrinter.PrintNode(sb, isExpr.TypeOrNull, indent + 1);
                break;
            case ReturnExpr retExpr:
                AstFormatHelpers.Line(sb, indent, "ReturnExpr");
                if (retExpr.Value is not null)
                    AstPrinter.PrintNode(sb, retExpr.Value, indent + 1);
                break;
            case AsExpr asExpr:
                AstFormatHelpers.Line(sb, indent, $"As {AstFormatHelpers.FormatType(asExpr.TargetType)}");
                AstPrinter.PrintNode(sb, asExpr.Target, indent + 1);
                break;
            case OrElseExpr orElse:
                AstFormatHelpers.Line(sb, indent, "OrElse");
                AstPrinter.PrintNode(sb, orElse.Target, indent + 1);
                AstPrinter.PrintNode(sb, orElse.Handler, indent + 1);
                break;
            default:
                AstFormatHelpers.Line(sb, indent, $"[Unknown: {expr.GetType().Name}]");
                break;
        }
    }
}
