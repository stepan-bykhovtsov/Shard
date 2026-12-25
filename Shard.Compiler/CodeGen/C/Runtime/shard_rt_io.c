#include "shard_rt.h"

#include <math.h>
#include <time.h>

#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

typedef struct ShardPanicState {
    bool unwind_enabled;
    bool pending;
    bool is_assertion;
    ShardString* msg;
} ShardPanicState;

typedef struct ShardTestNode {
    char* name;
    char* location;
    ShardString* own_error;
    struct ShardTestNode** children;
    size_t children_len;
    size_t children_cap;
} ShardTestNode;

typedef struct ShardTestState {
    ShardTestNode** roots;
    size_t roots_len;
    size_t roots_cap;
    ShardTestNode** stack;
    size_t stack_len;
    size_t stack_cap;
} ShardTestState;

static _Thread_local ShardPanicState shard_io_panic = { false, false, false, NULL };
static _Thread_local ShardTestState shard_io_tests = { NULL, 0u, 0u, NULL, 0u, 0u };

static void shard_io_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

static char* shard_io_dup_cstr(const char* s) {
    const char* src = s ? s : "";
    size_t len = strlen(src);
    char* copy = (char*)malloc(len + 1u);
    if (!copy) {
        shard_io_oom();
    }
    memcpy(copy, src, len + 1u);
    return copy;
}

static void shard_io_push_node(ShardTestNode*** arr, size_t* len, size_t* cap, ShardTestNode* node) {
    if (*len == *cap) {
        size_t next_cap = *cap == 0u ? 8u : (*cap * 2u);
        if (next_cap < *cap || next_cap > ((size_t)-1) / sizeof(ShardTestNode*)) {
            shard_io_oom();
        }
        ShardTestNode** next = (ShardTestNode**)realloc(*arr, next_cap * sizeof(ShardTestNode*));
        if (!next) {
            shard_io_oom();
        }
        *arr = next;
        *cap = next_cap;
    }
    (*arr)[(*len)++] = node;
}

void shard_io_init(void) {
#ifdef _WIN32
    (void)_setmode(_fileno(stdin), _O_BINARY);
    (void)_setmode(_fileno(stdout), _O_BINARY);
    (void)_setmode(_fileno(stderr), _O_BINARY);
#endif
}

ShardString* shard_console_read_line(void) {
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    int ch = 0;
    while ((ch = fgetc(stdin)) != EOF) {
        if (ch == '\n') {
            break;
        }
        if (ch == '\r') {
            int next = fgetc(stdin);
            if (next != '\n' && next != EOF) {
                (void)ungetc(next, stdin);
            }
            break;
        }
        char b = (char)(unsigned char)ch;
        shard_sb_append_utf8(&sb, &b, 1u);
    }
    return shard_sb_finish(&sb);
}

void shard_console_write_line(const ShardString* s) {
    if (s && s->byte_len > 0u) {
        (void)fwrite(s->bytes, 1u, s->byte_len, stdout);
    }
    (void)fputc('\n', stdout);
    (void)fflush(stdout);
}

int64_t shard_clock_now(void) {
    time_t now = time(NULL);
    return (now == (time_t)-1) ? 0 : (int64_t)now;
}

int64_t shard_i64_add(int64_t a, int64_t b) {
    return (int64_t)((uint64_t)a + (uint64_t)b);
}

int64_t shard_i64_sub(int64_t a, int64_t b) {
    return (int64_t)((uint64_t)a - (uint64_t)b);
}

int64_t shard_i64_mul(int64_t a, int64_t b) {
    return (int64_t)((uint64_t)a * (uint64_t)b);
}

int64_t shard_i64_neg(int64_t a) {
    return (int64_t)(UINT64_C(0) - (uint64_t)a);
}

int64_t shard_i64_div(int64_t a, int64_t b) {
    if (b == 0) {
        shard_panic_cstr("division by zero");
        return 0;
    }
    if (a == INT64_MIN && b == -1) {
        shard_panic_cstr("integer overflow in division");
        return 0;
    }
    return a / b;
}

int64_t shard_i64_mod(int64_t a, int64_t b) {
    if (b == 0) {
        shard_panic_cstr("remainder by zero");
        return 0;
    }
    if (a == INT64_MIN && b == -1) {
        shard_panic_cstr("integer overflow in remainder");
        return 0;
    }
    return a % b;
}

int64_t shard_hash_i64(int64_t v) {
    uint64_t x = (uint64_t)v;
    x = (x ^ (x >> 30)) * UINT64_C(0xBF58476D1CE4E5B9);
    x = (x ^ (x >> 27)) * UINT64_C(0x94D049BB133111EB);
    x = x ^ (x >> 31);
    return (int64_t)x;
}

