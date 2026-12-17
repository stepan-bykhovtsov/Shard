package dev.shard.intellij.highlight

import com.intellij.openapi.editor.colors.TextAttributesKey
import com.intellij.openapi.fileTypes.SyntaxHighlighter
import com.intellij.openapi.options.colors.AttributesDescriptor
import com.intellij.openapi.options.colors.ColorDescriptor
import com.intellij.openapi.options.colors.ColorSettingsPage
import dev.shard.intellij.ShardIcons
import javax.swing.Icon

class ShardColorSettingsPage : ColorSettingsPage {

    override fun getIcon(): Icon = ShardIcons.FILE

    override fun getHighlighter(): SyntaxHighlighter = ShardSyntaxHighlighter()

    override fun getDemoText(): String = DEMO_TEXT

    override fun getAdditionalHighlightingTagToDescriptorMap(): Map<String, TextAttributesKey>? = null

    override fun getAttributeDescriptors(): Array<AttributesDescriptor> = DESCRIPTORS

    override fun getColorDescriptors(): Array<ColorDescriptor> = ColorDescriptor.EMPTY_ARRAY

    override fun getDisplayName(): String = "Shard"

    companion object {
        private val DESCRIPTORS = arrayOf(
            AttributesDescriptor("Keyword", ShardTextAttributes.KEYWORD),
            AttributesDescriptor("Primitive type", ShardTextAttributes.PRIMITIVE_TYPE),
            AttributesDescriptor("Identifier", ShardTextAttributes.IDENTIFIER),
            AttributesDescriptor("Function declaration", ShardTextAttributes.FUNCTION_DECLARATION),
            AttributesDescriptor("Function call", ShardTextAttributes.FUNCTION_CALL),
            AttributesDescriptor("Local variable", ShardTextAttributes.LOCAL_VARIABLE),
            AttributesDescriptor("Mutable variable", ShardTextAttributes.MUTABLE_VARIABLE),
            AttributesDescriptor("Parameter", ShardTextAttributes.PARAMETER),
            AttributesDescriptor("Field", ShardTextAttributes.FIELD),
            AttributesDescriptor("Number", ShardTextAttributes.NUMBER),
            AttributesDescriptor("String", ShardTextAttributes.STRING),
            AttributesDescriptor("String//Escape sequence", ShardTextAttributes.VALID_STRING_ESCAPE),
            AttributesDescriptor("String//Interpolation braces", ShardTextAttributes.INTERPOLATION_BRACES),
            AttributesDescriptor("Line comment", ShardTextAttributes.LINE_COMMENT),
            AttributesDescriptor("Block comment", ShardTextAttributes.BLOCK_COMMENT),
            AttributesDescriptor("Operator", ShardTextAttributes.OPERATOR),
            AttributesDescriptor("Braces", ShardTextAttributes.BRACES),
            AttributesDescriptor("Parentheses", ShardTextAttributes.PARENTHESES),
            AttributesDescriptor("Brackets", ShardTextAttributes.BRACKETS),
            AttributesDescriptor("Dot", ShardTextAttributes.DOT),
            AttributesDescriptor("Comma", ShardTextAttributes.COMMA),
            AttributesDescriptor("Semicolon", ShardTextAttributes.SEMICOLON),
            AttributesDescriptor("Bad character", ShardTextAttributes.BAD_CHARACTER),
        )

        private val DEMO_TEXT = """
            /*
             * Shard capability-oriented and error-handling demo.
             * Block comments are non-nested /* like C# and Java */.
             */
            // Single-line comment
            error NotFound

            error IoError {
                NotFound(string path)
                AccessDenied(string path)
                UnexpectedEnd
            }

            error ReadPortError {
                IoError(IoError inner)
                ParseError(string raw)
            }

            interface Greeter {
                fun greet(string name) -> string
            }

            data GreetingConfig {
                string prefix = "Hello"
                mut int count = 0
            }

            Formal:Greeter(string prefix) {
                fun greet(string name) -> string = "{prefix}, {name}!\n"
            }

            library interface Math {
                fun clamp(int value, int min, int max) -> int
            }

            fun readPort(string path, string? fallbackLabel) with ConsoleOutput out -> int or ReadPortError {
                val title = fallbackLabel ?: "Shard"
                val text = readFile(path) or IoError(error)
                val maybePort = parsePort(text) or null
                val port = maybePort ?: 8080
                if (title is not null && port > 0) {
                    out.writeLine("{title}: {port}")
                }
                return port
            }

            fun main(System sys) -> void {
                use sys.console
                use Formal:Greeter("Welcome")
                val char ch = 'S'
                val items = [1, 2, 3]
                val port = readPort("port.txt", null) or {
                    sys.console.writeLine("Fallback port")
                    8080
                }
                val direct = readFile("cfg.txt") or error
                val strict = readFile("must.txt") or panic(error)
                if (port == 0) {
                    revoke Console
                }
                val g = Formal:Greeter("Hi")
                val result = g.greet("World")
                val done = true || false
            }
        """.trimIndent()
    }
}
