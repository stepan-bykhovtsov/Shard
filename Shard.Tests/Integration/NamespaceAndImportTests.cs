using Shard.Compiler.Pipeline;
using Shard.Compiler.Semantics;

namespace Shard.Tests.Integration;

[Collection("ConsoleCapture")]
public sealed class NamespaceAndImportTests
{
    [Fact]
    public void SameNamespaceFiles_SeeEachOtherWithoutImport()
    {
        var files = new SourceFile[]
        {
            new("app/models.shard", """
                data Person {
                    string name
                    int age
                }
                """),
            new("app/logic.shard", """
                fun describe(Person p) -> string = "{p.name}:{p.age}"
                """),
            new("main.shard", """
                import stl/system/*
                import app

                fun main(System sys) -> void {
                    use sys.console
                    val p = Person::{ name = "Ada", age = 36 }
                    Console.writeLine(describe(p))
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("Ada:36\n", output);
    }

    [Fact]
    public void ImportForms_Wildcard_Folder_Selective_File_Alias_And_DirectQualifier_WorkEndToEnd()
    {
        var files = new SourceFile[]
        {
            new("pkg/root_only.shard", """
                fun rootFn() -> int = 10
                """),
            new("pkg/sub/nested.shard", """
                fun nestedFn() -> int = 20
                """),
            new("main.shard", """
                import stl/system/*
                import stl/collections {list, set}
                import stl/collections/list as stdlist
                import pkg

                fun main(System sys) -> void {
                    use sys.console
                    val a = stl/collections/list#Lists::empty<int>()
                    mut var b = stdlist#Lists::empty<int>()
                    b.add(10)
                    b.add(20)
                    val directSize = b.size()
                    val hasTen = b.contains(10)

                    mut var s = Sets::empty<int>()
                    s.add(rootFn())

                    val nestedVal = pkg/sub/nested#nestedFn()
                    Console.writeLine("{a.size()}:{directSize}:{hasTen}:{s.size()}:{nestedVal}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("0:2:True:1:20\n", output);
    }

    [Fact]
    public void RecursiveWildcardImport_IncludesAllSubnamespaces()
    {
        var files = new SourceFile[]
        {
            new("lib/a.shard", "fun fA() -> int = 1"),
            new("lib/inner/b.shard", "fun fB() -> int = 2"),
            new("lib/inner/deep/c.shard", "fun fC() -> int = 3"),
            new("main.shard", """
                import stl/system/*
                import lib/*

                fun main(System sys) -> void {
                    use sys.console
                    Console.writeLine("{fA() + fB() + fC()}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("6\n", output);
    }

    [Fact]
    public void DistinctNamespaces_CanDefineIdenticalSymbolNames_WithoutCollision()
    {
        var files = new SourceFile[]
        {
            new("alpha/ops.shard", """
                data Box { int value }
                interface Tag { fun label() -> string }
                Named:Tag { fun label() -> string = "alpha" }
                error Fail { Bad(int code) }
                library interface Calc { fun apply(int x) -> int }
                library Impl:Calc { fun apply(int x) -> int = x + 1 }
                fun run(int x) -> int or Fail {
                    if (x < 0) return Fail.Bad(x)
                    return Impl:Calc::apply(x)
                }
                """),
            new("beta/ops.shard", """
                data Box { int value }
                interface Tag { fun label() -> string }
                Named:Tag { fun label() -> string = "beta" }
                error Fail { Bad(int code) }
                library interface Calc { fun apply(int x) -> int }
                library Impl:Calc { fun apply(int x) -> int = x * 10 }
                fun run(int x) -> int or Fail {
                    if (x < 0) return Fail.Bad(x)
                    return Impl:Calc::apply(x)
                }
                """),
            new("main.shard", """
                import stl/system/*
                import alpha/ops as a
                import beta/ops as b

                fun main(System sys) -> void {
                    use sys.console
                    val b1 = a#Box::{ value = 3 }
                    val b2 = b#Box::{ value = 4 }
                    val t1 = a#Named:Tag()
                    val t2 = b#Named:Tag()
                    select alpha/ops#Impl:Calc
                    val c1 = alpha/ops#Calc::apply(b1.value)
                    val r1 = a#run(5) or -1
                    val r2 = b#run(5) or -1
                    val errCheck = a#run(-2) or {
                        val code = if (error is a#Fail.Bad) -99 else -1
                        code
                    }
                    Console.writeLine("{b1.value}:{b2.value}:{t1.label()}:{t2.label()}:{c1}:{r1}:{r2}:{errCheck}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("3:4:alpha:beta:4:6:50:-99\n", output);
    }

    [Fact]
    public void QualifiedAnonymousImpl_Use_And_Revoke_WorkAcrossNamespaces()
    {
        var files = new SourceFile[]
        {
            new("caps/sink.shard", """
                interface Sink<T> {
                    fun emit(T item) -> string
                }
                """),
            new("main.shard", """
                import stl/system/*
                import caps/sink as cs

                fun send(cs#Sink<int> s, int x) -> string = s.emit(x)

                fun useCap(int x) with cs#Sink<int> -> string = cs#Sink<int>.emit(x)

                fun main(System sys) -> void {
                    use sys.console
                    val inlineImpl = cs#Sink<int> {
                        fun emit(int item) -> string = "inline:{item}"
                    }
                    use cs#Sink<int> {
                        fun emit(int item) -> string = "ctx:{item}"
                    }
                    val first = useCap(7)
                    revoke cs#Sink<int>
                    Console.writeLine("{send(inlineImpl, 3)}:{first}")
                }
                """)
        };

        string output = ShardTestHarness.CompileAndRunProject(files);
        Assert.Equal("inline:3:ctx:7\n", output);
    }

    [Fact]
    public void NonRecursiveFolderImport_DoesNotExposeSubfolderFiles()
    {
        var files = new SourceFile[]
        {
            new("pkg/top.shard", "fun topFn() -> int = 1"),
            new("pkg/sub/deep.shard", "fun deepFn() -> int = 2"),
            new("main.shard", """
                import pkg
                fun main() -> void {
                    val a = topFn()
                    val b = deepFn()
                }
                """)
        };

        var result = ShardTestHarness.CompileProject(files, includeStl: false);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("deepFn"));
    }

    [Fact]
    public void AmbiguousUnqualifiedImportReference_ReportsDiagnosticError()
    {
        var files = new SourceFile[]
        {
            new("a/util.shard", "fun helper() -> int = 1"),
            new("b/util.shard", "fun helper() -> int = 2"),
            new("main.shard", """
                import a
                import b
                fun main() -> void {
                    val x = helper()
                }
                """)
        };

        var result = ShardTestHarness.CompileProject(files, includeStl: false);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Ambiguous"));
    }

    [Fact]
    public void DuplicateSymbolInSameNamespace_And_InvalidQualifiedModule_ReportErrors()
    {
        var dupFiles = new SourceFile[]
        {
            new("app/one.shard", "fun same() -> int = 1"),
            new("app/two.shard", "fun same() -> int = 2"),
            new("main.shard", "fun main() -> void { }")
        };

        var dupResult = ShardTestHarness.CompileProject(dupFiles, includeStl: false);
        Assert.Contains(dupResult.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Duplicate"));

        var wrongFileResult = ShardTestHarness.CompileProject(
            [
                new("main.shard", """
                    fun main() -> void {
                        val s = stl/collections/list#Sets::empty<int>()
                    }
                    """)
            ],
            includeStl: true);
        Assert.Contains(wrongFileResult.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Sets"));
    }
}
