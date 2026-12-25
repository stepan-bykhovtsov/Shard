using Shard.Compiler;
using Shard.Compiler.Ast;

namespace Shard.Backend.C.Modular.Smeta;

/// <summary>
/// Compact binary serializer/deserializer for Shard AST nodes used inside <c>.smeta</c> manifests.
/// Preserves <see cref="AstSourceMap"/> line numbers and optional metadata properties.
/// </summary>
internal static class SmetaAstCodec
{
    public static void WriteUnit(BinaryWriter w, CompilationUnit unit)
    {
        w.Write(unit.FilePath);
        WriteList(w, unit.Imports, WriteImport);
        WriteList(w, unit.Declarations, WriteTopLevel);
    }

    public static CompilationUnit ReadUnit(BinaryReader r)
    {
        string path = r.ReadString();
        var imports = ReadList(r, ReadImport);
        var decls = ReadList(r, ReadTopLevel) ?? [];
        return new CompilationUnit(path, decls, imports);
    }

    private static void WriteImport(BinaryWriter w, ImportDecl imp)
    {
        WriteLine(w, imp);
        w.Write(imp.Path);
        w.Write(imp.IsWildcard);
        WriteNullableString(w, imp.Alias);
        WriteList(w, imp.SelectedFiles, (bw, item) =>
        {
            WriteLine(bw, item);
            bw.Write(item.FileName);
            WriteNullableString(bw, item.Alias);
        });
    }

    private static ImportDecl ReadImport(BinaryReader r)
    {
        int line = r.ReadInt32();
        string path = r.ReadString();
        bool isWildcard = r.ReadBoolean();
        string? alias = ReadNullableString(r);
        var selected = ReadList(r, br =>
        {
            int il = br.ReadInt32();
            return ApplyLine(new ImportItem(br.ReadString(), ReadNullableString(br)), il);
        });
        return ApplyLine(new ImportDecl(path, isWildcard, selected, alias), line);
    }

    private static void WriteTopLevel(BinaryWriter w, TopLevelDecl decl)
    {
        WriteLine(w, decl);
        switch (decl)
        {
            case InterfaceDecl i:
                w.Write((byte)1);
                w.Write(i.Name);
                w.Write(i.IsLibrary);
                WriteList(w, i.BaseInterfaces, WriteTypeRef);
                WriteList(w, i.Members, WriteMember);
                WriteList(w, i.TypeParams, WriteTypeParam);
                break;
            case LibraryDecl l:
                w.Write((byte)2);
                w.Write(l.Name);
                WriteOptional(w, l.InterfaceType, WriteTypeRef);
                WriteList(w, l.Members, WriteMember);
                break;
            case DataDecl d:
                w.Write((byte)3);
                w.Write(d.Name);
                WriteList(w, d.Fields, WriteField);
                WriteList(w, d.TypeParams, WriteTypeParam);
                break;
            case ErrorDecl e:
                w.Write((byte)4);
                w.Write(e.Name);
                WriteList(w, e.Variants, WriteErrorVariant);
                break;
            case EnumDecl en:
                w.Write((byte)5);
                w.Write(en.Name);
                WriteOptional(w, en.ValueType, WriteTypeRef);
                WriteList(w, en.Variants, (bw, v) =>
                {
                    WriteLine(bw, v);
                    bw.Write(v.Name);
                    WriteOptional(bw, v.Value, WriteExpr);
                });
                break;
            case UnionDecl u:
                w.Write((byte)6);
                w.Write(u.Name);
                WriteList(w, u.Variants, WriteErrorVariant);
                WriteList(w, u.TypeParams, WriteTypeParam);
                break;
            case TypeAliasDecl ta:
                w.Write((byte)7);
                w.Write(ta.Name);
                WriteTypeRef(w, ta.TargetType);
                WriteList(w, ta.TypeParams, WriteTypeParam);
                break;
            case ImplementationDecl im:
                w.Write((byte)8);
                w.Write(im.Name);
                WriteTypeRef(w, im.InterfaceType);
                WriteList(w, im.ConstructorParams, WriteParam);
                WriteList(w, im.UsesDependencies, WriteCapReq);
                WriteList(w, im.Members, WriteMember);
                WriteList(w, im.TypeParams, WriteTypeParam);
                break;
            case FunctionDecl fn:
                w.Write((byte)9);
                WriteFunctionBodylessTag(w, fn);
                break;
            case TestDecl td:
                w.Write((byte)10);
                WriteTestNode(w, td.Test);
                break;
            case TopLevelUseDecl tu:
                w.Write((byte)11);
                WriteExpr(w, tu.Target);
                break;
            default:
                throw new InvalidOperationException($"Unsupported TopLevelDecl in .smeta codec: {decl.GetType().Name}");
        }
    }

