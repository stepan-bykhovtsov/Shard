using Shard.Compiler.Ast;

namespace Shard.Backend.C.Modular.Smeta;

/// <summary>
/// Produces stripped <see cref="CompilationUnit"/> stubs for <c>.smeta</c> storage:
/// non-generic function/method bodies and non-generic library static initializers are removed
/// (they live compiled inside <c>.o</c>/<c>.a</c>), while all signatures, data defaults,
/// and generic templates are retained for semantic checking and deferred monomorphization.
/// </summary>
public static class SmetaAstStripper
{
    public static CompilationUnit Strip(CompilationUnit unit)
    {
        var decls = new List<TopLevelDecl>(unit.Declarations.Count);
        foreach (var decl in unit.Declarations)
            decls.Add(StripTopLevel(decl));

        var stripped = new CompilationUnit(unit.FilePath, decls, unit.Imports);
        CopyLine(unit, stripped);
        return stripped;
    }

    private static TopLevelDecl StripTopLevel(TopLevelDecl decl)
    {
        TopLevelDecl result = decl switch
        {
            FunctionDecl fn when !IsGeneric(fn) && !IsIntrinsic(fn) => fn with { Body = null },
            LibraryDecl lib => StripLibrary(lib),
            ImplementationDecl impl when !IsGeneric(impl) => StripImplementation(impl),
            _ => decl
        };
        CopyLine(decl, result);
        return result;
    }

    private static LibraryDecl StripLibrary(LibraryDecl lib)
    {
        var members = new List<MemberDecl>(lib.Members.Count);
        foreach (var member in lib.Members)
        {
            MemberDecl strippedMember = member switch
            {
                MemberMethodDecl mm when !IsGeneric(mm.Method) && !IsIntrinsic(mm.Method) =>
                    CopyLineReturn(mm, new MemberMethodDecl(CopyLineReturn(mm.Method, mm.Method with { Body = null }))),
                MemberFieldDecl mf =>
                    CopyLineReturn(mf, new MemberFieldDecl(CopyLineReturn(mf.Field, mf.Field with { Initializer = null }))),
                MemberVarDecl mv =>
                    CopyLineReturn(mv, new MemberVarDecl(CopyLineReturn(mv.VarDecl, mv.VarDecl with { Initializer = null }))),
                _ => member
            };
            members.Add(strippedMember);
        }

        return CopyLineReturn(lib, lib with { Members = members });
    }

    private static ImplementationDecl StripImplementation(ImplementationDecl impl)
    {
        var members = new List<MemberDecl>(impl.Members.Count);
        foreach (var member in impl.Members)
        {
            MemberDecl strippedMember = member switch
            {
                MemberMethodDecl mm when !IsGeneric(mm.Method) && !IsIntrinsic(mm.Method) =>
                    CopyLineReturn(mm, new MemberMethodDecl(CopyLineReturn(mm.Method, mm.Method with { Body = null }))),
                MemberFieldDecl mf when mf.Field.Initializer is not null =>
                    CopyLineReturn(mf, new MemberFieldDecl(CopyLineReturn(mf.Field, mf.Field with { Initializer = null }))),
                MemberVarDecl mv when mv.VarDecl.Initializer is not null =>
                    CopyLineReturn(mv, new MemberVarDecl(CopyLineReturn(mv.VarDecl, mv.VarDecl with { Initializer = null }))),
                _ => member
            };
            members.Add(strippedMember);
        }

        return CopyLineReturn(impl, impl with { Members = members });
    }

    public static bool IsIntrinsic(FunctionDecl fn) =>
        fn.Body is ExpressionBody { Expression: StringLiteralExpr { Value: "DONE BY COMPILER" } };

    public static bool IsGeneric(FunctionDecl fn) => fn.TypeParams is { Count: > 0 };
    public static bool IsGeneric(ImplementationDecl impl) => impl.TypeParams is { Count: > 0 };
    public static bool IsGeneric(DataDecl data) => data.TypeParams is { Count: > 0 };
    public static bool IsGeneric(UnionDecl union) => union.TypeParams is { Count: > 0 };
    public static bool IsGeneric(InterfaceDecl iface) => iface.TypeParams is { Count: > 0 };

    private static void CopyLine(AstNode source, AstNode target)
    {
        int line = AstSourceMap.GetLine(source);
        if (line > 0)
            target.WithLine(line);
    }

    private static T CopyLineReturn<T>(AstNode source, T target) where T : AstNode
    {
        CopyLine(source, target);
        return target;
    }
}
