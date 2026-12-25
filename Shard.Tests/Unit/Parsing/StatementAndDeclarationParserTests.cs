using Shard.Compiler;
using Shard.Compiler.Ast;
using Shard.Compiler.Lexing;
using Shard.Compiler.Parsing;
using Shard.Compiler.Parsing.Expressions;
using Shard.Compiler.Parsing.Structure;

namespace Shard.Tests.Unit.Parsing;

public sealed class StatementAndDeclarationParserTests
{
    private static CompilationUnit ParseUnit(string source)
    {
        var tokens = new ShardLexer(source, "unit.shard").Tokenize();
        return new ShardParserFactory().Create(tokens).ParseCompilationUnit("unit.shard");
    }

    [Fact]
    public void Parses_AllLoopVariants_IfElse_Use_Revoke()
    {
        const string source = """
            fun demo() -> void {
                use sys.console
                use Flag {
                    fun ok() -> bool = true
                }
                revoke Flag
                if (true) {
                    return
                } else {
                    break
                }
                while (false) continue
                for (i = 1..5) { }
                for (x in items) { }
                for (var j = 0; j < 3; j++) { }
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        Assert.IsType<UseStmt>(stmts[0]);
        var anonUse = Assert.IsType<UseStmt>(stmts[1]);
        Assert.NotNull(anonUse.AnonymousImplMembers);
        Assert.IsType<RevokeStmt>(stmts[2]);
        Assert.IsType<IfStmt>(stmts[3]);
        Assert.IsType<WhileStmt>(stmts[4]);
        Assert.IsType<ForStmt>(stmts[5]);
        Assert.IsType<ForInStmt>(stmts[6]);
        Assert.IsType<ForLoopStmt>(stmts[7]);
    }

    [Fact]
    public void Parses_Interfaces_Libraries_Data_Implementations_And_Tests()
    {
        const string source = """
            interface A
            interface B : A {
                mut int count
                fun ping() -> void
            }
            library interface Math {
                fun abs(int x) -> int
            }
            library Fast:Math {
                fun abs(int x) -> int = x
            }
            data Point {
                int x = 0
                int y = 0
            }
            Impl:B(int start) uses A a {
                count = start
                fun ping() -> void { ... }
            }
            """;

        var unit = ParseUnit(source);
        Assert.Equal(6, unit.Declarations.Count);
        Assert.IsType<InterfaceDecl>(unit.Declarations[0]);
        Assert.IsType<InterfaceDecl>(unit.Declarations[1]);
        Assert.True(Assert.IsType<InterfaceDecl>(unit.Declarations[2]).IsLibrary);
        Assert.IsType<LibraryDecl>(unit.Declarations[3]);
        Assert.IsType<DataDecl>(unit.Declarations[4]);
        var impl = Assert.IsType<ImplementationDecl>(unit.Declarations[5]);
        Assert.Single(impl.ConstructorParams);
        Assert.Single(impl.UsesDependencies);
    }

    [Fact]
    public void Parses_TypedVarDecl_WithGenericAndNullableTypes()
    {
        const string source = """
            fun demo() -> void {
                ArrayOf<5, int> xs = ArrayOf<5, int>()
                mut ArrayOf<2, string?>? ys = null
                string? label = "ok"
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        Assert.Equal(3, stmts.Count);

        var v1 = Assert.IsType<VarDeclStmt>(stmts[0]);
        Assert.False(v1.IsVar);
        Assert.Equal("xs", v1.Name);
        Assert.Equal("ArrayOf", v1.ExplicitType?.Name);
        Assert.Equal(2, v1.ExplicitType?.TypeArgs.Count);

        var v2 = Assert.IsType<VarDeclStmt>(stmts[1]);
        Assert.Equal("ys", v2.Name);
        Assert.True(v2.ExplicitType?.IsMutable);
        Assert.True(v2.ExplicitType?.IsNullable);
        Assert.Equal("ArrayOf", v2.ExplicitType?.Name);

        var v3 = Assert.IsType<VarDeclStmt>(stmts[2]);
        Assert.Equal("label", v3.Name);
        Assert.True(v3.ExplicitType?.IsNullable);
        Assert.Equal("string", v3.ExplicitType?.Name);
    }

    [Fact]
    public void ComparisonExpressions_AreNotMisclassifiedAsTypedVarDecls()
    {
        const string source = """
            fun demo(int a, int b) -> void {
                a < b
                val ok = a < b && b > 0
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        var exprStmt = Assert.IsType<ExprStmt>(stmts[0]);
        Assert.IsType<BinaryExpr>(exprStmt.Expression);
        Assert.IsType<VarDeclStmt>(stmts[1]);
    }

    [Fact]
    public void Parses_MemberAssign_DelegateMember_DelegateAll_And_WithClauses()
    {
        const string source = """
            interface Logger {
                fun log(string msg) -> void
            }

            interface Reader {
                fun read() -> string
            }

            Combo:Logger(Logger inner, Reader reader) {
                val tag = "combo"
                tag = "updated"
                Reader by reader
                by inner
                fun withBefore(int x) with Logger l, Reader -> int = x
                fun withAfter(int x) -> int with Logger l by inner
            }
            """;

        var unit = ParseUnit(source);
        var impl = Assert.IsType<ImplementationDecl>(unit.Declarations[2]);

        Assert.IsType<MemberVarDecl>(impl.Members[0]);
        var assign = Assert.IsType<MemberAssignDecl>(impl.Members[1]);
        Assert.Equal("tag", assign.Name);

        var delegateMember = Assert.IsType<DelegateMemberDecl>(impl.Members[2]);
        Assert.Equal("Reader", delegateMember.InterfaceType.Name);

        Assert.IsType<DelegateAllDecl>(impl.Members[3]);

        var withBefore = Assert.IsType<MemberMethodDecl>(impl.Members[4]).Method;
        Assert.Equal(2, withBefore.WithCapabilities.Count);
        Assert.Equal("l", withBefore.WithCapabilities[0].Alias);
        Assert.Equal("int", withBefore.ReturnType?.Name);
        Assert.IsType<ExpressionBody>(withBefore.Body);

        var withAfter = Assert.IsType<MemberMethodDecl>(impl.Members[5]).Method;
        Assert.Single(withAfter.WithCapabilities);
        Assert.Equal("int", withAfter.ReturnType?.Name);
        Assert.IsType<DelegatedBody>(withAfter.Body);
    }

    [Fact]
    public void SyntaxErrors_ThrowParseException()
    {
        Assert.Throws<ParseException>(() => ParseUnit("123"));
        Assert.Throws<ParseException>(() => ParseUnit("fun noBody()"));
        Assert.Throws<ParseException>(() => ParseUnit("fun f() { if (true { } }"));
    }

    [Fact]
    public void AnonymousUseWithoutDeclarationParser_ThrowsInvalidOperationException()
    {
        var tokens = new TokenStream(new ShardLexer("use Flag { fun ok() -> bool = true }", "use.shard").Tokenize());
        var typeParser = new TypeRefParser();
        var exprParser = new ExpressionParser(new OperatorPrecedenceTable(), typeParser);
        var stmtParser = new StatementParser(typeParser, exprParser);

        Assert.Throws<InvalidOperationException>(() => stmtParser.ParseStatement(tokens));
    }

    [Fact]
    public void Parses_ErrorDecls_StandaloneAndVariantFamilies()
    {
        const string source = """
            error NotFound

            error IoError {
                NotFound(string path)
                AccessDenied(string path)
                UnexpectedEnd
            }

            error CompactError { A(int code, string msg), B; C }
            """;

        var unit = ParseUnit(source);
        Assert.Equal(3, unit.Declarations.Count);

        var single = Assert.IsType<ErrorDecl>(unit.Declarations[0]);
        Assert.Equal("NotFound", single.Name);
        Assert.Empty(single.Variants);

        var io = Assert.IsType<ErrorDecl>(unit.Declarations[1]);
        Assert.Equal("IoError", io.Name);
        Assert.Equal(3, io.Variants.Count);
        Assert.Equal("NotFound", io.Variants[0].Name);
        Assert.Equal("path", Assert.Single(io.Variants[0].Fields).Name);
        Assert.Equal("string", Assert.Single(io.Variants[0].Fields).Type.Name);
        Assert.Equal("UnexpectedEnd", io.Variants[2].Name);
        Assert.Empty(io.Variants[2].Fields);

        var compact = Assert.IsType<ErrorDecl>(unit.Declarations[2]);
        Assert.Equal(3, compact.Variants.Count);
        Assert.Equal(2, compact.Variants[0].Fields.Count);
    }

    [Fact]
    public void MalformedErrorDecls_ThrowParseException()
    {
        Assert.Throws<ParseException>(() => ParseUnit("error Empty { }"));
        Assert.Throws<ParseException>(() => ParseUnit("error Bad { A B }"));
        Assert.Throws<ParseException>(() => ParseUnit("error Bad { A(string) }"));
    }

    [Fact]
    public void Parses_ErrorUnionReturnTypes_And_ErrorUnionTypedVarDecl()
    {
        const string source = """
            fun readFile(string filePath) with FileSystemRead -> File or IoError {
                File or IoError res = open(filePath)
                return res
            }
            fun writeFile(string filePath, string text) with FileSystemWrite -> void or IoError { }
            fun findUser(int id) with Db -> User? or DbError { }
            """;

        var unit = ParseUnit(source);
        Assert.Equal(3, unit.Declarations.Count);

        var readFn = Assert.IsType<FunctionDecl>(unit.Declarations[0]);
        Assert.Equal("File", readFn.ReturnType?.Name);
        Assert.Equal("IoError", readFn.ReturnType?.ErrorType?.Name);
        var varDecl = Assert.IsType<VarDeclStmt>(Assert.IsType<BlockBody>(readFn.Body).Block.Statements[0]);
        Assert.Equal("File", varDecl.ExplicitType?.Name);
        Assert.Equal("IoError", varDecl.ExplicitType?.ErrorType?.Name);
        Assert.Equal("res", varDecl.Name);

        var writeFn = Assert.IsType<FunctionDecl>(unit.Declarations[1]);
        Assert.Equal("void", writeFn.ReturnType?.Name);
        Assert.Equal("IoError", writeFn.ReturnType?.ErrorType?.Name);

        var findFn = Assert.IsType<FunctionDecl>(unit.Declarations[2]);
        Assert.Equal("User", findFn.ReturnType?.Name);
        Assert.True(findFn.ReturnType?.IsNullable);
        Assert.Equal("DbError", findFn.ReturnType?.ErrorType?.Name);
    }

    [Fact]
    public void Parses_IdentityOperators_GenericUse_And_GenericRevoke()
    {
        const string source = """
            fun demo(Console a, Console b) -> bool {
                use Eq<string> {
                    fun eq(string x, string y) -> bool = x.length() == y.length()
                }
                revoke Eq<int>
                val same = a === b
                val diff = a !== b
                return same && !diff
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        var useStmt = Assert.IsType<UseStmt>(stmts[0]);
        var genTarget = Assert.IsType<GenericRefExpr>(useStmt.Target);
        Assert.Equal("Eq", genTarget.Name);
        Assert.Single(genTarget.TypeArgs);
        Assert.NotNull(useStmt.AnonymousImplMembers);

        var revokeStmt = Assert.IsType<RevokeStmt>(stmts[1]);
        Assert.Equal("Eq", revokeStmt.TargetName);
        Assert.NotNull(revokeStmt.TargetType);
        Assert.Equal("int", Assert.IsType<TypeRefArg>(Assert.Single(revokeStmt.TargetType!.TypeArgs)).Type.Name);

        var sameDecl = Assert.IsType<VarDeclStmt>(stmts[2]);
        Assert.Equal("===", Assert.IsType<BinaryExpr>(sameDecl.Initializer).Operator);

        var diffDecl = Assert.IsType<VarDeclStmt>(stmts[3]);
        Assert.Equal("!==", Assert.IsType<BinaryExpr>(diffDecl.Initializer).Operator);
    }

    [Fact]
    public void Parses_AnonImplExpr_DistinctFrom_TrailingLambda()
    {
        const string source = """
            fun makeIter() -> mut Iterator<int> = Iterator<int> {
                var int index = 0
                fun hasNext() -> bool = index < 1
                mut fun next() -> int = index++
            }

            fun runLambda() -> void {
                items { var x = 1; log(x) }
            }
            """;

        var unit = ParseUnit(source);
        Assert.Equal(2, unit.Declarations.Count);

        var iterFn = Assert.IsType<FunctionDecl>(unit.Declarations[0]);
        var exprBody = Assert.IsType<ExpressionBody>(iterFn.Body);
        var anon = Assert.IsType<AnonImplExpr>(exprBody.Expression);
        Assert.Equal("Iterator", anon.InterfaceType.Name);
        Assert.Equal(3, anon.Members.Count);

        var lambdaFn = Assert.IsType<FunctionDecl>(unit.Declarations[1]);
        var lambdaStmts = Assert.IsType<BlockBody>(lambdaFn.Body).Block.Statements;
        var call = Assert.IsType<CallExpr>(Assert.IsType<ExprStmt>(lambdaStmts[0]).Expression);
        Assert.IsType<LambdaExpr>(Assert.Single(call.Arguments));
    }

    [Fact]
    public void Parses_PostfixBang_NestedBangs_And_CompoundIndexOps()
    {
        const string source = """
            fun demo(mut List<int> list) -> int {
                val a = list[0]!
                val b = open()!!
                list[0] = 1
                list[0] += 2
                list[0]++
                return a + b
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        var aDecl = Assert.IsType<VarDeclStmt>(stmts[0]);
        var bang = Assert.IsType<PostfixUnaryExpr>(aDecl.Initializer);
        Assert.Equal("!", bang.Operator);
        Assert.IsType<IndexExpr>(bang.Operand);

        var bDecl = Assert.IsType<VarDeclStmt>(stmts[1]);
        var outerBang = Assert.IsType<PostfixUnaryExpr>(bDecl.Initializer);
        Assert.Equal("!", outerBang.Operator);
        var innerBang = Assert.IsType<PostfixUnaryExpr>(outerBang.Operand);
        Assert.Equal("!", innerBang.Operator);
        Assert.IsType<CallExpr>(innerBang.Operand);

        var setAssign = Assert.IsType<AssignStmt>(stmts[2]);
        Assert.Equal("=", setAssign.Operator);
        Assert.IsType<IndexExpr>(setAssign.Target);

        var addAssign = Assert.IsType<AssignStmt>(stmts[3]);
        Assert.Equal("+=", addAssign.Operator);
        Assert.IsType<IndexExpr>(addAssign.Target);

        var postInc = Assert.IsType<PostfixUnaryExpr>(Assert.IsType<ExprStmt>(stmts[4]).Expression);
        Assert.Equal("++", postInc.Operator);
        Assert.IsType<IndexExpr>(postInc.Operand);
    }

    [Fact]
    public void Parses_IfExpr_WithExpressions_Blocks_And_ChainedElseIf()
    {
        const string source = """
            fun pick(int x) -> int {
                val a = if (x > 0) 10 else 20
                val b = if (x < 0) {
                    val t = x * 2
                    t
                } else if (x == 0) 0 else 1
                return if (a > b) a else b
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        var aDecl = Assert.IsType<VarDeclStmt>(stmts[0]);
        Assert.IsType<IfExpr>(aDecl.Initializer);

        var bDecl = Assert.IsType<VarDeclStmt>(stmts[1]);
        var outerIf = Assert.IsType<IfExpr>(bDecl.Initializer);
        Assert.IsType<BlockExpr>(outerIf.ThenBranch);
        Assert.IsType<IfExpr>(outerIf.ElseBranch);

        var retStmt = Assert.IsType<ReturnStmt>(stmts[2]);
        Assert.IsType<IfExpr>(retStmt.Value);
    }

    [Fact]
    public void Parses_ForIn_WithAndWithoutVal()
    {
        const string source = """
            fun walk(List<int> items) -> int {
                var sum = 0
                for (x in items) sum += x
                for (val y in items) {
                    sum += y
                }
                return sum
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        var first = Assert.IsType<ForInStmt>(stmts[1]);
        Assert.Equal("x", first.VarName);

        var second = Assert.IsType<ForInStmt>(stmts[2]);
        Assert.Equal("y", second.VarName);
    }

    [Fact]
    public void Parses_UselibStmt_And_LibInterfaceStaticAccess()
    {
        const string source = """
            fun demo() -> int {
                uselib Fast:Math
                val a = Fast:Math::max(1, 2)
                val b = Math::max(3, 4)
                return a + b
            }
            """;

        var unit = ParseUnit(source);
        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;

        var uselibStmt = Assert.IsType<UselibStmt>(stmts[0]);
        var target = Assert.IsType<ImplRefExpr>(uselibStmt.Target);
        Assert.Equal("Fast", target.ImplName);
        Assert.Equal("Math", target.InterfaceType.Name);

        var declA = Assert.IsType<VarDeclStmt>(stmts[1]);
        var callA = Assert.IsType<CallExpr>(declA.Initializer);
        var staticA = Assert.IsType<StaticAccessExpr>(callA.Callee);
        Assert.IsType<ImplRefExpr>(staticA.Target);
    }

    [Fact]
    public void Parses_AllImportForms_And_NamespaceQualifiedTypesAndExpressions()
    {
        const string source = """
            import std
            import std/*
            import std/collections
            import std/collections/*
            import std/collections {list, set}
            import std/collections/list
            import std/collections/list as stdlist

            fun demo(stdlist#List<int> xs) -> std/collections/list#List<int>? {
                val a = std/collections/list#List::empty<int>()
                val b = stdlist#List::empty<int>()
                val c = stdlist#Array:List<int>()
                val u = models/user#User::{ name = "Alice" }
                val div = 10 / 2
                return null
            }
            """;

        var unit = ParseUnit(source);
        Assert.NotNull(unit.Imports);
        Assert.Equal(7, unit.Imports!.Count);
        Assert.Equal(new ImportDecl("std"), unit.Imports[0]);
        Assert.Equal(new ImportDecl("std", IsWildcard: true), unit.Imports[1]);
        Assert.Equal(new ImportDecl("std/collections"), unit.Imports[2]);
        Assert.Equal(new ImportDecl("std/collections", IsWildcard: true), unit.Imports[3]);
        Assert.Equal("std/collections", unit.Imports[4].Path);
        Assert.Equal(["list", "set"], unit.Imports[4].SelectedFiles!.Select(f => f.FileName).ToArray());
        Assert.Equal(new ImportDecl("std/collections/list"), unit.Imports[5]);
        Assert.Equal(new ImportDecl("std/collections/list", Alias: "stdlist"), unit.Imports[6]);

        var fn = Assert.IsType<FunctionDecl>(Assert.Single(unit.Declarations));
        Assert.Equal("stdlist", fn.Parameters[0].Type.Namespace);
        Assert.Equal("List", fn.Parameters[0].Type.Name);
        Assert.Equal("std/collections/list", fn.ReturnType!.Namespace);

        var stmts = Assert.IsType<BlockBody>(fn.Body).Block.Statements;
        var callA = Assert.IsType<CallExpr>(Assert.IsType<VarDeclStmt>(stmts[0]).Initializer);
        var saA = Assert.IsType<StaticAccessExpr>(callA.Callee);
        var qA = Assert.IsType<QualifiedRefExpr>(saA.Target);
        Assert.Equal("std/collections/list", qA.Namespace);
        Assert.Equal("List", qA.Name);

        var callB = Assert.IsType<CallExpr>(Assert.IsType<VarDeclStmt>(stmts[1]).Initializer);
        var saB = Assert.IsType<StaticAccessExpr>(callB.Callee);
        var qB = Assert.IsType<QualifiedRefExpr>(saB.Target);
        Assert.Equal("stdlist", qB.Namespace);
        Assert.Equal("List", qB.Name);

        var callC = Assert.IsType<CallExpr>(Assert.IsType<VarDeclStmt>(stmts[2]).Initializer);
        var implC = Assert.IsType<ImplRefExpr>(callC.Callee);
        Assert.Equal("stdlist", implC.Namespace);
        Assert.Equal("Array", implC.ImplName);
        Assert.Equal("List", implC.InterfaceType.Name);

        var initU = Assert.IsType<TypedObjectInitExpr>(Assert.IsType<VarDeclStmt>(stmts[3]).Initializer);
        var qU = Assert.IsType<QualifiedRefExpr>(initU.TypeTarget);
        Assert.Equal("models/user", qU.Namespace);
        Assert.Equal("User", qU.Name);

        var divExpr = Assert.IsType<BinaryExpr>(Assert.IsType<VarDeclStmt>(stmts[4]).Initializer);
        Assert.Equal("/", divExpr.Operator);
    }

    [Fact]
    public void ImportAfterDeclaration_And_WildcardWithAlias_ThrowParseException()
    {
        Assert.Throws<ParseException>(() => ParseUnit("""
            fun f() -> void { }
            import std/*
            """));

        Assert.Throws<ParseException>(() => ParseUnit("import std/* as s\nfun f() -> void { }"));
    }
}