int64_t shard_hash_double(double v) {
    if (isnan(v)) {
        return shard_hash_i64(INT64_C(0x7FF8000000000000));
    }
    if (v == 0.0) {
        v = 0.0;
    }
    uint64_t bits = 0u;
    memcpy(&bits, &v, sizeof(bits));
    return shard_hash_i64((int64_t)bits);
}

int64_t shard_hash_bool(bool v) {
    return v ? 1 : 0;
}

int64_t shard_hash_char(shard_char v) {
    return shard_hash_i64((int64_t)v);
}

int64_t shard_hash_combine(int64_t seed, int64_t h) {
    uint64_t s = (uint64_t)seed;
    uint64_t u = (uint64_t)h;
    s ^= u + UINT64_C(0x9E3779B97F4A7C15) + (s << 6) + (s >> 2);
    return (int64_t)s;
}

void shard_panic_set_unwind(bool enabled) {
    shard_io_panic.unwind_enabled = enabled;
}

static void shard_io_set_pending_owned(ShardString* owned_msg, bool is_assertion) {
    if (!shard_io_panic.unwind_enabled) {
        const char* text = (owned_msg && owned_msg->bytes) ? owned_msg->bytes : "panic";
        fprintf(stderr, "panic: %s\n", text);
        fflush(stderr);
        shard_str_release(owned_msg);
        exit(101);
    }
    if (!shard_io_panic.pending) {
        shard_io_panic.pending = true;
        shard_io_panic.is_assertion = is_assertion;
        shard_io_panic.msg = owned_msg ? owned_msg : shard_str_from_cstr("panic");
    } else {
        shard_str_release(owned_msg);
    }
}

void shard_panic_cstr(const char* msg) {
    const char* text = msg ? msg : "panic";
    if (!shard_io_panic.unwind_enabled) {
        fprintf(stderr, "panic: %s\n", text);
        fflush(stderr);
        exit(101);
    }
    shard_io_set_pending_owned(shard_str_from_cstr(text), false);
}

void shard_panic_str(const ShardString* msg) {
    if (!shard_io_panic.unwind_enabled) {
        const char* text = (msg && msg->bytes) ? msg->bytes : "panic";
        fprintf(stderr, "panic: %s\n", text);
        fflush(stderr);
        exit(101);
    }
    ShardString* retained = msg ? shard_str_retain((ShardString*)msg) : shard_str_from_cstr("panic");
    shard_io_set_pending_owned(retained, false);
}

bool shard_panic_is_pending(void) {
    return shard_io_panic.pending;
}

bool shard_panic_is_assertion(void) {
    return shard_io_panic.pending && shard_io_panic.is_assertion;
}

const ShardString* shard_panic_peek_message(void) {
    return shard_io_panic.pending ? shard_io_panic.msg : NULL;
}

ShardString* shard_panic_take_message(void) {
    if (!shard_io_panic.pending) {
        return NULL;
    }
    ShardString* msg = shard_io_panic.msg;
    shard_io_panic.msg = NULL;
    shard_io_panic.pending = false;
    shard_io_panic.is_assertion = false;
    return msg;
}

void shard_panic_clear(void) {
    if (shard_io_panic.msg) {
        shard_str_release(shard_io_panic.msg);
        shard_io_panic.msg = NULL;
    }
    shard_io_panic.pending = false;
    shard_io_panic.is_assertion = false;
}

void shard_test_runner_assert(const ShardString* stmt, const ShardString* msg, bool pass) {
    if (pass) {
        return;
    }
    bool has_stmt = !shard_str_is_null_or_blank(stmt);
    bool has_msg = !shard_str_is_null_or_blank(msg);
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    if (has_stmt && has_msg) {
        shard_sb_append_cstr(&sb, "assertion failed: ");
        shard_sb_append_str(&sb, stmt);
        shard_sb_append_cstr(&sb, " (");
        shard_sb_append_str(&sb, msg);
        shard_sb_append_cstr(&sb, ")");
    } else if (has_msg) {
        shard_sb_append_cstr(&sb, "assertion failed: ");
        shard_sb_append_str(&sb, msg);
    } else if (has_stmt) {
        shard_sb_append_cstr(&sb, "assertion failed: ");
        shard_sb_append_str(&sb, stmt);
    } else {
        shard_sb_append_cstr(&sb, "assertion failed");
    }
    shard_io_set_pending_owned(shard_sb_finish(&sb), true);
}

void shard_test_runner_fail(const ShardString* msg) {
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    if (!shard_str_is_null_or_blank(msg)) {
        shard_sb_append_cstr(&sb, "assertion failed: ");
        shard_sb_append_str(&sb, msg);
    } else {
        shard_sb_append_cstr(&sb, "assertion failed");
    }
    shard_io_set_pending_owned(shard_sb_finish(&sb), true);
}