    private static TopLevelDecl ReadTopLevel(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        TopLevelDecl decl = tag switch
        {
            1 => new InterfaceDecl(
                r.ReadString(),
                r.ReadBoolean(),
                ReadList(r, ReadTypeRef) ?? [],
                ReadList(r, ReadMember) ?? [],
                ReadList(r, ReadTypeParam)),
            2 => new LibraryDecl(
                r.ReadString(),
                ReadOptional(r, ReadTypeRef),
                ReadList(r, ReadMember) ?? []),
            3 => new DataDecl(
                r.ReadString(),
                ReadList(r, ReadField) ?? [],
                ReadList(r, ReadTypeParam)),
            4 => new ErrorDecl(
                r.ReadString(),
                ReadList(r, ReadErrorVariant) ?? []),
            5 => new EnumDecl(
                r.ReadString(),
                ReadOptional(r, ReadTypeRef),
                ReadList(r, br =>
                {
                    int vl = br.ReadInt32();
                    return ApplyLine(new EnumVariantDecl(br.ReadString(), ReadOptional(br, ReadExpr)), vl);
                }) ?? []),
            6 => new UnionDecl(
                r.ReadString(),
                ReadList(r, ReadErrorVariant) ?? [],
                ReadList(r, ReadTypeParam)),
            7 => new TypeAliasDecl(
                r.ReadString(),
                ReadTypeRef(r),
                ReadList(r, ReadTypeParam)),
            8 => new ImplementationDecl(
                r.ReadString(),
                ReadTypeRef(r),
                ReadList(r, ReadParam) ?? [],
                ReadList(r, ReadCapReq) ?? [],
                ReadList(r, ReadMember) ?? [],
                ReadList(r, ReadTypeParam)),
            9 => ReadFunction(r),
            10 => new TestDecl(ReadTestNode(r)),
            11 => new TopLevelUseDecl(ReadExpr(r)),
            _ => throw new InvalidDataException($"Unknown TopLevelDecl tag {tag} in .smeta.")
        };
        return ApplyLine(decl, line);
    }

    private static void WriteFunctionBodylessTag(BinaryWriter w, FunctionDecl fn)
    {
        WriteOptional(w, fn.ReturnType, WriteTypeRef);
        w.Write(fn.Name);
        WriteList(w, fn.Parameters, WriteParam);
        WriteList(w, fn.WithCapabilities, WriteCapReq);
        WriteOptional(w, fn.Body, WriteFunctionBody);
        w.Write(fn.IsMutable);
        WriteList(w, fn.TypeParams, WriteTypeParam);
    }

    private static FunctionDecl ReadFunction(BinaryReader r)
    {
        var ret = ReadOptional(r, ReadTypeRef);
        string name = r.ReadString();
        var parms = ReadList(r, ReadParam) ?? [];
        var caps = ReadList(r, ReadCapReq) ?? [];
        var body = ReadOptional(r, ReadFunctionBody);
        bool isMut = r.ReadBoolean();
        var tparams = ReadList(r, ReadTypeParam);
        return new FunctionDecl(ret, name, parms, caps, body, isMut, tparams);
    }

    private static void WriteFunctionBody(BinaryWriter w, FunctionBody body)
    {
        WriteLine(w, body);
        switch (body)
        {
            case BlockBody b:
                w.Write((byte)1);
                WriteStmt(w, b.Block);
                break;
            case ExpressionBody e:
                w.Write((byte)2);
                WriteExpr(w, e.Expression);
                break;
            case DelegatedBody d:
                w.Write((byte)3);
                WriteExpr(w, d.Target);
                break;
            default:
                throw new InvalidOperationException($"Unsupported FunctionBody: {body.GetType().Name}");
        }
    }

    private static FunctionBody ReadFunctionBody(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        FunctionBody body = tag switch
        {
            1 => new BlockBody((BlockStmt)ReadStmt(r)),
            2 => new ExpressionBody(ReadExpr(r)),
            3 => new DelegatedBody(ReadExpr(r)),
            _ => throw new InvalidDataException($"Unknown FunctionBody tag {tag} in .smeta.")
        };
        return ApplyLine(body, line);
    }

