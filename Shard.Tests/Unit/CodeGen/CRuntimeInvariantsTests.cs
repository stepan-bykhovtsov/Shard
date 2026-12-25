using Shard.Backend.C.Runtime;
using Shard.Tests.Integration;

namespace Shard.Tests.Unit.CodeGen;

public sealed class CRuntimeInvariantsTests
{
    private static string RunRuntimeC(string testBodyC, bool useThreads = false)
    {
        string threadInclude = useThreads
            ? """
              #ifdef _WIN32
              #ifndef WIN32_LEAN_AND_MEAN
              #define WIN32_LEAN_AND_MEAN
              #endif
              #include <winsock2.h>
              #include <windows.h>
              #else
              #include <pthread.h>
              #endif
              """
            : "";

        string cSource = $$"""
            {{threadInclude}}
            {{ShardCRuntimeResources.GetBundledSource()}}

            static void assert_true(bool cond, const char* msg) {
                if (!cond) {
                    fprintf(stderr, "ASSERT FAILED: %s\n", msg);
                    exit(1);
                }
            }

            {{testBodyC}}
            """;

        string tempDir = Path.Combine(Path.GetTempPath(), "shard-rt-test", Guid.NewGuid().ToString("N"));
        try
        {
            IReadOnlyList<string>? extraArgs = useThreads && !OperatingSystem.IsWindows() ? ["-pthread"] : null;
            string exePath = ShardTestHarness.CompileC11ToExecutable(cSource, tempDir, extraArgs);
            var (exitCode, stdout, stderr) = ShardTestHarness.ExecuteExecutableWithExitCode(exePath);
            Assert.True(exitCode == 0, $"Runtime C test failed (exit {exitCode}).\nStderr:\n{stderr}\nStdout:\n{stdout}");
            return stdout;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void AtomicRc_UnifiesShardString_AndProtectsMultithreadedAccess()
    {
        const string body = """
            typedef struct AtomicBox {
                ShardRcHeader header;
                struct AtomicBox* child;
                ShardString* text;
            } AtomicBox;

            static _Atomic int64_t g_box_drops = 0;

            static void box_drop(ShardRcHeader* obj, bool release_children) {
                AtomicBox* self = (AtomicBox*)obj;
                atomic_fetch_add_explicit(&g_box_drops, INT64_C(1), memory_order_relaxed);
                if (release_children) {
                    SHARD_RELEASE(self->child);
                }
                self->child = NULL;
                shard_str_release(self->text);
                self->text = NULL;
            }

            static const ShardTypeInfo g_box_ti = { "AtomicBox", 0u, NULL, box_drop };

            typedef struct ThreadCtx {
                AtomicBox* box;
                ShardString* str;
                int iterations;
                _Atomic int64_t upgrades;
            } ThreadCtx;

            static void run_worker(ThreadCtx* ctx) {
                int64_t ok_upgrades = 0;
                for (int i = 0; i < ctx->iterations; i++) {
                    shard_retain((ShardRcHeader*)ctx->box);
                    shard_str_retain(ctx->str);
                    shard_weak_retain((ShardRcHeader*)ctx->box);
                    ShardRcHeader* up = shard_weak_upgrade((ShardRcHeader*)ctx->box);
                    if (up != NULL) {
                        ok_upgrades++;
                        shard_release(up);
                    }
                    shard_weak_release((ShardRcHeader*)ctx->box);
                    shard_str_release(ctx->str);
                    shard_release((ShardRcHeader*)ctx->box);
                }
                atomic_fetch_add_explicit(&ctx->upgrades, ok_upgrades, memory_order_relaxed);
            }

            #ifdef _WIN32
            static DWORD WINAPI worker_entry(LPVOID arg) {
                run_worker((ThreadCtx*)arg);
                return 0;
            }
            #else
            static void* worker_entry(void* arg) {
                run_worker((ThreadCtx*)arg);
                return NULL;
            }
            #endif

            int main(void) {
                shard_io_init();
                shard_panic_set_unwind(true);

                static ShardString lit = SHARD_STR_LIT("hello");
                assert_true(shard_rc_is_atomic(&lit.header), "literal should be atomic");
                assert_true((lit.header.flags & SHARD_RC_IMMORTAL) != 0u, "literal should be immortal");
                shard_str_retain(&lit);
                shard_str_release(&lit);
                shard_release((ShardRcHeader*)&lit);
                assert_true(shard_str_live_count() == 0u, "literal must not affect live string count");

                ShardString* s = shard_str_from_cstr("Привет");
                assert_true(shard_rc_is_atomic((ShardRcHeader*)s), "dynamic ShardString must be atomic");
                assert_true(shard_str_live_count() == 1u, "expected 1 live string");
                assert_true(shard_live_alloc_count() == 1u, "expected 1 live alloc for dynamic string");
                shard_retain((ShardRcHeader*)s);
                shard_str_release(s);
                assert_true(shard_str_live_count() == 1u, "string still alive after mixed retain/release");
                shard_release((ShardRcHeader*)s);
                assert_true(shard_str_live_count() == 0u, "string released cleanly");
                assert_true(shard_live_alloc_count() == 0u, "alloc released cleanly");

                AtomicBox* child = SHARD_ALLOC_ATOMIC(AtomicBox, &g_box_ti);
                child->text = shard_str_from_cstr("nested");
                AtomicBox* root = SHARD_ALLOC_ATOMIC(AtomicBox, &g_box_ti);
                root->child = child;
                root->text = shard_str_from_cstr("root");
                assert_true(shard_rc_is_atomic(&root->header), "root must be atomic");
                assert_true(shard_rc_is_atomic(&child->header), "child must be atomic");
                assert_true((root->header.flags & SHARD_RC_IS_CYCLIC) == 0u, "atomic obj must not be cyclic");

                shard_weak_retain(&root->header);

                ThreadCtx ctx = { root, root->text, 25000, 0 };
            #ifdef _WIN32
                HANDLE threads[4];
                for (int i = 0; i < 4; i++) {
                    threads[i] = CreateThread(NULL, 0, worker_entry, &ctx, 0, NULL);
                    assert_true(threads[i] != NULL, "CreateThread failed");
                }
                WaitForMultipleObjects(4, threads, TRUE, INFINITE);
                for (int i = 0; i < 4; i++) {
                    CloseHandle(threads[i]);
                }
            #else
                pthread_t threads[4];
                for (int i = 0; i < 4; i++) {
                    assert_true(pthread_create(&threads[i], NULL, worker_entry, &ctx) == 0, "pthread_create failed");
                }
                for (int i = 0; i < 4; i++) {
                    pthread_join(threads[i], NULL);
                }
            #endif
                assert_true(atomic_load(&ctx.upgrades) == INT64_C(100000), "all weak upgrades while strong held should succeed");
                assert_true(shard_live_alloc_count() == 4u, "2 boxes + 2 strings should still be alive");

                SHARD_RELEASE(root);
                assert_true(atomic_load(&g_box_drops) == INT64_C(2), "both boxes must be dropped after final strong release");
                assert_true(shard_str_live_count() == 0u, "both strings must be dropped");
                assert_true(shard_live_alloc_count() == 1u, "root shell must stay alive for remaining weak ref");
                assert_true(shard_weak_upgrade(&root->header) == NULL, "weak upgrade on dropped atomic obj must return NULL");
                shard_weak_release(&root->header);
                assert_true(shard_live_alloc_count() == 0u, "root shell freed after weak release");

                shard_cc_free_thread_state();
                printf("OK\n");
                return 0;
            }
            """;

        string output = RunRuntimeC(body, useThreads: true);
        Assert.Equal("OK\n", output);
    }

    [Fact]
    public void AtomicRc_CyclicCollectorSkipsAtomicChildren_AndRejectsBufferedPromotion()
    {
        const string body = """
            typedef struct CycNode {
                ShardRcHeader header;
                struct CycNode* peer;
                ShardRcHeader* atomic_leaf;
            } CycNode;

            static int64_t g_cyc_drops = 0;
            static int64_t g_leaf_drops = 0;

            static void leaf_drop(ShardRcHeader* obj, bool release_children) {
                (void)obj;
                (void)release_children;
                g_leaf_drops++;
            }

            static const ShardTypeInfo g_leaf_ti = { "Leaf", 1u, NULL, leaf_drop };

            static void cyc_trace(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack) {
                CycNode* self = (CycNode*)obj;
                visit((ShardRcHeader*)self->peer, stack);
                visit(self->atomic_leaf, stack);
            }

            static void cyc_drop(ShardRcHeader* obj, bool release_children) {
                CycNode* self = (CycNode*)obj;
                g_cyc_drops++;
                if (release_children) {
                    SHARD_RELEASE(self->peer);
                    SHARD_RELEASE(self->atomic_leaf);
                }
                self->peer = NULL;
                self->atomic_leaf = NULL;
            }

            static const ShardTypeInfo g_cyc_ti = { "CycNode", 1u, cyc_trace, cyc_drop };

            int main(void) {
                shard_io_init();
                shard_panic_set_unwind(true);
                shard_cc_set_threshold(100000u);

                ShardRcHeader* promoted = shard_alloc(sizeof(ShardRcHeader), &g_leaf_ti);
                assert_true(!shard_rc_is_atomic(promoted), "normal alloc must be non-atomic");
                shard_rc_mark_atomic(promoted);
                assert_true(shard_rc_is_atomic(promoted), "mark_atomic must set IS_ATOMIC");
                assert_true((promoted->flags & SHARD_RC_IS_CYCLIC) == 0u, "mark_atomic must clear IS_CYCLIC");

                CycNode* a = SHARD_ALLOC(CycNode, &g_cyc_ti);
                CycNode* b = SHARD_ALLOC(CycNode, &g_cyc_ti);
                shard_retain(&b->header);
                a->peer = b;
                shard_retain(&a->header);
                b->peer = a;
                a->atomic_leaf = promoted;
                shard_retain(promoted);
                b->atomic_leaf = promoted;

                /* Buffer `a` as PURPLE and verify mark_atomic refuses buffered objects. */
                shard_retain(&a->header);
                shard_release(&a->header);
                assert_true((a->header.flags & SHARD_RC_BUFFERED) != 0u, "cyclic node should be buffered");
                shard_rc_mark_atomic(&a->header);
                assert_true(shard_panic_is_pending(), "mark_atomic on buffered object must panic");
                shard_panic_clear();
                assert_true(!shard_rc_is_atomic(&a->header), "buffered object must remain non-atomic");

                /* Release external refs and collect cycle + atomic leaf safely. */
                SHARD_RELEASE(a);
                SHARD_RELEASE(b);
                shard_cc_collect_now();

                assert_true(!shard_panic_is_pending(), "no panic should occur during cycle collection");
                assert_true(g_cyc_drops == 2, "both cyclic nodes must be collected");
                assert_true(g_leaf_drops == 1, "atomic leaf must be released once after cycle collection");
                assert_true(shard_live_alloc_count() == 0u, "no live allocations should remain");

                shard_cc_free_thread_state();
                printf("OK\n");
                return 0;
            }
            """;

        string output = RunRuntimeC(body);
        Assert.Equal("OK\n", output);
    }

    [Fact]
    public void ReleaseDrop_UsesIterativeFallbackStack_ForDeepGreenCyclicAndAtomicChains()
    {
        const string body = """
            typedef struct ChainNode {
                ShardRcHeader header;
                struct ChainNode* next;
                ShardString* tag;
            } ChainNode;

            static int64_t g_drops = 0;

            static void chain_trace(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack) {
                ChainNode* self = (ChainNode*)obj;
                visit((ShardRcHeader*)self->next, stack);
            }

            static void chain_drop(ShardRcHeader* obj, bool release_children) {
                ChainNode* self = (ChainNode*)obj;
                g_drops++;
                if (release_children) {
                    SHARD_RELEASE(self->next);
                }
                self->next = NULL;
                shard_str_release(self->tag);
                self->tag = NULL;
            }

            static const ShardTypeInfo g_green_ti = { "GreenChain", 0u, NULL, chain_drop };
            static const ShardTypeInfo g_cyclic_ti = { "CyclicChain", 1u, chain_trace, chain_drop };

            static ChainNode* build_chain(int count, int mode) {
                ChainNode* head = NULL;
                for (int i = 0; i < count; i++) {
                    ChainNode* n = NULL;
                    if (mode == 0) {
                        n = SHARD_ALLOC(ChainNode, &g_green_ti);
                    } else if (mode == 1) {
                        n = SHARD_ALLOC(ChainNode, &g_cyclic_ti);
                    } else {
                        n = SHARD_ALLOC_ATOMIC(ChainNode, &g_green_ti);
                    }
                    n->next = head;
                    n->tag = (i % 1000 == 0) ? shard_str_from_cstr("checkpoint") : shard_str_empty();
                    head = n;
                }
                return head;
            }

            typedef struct CycHolder {
                ShardRcHeader header;
                struct CycHolder* peer;
                ChainNode* green_chain;
            } CycHolder;

            static int64_t g_holder_drops = 0;

            static void holder_trace(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack) {
                CycHolder* self = (CycHolder*)obj;
                visit((ShardRcHeader*)self->peer, stack);
                visit((ShardRcHeader*)self->green_chain, stack);
            }

            static void holder_drop(ShardRcHeader* obj, bool release_children) {
                CycHolder* self = (CycHolder*)obj;
                g_holder_drops++;
                if (release_children) {
                    SHARD_RELEASE(self->peer);
                    SHARD_RELEASE(self->green_chain);
                }
                self->peer = NULL;
                self->green_chain = NULL;
            }

            static const ShardTypeInfo g_holder_ti = { "CycHolder", 1u, holder_trace, holder_drop };

            int main(void) {
                shard_io_init();
                const int N = 200000;

                for (int mode = 0; mode < 3; mode++) {
                    g_drops = 0;
                    ChainNode* head = build_chain(N, mode);
                    SHARD_RELEASE(head);
                    shard_cc_collect_now();
                    assert_true(g_drops == N, "every node in deep chain must be dropped");
                    assert_true(shard_live_alloc_count() == 0u, "no leaked nodes in deep chain");
                    assert_true(shard_str_live_count() == 0u, "no leaked strings in deep chain");
                }

                /* Deep GREEN chain freed via CollectWhite's green_to_release loop. */
                g_drops = 0;
                g_holder_drops = 0;
                shard_cc_set_threshold(100000u);
                CycHolder* h1 = SHARD_ALLOC(CycHolder, &g_holder_ti);
                CycHolder* h2 = SHARD_ALLOC(CycHolder, &g_holder_ti);
                shard_retain(&h2->header);
                h1->peer = h2;
                shard_retain(&h1->header);
                h2->peer = h1;
                h1->green_chain = build_chain(100000, 0);
                h2->green_chain = NULL;
                SHARD_RELEASE(h1);
                SHARD_RELEASE(h2);
                shard_cc_collect_now();
                assert_true(g_holder_drops == 2, "both holder nodes must be collected");
                assert_true(g_drops == 100000, "deep green chain attached to cycle must all be dropped");
                assert_true(shard_live_alloc_count() == 0u, "all allocs freed after cycle + chain");

                shard_cc_free_thread_state();
                printf("OK\n");
                return 0;
            }
            """;

        string output = RunRuntimeC(body);
        Assert.Equal("OK\n", output);
    }

    [Fact]
    public void Utf8ByteAndCursorApi_TraversesMultibyteValidatesBoundaries_AndHandlesMalformedInput()
    {
        const string body = """
            int main(void) {
                shard_io_init();
                shard_panic_set_unwind(true);

                /* NULL safety */
                assert_true(shard_str_byte_len(NULL) == 0u, "NULL byte_len must be 0");
                assert_true(shard_str_bytes(NULL)[0] == '\0', "NULL bytes must be empty cstr");
                assert_true(shard_str_is_ascii(NULL), "NULL is_ascii must be true");
                assert_true(!shard_str_byte_at_or_null(NULL, 0, NULL), "NULL byte_at_or_null must be false");

                /* Mixed ASCII + Cyrillic (2B) + CJK (3B) + Emoji (4B) */
                const char* utf8 = "A\xD0\x9F\xE4\xB8\x96\xF0\x9F\x98\x80Z";
                ShardString* s = shard_str_from_cstr(utf8);
                assert_true(!shard_str_is_ascii(s), "mixed UTF-8 is not ASCII");
                assert_true(shard_str_byte_len(s) == 11u, "expected 11 bytes");
                assert_true(shard_str_length(s) == 5, "expected 5 code points");
                assert_true(shard_str_byte_at(s, 0) == (uint8_t)'A', "byte 0 mismatch");
                assert_true(shard_str_byte_at(s, 10) == (uint8_t)'Z', "byte 10 mismatch");
                uint8_t b = 0u;
                assert_true(!shard_str_byte_at_or_null(s, -1, &b), "negative byte index must fail");
                assert_true(!shard_str_byte_at_or_null(s, 11, &b), "past-end byte index must fail");

                /* Forward cursor traversal */
                ShardStrCursor cur = shard_str_cursor_new(s);
                const shard_char expected_cps[5] = { (shard_char)'A', 0x041Fu, 0x4E16u, 0x1F600u, (shard_char)'Z' };
                const size_t expected_offsets[6] = { 0u, 1u, 3u, 6u, 10u, 11u };
                for (int i = 0; i < 5; i++) {
                    assert_true(shard_str_cursor_has_next(&cur), "expected has_next");
                    assert_true(shard_str_cursor_byte_pos(&cur) == expected_offsets[i], "byte_pos mismatch");
                    assert_true(shard_str_cursor_char_pos(&cur) == (size_t)i, "char_pos mismatch");
                    shard_char peeked = 0u;
                    assert_true(shard_str_cursor_peek(&cur, &peeked) && peeked == expected_cps[i], "peek mismatch");
                    shard_char cp = 0u;
                    assert_true(shard_str_cursor_next(&cur, &cp) && cp == expected_cps[i], "next mismatch");
                }
                assert_true(!shard_str_cursor_has_next(&cur), "cursor must be at end");
                assert_true(shard_str_cursor_byte_pos(&cur) == 11u, "end byte_pos must be 11");
                assert_true(shard_str_cursor_char_pos(&cur) == 5u, "end char_pos must be 5");

                /* Backward cursor traversal */
                for (int i = 4; i >= 0; i--) {
                    shard_char cp = 0u;
                    assert_true(shard_str_cursor_prev(&cur, &cp) && cp == expected_cps[i], "prev mismatch");
                    assert_true(shard_str_cursor_byte_pos(&cur) == expected_offsets[i], "prev byte_pos mismatch");
                    assert_true(shard_str_cursor_char_pos(&cur) == (size_t)i, "prev char_pos mismatch");
                }
                assert_true(!shard_str_cursor_prev(&cur, NULL), "prev at start must return false");

                /* Valid byte slice & cursor_at_byte */
                ShardString* sliced = shard_str_slice_bytes(s, 1, 10);
                assert_true(shard_str_length(sliced) == 3, "slice must contain 3 code points");
                assert_true(shard_str_byte_len(sliced) == 9u, "slice must be 9 bytes");
                ShardStrCursor mid = shard_str_cursor_at_byte(s, 6u);
                assert_true(shard_str_cursor_char_pos(&mid) == 3u, "at_byte char_pos mismatch");
                shard_char emoji = 0u;
                assert_true(shard_str_cursor_next(&mid, &emoji) && emoji == 0x1F600u, "at_byte next must decode emoji");

                /* Non-boundary byte slice & cursor must panic */
                ShardString* bad_slice = shard_str_slice_bytes(s, 2, 10);
                assert_true(shard_panic_is_pending(), "mid-codepoint slice must panic");
                shard_panic_clear();
                shard_str_release(bad_slice);

                (void)shard_str_cursor_at_byte(s, 7u);
                assert_true(shard_panic_is_pending(), "mid-codepoint cursor_at_byte must panic");
                shard_panic_clear();

                /* Long malformed UTF-8 continuation run: prev must remain O(1) and yield 0xFFFD */
                size_t bad_len = 200000u;
                char* bad_buf = (char*)malloc(bad_len);
                assert_true(bad_buf != NULL, "malloc failed");
                memset(bad_buf, 0x80, bad_len);
                ShardString* bad_str = shard_str_from_utf8(bad_buf, bad_len);
                free(bad_buf);
                ShardStrCursor bcur = shard_str_cursor_at_byte(bad_str, bad_len);
                shard_char rep = 0u;
                int rep_count = 0;
                while (shard_str_cursor_prev(&bcur, &rep)) {
                    assert_true(rep == 0xFFFDu, "malformed byte must yield U+FFFD");
                    rep_count++;
                }
                assert_true((size_t)rep_count == bad_len, "must step backward over every malformed byte");

                /* Public shard_utf8_decode_one end-of-buffer */
                shard_char end_cp = 123u;
                assert_true(shard_utf8_decode_one(utf8, 11u, 11u, &end_cp) == 0u && end_cp == 0u, "decode_one past end");

                shard_str_release(bad_str);
                shard_str_release(sliced);
                shard_str_release(s);
                assert_true(shard_str_live_count() == 0u, "all strings must be freed");
                assert_true(shard_live_alloc_count() == 0u, "all allocs must be freed");

                shard_cc_free_thread_state();
                printf("OK\n");
                return 0;
            }
            """;

        string output = RunRuntimeC(body);
        Assert.Equal("OK\n", output);
    }

    [Fact]
    public void DeepLinkedListAndUnicodeForIn_WorkEndToEndInC11Backend()
    {
        const string source = """
            data Node {
                int value
                Node? next
            }

            fun main(System sys) -> void {
                use sys.console
                var Node? head = null
                for (i = 0..149999) {
                    head = Node::{ value = i, next = head }
                }
                val first = head
                if (first is not null) {
                    Console.writeLine("{first.value}")
                }

                val text = "AП世😀Z"
                var rebuilt = ""
                for (ch in text) {
                    rebuilt = "{rebuilt}{ch}"
                }
                Console.writeLine(rebuilt)
                Console.writeLine("{text.length()}")
            }
            """;

        var compiled = ShardTestHarness.CompileSingle(source);
        Assert.DoesNotContain(compiled.Diagnostics, d => d.Severity == Shard.Compiler.Semantics.DiagnosticSeverity.Error);
        Assert.NotNull(compiled.EmittedCode);
        Assert.Contains("shard_str_cursor_new(", compiled.EmittedCode);
        Assert.Contains("shard_str_cursor_next(", compiled.EmittedCode);

        string output = ShardTestHarness.CompileAndRunMain(source);
        Assert.Equal("149999\nAП世😀Z\n5\n", output);
    }
}
