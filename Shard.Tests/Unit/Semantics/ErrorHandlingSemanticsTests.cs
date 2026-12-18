using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Semantics;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Tests.Unit.Semantics;

public sealed class ErrorHandlingSemanticsTests
{
    private static (IReadOnlyList<Diagnostic> Diagnostics, SymbolTable Symbols) AnalyzeWithSymbols(string source)
    {
        var tokens = new ShardLexer(source, "err.shard").Tokenize();
        var unit = new ShardParserFactory().Create(tokens).ParseCompilationUnit("err.shard");
        var symbols = new SymbolTable();
        symbols.Register(unit);
        ISemanticAnalyzer analyzer = new ShardSemanticAnalyzer(symbols);
        var diagnostics = analyzer.Analyze([unit]);
        return (diagnostics, symbols);
    }

    private static IReadOnlyList<Diagnostic> Analyze(string source) => AnalyzeWithSymbols(source).Diagnostics;

    [Fact]
    public void DuplicateErrorDecl_AndDuplicateVariant_ReportErrors()
    {
        var diags = Analyze("""
            error IoError {
                NotFound(string path)
                NotFound(string other)
            }
            error IoError {
                Timeout
            }
            """);

        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("NotFound"));
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("IoError"));
    }

    [Fact]
    public void ErrorDecl_UnknownVariantFieldType_ReportsError()
    {
        var diags = Analyze("""
            error BadError {
                Broken(MissingType x)
            }
            """);

        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("MissingType"));
    }

    [Fact]
    public void ReturnType_OrWithNonErrorType_ReportsError()
    {
        var diags = Analyze("""
            data PlainData { int x }
            fun f() -> int or PlainData {
                return 1
            }
            """);

        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("PlainData"));
    }

    [Fact]
    public void ErrorVariantNamespace_SeparateFromErrorTypeNamespace_AllowsWrapping()
    {
        var diags = Analyze("""
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }
            error ParseError {
                InvalidFormat(string raw)
            }
            error ReadPortError {
                IoError(IoError inner)
                ParseError(ParseError inner)
            }

            fun readRaw() -> string or IoError {
                return IoError.NotFound("port.txt")
            }

            fun parseNum(string s) -> int or ParseError {
                return ParseError.InvalidFormat(s)
            }

            fun readPort() -> int or ReadPortError {
                val raw = readRaw() or IoError(error)
                val port = parseNum(raw) or ParseError(error)
                return port
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void QualifiedAndStandaloneErrorConstruction_ValidatesArgCountAndTypes()
    {
        var diags = Analyze("""
            error NotFound
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }

            fun okStandalone() -> int or NotFound {
                return NotFound
            }

            fun okQualified() -> int or IoError {
                if (true) return IoError.NotFound("a.txt")
                return IoError.UnexpectedEnd
            }

            fun badArgs() -> int or IoError {
                if (true) return IoError.NotFound(123)
                if (true) return IoError.NotFound()
                return IoError.UnexpectedEnd("extra")
            }
            """);

        Assert.DoesNotContain(diags, d => d.Message.Contains("okStandalone"));
        Assert.DoesNotContain(diags, d => d.Message.Contains("okQualified"));
        Assert.Equal(3, diags.Count(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("badArgs")));
    }

    [Fact]
    public void DirectUseOfErrorUnionWithoutOr_ReportsError()
    {
        var diags = Analyze("""
            error IoError { UnexpectedEnd }
            data FileInfo { string name }

            fun openFile() -> FileInfo or IoError {
                return IoError.UnexpectedEnd
            }

            fun consume(FileInfo f) -> void { }

            fun bad() -> void {
                val res = openFile()
                val n = res.name
                consume(res)
            }
            """);

        Assert.True(diags.Count(d => d.Severity == DiagnosticSeverity.Error) >= 2);
    }

    [Fact]
    public void ErrorVarOutsideOrHandler_ReportsError()
    {
        var diags = Analyze("""
            fun bad() -> void {
                val x = error
            }
            """);

        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("error"));
    }

    [Fact]
    public void OrElseHandlers_AllSixVariants_PassValidation()
    {
        var diags = Analyze("""
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }
            error AppError {
                IoError(IoError inner)
                Failed
            }

            fun getText() -> string or IoError {
                return "ok"
            }

            fun writeText(string s) -> void or IoError {
                return
            }

            fun helperPropagate() -> string or IoError {
                val t = getText() or error
                writeText(t) or error
                return t
            }

            fun helperWrap() -> string or AppError {
                val t = getText() or IoError(error)
                writeText(t) or Failed
                return t
            }

            fun helperReturnAndFallbackAndNullAndPanic() -> string {
                val a = getText() or return "early"
                val b = getText() or "fallback"
                val c = getText() or {
                    val prefix = "default:"
                    prefix + "val"
                }
                val string? d = getText() or null
                val e = getText() or panic(error)
                return a + b + c + (d ?: "none") + e
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void OrElseHandlers_InvalidCases_ReportErrors()
    {
        var diags = Analyze("""
            error IoError { UnexpectedEnd }
            error ParseError { BadInput }

            fun getText() -> string or IoError {
                return "ok"
            }

            fun wrongPropagate() -> string or ParseError {
                return getText() or error
            }

            fun propagateFromNonErrorFn() -> string {
                return getText() or error
            }

            fun wrongFallbackType() -> string {
                return getText() or 123
            }

            fun wrongReturnInOr() -> int {
                val s = getText() or return "wrong"
                return 0
            }

            fun badVoidOrNull() -> void or IoError {
                return
            }

            fun testVoidNull() -> void {
                val x = badVoidOrNull() or null
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("wrongPropagate") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("propagateFromNonErrorFn") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("wrongFallbackType") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("wrongReturnInOr") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("testVoidNull") && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ReturnInsideErrorUnionFunction_RejectsIncompatibleType()
    {
        var diags = Analyze("""
            error IoError { UnexpectedEnd }
            error OtherError { Boom }

            fun badReturn1() -> int or IoError {
                return "not-an-int"
            }

            fun badReturn2() -> int or IoError {
                return OtherError.Boom
            }

            fun badBareReturn() -> int or IoError {
                return
            }
            """);

        Assert.Contains(diags, d => d.Message.Contains("badReturn1") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badReturn2") && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Message.Contains("badBareReturn") && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SymbolTable_ExposesErrors_OrElseResolutions_AndExprTypes()
    {
        var (diags, symbols) = AnalyzeWithSymbols("""
            error IoError {
                NotFound(string path)
                UnexpectedEnd
            }
            error AppError {
                IoError(IoError inner)
            }

            fun readFile() -> string or IoError = "data"

            fun run() -> string or AppError {
                val a = readFile() or IoError(error)
                val b = readFile() or "fallback"
                val string? c = readFile() or null
                val d = readFile() or panic(error)
                val e = readFile() or return "early"
                return a + b + (c ?: "") + d + e
            }

            fun propagate() -> string or IoError {
                val a = readFile() or error
                return a
            }
            """);

        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);

        ISymbolTable sym = symbols;
        Assert.True(sym.Errors.ContainsKey("IoError"));
        Assert.True(sym.Errors.ContainsKey("AppError"));
        Assert.Equal(6, sym.OrElseResolutions.Count);

        var kinds = sym.OrElseResolutions.Values.Select(r => r.Kind).ToHashSet();
        Assert.Contains(OrElseResolutionKind.WrapVariant, kinds);
        Assert.Contains(OrElseResolutionKind.Fallback, kinds);
        Assert.Contains(OrElseResolutionKind.ToNull, kinds);
        Assert.Contains(OrElseResolutionKind.Panic, kinds);
        Assert.Contains(OrElseResolutionKind.EarlyReturn, kinds);
        Assert.Contains(OrElseResolutionKind.PropagateError, kinds);
        Assert.NotEmpty(sym.ExprTypes);
    }

    [Fact]
    public void ShardType_FactoriesAndDisplayNames_WorkAsExpected()
    {
        Assert.Equal("int?", ShardType.Named("int", isNullable: true).DisplayName);
        Assert.Equal("int or IoError", ShardType.ErrorUnion(ShardType.Named("int"), "IoError").DisplayName);
        Assert.Equal("IoError", ShardType.ErrorType("IoError").DisplayName);
        Assert.Equal("IoError.NotFound", ShardType.ErrorVariant("IoError", "NotFound").DisplayName);
        Assert.Equal("Console:Out?", ShardType.Impl("Console", "Out", isNullable: true).DisplayName);
        Assert.Equal("never", ShardType.Never.DisplayName);
        Assert.Equal("void", ShardType.Void.DisplayName);
        Assert.Equal("null", ShardType.Null.DisplayName);
        Assert.Equal("<unknown>", ShardType.Unknown.DisplayName);
    }

    [Fact]
    public void NullableErrorUnion_And_VoidNullable_AreHandledProperly()
    {
        var diags = Analyze("""
            error DbError { Timeout }
            data User { string name }

            fun findUser(int id) -> User? or DbError {
                if (id == 0) return null
                if (id < 0) return DbError.Timeout
                return User::{ name = "Alice" }
            }

            fun useFound() -> string {
                val u = findUser(1) or return "err"
                if (u is null) return "none"
                return u.name
            }

            fun badVoidNullable(void? x) -> void { }
            """);

        Assert.DoesNotContain(diags, d => d.Message.Contains("findUser"));
        Assert.DoesNotContain(diags, d => d.Message.Contains("useFound"));
        Assert.Contains(diags, d => d.Message.Contains("badVoidNullable") && d.Severity == DiagnosticSeverity.Error);
    }
}