    private static void WriteMember(BinaryWriter w, MemberDecl m)
    {
        WriteLine(w, m);
        switch (m)
        {
            case MemberFieldDecl f:
                w.Write((byte)1);
                WriteField(w, f.Field);
                break;
            case MemberVarDecl v:
                w.Write((byte)2);
                WriteStmt(w, v.VarDecl);
                break;
            case MemberAssignDecl a:
                w.Write((byte)3);
                w.Write(a.Name);
                WriteExpr(w, a.Value);
                break;
            case MemberMethodDecl mm:
                w.Write((byte)4);
                WriteLine(w, mm.Method);
                WriteFunctionBodylessTag(w, mm.Method);
                break;
            case DelegateAllDecl da:
                w.Write((byte)5);
                WriteExpr(w, da.Target);
                break;
            case DelegateMemberDecl dm:
                w.Write((byte)6);
                WriteTypeRef(w, dm.InterfaceType);
                WriteExpr(w, dm.Target);
                break;
            default:
                throw new InvalidOperationException($"Unsupported MemberDecl: {m.GetType().Name}");
        }
    }

    private static MemberDecl ReadMember(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        MemberDecl m = tag switch
        {
            1 => new MemberFieldDecl(ReadField(r)),
            2 => new MemberVarDecl((VarDeclStmt)ReadStmt(r)),
            3 => new MemberAssignDecl(r.ReadString(), ReadExpr(r)),
            4 => ReadMemberMethod(r),
            5 => new DelegateAllDecl(ReadExpr(r)),
            6 => new DelegateMemberDecl(ReadTypeRef(r), ReadExpr(r)),
            _ => throw new InvalidDataException($"Unknown MemberDecl tag {tag} in .smeta.")
        };
        return ApplyLine(m, line);
    }

    private static void WriteTypeRef(BinaryWriter w, TypeRef t)
    {
        WriteLine(w, t);
        w.Write(t.Name);
        WriteList(w, t.TypeArgs, WriteTypeArg);
        w.Write(t.IsNullable);
        w.Write(t.IsMutable);
        WriteOptional(w, t.ErrorType, WriteTypeRef);
        WriteList(w, t.FunctionParamTypes, WriteTypeRef);
        WriteOptional(w, t.FunctionReturnType, WriteTypeRef);
        WriteNullableString(w, t.Namespace);
    }

    private static TypeRef ReadTypeRef(BinaryReader r)
    {
        int line = r.ReadInt32();
        string name = r.ReadString();
        var args = ReadList(r, ReadTypeArg) ?? [];
        bool isNullable = r.ReadBoolean();
        bool isMut = r.ReadBoolean();
        var err = ReadOptional(r, ReadTypeRef);
        var fnParams = ReadList(r, ReadTypeRef);
        var fnRet = ReadOptional(r, ReadTypeRef);
        string? ns = ReadNullableString(r);
        return ApplyLine(new TypeRef(name, args, isNullable, isMut, err, fnParams, fnRet, ns), line);
    }

    private static void WriteTypeArg(BinaryWriter w, TypeArg a)
    {
        WriteLine(w, a);
        switch (a)
        {
            case TypeRefArg tr:
                w.Write((byte)1);
                WriteTypeRef(w, tr.Type);
                break;
            case IntTypeArg ia:
                w.Write((byte)2);
                w.Write(ia.Value);
                break;
            default:
                throw new InvalidOperationException($"Unsupported TypeArg: {a.GetType().Name}");
        }
    }

    private static TypeArg ReadTypeArg(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        TypeArg a = tag switch
        {
            1 => new TypeRefArg(ReadTypeRef(r)),
            2 => new IntTypeArg(r.ReadInt32()),
            _ => throw new InvalidDataException($"Unknown TypeArg tag {tag} in .smeta.")
        };
        return ApplyLine(a, line);
    }

    private static void WriteTypeParam(BinaryWriter w, TypeParameter tp)
    {
        WriteLine(w, tp);
        w.Write(tp.Name);
        WriteOptional(w, tp.Constraint, WriteTypeRef);
    }

    private static TypeParameter ReadTypeParam(BinaryReader r)
    {
        int line = r.ReadInt32();
        return ApplyLine(new TypeParameter(r.ReadString(), ReadOptional(r, ReadTypeRef)), line);
    }

    private static void WriteParam(BinaryWriter w, Parameter p)
    {
        WriteLine(w, p);
        WriteTypeRef(w, p.Type);
        WriteNullableString(w, p.Name);
    }

    private static Parameter ReadParam(BinaryReader r)
    {
        int line = r.ReadInt32();
        return ApplyLine(new Parameter(ReadTypeRef(r), ReadNullableString(r)), line);
    }

    private static void WriteCapReq(BinaryWriter w, CapabilityRequirement c)
    {
        WriteLine(w, c);
        WriteTypeRef(w, c.Type);
        WriteNullableString(w, c.Alias);
        w.Write(c.IsInner);
    }

    private static CapabilityRequirement ReadCapReq(BinaryReader r)
    {
        int line = r.ReadInt32();
        return ApplyLine(new CapabilityRequirement(ReadTypeRef(r), ReadNullableString(r), r.ReadBoolean()), line);
    }

