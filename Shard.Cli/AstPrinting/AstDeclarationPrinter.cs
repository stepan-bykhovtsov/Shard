using System.Text;
using Shard.Compiler.Ast;

namespace Shard.Cli.AstPrinting;

internal static class AstDeclarationPrinter
{
    public static void PrintImport(StringBuilder sb, ImportDecl imp, int indent)
    {
        if (imp.IsWildcard)
        {
            AstFormatHelpers.Line(sb, indent, $"Import {imp.Path}/*");
            return;
        }

        if (imp.SelectedFiles is { Count: > 0 } files)
        {
            var items = string.Join(", ", files.Select(f => f.Alias is not null ? $"{f.FileName} as {f.Alias}" : f.FileName));
            AstFormatHelpers.Line(sb, indent, $"Import {imp.Path} {{{items}}}");
            return;
        }

        var aliasPart = imp.Alias is not null ? $" as {imp.Alias}" : "";
        AstFormatHelpers.Line(sb, indent, $"Import {imp.Path}{aliasPart}");
    }

    public static void PrintDecl(StringBuilder sb, TopLevelDecl decl, int indent)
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
                AstFormatHelpers.Line(sb, indent, $"Data {data.Name}");
                AstFormatHelpers.PrintChildren(sb, data.Fields, indent + 1);
                break;
            case EnumDecl enumDecl:
                AstFormatHelpers.Line(sb, indent, enumDecl.ValueType is not null ? $"Enum {enumDecl.Name}({AstFormatHelpers.FormatType(enumDecl.ValueType)})" : $"Enum {enumDecl.Name}");
                foreach (var v in enumDecl.Variants)
                {
                    AstFormatHelpers.Line(sb, indent + 1, $"Variant {v.Name}");
                    if (v.Value is not null) AstPrinter.PrintNode(sb, v.Value, indent + 2);
                }
                break;
            case UnionDecl unionDecl:
                AstFormatHelpers.Line(sb, indent, $"Union {unionDecl.Name}");
                AstFormatHelpers.PrintChildren(sb, unionDecl.Variants, indent + 1);
                break;
            case TypeAliasDecl aliasDecl:
                AstFormatHelpers.Line(sb, indent, $"Typealias {aliasDecl.Name} = {AstFormatHelpers.FormatType(aliasDecl.TargetType)}");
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
                AstFormatHelpers.Line(sb, indent, "Use");
                AstPrinter.PrintNode(sb, topUse.Target, indent + 1);
                break;
        }
    }

    public static void PrintFunctionDecl(StringBuilder sb, FunctionDecl fn, int indent, bool isLocal = false)
    {
        var localPrefix = isLocal ? "Local" : "";
        var mutPrefix = fn.IsMutable ? "mut " : "";
        var withPart = fn.WithCapabilities.Count > 0 ? " with " + AstFormatHelpers.FormatCaps(fn.WithCapabilities) : "";
        var ret = fn.ReturnType is not null ? " -> " + AstFormatHelpers.FormatType(fn.ReturnType) : "";
        AstFormatHelpers.Line(sb, indent, $"{mutPrefix}{localPrefix}Fun {fn.Name}({AstFormatHelpers.FormatParams(fn.Parameters)}){withPart}{ret}");
        if (fn.Body is not null)
            AstPrinter.PrintNode(sb, fn.Body, indent + 1);
    }

    public static void PrintTestNode(StringBuilder sb, TestNode test, int indent)
    {
        switch (test.Name)
        {
            case LiteralTestName lit:
                AstFormatHelpers.Line(sb, indent, "Test (literal)");
                AstPrinter.PrintNode(sb, lit.NameExpr, indent + 1);
                break;
            case SourceTestName src:
                AstFormatHelpers.Line(sb, indent, $"Test \"{AstFormatHelpers.Escape(src.Text)}\" (source)");
                break;
        }

        AstPrinter.PrintNode(sb, test.Body, indent + 1);
    }

    public static void PrintErrorVariant(StringBuilder sb, ErrorVariantDecl variant, int indent)
    {
        var fields = variant.Fields.Count > 0 ? $"({AstFormatHelpers.FormatParams(variant.Fields)})" : "";
        AstFormatHelpers.Line(sb, indent, $"Variant {variant.Name}{fields}");
    }

    public static void PrintField(StringBuilder sb, FieldDecl field, int indent)
    {
        var innerPrefix = field.IsInner ? "inner " : "";
        var varPrefix = field.IsVar ? "var " : "";
        AstFormatHelpers.Line(sb, indent, $"Field {innerPrefix}{varPrefix}{AstFormatHelpers.FormatType(field.Type)} {field.Name}");
        if (field.Initializer is null)
            return;

        AstFormatHelpers.Line(sb, indent + 1, "=");
        AstPrinter.PrintNode(sb, field.Initializer, indent + 2);
    }

    public static void PrintMemberDecl(StringBuilder sb, MemberDecl member, int indent)
    {
        switch (member)
        {
            case MemberFieldDecl mf:
                AstPrinter.PrintNode(sb, mf.Field, indent);
                break;
            case MemberVarDecl mv:
                AstPrinter.PrintNode(sb, mv.VarDecl, indent);
                break;
            case MemberMethodDecl mm:
                AstPrinter.PrintNode(sb, mm.Method, indent);
                break;
            case MemberAssignDecl ma:
                AstFormatHelpers.Line(sb, indent, $"MemberAssign {ma.Name} =");
                AstPrinter.PrintNode(sb, ma.Value, indent + 1);
                break;
            case DelegateAllDecl da:
                AstFormatHelpers.Line(sb, indent, "DelegateAll by");
                AstPrinter.PrintNode(sb, da.Target, indent + 1);
                break;
            case DelegateMemberDecl dm:
                AstFormatHelpers.Line(sb, indent, $"DelegateMember {AstFormatHelpers.FormatType(dm.InterfaceType)} by");
                AstPrinter.PrintNode(sb, dm.Target, indent + 1);
                break;
        }
    }

    public static void PrintBody(StringBuilder sb, FunctionBody body, int indent)
    {
        switch (body)
        {
            case BlockBody bb:
                AstPrinter.PrintNode(sb, bb.Block, indent);
                break;
            case ExpressionBody eb:
                AstFormatHelpers.Line(sb, indent, "= ExprBody");
                AstPrinter.PrintNode(sb, eb.Expression, indent + 1);
                break;
            case DelegatedBody db:
                AstFormatHelpers.Line(sb, indent, "by DelegatedBody");
                AstPrinter.PrintNode(sb, db.Target, indent + 1);
                break;
        }
    }

    private static void PrintInterfaceDecl(StringBuilder sb, InterfaceDecl iface, int indent)
    {
        var lib = iface.IsLibrary ? "library " : "";
        var bases = iface.BaseInterfaces.Count > 0
            ? " : " + string.Join(", ", iface.BaseInterfaces.Select(AstFormatHelpers.FormatType))
            : "";
        AstFormatHelpers.Line(sb, indent, $"{lib}Interface {iface.Name}{bases}");
        AstFormatHelpers.PrintChildren(sb, iface.Members, indent + 1);
    }

    private static void PrintLibraryDecl(StringBuilder sb, LibraryDecl libDecl, int indent)
    {
        var ifPart = libDecl.InterfaceType is not null ? ":" + AstFormatHelpers.FormatType(libDecl.InterfaceType) : "";
        AstFormatHelpers.Line(sb, indent, $"Library {libDecl.Name}{ifPart}");
        AstFormatHelpers.PrintChildren(sb, libDecl.Members, indent + 1);
    }

    private static void PrintImplementationDecl(StringBuilder sb, ImplementationDecl impl, int indent)
    {
        var ctor = impl.ConstructorParams.Count > 0 ? $"({AstFormatHelpers.FormatParams(impl.ConstructorParams)})" : "";
        var uses = impl.UsesDependencies.Count > 0 ? " uses " + AstFormatHelpers.FormatCaps(impl.UsesDependencies) : "";
        AstFormatHelpers.Line(sb, indent, $"Impl {impl.Name}:{AstFormatHelpers.FormatType(impl.InterfaceType)}{ctor}{uses}");
        AstFormatHelpers.PrintChildren(sb, impl.Members, indent + 1);
    }

    private static void PrintErrorDecl(StringBuilder sb, ErrorDecl errorDecl, int indent)
    {
        AstFormatHelpers.Line(sb, indent, $"Error {errorDecl.Name}");
        foreach (var variant in errorDecl.Variants)
            PrintErrorVariant(sb, variant, indent + 1);
    }
}
