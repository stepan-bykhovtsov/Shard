package dev.shard.intellij.psi

import com.intellij.codeInsight.daemon.impl.HighlightInfo
import com.intellij.lang.annotation.HighlightSeverity
import com.intellij.openapi.editor.colors.TextAttributesKey
import com.intellij.psi.PsiErrorElement
import com.intellij.psi.util.PsiTreeUtil
import com.intellij.testFramework.fixtures.BasePlatformTestCase
import dev.shard.intellij.ShardFileType
import dev.shard.intellij.highlight.ShardTextAttributes

class ShardParserAndAnnotatorTest : BasePlatformTestCase() {

    private fun parseShard(code: String): ShardFile {
        val file = myFixture.configureByText(ShardFileType, code)
        assertTrue("Expected ShardFile", file is ShardFile)
        return file as ShardFile
    }

    private fun assertNoPsiErrors(file: ShardFile) {
        val errors = PsiTreeUtil.findChildrenOfType(file, PsiErrorElement::class.java)
        val text = file.text
        assertTrue(
            "Expected no PsiErrorElements, found: ${errors.map { e ->
                val off = e.textRange.startOffset
                val ctx = text.substring(maxOf(0, off - 12), minOf(text.length, off + 16)).replace("\n", "\\n")
                "${e.errorDescription} at $off ('$ctx')"
            }}",
            errors.isEmpty(),
        )
    }

    fun testParsesTopLevelDeclarationsWithoutErrors() {
        val code = """
            error NotFound

            error IoError {
                NotFound(string path)
                IoError(IoError inner)
                UnexpectedEnd
            }

            interface Marker

            library interface Math : BaseMath, Numeric {
                fun clamp(int value, int min, int max) -> int
            }

            library StdMath : Math {
                by coreMath
                val int version = 1
                fun clamp(int value, int min, int max) -> int = value
            }

            data Pair<A : Comparable, B> {
                mut val A first,
                B second = defaultB
            }

            BoxImpl<T : Any>:Box<T>(int seed) inner uses mut Console out, Logger {
                by innerBox
                Box by delegateBox
                inner mut int count = seed
                label = "box"

                mut fun inc(int step) with Metrics m -> int or IoError {
                    count += step
                    return count
                }
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)

        val errors = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardErrorDecl::class.java)
        assertEquals(2, errors.size)
        assertEquals("NotFound", errors[0].nameIdentifier?.text)
        assertEquals(0, errors[0].variants.size)
        assertEquals("IoError", errors[1].nameIdentifier?.text)
        assertEquals(listOf("NotFound", "IoError", "UnexpectedEnd"), errors[1].variants.map { it.nameIdentifier?.text })
        assertEquals("inner", errors[1].variants[1].paramList?.params?.single()?.nameIdentifier?.text)

        val interfaces = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardInterfaceDecl::class.java)
        assertEquals(2, interfaces.size)
        assertFalse(interfaces[0].isLibrary)
        assertEquals("Marker", interfaces[0].nameIdentifier?.text)
        assertTrue(interfaces[1].isLibrary)
        assertEquals("Math", interfaces[1].nameIdentifier?.text)
        assertEquals(1, interfaces[1].functions.size)

        val libs = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardLibraryDecl::class.java)
        assertEquals(1, libs.size)
        assertEquals("StdMath", libs[0].nameIdentifier?.text)
        assertEquals(1, libs[0].byClauses.size)
        assertEquals(1, libs[0].fields.size)
        assertEquals(1, libs[0].functions.size)

        val dataDecls = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardDataDecl::class.java)
        assertEquals(1, dataDecls.size)
        assertEquals("Pair", dataDecls[0].nameIdentifier?.text)
        assertEquals(listOf("first", "second"), dataDecls[0].fields.map { it.nameIdentifier?.text })
        assertTrue(dataDecls[0].fields[0].isMutable)
        assertFalse(dataDecls[0].fields[1].isMutable)

        val impls = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardImplDecl::class.java)
        assertEquals(1, impls.size)
        val impl = impls[0]
        assertEquals("BoxImpl", impl.implNameIdentifier?.text)
        assertEquals("Box", impl.interfaceNameIdentifier?.text)
        assertEquals("seed", impl.paramList?.params?.single()?.nameIdentifier?.text)
        assertEquals(1, impl.usesClauses.size)
        assertNotNull(impl.usesClauses[0].innerKeyword)
        assertEquals(2, impl.byClauses.size)
        assertEquals(1, impl.fields.size)
        assertNotNull(impl.fields[0].innerKeyword)
        assertEquals("count", impl.fields[0].nameIdentifier?.text)
        assertEquals(1, impl.assignFields.size)
        assertEquals("label", impl.assignFields[0].nameIdentifier?.text)
        assertEquals(1, impl.functions.size)
        assertTrue(impl.functions[0].isMutable)
        assertEquals("inc", impl.functions[0].nameIdentifier?.text)
    }

    fun testParsesFunctionTypesStatementsCallsLambdasAndExpressions() {
        val code = """
            fun higher((int, string) -> bool pred, () -> void hook) -> ((int) -> int)? {
                val int fn = 0
                return null
            }

            fun demo(System sys, List<int> items) with ConsoleOutput out -> int or IoError {
                use sys.console
                use Greeter {
                    fun greet(string name) -> string = "hi {name}"
                }
                val char ch = 'S'
                mut var total = 0
                int direct = 10

                for (i = 0..10) {
                    total += i
                }
                for (item in items) {
                    if (item is not null && item > 0) {
                        total += item
                    } else {
                        continue
                    }
                }
                for (mut int j = 0; j < 3; j++) {
                    while (false) {
                        break
                    }
                }

                val mapped = items.map { x -> x * 2 }
                val built = Config::{ host = "localhost", port = 8080 }
                val g = Formal:Greeter("Welcome")
                val msg = g.greet("Shard")
                val parsed = Math::clamp<int>(total, 0, 100) or {
                    out.writeLine("fallback: {ch} {direct}")
                    0
                }
                val cast = parsed as int
                val handled = readFile("a.txt") or error
                revoke Console
                ...
                return (cast + mapped[0])
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)

        val funs = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardFunDecl::class.java)
        assertEquals(2, funs.size)

        val higher = funs[0]
        assertEquals("higher", higher.nameIdentifier?.text)
        assertEquals(2, higher.paramList?.params?.size)
        assertNotNull(higher.paramList?.params?.get(0)?.typeRef?.functionType)
        assertNotNull(higher.paramList?.params?.get(1)?.typeRef?.functionType)
        assertNotNull(higher.returnType)

        val demo = funs[1]
        assertEquals(1, demo.withClauses.size)
        assertEquals("out", demo.withClauses[0].capabilities.single().aliasIdentifier?.text)

        val forStmts = PsiTreeUtil.findChildrenOfType(demo, ShardForStmt::class.java).toList()
        assertEquals(3, forStmts.size)
        assertEquals("i", forStmts[0].loopVariable?.text)
        assertEquals("item", forStmts[1].loopVariable?.text)
        assertEquals("j", forStmts[2].initVarDecl?.nameIdentifier?.text)

        val lambdas = PsiTreeUtil.findChildrenOfType(demo, ShardLambdaExpr::class.java)
        assertEquals(2, lambdas.size)
        assertEquals("x", lambdas.first().params.single().nameIdentifier?.text)

        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardStructInitExpr::class.java).isNotEmpty())
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardImplExpr::class.java).isNotEmpty())
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardOrExpr::class.java).size >= 2)
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardIsExpr::class.java).isNotEmpty())
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardAsExpr::class.java).isNotEmpty())
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardIndexExpr::class.java).isNotEmpty())
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardPostfixExpr::class.java).isNotEmpty())
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardUseStmt::class.java).size == 2)
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardRevokeStmt::class.java).size == 1)
        assertTrue(PsiTreeUtil.findChildrenOfType(demo, ShardEllipsisStmt::class.java).size == 1)
    }

    fun testRecoversCleanlyOnIncompleteAndMalformedCode() {
        val incomplete = """
            fun broken(int a,
            data BrokenData {
                string name =
            }
            fun validAfter() -> int {
                if (a > 0
                val unclosed = "hello {x
                return 42
            }
        """.trimIndent()

        val file = parseShard(incomplete)
        val funs = PsiTreeUtil.findChildrenOfType(file, ShardFunDecl::class.java).toList()
        assertTrue("Should still parse partial and subsequent functions", funs.any { it.nameIdentifier?.text == "broken" })
        assertTrue("Should recover and parse subsequent validAfter function", funs.any { it.nameIdentifier?.text == "validAfter" })
        assertTrue("Expected error elements for incomplete syntax", PsiTreeUtil.findChildrenOfType(file, PsiErrorElement::class.java).isNotEmpty())
    }

    fun testAnnotatorHighlightsDeclarationsCallsVariablesParametersFieldsAndContextualInner() {
        val code = """
            error ReadError {
                IoError(IoError inner)
            }

            data Config {
                string host = "localhost"
            }

            GreeterImpl:Greeter(string prefix) inner uses mut Logger log {
                inner mut int counter = 0

                fun greet(string name) with Console out -> string {
                    val greeting = "{prefix}, {name}"
                    mut var step = 1
                    step += 1
                    counter += step
                    out.writeLine(greeting)
                    log.info(helper(step))
                    for (idx = 0..3) {
                        val doubled = items.map { item -> item + idx }
                    }
                    return greeting
                }
            }

            fun helper(int v) -> int = v + 1
        """.trimIndent()

        myFixture.configureByText(ShardFileType, code)
        val infos = myFixture.doHighlighting()
            .filter { it.severity == HighlightSeverity.INFORMATION && it.forcedTextAttributesKey != null }

        fun keysFor(text: String): List<TextAttributesKey> =
            infos.filter { it.text == text }.mapNotNull { it.forcedTextAttributesKey }

        // Function declarations
        assertTrue(ShardTextAttributes.FUNCTION_DECLARATION in keysFor("greet"))
        assertTrue(ShardTextAttributes.FUNCTION_DECLARATION in keysFor("helper"))

        // Function & member calls
        assertTrue(ShardTextAttributes.FUNCTION_CALL in keysFor("writeLine"))
        assertTrue(ShardTextAttributes.FUNCTION_CALL in keysFor("info"))
        assertTrue(ShardTextAttributes.FUNCTION_CALL in keysFor("helper"))
        assertTrue(ShardTextAttributes.FUNCTION_CALL in keysFor("map"))

        // Parameters & usages (ctor param `prefix`, fun param `name`, `v`, `with` alias `out`, lambda param `item`)
        assertEquals(
            listOf(ShardTextAttributes.PARAMETER, ShardTextAttributes.PARAMETER),
            keysFor("prefix"),
        )
        assertEquals(
            listOf(ShardTextAttributes.PARAMETER, ShardTextAttributes.PARAMETER),
            keysFor("name"),
        )
        assertEquals(
            listOf(ShardTextAttributes.PARAMETER, ShardTextAttributes.PARAMETER),
            keysFor("out"),
        )
        assertEquals(
            listOf(ShardTextAttributes.PARAMETER, ShardTextAttributes.PARAMETER),
            keysFor("item"),
        )
        assertEquals(
            listOf(ShardTextAttributes.PARAMETER, ShardTextAttributes.PARAMETER),
            keysFor("v"),
        )

        // Fields & usages (`host`, `log`, `counter`)
        assertTrue(ShardTextAttributes.FIELD in keysFor("host"))
        assertEquals(
            listOf(ShardTextAttributes.FIELD, ShardTextAttributes.FIELD),
            keysFor("log"),
        )
        assertEquals(
            listOf(ShardTextAttributes.FIELD, ShardTextAttributes.FIELD),
            keysFor("counter"),
        )

        // Immutable local variables (`greeting`, `idx`, `doubled`)
        assertEquals(
            listOf(
                ShardTextAttributes.LOCAL_VARIABLE,
                ShardTextAttributes.LOCAL_VARIABLE,
                ShardTextAttributes.LOCAL_VARIABLE,
            ),
            keysFor("greeting"),
        )
        assertEquals(
            listOf(ShardTextAttributes.LOCAL_VARIABLE, ShardTextAttributes.LOCAL_VARIABLE),
            keysFor("idx"),
        )
        assertEquals(listOf(ShardTextAttributes.LOCAL_VARIABLE), keysFor("doubled"))

        // Mutable local variables (`step`)
        assertEquals(
            listOf(
                ShardTextAttributes.MUTABLE_VARIABLE,
                ShardTextAttributes.MUTABLE_VARIABLE,
                ShardTextAttributes.MUTABLE_VARIABLE,
                ShardTextAttributes.MUTABLE_VARIABLE,
            ),
            keysFor("step"),
        )

        // Contextual `inner`: 2 modifier keywords (`inner uses`, `inner mut int`) + 1 parameter name (`IoError inner`)
        val innerKeys = keysFor("inner")
        assertEquals(
            listOf(
                ShardTextAttributes.PARAMETER,
                ShardTextAttributes.KEYWORD,
                ShardTextAttributes.KEYWORD,
            ),
            innerKeys,
        )
    }

    fun testAnnotatorRespectsDeclarationOrderInBlockScope() {
        val code = """
            fun scopeTest() -> int {
                val before = x
                val x = 10
                return x
            }
        """.trimIndent()

        myFixture.configureByText(ShardFileType, code)
        val infos: List<HighlightInfo> = myFixture.doHighlighting()
            .filter { it.severity == HighlightSeverity.INFORMATION && it.forcedTextAttributesKey != null }

        // Only `val x = 10` (decl) and `return x` (usage after decl) should be LOCAL_VARIABLE;
        // `val before = x` is before `val x = 10` so `x` there must NOT resolve to `LOCAL_VARIABLE`.
        val xHighlights = infos.filter { it.text == "x" }
        assertEquals(2, xHighlights.size)
        assertTrue(xHighlights.all { it.forcedTextAttributesKey == ShardTextAttributes.LOCAL_VARIABLE })
    }

    fun testParsesGenericRevokeGenericUseDotAccessAndIdentityEquality() {
        val code = """
            interface Eq<T> {
                fun eq(T a, T b) -> bool
            }

            fun check(Console a, Console b) -> bool {
                use Eq<string> {
                    fun eq(string x, string y) -> bool = x == y
                }
                revoke Eq<int>
                val direct = Eq<string>.eq("hi", "hi")
                return a === b && !(a !== b) && direct
            }

            fun makeIterator<T>() -> mut Iterator<T> = Iterator<T> {
                var int index = 0
                fun hasNext() -> bool = index < 1
                mut fun next() -> T = item
            }

            fun unwrapAndIndex(mut List<int> list) -> int {
                list[0] += 5
                list[0]++
                val v = list[0]!
                val res = readSomething() or panic("boom")
                val picked = if (v > 0) {
                    val shifted = v + 1
                    shifted
                } else if (res == 0) {
                    10
                } else 20
                return picked
            }

            fun uselibAndStaticAccess() -> int {
                uselib Fast:MathOps
                val a = Fast:MathOps::mul(2, 3)
                return MathOps::mul(4, 5) + a
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)
    }

    fun testParsesAllImportFormsAndHashQualifiedReferencesWithoutErrors() {
        val code = """
            import std
            import std/*
            import std/collections
            import std/collections/*
            import std/collections {list, set}
            import std/collections/list
            import std/collections/list as stdlist

            LocalBoxImpl:models/box#Box<int>(models/user#User owner) {
                models/audit#Audit by owner.audit
            }

            fun run(models/user#User user) -> void {
                val x = 1
                val fromOther = other#x
                val list = std/collections/list#Lists::empty<int>()
                val list2 = stdlist#Lists::empty<int>()
                val boxed = models/box#BoxImpl:models/box#Box(user)
                val obj = models/user#User::{ name = "Alice" }
                val ok = obj is models/user#User
                val cast = obj as models/user#User
                use std/system#Console {
                    fun writeLine(string text) -> void {}
                }
                uselib alpha/ops#Impl:Calc
                revoke std/system#Console
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)

        val imports = PsiTreeUtil.getChildrenOfTypeAsList(file, ShardImportDecl::class.java)
        assertEquals(7, imports.size)

        val infos: List<HighlightInfo> = myFixture.doHighlighting()
            .filter { it.severity == HighlightSeverity.INFORMATION && it.forcedTextAttributesKey != null }
        val xLocalHighlights = infos.filter { it.text == "x" && it.forcedTextAttributesKey == ShardTextAttributes.LOCAL_VARIABLE }
        // Only `val x = 1` should be highlighted as LOCAL_VARIABLE, NOT `other#x`.
        assertEquals(1, xLocalHighlights.size)
    }

    fun testParsesLocalFunctionsAndTestNodes() {
        val code = """
            import std/testing/expectations

            use Expect
            use Fast:MathOps

            test "List::add" {
                test "add increases size" {
                    fun on(mut List<int> list) {
                        val oldSize = list.size()
                        list.add(0)
                    }
                    fun sq(int x) -> int = x * x

                    test on([])
                    test val y = 1
                    test "a" + "b"
                }
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)

        val testNodes = PsiTreeUtil.findChildrenOfType(file, ShardTestStmt::class.java)
        assertEquals(5, testNodes.size)

        val localFuns = PsiTreeUtil.findChildrenOfType(file, ShardFunDecl::class.java)
        assertEquals(listOf("on", "sq"), localFuns.map { it.nameIdentifier?.text })
    }

    fun testReportsErrorForBlockTestWithoutName() {
        val file = parseShard("test { val x = 1 }")
        val errors = PsiTreeUtil.findChildrenOfType(file, PsiErrorElement::class.java)
        assertTrue(errors.any { it.errorDescription.contains("Block test requires a name") })
    }

    fun testParsesFunctionTypesInsideGenericArgsWithoutErrors() {
        val code = """
            data TransitionContext { string actor }

            Map:GuardRegistry {
                mut val Map<string, (TransitionContext) -> bool> _guards = Map::empty<string, (TransitionContext) -> bool>()
                mut val List<((int) -> bool)?> _checks = List::empty<((int) -> bool)?>()
            }

            fun demo(int a, int b, int c, int d) -> bool {
                use Box<(int) -> bool> {
                    fun check((int) -> bool fn) -> bool = fn(1)
                }
                return a < (b - c) && (b - c) > d
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)
    }

    fun testParsesEnumUnionTypealiasMatchAndExtendedIsPatternsWithoutErrors() {
        val code = """
            typealias StringMap<V> = Map<string, V>

            enum HttpCode(int) {
                Ok = 200
                NotFound = 404
            }

            union JsonValue {
                Null
                Bool(bool)
                Object(StringMap<JsonValue>)
            }

            error TransitionError {
                Invalid(HttpCode code, string reason)
            }

            fun classify(JsonValue v, HttpCode c, char ch) -> string {
                val ok = c is .Ok | .NotFound
                val isObj = v is .Object(entries)
                val kind = match (ch) {
                    'a'..'z' | 'A'..'Z' -> "alpha"
                    '0'..'9' -> "digit"
                    else -> "other"
                }
                val txt = match (v) {
                    .Null -> "null"
                    .Bool(b) if b -> "true"
                    .Bool(_) -> "false"
                    .Object as o -> r"${'$'}{ok}:{isObj}:{kind}"
                }
                return txt
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)
    }

    fun testParsesSelectStatementAndExpressionWithoutErrors() {
        val code = """
            fun worker(Channel<int> inbox, Channel<int> outbox) with Cancellation {
                while (true) {
                    select {
                        val msg = inbox.recv() -> outbox.send(msg)
                        outbox.send(42) -> 0
                        after(Duration::seconds(5)) -> 1
                        cancelled -> break
                        else -> continue
                    }
                }
            }
        """.trimIndent()

        val file = parseShard(code)
        assertNoPsiErrors(file)
    }
}