    private static void WriteField(BinaryWriter w, FieldDecl f)
    {
        WriteLine(w, f);
        WriteTypeRef(w, f.Type);
        w.Write(f.Name);
        WriteOptional(w, f.Initializer, WriteExpr);
        w.Write(f.IsVar);
        w.Write(f.IsInner);
    }

    private static FieldDecl ReadField(BinaryReader r)
    {
        int line = r.ReadInt32();
        return ApplyLine(new FieldDecl(ReadTypeRef(r), r.ReadString(), ReadOptional(r, ReadExpr), r.ReadBoolean(), r.ReadBoolean()), line);
    }

    private static void WriteErrorVariant(BinaryWriter w, ErrorVariantDecl v)
    {
        WriteLine(w, v);
        w.Write(v.Name);
        WriteList(w, v.Fields, WriteParam);
    }

    private static ErrorVariantDecl ReadErrorVariant(BinaryReader r)
    {
        int line = r.ReadInt32();
        return ApplyLine(new ErrorVariantDecl(r.ReadString(), ReadList(r, ReadParam) ?? []), line);
    }

    private static void WriteTestNode(BinaryWriter w, TestNode t)
    {
        WriteLine(w, t);
        switch (t.Name)
        {
            case LiteralTestName ln:
                w.Write((byte)1);
                WriteExpr(w, ln.NameExpr);
                break;
            case SourceTestName sn:
                w.Write((byte)2);
                w.Write(sn.Text);
                break;
            default:
                throw new InvalidOperationException($"Unsupported TestName: {t.Name.GetType().Name}");
        }
        WriteStmt(w, t.Body);
        WriteNullableString(w, t.Span.File);
        w.Write(t.Span.Line);
        w.Write(t.Span.Column);
        w.Write(t.Span.Length);
        w.Write(t.Span.Offset);
    }

    private static TestNode ReadTestNode(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte ntag = r.ReadByte();
        TestName name = ntag switch
        {
            1 => new LiteralTestName(ReadExpr(r)),
            2 => new SourceTestName(r.ReadString()),
            _ => throw new InvalidDataException($"Unknown TestName tag {ntag} in .smeta.")
        };
        var body = ReadStmt(r);
        string? file = ReadNullableString(r);
        int sl = r.ReadInt32();
        int sc = r.ReadInt32();
        int slen = r.ReadInt32();
        int soff = r.ReadInt32();
        return ApplyLine(new TestNode(name, body, new SourceSpan(file ?? string.Empty, sl, sc, slen, soff)), line);
    }

    private static void WriteStmt(BinaryWriter w, Stmt s)
    {
        WriteLine(w, s);
        switch (s)
        {
            case BlockStmt b:
                w.Write((byte)1);
                WriteList(w, b.Statements, WriteStmt);
                break;
            case VarDeclStmt v:
                w.Write((byte)2);
                w.Write(v.IsVar);
                WriteOptional(w, v.ExplicitType, WriteTypeRef);
                w.Write(v.Name);
                WriteOptional(w, v.Initializer, WriteExpr);
                w.Write(v.IsMutable);
                w.Write(v.IsInner);
                break;
            case UseStmt u:
                w.Write((byte)3);
                WriteExpr(w, u.Target);
                WriteList(w, u.AnonymousImplMembers, WriteMember);
                break;
            case RevokeStmt rv:
                w.Write((byte)4);
                w.Write(rv.TargetName);
                WriteOptional(w, rv.TargetType, WriteTypeRef);
                break;
            case UselibStmt ul:
                w.Write((byte)5);
                WriteExpr(w, ul.Target);
                break;
            case AssignStmt a:
                w.Write((byte)6);
                WriteExpr(w, a.Target);
                w.Write(a.Operator);
                WriteExpr(w, a.Value);
                break;
            case IfStmt i:
                w.Write((byte)7);
                WriteExpr(w, i.Condition);
                WriteStmt(w, i.ThenBranch);
                WriteOptional(w, i.ElseBranch, WriteStmt);
                break;
            case WhileStmt wh:
                w.Write((byte)8);
                WriteExpr(w, wh.Condition);
                WriteStmt(w, wh.Body);
                break;
            case ForStmt f:
                w.Write((byte)9);
                w.Write(f.VarName);
                WriteExpr(w, f.Range);
                WriteStmt(w, f.Body);
                break;
            case ForInStmt fi:
                w.Write((byte)10);
                w.Write(fi.VarName);
                WriteExpr(w, fi.Collection);
                WriteStmt(w, fi.Body);
                break;
            case ForLoopStmt fl:
                w.Write((byte)11);
                WriteOptional(w, fl.Init, WriteStmt);
                WriteOptional(w, fl.Condition, WriteExpr);
                WriteOptional(w, fl.Step, WriteStmt);
                WriteStmt(w, fl.Body);
                break;
            case ReturnStmt rt:
                w.Write((byte)12);
                WriteOptional(w, rt.Value, WriteExpr);
                break;
            case BreakStmt: w.Write((byte)13); break;
            case ContinueStmt: w.Write((byte)14); break;
            case PlaceholderStmt: w.Write((byte)15); break;
            case LocalFunctionStmt lf:
                w.Write((byte)16);
                WriteLine(w, lf.Function);
                WriteFunctionBodylessTag(w, lf.Function);
                break;
            case TestStmt ts:
                w.Write((byte)17);
                WriteTestNode(w, ts.Test);
                break;
            case ExprStmt es:
                w.Write((byte)18);
                WriteExpr(w, es.Expression);
                break;
            default:
                throw new InvalidOperationException($"Unsupported Stmt: {s.GetType().Name}");
        }
    }

