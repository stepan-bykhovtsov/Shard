using Shard.Cli;
using Shard.Cli.AstPrinting;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;

namespace Shard.Tests.Unit.Cli;

public sealed class AstPrinterTests
{
    [Fact]
    public void Print_IsIdempotent_AndCoversDeclarationsStatementsAndExpressions()
    {
        const string source = """
            library interface MathLib {
                fun sqrt(double x) -> double
            }
            data Point {
                int x
                int y
            }
            interface Greeter {
                mut string label
                fun greet(string name) with MathLib -> string
            }
            Named:Greeter(string p) uses MathLib {
                label = p
                fun greet(string name) with MathLib -> string = "{label}\t{name}"
            }
            fun main() -> void {
                val arr = [1, 2]
                var pt = Point::{ x = 1, y = 2 }
                for (i = 1..2) {
                    if (pt is not null)
                        continue
                    else
                        break
                }
                for (item in arr) { ... }
                val mapped = arr.map { v -> v + 1 }
                val casted = Named:Greeter("hi") as Greeter
                use Greeter {
                    fun greet(string name) -> string = name
                }
                revoke Greeter
                val r = MathLib::sqrt(4.0)
            }
            """;

        var tokens = new ShardLexer(source, "sample.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("sample.shard");

        var printer = new AstPrinter();
        string first = printer.Print(unit);
        string second = printer.Print(unit);

        Assert.Equal(first, second);
        Assert.Contains("CompilationUnit (sample.shard)", first);
        Assert.Contains("library Interface MathLib", first);
        Assert.Contains("Data Point", first);
        Assert.Contains("Impl Named:Greeter(string p) uses MathLib", first);
        Assert.Contains("MemberAssign label =", first);
        Assert.Contains("InterpolatedString", first);
        Assert.Contains("Array", first);
        Assert.Contains("TypedObjectInit", first);
        Assert.Contains("For i =", first);
        Assert.Contains("For item in", first);
        Assert.Contains("...", first);
        Assert.Contains("Lambda{ v ->", first);
        Assert.Contains("As Greeter", first);
        Assert.Contains("AnonymousImpl", first);
        Assert.Contains("Revoke Greeter", first);
        Assert.Contains("StaticAccess ::sqrt", first);
        Assert.DoesNotContain("[Unknown:", first);
    }

    [Fact]
    public void Print_EscapesSpecialCharactersInStrings()
    {
        const string source = """
            fun demo() -> void {
                val s = "a\nb\\c\t\"d\""
                val c = '\n'
            }
            """;

        var tokens = new ShardLexer(source, "esc.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("esc.shard");

        string printed = new AstPrinter().Print(unit);
        Assert.Contains("String(\"a\\nb\\\\c\\t\\\"d\\\"\")", printed);
        Assert.Contains("Char('\\n')", printed);
    }

    [Fact]
    public void Print_CoversErrorDecls_OrTypeRefs_ErrorVar_OrElse_And_BlockExpr()
    {
        const string source = """
            error NotFound
            error IoError {
                Missing(string path)
                UnexpectedEnd
            }

            fun load(string path) -> int or IoError {
                val res = parse(path) or {
                    val code = error
                    return Missing(path)
                }
                return res
            }

            fun parse(string raw) -> int or NotFound {
                return NotFound
            }
            """;

        var tokens = new ShardLexer(source, "errors.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("errors.shard");

        string printed = new AstPrinter().Print(unit);

        Assert.Contains("Error NotFound", printed);
        Assert.Contains("Error IoError", printed);
        Assert.Contains("Variant Missing(string path)", printed);
        Assert.Contains("Variant UnexpectedEnd", printed);
        Assert.Contains("Fun load(string path) -> int or IoError", printed);
        Assert.Contains("OrElse", printed);
        Assert.Contains("BlockExpr", printed);
        Assert.Contains("ErrorVar", printed);
        Assert.DoesNotContain("[Unknown:", printed);
    }

    [Fact]
    public void Print_CoversImportsAndQualifiedNamespaceNodes()
    {
        const string source = """
            import stl/*
            import stl/collections {list, set}
            import stl/collections/list as stdlist

            use List
            use Fast:Math

            fun demo(stdlist#List<int> xs) -> void {
                val ys = stl/collections/list#List::empty<int>()
            }
            """;

        var tokens = new ShardLexer(source, "ns.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("ns.shard");

        string printed = new AstPrinter().Print(unit);

        Assert.Contains("Import stl/*", printed);
        Assert.Contains("Import stl/collections {list, set}", printed);
        Assert.Contains("Import stl/collections/list as stdlist", printed);
        Assert.Contains("Use", printed);
        Assert.Contains("ImplRef Fast:Math", printed);
        Assert.Contains("Fun demo(stdlist#List<int> xs) -> void", printed);
        Assert.Contains("QualifiedId(stl/collections/list#List)", printed);
        Assert.DoesNotContain("[Unknown:", printed);
    }
}