ShardString* shard_test_runner_run_catching_panic(void (*action)(void*), void* env) {
    bool prev_unwind = shard_io_panic.unwind_enabled;
    shard_io_panic.unwind_enabled = true;
    if (action) {
        action(env);
    }
    shard_io_panic.unwind_enabled = prev_unwind;
    if (!shard_io_panic.pending) {
        return NULL;
    }
    if (shard_io_panic.is_assertion) {
        return NULL;
    }
    return shard_panic_take_message();
}

static bool shard_io_node_is_failed(const ShardTestNode* node) {
    if (node->own_error != NULL) {
        return true;
    }
    for (size_t i = 0u; i < node->children_len; i++) {
        if (shard_io_node_is_failed(node->children[i])) {
            return true;
        }
    }
    return false;
}

static void shard_io_print_node(
    const ShardTestNode* node,
    int depth,
    int* passed,
    int* failed) {
    bool is_failed = shard_io_node_is_failed(node);
    const char* mark = is_failed ? "\xE2\x9C\x97" : "\xE2\x9C\x93";

    if (node->children_len == 0u || node->own_error != NULL) {
        if (is_failed) {
            (*failed)++;
        } else {
            (*passed)++;
        }
    }

    for (int i = 0; i < depth * 2; i++) {
        (void)fputc(' ', stdout);
    }
    if (node->own_error != NULL) {
        printf("%s %s   %s  (%s)\n", mark, node->name, node->own_error->bytes, node->location);
    } else {
        printf("%s %s\n", mark, node->name);
    }

    for (size_t i = 0u; i < node->children_len; i++) {
        shard_io_print_node(node->children[i], depth + 1, passed, failed);
    }
}

static void shard_io_free_node(ShardTestNode* node) {
    for (size_t i = 0u; i < node->children_len; i++) {
        shard_io_free_node(node->children[i]);
    }
    free(node->children);
    free(node->name);
    free(node->location);
    if (node->own_error) {
        shard_str_release(node->own_error);
    }
    free(node);
}

void shard_tests_run(const char* name, const char* location, void (*body)(void*), void* env) {
    ShardTestNode* node = (ShardTestNode*)calloc(1u, sizeof(ShardTestNode));
    if (!node) {
        shard_io_oom();
    }
    node->name = shard_io_dup_cstr(name);
    node->location = shard_io_dup_cstr(location);

    if (shard_io_tests.stack_len > 0u) {
        ShardTestNode* parent = shard_io_tests.stack[shard_io_tests.stack_len - 1u];
        shard_io_push_node(&parent->children, &parent->children_len, &parent->children_cap, node);
    } else {
        shard_io_push_node(&shard_io_tests.roots, &shard_io_tests.roots_len, &shard_io_tests.roots_cap, node);
    }

    shard_io_push_node(&shard_io_tests.stack, &shard_io_tests.stack_len, &shard_io_tests.stack_cap, node);

    bool prev_unwind = shard_io_panic.unwind_enabled;
    shard_io_panic.unwind_enabled = true;
    if (body) {
        body(env);
    }
    shard_io_panic.unwind_enabled = prev_unwind;

    if (shard_io_panic.pending) {
        bool was_assertion = shard_io_panic.is_assertion;
        ShardString* msg = shard_panic_take_message();
        if (was_assertion) {
            node->own_error = msg;
        } else {
            ShardStringBuilder sb;
            shard_sb_init(&sb);
            shard_sb_append_cstr(&sb, "panic: ");
            shard_sb_append_str(&sb, msg);
            shard_str_release(msg);
            node->own_error = shard_sb_finish(&sb);
        }
    }

    shard_io_tests.stack_len--;
}

int shard_tests_report(void) {
    int passed = 0;
    int failed = 0;
    for (size_t i = 0u; i < shard_io_tests.roots_len; i++) {
        shard_io_print_node(shard_io_tests.roots[i], 0, &passed, &failed);
    }
    printf("%d passed, %d failed\n", passed, failed);
    (void)fflush(stdout);

    for (size_t i = 0u; i < shard_io_tests.roots_len; i++) {
        shard_io_free_node(shard_io_tests.roots[i]);
    }
    free(shard_io_tests.roots);
    free(shard_io_tests.stack);
    shard_io_tests.roots = NULL;
    shard_io_tests.roots_len = 0u;
    shard_io_tests.roots_cap = 0u;
    shard_io_tests.stack = NULL;
    shard_io_tests.stack_len = 0u;
    shard_io_tests.stack_cap = 0u;

    return failed == 0 ? 0 : 1;
}

ShardString* shard_display_double(double v) {
    return shard_str_from_double(v);
}

ShardString* shard_display_int(int64_t v) {
    return shard_str_from_int(v);
}

ShardString* shard_display_bool(bool v) {
    return shard_str_from_bool(v);
}

ShardString* shard_display_char(shard_char v) {
    return shard_str_from_char(v);
}

ShardString* shard_format_bool_opt(bool has_value, bool value) {
    return has_value ? shard_str_from_bool(value) : shard_str_empty();
}