    private static Stmt ReadStmt(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        Stmt s = tag switch
        {
            1 => new BlockStmt(ReadList(r, ReadStmt) ?? []),
            2 => new VarDeclStmt(r.ReadBoolean(), ReadOptional(r, ReadTypeRef), r.ReadString(), ReadOptional(r, ReadExpr), r.ReadBoolean(), r.ReadBoolean()),
            3 => new UseStmt(ReadExpr(r), ReadList(r, ReadMember)),
            4 => new RevokeStmt(r.ReadString(), ReadOptional(r, ReadTypeRef)),
            5 => new UselibStmt(ReadExpr(r)),
            6 => new AssignStmt(ReadExpr(r), r.ReadString(), ReadExpr(r)),
            7 => new IfStmt(ReadExpr(r), ReadStmt(r), ReadOptional(r, ReadStmt)),
            8 => new WhileStmt(ReadExpr(r), ReadStmt(r)),
            9 => new ForStmt(r.ReadString(), ReadExpr(r), ReadStmt(r)),
            10 => new ForInStmt(r.ReadString(), ReadExpr(r), ReadStmt(r)),
            11 => new ForLoopStmt(ReadOptional(r, ReadStmt), ReadOptional(r, ReadExpr), ReadOptional(r, ReadStmt), ReadStmt(r)),
            12 => new ReturnStmt(ReadOptional(r, ReadExpr)),
            13 => new BreakStmt(),
            14 => new ContinueStmt(),
            15 => new PlaceholderStmt(),
            16 => ReadLocalFunctionStmt(r),
            17 => new TestStmt(ReadTestNode(r)),
            18 => new ExprStmt(ReadExpr(r)),
            _ => throw new InvalidDataException($"Unknown Stmt tag {tag} in .smeta.")
        };
        return ApplyLine(s, line);
    }

    private static MemberMethodDecl ReadMemberMethod(BinaryReader r)
    {
        int fnLine = r.ReadInt32();
        return new MemberMethodDecl(ApplyLine(ReadFunction(r), fnLine));
    }

    private static LocalFunctionStmt ReadLocalFunctionStmt(BinaryReader r)
    {
        int fnLine = r.ReadInt32();
        return new LocalFunctionStmt(ApplyLine(ReadFunction(r), fnLine));
    }

