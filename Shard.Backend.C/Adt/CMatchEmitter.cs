using System.Text;
using Shard.Backend.C.Ir;
using Shard.Compiler.Ast;
using Shard.Compiler.Semantics.Symbols;
using Shard.Compiler.Semantics.Types;

namespace Shard.Backend.C.Adt;

internal sealed class CMatchEmitter(
    CEmissionState state,
    CTypeEmitter types,
    CCallEmitter calls,
    CAdtEmitter adt)
{
    public CExpressionEmitter ExprEmitter { get; set; } = null!;

    private IrProgram Ir => state.Ir;
    private ISymbolTable Symbols => state.Symbols;

    public CExprResult EmitMatchExpr(
        MatchExpr matchExpr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent,
        IrType? expectedType)
    {
        var resultIr = expectedType is not null && expectedType is not IrVoidType
            ? expectedType
            : calls.ResolveIrType(Symbols.GetExprType(matchExpr), scope, defaultFunctionScoped: false);
        bool hasResult = resultIr is not IrVoidType;

        var scrutinees = new List<(string Expr, IrType Type, bool IsOwned)>(matchExpr.Scrutinees.Count);
        foreach (var scr in matchExpr.Scrutinees)
        {
            var sRes = ExprEmitter.EmitExpr(scr, preamble, scope, fnState, indent);
            string sTmp = types.HoistToTemp(preamble, fnState, sRes, indent);
            if (sRes.IsOwned && sRes.Type.ContainsRef)
                fnState.PushCleanup(sTmp, sRes.Type, isTemp: true);
            scrutinees.Add((sTmp, sRes.Type, sRes.IsOwned));
        }

        string outVar = hasResult ? fnState.NextTemp("mres") : "";
        if (hasResult)
            CEmissionState.AppendLine(preamble, indent, $"{types.CType(resultIr)} {outVar} = {types.ZeroExpr(resultIr)};");

        // Fast C switch path for simple single-scrutinee tag/enum/integer/char matches.
        if (scrutinees.Count == 1 && CanUseSwitch(matchExpr, scrutinees[0].Type))
        {
            EmitSwitchMatch(matchExpr, scrutinees[0].Expr, scrutinees[0].Type, outVar, hasResult, resultIr, preamble, scope, fnState, indent);
            return new CExprResult(hasResult ? outVar : "", resultIr, hasResult && resultIr.ContainsRef);
        }

        // Decision-tree if/else lowering (supports multi-match without tuples, guards, strings, ranges, nested/or patterns).
        EmitIfChainMatch(matchExpr, scrutinees, outVar, hasResult, resultIr, preamble, scope, fnState, indent);
        return new CExprResult(hasResult ? outVar : "", resultIr, hasResult && resultIr.ContainsRef);
    }

    public CExprResult EmitIsPatternExpr(
        IsExpr isExpr,
        StringBuilder preamble,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        var target = ExprEmitter.EmitExpr(isExpr.Target, preamble, scope, fnState, indent);
        string targetTmp = types.HoistToTemp(preamble, fnState, target, indent);
        if (target.IsOwned && target.Type.ContainsRef)
            fnState.PushCleanup(targetTmp, target.Type, isTemp: true);

        string okVar = fnState.NextTemp("isp");
        CEmissionState.AppendLine(preamble, indent, $"bool {okVar} = false;");
        var dummyBindings = new List<(string Name, string CExpr, IrType Type)>();
        string cond = BuildPatternCondition(isExpr.MatchPattern!, targetTmp, target.Type, dummyBindings, preamble, fnState, indent);
        CEmissionState.AppendLine(preamble, indent, $"{okVar} = {(isExpr.IsNegated ? $"!({cond})" : cond)};");
        return new CExprResult(okVar, IrType.Bool, false);
    }

    public void EmitIfPatternBindings(
        Expr condition,
        StringBuilder sb,
        CEmitterScope targetScope,
        CEmitterScope lookupScope,
        CFunctionState fnState,
        int indent)
    {
        // Re-extract pattern bindings directly from the scrutinee inside the true branch (zero overhead for non-matching paths).
        switch (condition)
        {
            case IsExpr { IsNegated: false, MatchPattern: not null } isExpr:
            {
                var bindings = Symbols.GetIsPatternBindings(isExpr);
                if (bindings.Count == 0)
                    return;

                var target = ExprEmitter.EmitExpr(isExpr.Target, sb, lookupScope, fnState, indent);
                string targetTmp = types.HoistToTemp(sb, fnState, target, indent);
                var extracted = new List<(string Name, string CExpr, IrType Type)>();
                BuildPatternCondition(isExpr.MatchPattern, targetTmp, target.Type, extracted, sb, fnState, indent);
                foreach (var (name, cExpr, irType) in extracted)
                {
                    string vName = fnState.NextTemp(IrMangler.EscapeIdentifier(name));
                    CEmissionState.AppendLine(sb, indent, $"{types.CType(irType)} {vName} = {cExpr};");
                    if (irType.ContainsRef)
                    {
                        types.EmitRetainStmt(sb, vName, irType, indent);
                        fnState.PushCleanup(vName, irType, isTemp: false);
                    }
                    targetScope.Locals[name] = new CLocalVar(name, vName, irType, false, false, false);
                }
                break;
            }
            case BinaryExpr { Operator: "&&" } andExpr:
                EmitIfPatternBindings(andExpr.Left, sb, targetScope, lookupScope, fnState, indent);
                EmitIfPatternBindings(andExpr.Right, sb, targetScope, lookupScope, fnState, indent);
                break;
        }
    }

    private bool CanUseSwitch(MatchExpr matchExpr, IrType scrType)
    {
        if (matchExpr.Arms.Any(a => a.Guard is not null))
            return false;

        bool isTagSwitch = scrType is IrEnumType or IrUnionType or IrErrorFamilyType;
        bool isScalarSwitch = scrType is IrPrimitiveType { Kind: not IrPrimitiveKind.Double and not IrPrimitiveKind.Void and not IrPrimitiveKind.Bool };
        if (!isTagSwitch && !isScalarSwitch)
            return false;

        if (scrType is IrEnumType en && en.IsStringEnum && matchExpr.Arms.Any(a => a.Pattern is not (WildcardPattern or BindingPattern or VariantPattern or OrPattern)))
            return false;

        foreach (var arm in matchExpr.Arms)
        {
            if (!IsSwitchArmPattern(arm.Pattern, isTagSwitch))
                return false;
        }
        return true;
    }

    private static bool IsSwitchArmPattern(Pattern pat, bool isTagSwitch) => pat switch
    {
        WildcardPattern => true,
        BindingPattern => !isTagSwitch,
        VariantPattern vp => isTagSwitch && IsSimpleVariantSwitch(vp),
        LiteralPattern { Literal: IntLiteralExpr or CharLiteralExpr or UnaryExpr { Operator: "-", Operand: IntLiteralExpr } } => !isTagSwitch,
        OrPattern op => op.Alternatives.All(a => IsSwitchArmPattern(a, isTagSwitch) && a is not VariantPattern { PositionalArgs.Count: > 0 } and not VariantPattern { FieldArgs.Count: > 0 }),
        _ => false
    };

    private static bool IsSimpleVariantSwitch(VariantPattern vp)
    {
        if (vp.PositionalArgs is { } pos)
            return pos.All(p => p is WildcardPattern or BindingPattern);
        if (vp.FieldArgs is { } fields)
            return fields.All(f => f.Value is WildcardPattern or BindingPattern);
        return true;
    }

    private void EmitSwitchMatch(
        MatchExpr matchExpr,
        string scrExpr,
        IrType scrType,
        string outVar,
        bool hasResult,
        IrType resultIr,
        StringBuilder sb,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string switchHead = scrType switch
        {
            IrUnionType { IsHeap: true } => $"{scrExpr}->tag",
            IrUnionType or IrErrorFamilyType => $"({scrExpr}).tag",
            _ => scrExpr
        };
        CEmissionState.AppendLine(sb, indent, $"switch ({switchHead}) {{");
        bool emittedDefault = false;
        foreach (var arm in matchExpr.Arms)
        {
            if (arm.Pattern is WildcardPattern or BindingPattern)
            {
                CEmissionState.AppendLine(sb, indent + 1, "default: {");
                emittedDefault = true;
            }
            else
            {
                var labels = CollectSwitchLabels(arm.Pattern, scrType);
                foreach (var lbl in labels)
                    CEmissionState.AppendLine(sb, indent + 1, $"case {lbl}:");
                CEmissionState.AppendLine(sb, indent + 1, "{");
            }

            var armScope = new CEmitterScope(scope, fnState.Cleanups.Count);
            if (arm.Pattern is BindingPattern bp)
                armScope.Locals[bp.Name] = new CLocalVar(bp.Name, scrExpr, scrType, false, false, false);
            else if (arm.Pattern is VariantPattern vp)
                EmitVariantBindingsIntoScope(vp, scrExpr, scrType, armScope, sb, fnState, indent + 2);

            EmitArmBody(arm.Body, outVar, hasResult, resultIr, sb, armScope, fnState, indent + 2);
            types.PopAndEmitCleanupReleases(sb, fnState, armScope.CleanupStartDepth, indent + 2);
            CEmissionState.AppendLine(sb, indent + 2, "break;");
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        if (!emittedDefault)
            CEmissionState.AppendLine(sb, indent + 1, "default: break;");
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private List<string> CollectSwitchLabels(Pattern pat, IrType scrType)
    {
        var labels = new List<string>();
        switch (pat)
        {
            case OrPattern op:
                foreach (var a in op.Alternatives)
                    labels.AddRange(CollectSwitchLabels(a, scrType));
                break;
            case VariantPattern vp:
                if (scrType is IrEnumType enIr && Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl)
                {
                    var v = enDecl.Variants.FirstOrDefault(x => x.Name == vp.VariantName);
                    labels.Add(!enDecl.EnumType.IsStringEnum && enDecl.ValueType is not null
                        ? adt.FormatEnumConst(enDecl, v.ValueExpr!)
                        : v.Ordinal.ToString());
                }
                else if (scrType is IrUnionType uIr && Ir.FindUnion(uIr.CanonicalKey) is { } uDecl)
                {
                    var v = uDecl.Variants.FirstOrDefault(x => x.Name == vp.VariantName);
                    if (v is not null) labels.Add(v.Tag.ToString());
                }
                else if (scrType is IrErrorFamilyType errIr && Ir.FindError(errIr.BaseCanonicalKey) is { } errDecl)
                {
                    var v = errDecl.Variants.FirstOrDefault(x => x.Name == vp.VariantName);
                    if (v is not null) labels.Add(v.Tag.ToString());
                }
                break;
            case LiteralPattern { Literal: CharLiteralExpr ch }:
                labels.Add(CEmissionState.FormatCharLiteral(ch.Value));
                break;
            case LiteralPattern { Literal: IntLiteralExpr il } when scrType is IrPrimitiveType pt:
                labels.Add(CNumericEmitter.FormatIntLiteral(il, pt));
                break;
            case LiteralPattern { Literal: UnaryExpr { Operator: "-", Operand: IntLiteralExpr nl } } when scrType is IrPrimitiveType npt:
                labels.Add(CNumericEmitter.FormatNegatedIntLiteral(nl, npt));
                break;
        }
        return labels;
    }

    private void EmitVariantBindingsIntoScope(
        VariantPattern vp,
        string scrExpr,
        IrType scrType,
        CEmitterScope armScope,
        StringBuilder sb,
        CFunctionState fnState,
        int indent)
    {
        if (scrType is IrUnionType uIr && Ir.FindUnion(uIr.CanonicalKey) is { } uDecl
            && uDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName) is { } uv)
        {
            string acc = uIr.IsHeap ? $"{scrExpr}->u.{uv.MangledName}" : $"({scrExpr}).u.{uv.MangledName}";
            BindVariantFields(vp, uv, acc, armScope, sb, fnState, indent);
        }
        else if (scrType is IrErrorFamilyType errIr && Ir.FindError(errIr.BaseCanonicalKey) is { } errDecl
            && errDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName) is { } ev)
        {
            string acc = $"({scrExpr}).u.{ev.MangledName}";
            BindVariantFields(vp, ev, acc, armScope, sb, fnState, indent);
        }
    }

    private void BindVariantFields(
        VariantPattern vp,
        IrErrorVariant variant,
        string acc,
        CEmitterScope armScope,
        StringBuilder sb,
        CFunctionState fnState,
        int indent)
    {
        if (vp.PositionalArgs is { } pos)
        {
            for (int i = 0; i < pos.Count && i < variant.Fields.Count; i++)
            {
                if (pos[i] is BindingPattern bp)
                    BindVariantField(armScope, bp.Name, variant.Fields[i], acc, sb, fnState, indent);
            }
        }
        else if (vp.FieldArgs is { } fields)
        {
            foreach (var fp in fields)
            {
                if (fp.Value is BindingPattern bp && variant.Fields.FirstOrDefault(f => f.Name == fp.Name) is { } f)
                    BindVariantField(armScope, bp.Name, f, acc, sb, fnState, indent);
            }
        }
    }

    private void BindVariantField(
        CEmitterScope armScope,
        string name,
        IrField f,
        string acc,
        StringBuilder sb,
        CFunctionState fnState,
        int indent)
    {
        string vName = fnState.NextTemp(IrMangler.EscapeIdentifier(name));
        CEmissionState.AppendLine(sb, indent, $"{types.CType(f.Type)} {vName} = {acc}.{f.MangledName};");
        armScope.Locals[name] = new CLocalVar(name, vName, f.Type, false, false, false);
    }

    private void EmitIfChainMatch(
        MatchExpr matchExpr,
        List<(string Expr, IrType Type, bool IsOwned)> scrutinees,
        string outVar,
        bool hasResult,
        IrType resultIr,
        StringBuilder sb,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string matchedFlag = fnState.NextTemp("mhit");
        CEmissionState.AppendLine(sb, indent, $"bool {matchedFlag} = false;");
        foreach (var arm in matchExpr.Arms)
        {
            CEmissionState.AppendLine(sb, indent, $"if (!{matchedFlag}) {{");
            var bindings = new List<(string Name, string CExpr, IrType Type)>();
            if (arm.Pattern is OrPattern topOr && HasAnyBinding(topOr))
            {
                EmitOrArmWithBindings(topOr, scrutinees, arm, matchedFlag, outVar, hasResult, resultIr, sb, scope, fnState, indent + 1);
                CEmissionState.AppendLine(sb, indent, "}");
                continue;
            }
            string cond = scrutinees.Count > 1
                ? BuildMultiPatternCondition(arm.Pattern, scrutinees, bindings, sb, fnState, indent + 1)
                : BuildPatternCondition(arm.Pattern, scrutinees[0].Expr, scrutinees[0].Type, bindings, sb, fnState, indent + 1);

            CEmissionState.AppendLine(sb, indent + 1, $"if ({cond}) {{");
            var armScope = new CEmitterScope(scope, fnState.Cleanups.Count);
            foreach (var (name, cExpr, irType) in bindings)
            {
                string vName = fnState.NextTemp(IrMangler.EscapeIdentifier(name));
                CEmissionState.AppendLine(sb, indent + 2, $"{types.CType(irType)} {vName} = {cExpr};");
                armScope.Locals[name] = new CLocalVar(name, vName, irType, false, false, false);
            }

            if (arm.Guard is not null)
            {
                var gRes = ExprEmitter.EmitExpr(arm.Guard, sb, armScope, fnState, indent + 2, IrType.Bool);
                CEmissionState.AppendLine(sb, indent + 2, $"if ({gRes.Code}) {{");
                CEmissionState.AppendLine(sb, indent + 3, $"{matchedFlag} = true;");
                EmitArmBody(arm.Body, outVar, hasResult, resultIr, sb, armScope, fnState, indent + 3);
                CEmissionState.AppendLine(sb, indent + 2, "}");
            }
            else
            {
                CEmissionState.AppendLine(sb, indent + 2, $"{matchedFlag} = true;");
                EmitArmBody(arm.Body, outVar, hasResult, resultIr, sb, armScope, fnState, indent + 2);
            }

            types.PopAndEmitCleanupReleases(sb, fnState, armScope.CleanupStartDepth, indent + 2);
            CEmissionState.AppendLine(sb, indent + 1, "}");
            CEmissionState.AppendLine(sb, indent, "}");
        }
    }

    private static bool HasAnyBinding(Pattern pat) => pat switch
    {
        BindingPattern => true,
        OrPattern op => op.Alternatives.Any(HasAnyBinding),
        TuplePattern tp => tp.Elements.Any(HasAnyBinding),
        VariantPattern vp => (vp.PositionalArgs?.Any(HasAnyBinding) ?? false) || (vp.FieldArgs?.Any(f => HasAnyBinding(f.Value)) ?? false),
        _ => false
    };

    private void EmitOrArmWithBindings(
        OrPattern orPat,
        List<(string Expr, IrType Type, bool IsOwned)> scrutinees,
        MatchArm arm,
        string matchedFlag,
        string outVar,
        bool hasResult,
        IrType resultIr,
        StringBuilder sb,
        CEmitterScope scope,
        CFunctionState fnState,
        int indent)
    {
        string altHit = fnState.NextTemp("ohit");
        CEmissionState.AppendLine(sb, indent, $"bool {altHit} = false;");
        // Pre-declare unified binding variables using the first alternative's types.
        var firstAltBindings = new List<(string Name, string CExpr, IrType Type)>();
        var probeSb = new StringBuilder();
        _ = scrutinees.Count > 1
            ? BuildMultiPatternCondition(orPat.Alternatives[0], scrutinees, firstAltBindings, probeSb, fnState, indent)
            : BuildPatternCondition(orPat.Alternatives[0], scrutinees[0].Expr, scrutinees[0].Type, firstAltBindings, probeSb, fnState, indent);
        var armScope = new CEmitterScope(scope, fnState.Cleanups.Count);
        var localVars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, _, irType) in firstAltBindings)
        {
            string vName = fnState.NextTemp(IrMangler.EscapeIdentifier(name));
            CEmissionState.AppendLine(sb, indent, $"{types.CType(irType)} {vName} = {types.ZeroExpr(irType)};");
            localVars[name] = vName;
            armScope.Locals[name] = new CLocalVar(name, vName, irType, false, false, false);
        }
        foreach (var alt in orPat.Alternatives)
        {
            var altBindings = new List<(string Name, string CExpr, IrType Type)>();
            string cond = scrutinees.Count > 1
                ? BuildMultiPatternCondition(alt, scrutinees, altBindings, sb, fnState, indent)
                : BuildPatternCondition(alt, scrutinees[0].Expr, scrutinees[0].Type, altBindings, sb, fnState, indent);
            CEmissionState.AppendLine(sb, indent, $"if (!{altHit} && ({cond})) {{");
            foreach (var (name, cExpr, _) in altBindings)
            {
                if (localVars.TryGetValue(name, out var vName))
                    CEmissionState.AppendLine(sb, indent + 1, $"{vName} = {cExpr};");
            }
            CEmissionState.AppendLine(sb, indent + 1, $"{altHit} = true;");
            CEmissionState.AppendLine(sb, indent, "}");
        }
        CEmissionState.AppendLine(sb, indent, $"if ({altHit}) {{");
        if (arm.Guard is not null)
        {
            var gRes = ExprEmitter.EmitExpr(arm.Guard, sb, armScope, fnState, indent + 1, IrType.Bool);
            CEmissionState.AppendLine(sb, indent + 1, $"if ({gRes.Code}) {{");
            CEmissionState.AppendLine(sb, indent + 2, $"{matchedFlag} = true;");
            EmitArmBody(arm.Body, outVar, hasResult, resultIr, sb, armScope, fnState, indent + 2);
            CEmissionState.AppendLine(sb, indent + 1, "}");
        }
        else
        {
            CEmissionState.AppendLine(sb, indent + 1, $"{matchedFlag} = true;");
            EmitArmBody(arm.Body, outVar, hasResult, resultIr, sb, armScope, fnState, indent + 1);
        }
        types.PopAndEmitCleanupReleases(sb, fnState, armScope.CleanupStartDepth, indent + 1);
        CEmissionState.AppendLine(sb, indent, "}");
    }

    private string BuildMultiPatternCondition(
        Pattern pat,
        List<(string Expr, IrType Type, bool IsOwned)> scrutinees,
        List<(string Name, string CExpr, IrType Type)> bindings,
        StringBuilder sb,
        CFunctionState fnState,
        int indent)
    {
        if (pat is WildcardPattern)
            return "true";
        if (pat is OrPattern orP)
            return BuildOrPatternCondition(orP.Alternatives, (alt, altB) => BuildMultiPatternCondition(alt, scrutinees, altB, sb, fnState, indent), bindings);
        if (pat is TuplePattern tp)
        {
            var parts = new List<string>();
            for (int i = 0; i < tp.Elements.Count && i < scrutinees.Count; i++)
                parts.Add($"({BuildPatternCondition(tp.Elements[i], scrutinees[i].Expr, scrutinees[i].Type, bindings, sb, fnState, indent)})");
            return parts.Count == 0 ? "true" : string.Join(" && ", parts);
        }
        return "false";
    }

    private string BuildPatternCondition(
        Pattern pat,
        string expr,
        IrType type,
        List<(string Name, string CExpr, IrType Type)> bindings,
        StringBuilder sb,
        CFunctionState fnState,
        int indent)
    {
        switch (pat)
        {
            case WildcardPattern:
                return "true";

            case BindingPattern bp:
                bindings.Add((bp.Name, expr, type));
                return "true";

            case LiteralPattern lp:
                return BuildLiteralCondition(lp.Literal, expr, type);

            case RangePattern rp:
            {
                if (type is IrOptionType optR)
                {
                    string check = types.IsNotNullExpr(expr, optR);
                    string unwrapped = types.FormatUnwrapOption(expr, optR);
                    string loOpt = FormatScalarPatternBound(rp.Start, optR.InnerType);
                    string hiOpt = FormatScalarPatternBound(rp.End, optR.InnerType);
                    return $"({check} && ({unwrapped}) >= ({loOpt}) && ({unwrapped}) <= ({hiOpt}))";
                }
                string lo = FormatScalarPatternBound(rp.Start, type);
                string hi = FormatScalarPatternBound(rp.End, type);
                return $"(({expr}) >= ({lo}) && ({expr}) <= ({hi}))";
            }

            case OrPattern orP:
                return BuildOrPatternCondition(orP.Alternatives, (alt, altB) => BuildPatternCondition(alt, expr, type, altB, sb, fnState, indent), bindings);

            case VariantPattern vp:
                return BuildVariantPatternCondition(vp, expr, type, bindings, sb, fnState, indent);

            default:
                return "false";
        }
    }

    private string BuildLiteralCondition(Expr lit, string expr, IrType type)
    {
        if (lit is NullLiteralExpr)
            return types.IsNullExpr(expr, type);
        if (type is IrOptionType opt)
            return $"({types.IsNotNullExpr(expr, opt)} && {BuildLiteralCondition(lit, types.FormatUnwrapOption(expr, opt), opt.InnerType)})";
        if (lit is BoolLiteralExpr b)
            return b.Value ? $"({expr})" : $"(!({expr}))";
        if (lit is CharLiteralExpr ch)
            return $"(({expr}) == {CEmissionState.FormatCharLiteral(ch.Value)})";
        if (lit is StringLiteralExpr s)
            return $"shard_str_eq({expr}, {state.InternString(s.Value)})";
        if (lit is DoubleLiteralExpr d)
            return $"(({expr}) == {CEmissionState.FormatDoubleLiteral(d.Value)})";
        if (lit is UnaryExpr { Operator: "-", Operand: DoubleLiteralExpr nd })
            return $"(({expr}) == -{CEmissionState.FormatDoubleLiteral(nd.Value)})";
        if (lit is IntLiteralExpr il && type is IrPrimitiveType pt)
            return $"(({expr}) == {CNumericEmitter.FormatIntLiteral(il, pt)})";
        if (lit is UnaryExpr { Operator: "-", Operand: IntLiteralExpr nl } && type is IrPrimitiveType npt)
            return $"(({expr}) == {CNumericEmitter.FormatNegatedIntLiteral(nl, npt)})";
        return "false";
    }

    private static string BuildOrPatternCondition(
        IReadOnlyList<Pattern> alternatives,
        Func<Pattern, List<(string Name, string CExpr, IrType Type)>, string> buildAlt,
        List<(string Name, string CExpr, IrType Type)> bindings)
    {
        var parts = new List<string>(alternatives.Count);
        for (int i = 0; i < alternatives.Count; i++)
        {
            var altBindings = i == 0 ? bindings : new List<(string, string, IrType)>();
            parts.Add($"({buildAlt(alternatives[i], altBindings)})");
        }
        return $"({string.Join(" || ", parts)})";
    }

    private static string FormatScalarPatternBound(Expr bound, IrType type) =>
        CAdtEmitter.FormatScalarConst(bound, type);

    private string BuildVariantPatternCondition(
        VariantPattern vp,
        string expr,
        IrType type,
        List<(string Name, string CExpr, IrType Type)> bindings,
        StringBuilder sb,
        CFunctionState fnState,
        int indent)
    {
        if (type is IrEnumType enIr && Ir.FindEnum(enIr.BaseCanonicalKey) is { } enDecl)
        {
            var v = enDecl.Variants.FirstOrDefault(x => x.Name == vp.VariantName);
            string lit = !enDecl.EnumType.IsStringEnum && enDecl.ValueType is not null
                ? adt.FormatEnumConst(enDecl, v.ValueExpr!)
                : v.Ordinal.ToString();
            return $"(({expr}) == {lit})";
        }

        IrErrorVariant? variant = null;
        string tagCheck = "false";
        string acc = "";
        if (type is IrUnionType uIr && Ir.FindUnion(uIr.CanonicalKey) is { } uDecl)
        {
            variant = uDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName);
            if (variant is null) return "false";
            tagCheck = uIr.IsHeap ? $"(({expr}) != NULL && ({expr})->tag == {variant.Tag})" : $"(({expr}).tag == {variant.Tag})";
            acc = uIr.IsHeap ? $"({expr})->u.{variant.MangledName}" : $"({expr}).u.{variant.MangledName}";
        }
        else if (type is IrErrorFamilyType errIr && Ir.FindError(errIr.BaseCanonicalKey) is { } errDecl)
        {
            variant = errDecl.Variants.FirstOrDefault(v => v.Name == vp.VariantName);
            if (variant is null) return "false";
            tagCheck = $"(({expr}).tag == {variant.Tag})";
            acc = $"({expr}).u.{variant.MangledName}";
        }
        else
        {
            return "false";
        }

        var checks = new List<string> { tagCheck };
        if (vp.PositionalArgs is { } pos)
        {
            for (int i = 0; i < pos.Count && i < variant.Fields.Count; i++)
            {
                var f = variant.Fields[i];
                string fExpr = $"{acc}.{f.MangledName}";
                if (pos[i] is BindingPattern bp)
                    bindings.Add((bp.Name, fExpr, f.Type));
                else if (pos[i] is not WildcardPattern)
                    checks.Add($"({BuildPatternCondition(pos[i], fExpr, f.Type, bindings, sb, fnState, indent)})");
            }
        }
        else if (vp.FieldArgs is { } fields)
        {
            foreach (var fp in fields)
            {
                var f = variant.Fields.FirstOrDefault(x => x.Name == fp.Name);
                if (f is null) continue;
                string fExpr = $"{acc}.{f.MangledName}";
                if (fp.Value is BindingPattern bp)
                    bindings.Add((bp.Name, fExpr, f.Type));
                else if (fp.Value is not WildcardPattern)
                    checks.Add($"({BuildPatternCondition(fp.Value, fExpr, f.Type, bindings, sb, fnState, indent)})");
            }
        }
        return string.Join(" && ", checks);
    }

    private void EmitArmBody(
        Expr body,
        string outVar,
        bool hasResult,
        IrType resultIr,
        StringBuilder sb,
        CEmitterScope armScope,
        CFunctionState fnState,
        int indent)
    {
        var val = ExprEmitter.EmitExpr(body, sb, armScope, fnState, indent, hasResult ? resultIr : null);
        if (hasResult && Symbols.GetExprType(body) is not ShardType.NeverType && !string.IsNullOrEmpty(val.Code))
        {
            val = types.EmitConvert(sb, fnState, val, resultIr, indent);
            val = types.EnsureOwned(sb, fnState, val, indent);
            fnState.MarkCleanupMoved(val.Code);
            CEmissionState.AppendLine(sb, indent, $"{outVar} = {val.Code};");
        }
    }
}