    private static void WriteExpr(BinaryWriter w, Expr e)
    {
        WriteLine(w, e);
        switch (e)
        {
            case IdentifierExpr id: w.Write((byte)1); w.Write(id.Name); break;
            case QualifiedRefExpr qr: w.Write((byte)2); w.Write(qr.Namespace); w.Write(qr.Name); break;
            case ErrorVarExpr: w.Write((byte)3); break;
            case ThisExpr: w.Write((byte)4); break;
            case IntLiteralExpr il: w.Write((byte)5); w.Write(il.Value); WriteNullableString(w, il.RawText); break;
            case DoubleLiteralExpr dl: w.Write((byte)6); w.Write(dl.Value); break;
            case CharLiteralExpr cl: w.Write((byte)7); w.Write(cl.Value); break;
            case BoolLiteralExpr bl: w.Write((byte)8); w.Write(bl.Value); break;
            case NullLiteralExpr: w.Write((byte)9); break;
            case StringLiteralExpr sl: w.Write((byte)10); w.Write(sl.Value); break;
            case InterpolatedStringExpr ise:
                w.Write((byte)11);
                WriteList(w, ise.Parts, (bw, part) =>
                {
                    if (part is TextPart tp) { bw.Write((byte)1); bw.Write(tp.Text); }
                    else if (part is ExprPart ep) { bw.Write((byte)2); WriteExpr(bw, ep.Expression); }
                    else throw new InvalidOperationException($"Unsupported InterpolatedPart: {part.GetType().Name}");
                });
                break;
            case ArrayLiteralExpr al: w.Write((byte)12); WriteList(w, al.Elements, WriteExpr); break;
            case GenericRefExpr gr:
                w.Write((byte)13);
                w.Write(gr.Name);
                WriteList(w, gr.TypeArgs, WriteTypeArg);
                WriteNullableString(w, gr.Namespace);
                break;
            case ImplRefExpr ir:
                w.Write((byte)14);
                w.Write(ir.ImplName);
                WriteTypeRef(w, ir.InterfaceType);
                WriteList(w, ir.TypeArgs, WriteTypeArg);
                WriteNullableString(w, ir.Namespace);
                break;
            case AnonImplExpr ai:
                w.Write((byte)15);
                WriteTypeRef(w, ai.InterfaceType);
                WriteList(w, ai.Members, WriteMember);
                break;
            case MemberAccessExpr ma:
                w.Write((byte)16);
                WriteExpr(w, ma.Target);
                w.Write(ma.MemberName);
                WriteList(w, ma.TypeArgs, WriteTypeArg);
                break;
            case StaticAccessExpr sa:
                w.Write((byte)17);
                WriteExpr(w, sa.Target);
                w.Write(sa.MemberName);
                WriteList(w, sa.TypeArgs, WriteTypeArg);
                break;
            case TypedObjectInitExpr toi:
                w.Write((byte)18);
                WriteExpr(w, toi.TypeTarget);
                WriteList(w, toi.Fields, (bw, pair) => { bw.Write(pair.Field); WriteExpr(bw, pair.Value); });
                break;
            case IndexExpr idx: w.Write((byte)19); WriteExpr(w, idx.Target); WriteExpr(w, idx.Index); break;
            case CallExpr call:
                w.Write((byte)20);
                WriteExpr(w, call.Callee);
                WriteList(w, call.Arguments, WriteExpr);
                WriteList(w, call.ArgumentExpressions, (bw, s) => bw.Write(s));
                break;
            case LambdaExpr lam:
                w.Write((byte)21);
                WriteList(w, lam.Parameters, (bw, s) => bw.Write(s));
                WriteList(w, lam.Body, WriteStmt);
                WriteList(w, lam.ParameterTypes, (bw, tr) => WriteOptional(bw, tr, WriteTypeRef));
                break;
            case UnaryExpr u: w.Write((byte)22); w.Write(u.Operator); WriteExpr(w, u.Operand); break;
            case PostfixUnaryExpr pu: w.Write((byte)23); WriteExpr(w, pu.Operand); w.Write(pu.Operator); break;
            case BinaryExpr b: w.Write((byte)24); WriteExpr(w, b.Left); w.Write(b.Operator); WriteExpr(w, b.Right); break;
            case IsExpr isE:
                w.Write((byte)25);
                WriteExpr(w, isE.Target);
                w.Write(isE.IsNegated);
                WriteExpr(w, isE.TypeOrNull);
                WriteOptional(w, isE.MatchPattern, WritePattern);
                break;
            case ReturnExpr re: w.Write((byte)26); WriteOptional(w, re.Value, WriteExpr); break;
            case AsExpr ae: w.Write((byte)27); WriteExpr(w, ae.Target); WriteTypeRef(w, ae.TargetType); break;
            case OrElseExpr oe: w.Write((byte)28); WriteExpr(w, oe.Target); WriteExpr(w, oe.Handler); break;
            case BlockExpr be:
                w.Write((byte)29);
                WriteList(w, be.Statements, WriteStmt);
                WriteOptional(w, be.ResultExpr, WriteExpr);
                break;
            case IfExpr ie:
                w.Write((byte)30);
                WriteExpr(w, ie.Condition);
                WriteExpr(w, ie.ThenBranch);
                WriteExpr(w, ie.ElseBranch);
                break;
            case MatchExpr me:
                w.Write((byte)31);
                WriteList(w, me.Scrutinees, WriteExpr);
                WriteList(w, me.Arms, (bw, arm) =>
                {
                    WriteLine(bw, arm);
                    WritePattern(bw, arm.Pattern);
                    WriteOptional(bw, arm.Guard, WriteExpr);
                    WriteExpr(bw, arm.Body);
                });
                break;
            case ContextualVariantExpr cv:
                w.Write((byte)32);
                w.Write(cv.VariantName);
                WriteList(w, cv.PositionalArgs, WriteExpr);
                break;
            case SelectExpr se:
                w.Write((byte)33);
                WriteList(w, se.Arms, WriteSelectArm);
                break;
            default:
                throw new InvalidOperationException($"Unsupported Expr: {e.GetType().Name}");
        }
    }

    private static Expr ReadExpr(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        Expr e = tag switch
        {
            1 => new IdentifierExpr(r.ReadString()),
            2 => new QualifiedRefExpr(r.ReadString(), r.ReadString()),
            3 => new ErrorVarExpr(),
            4 => new ThisExpr(),
            5 => new IntLiteralExpr(r.ReadInt64()) { RawText = ReadNullableString(r) },
            6 => new DoubleLiteralExpr(r.ReadDouble()),
            7 => new CharLiteralExpr(r.ReadChar()),
            8 => new BoolLiteralExpr(r.ReadBoolean()),
            9 => new NullLiteralExpr(),
            10 => new StringLiteralExpr(r.ReadString()),
            11 => new InterpolatedStringExpr(ReadList<InterpolatedPart>(r, br =>
                br.ReadByte() == 1 ? new TextPart(br.ReadString()) : new ExprPart(ReadExpr(br))) ?? []),
            12 => new ArrayLiteralExpr(ReadList(r, ReadExpr) ?? []),
            13 => new GenericRefExpr(r.ReadString(), ReadList(r, ReadTypeArg) ?? [], ReadNullableString(r)),
            14 => new ImplRefExpr(r.ReadString(), ReadTypeRef(r), ReadList(r, ReadTypeArg), ReadNullableString(r)),
            15 => new AnonImplExpr(ReadTypeRef(r), ReadList(r, ReadMember) ?? []),
            16 => new MemberAccessExpr(ReadExpr(r), r.ReadString(), ReadList(r, ReadTypeArg)),
            17 => new StaticAccessExpr(ReadExpr(r), r.ReadString(), ReadList(r, ReadTypeArg)),
            18 => new TypedObjectInitExpr(ReadExpr(r), ReadList(r, br => (br.ReadString(), ReadExpr(br))) ?? []),
            19 => new IndexExpr(ReadExpr(r), ReadExpr(r)),
            20 => new CallExpr(ReadExpr(r), ReadList(r, ReadExpr) ?? []) { ArgumentExpressions = ReadList(r, br => br.ReadString()) },
            21 => new LambdaExpr(
                ReadList(r, br => br.ReadString()) ?? [],
                ReadList(r, ReadStmt) ?? [],
                ReadList(r, br => ReadOptional(br, ReadTypeRef))),
            22 => new UnaryExpr(r.ReadString(), ReadExpr(r)),
            23 => new PostfixUnaryExpr(ReadExpr(r), r.ReadString()),
            24 => new BinaryExpr(ReadExpr(r), r.ReadString(), ReadExpr(r)),
            25 => new IsExpr(ReadExpr(r), r.ReadBoolean(), ReadExpr(r)) { MatchPattern = ReadOptional(r, ReadPattern) },
            26 => new ReturnExpr(ReadOptional(r, ReadExpr)),
            27 => new AsExpr(ReadExpr(r), ReadTypeRef(r)),
            28 => new OrElseExpr(ReadExpr(r), ReadExpr(r)),
            29 => new BlockExpr(ReadList(r, ReadStmt) ?? [], ReadOptional(r, ReadExpr)),
            30 => new IfExpr(ReadExpr(r), ReadExpr(r), ReadExpr(r)),
            31 => new MatchExpr(
                ReadList(r, ReadExpr) ?? [],
                ReadList(r, br =>
                {
                    int al = br.ReadInt32();
                    return ApplyLine(new MatchArm(ReadPattern(br), ReadOptional(br, ReadExpr), ReadExpr(br)), al);
                }) ?? []),
            32 => new ContextualVariantExpr(r.ReadString(), ReadList(r, ReadExpr)),
            33 => new SelectExpr(ReadList(r, ReadSelectArm) ?? []),
            _ => throw new InvalidDataException($"Unknown Expr tag {tag} in .smeta.")
        };
        return ApplyLine(e, line);
    }

    private static void WriteSelectArm(BinaryWriter w, SelectArm arm)
    {
        WriteLine(w, arm);
        switch (arm)
        {
            case SelectRecvArm rv:
                w.Write((byte)1);
                WriteNullableString(w, rv.BindingName);
                w.Write(rv.IsMutable);
                WriteOptional(w, rv.ExplicitType, WriteTypeRef);
                WriteExpr(w, rv.ChannelExpr);
                break;
            case SelectSendArm sd:
                w.Write((byte)2);
                WriteExpr(w, sd.ChannelExpr);
                WriteExpr(w, sd.ValueExpr);
                break;
            case SelectAfterArm af:
                w.Write((byte)3);
                WriteExpr(w, af.DurationExpr);
                break;
            case SelectCancelledArm:
                w.Write((byte)4);
                break;
            case SelectElseArm:
                w.Write((byte)5);
                break;
            default:
                throw new InvalidOperationException($"Unsupported SelectArm: {arm.GetType().Name}");
        }
        WriteOptional(w, arm.BodyExpr, WriteExpr);
        WriteOptional(w, arm.BodyStmt, WriteStmt);
    }

    private static SelectArm ReadSelectArm(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        SelectArm arm = tag switch
        {
            1 => new SelectRecvArm(ReadNullableString(r), r.ReadBoolean(), ReadOptional(r, ReadTypeRef), ReadExpr(r), ReadOptional(r, ReadExpr), ReadOptional(r, ReadStmt)),
            2 => new SelectSendArm(ReadExpr(r), ReadExpr(r), ReadOptional(r, ReadExpr), ReadOptional(r, ReadStmt)),
            3 => new SelectAfterArm(ReadExpr(r), ReadOptional(r, ReadExpr), ReadOptional(r, ReadStmt)),
            4 => new SelectCancelledArm(ReadOptional(r, ReadExpr), ReadOptional(r, ReadStmt)),
            5 => new SelectElseArm(ReadOptional(r, ReadExpr), ReadOptional(r, ReadStmt)),
            _ => throw new InvalidDataException($"Unknown SelectArm tag {tag} in .smeta.")
        };
        return ApplyLine(arm, line);
    }

    private static void WritePattern(BinaryWriter w, Pattern p)
    {
        WriteLine(w, p);
        switch (p)
        {
            case WildcardPattern: w.Write((byte)1); break;
            case BindingPattern bp: w.Write((byte)2); w.Write(bp.Name); break;
            case LiteralPattern lp: w.Write((byte)3); WriteExpr(w, lp.Literal); break;
            case RangePattern rp: w.Write((byte)4); WriteExpr(w, rp.Start); WriteExpr(w, rp.End); break;
            case VariantPattern vp:
                w.Write((byte)5);
                WriteNullableString(w, vp.TypeName);
                WriteNullableString(w, vp.Namespace);
                w.Write(vp.VariantName);
                WriteList(w, vp.PositionalArgs, WritePattern);
                WriteNullableString(w, vp.Alias);
                break;
            case OrPattern op: w.Write((byte)6); WriteList(w, op.Alternatives, WritePattern); break;
            case TuplePattern tp: w.Write((byte)7); WriteList(w, tp.Elements, WritePattern); break;
            default:
                throw new InvalidOperationException($"Unsupported Pattern: {p.GetType().Name}");
        }
    }

    private static Pattern ReadPattern(BinaryReader r)
    {
        int line = r.ReadInt32();
        byte tag = r.ReadByte();
        Pattern p = tag switch
        {
            1 => new WildcardPattern(),
            2 => new BindingPattern(r.ReadString()),
            3 => new LiteralPattern(ReadExpr(r)),
            4 => new RangePattern(ReadExpr(r), ReadExpr(r)),
            5 => new VariantPattern(ReadNullableString(r), ReadNullableString(r), r.ReadString(), ReadList(r, ReadPattern), ReadNullableString(r)),
            6 => new OrPattern(ReadList(r, ReadPattern) ?? []),
            7 => new TuplePattern(ReadList(r, ReadPattern) ?? []),
            _ => throw new InvalidDataException($"Unknown Pattern tag {tag} in .smeta.")
        };
        return ApplyLine(p, line);
    }

    private static void WriteLine(BinaryWriter w, AstNode node) => w.Write(AstSourceMap.GetLine(node));

    private static T ApplyLine<T>(T node, int line) where T : AstNode
    {
        if (line > 0)
            node.WithLine(line);
        return node;
    }

    private static void WriteNullableString(BinaryWriter w, string? value)
    {
        w.Write(value is not null);
        if (value is not null)
            w.Write(value);
    }

    private static string? ReadNullableString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    private static void WriteOptional<T>(BinaryWriter w, T? value, Action<BinaryWriter, T> write) where T : class
    {
        w.Write(value is not null);
        if (value is not null)
            write(w, value);
    }

    private static T? ReadOptional<T>(BinaryReader r, Func<BinaryReader, T> read) where T : class =>
        r.ReadBoolean() ? read(r) : null;

    private static void WriteList<T>(BinaryWriter w, IReadOnlyList<T>? list, Action<BinaryWriter, T> write)
    {
        if (list is null)
        {
            w.Write(-1);
            return;
        }
        w.Write(list.Count);
        foreach (var item in list)
            write(w, item);
    }

    private static List<T>? ReadList<T>(BinaryReader r, Func<BinaryReader, T> read)
    {
        int count = r.ReadInt32();
        if (count < 0)
            return null;
        var list = new List<T>(count);
        for (int i = 0; i < count; i++)
            list.Add(read(r));
        return list;
    }
}
