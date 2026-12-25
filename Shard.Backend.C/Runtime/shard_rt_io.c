#include "shard_rt.h"

#include <math.h>
#include <time.h>

#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#include <windows.h>
#include <shellapi.h>
#else
#include <unistd.h>
#ifdef __APPLE__
#include <crt_externs.h>
#else
extern char** environ;
#endif
#endif

static _Thread_local ShardPanicState shard_io_panic = { false, false, false, NULL };
static _Thread_local ShardTestState shard_io_tests = { NULL, 0u, 0u, NULL, 0u, 0u };

static ShardPanicState* shard_io_ps(void) {
    ShardPanicState* ps = shard_current_panic_state();
    return ps ? ps : &shard_io_panic;
}

static ShardTestState* shard_io_ts(void) {
    ShardTestState* ts = shard_current_test_state();
    return ts ? ts : &shard_io_tests;
}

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
    shard_conc_init();
}

ShardString* shard_console_read_line(void) {
    shard_conc_io_lock();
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
    shard_conc_io_unlock();
    return shard_sb_finish(&sb);
}

void shard_console_write_line(const ShardString* s) {
    shard_conc_io_lock();
    if (s && s->byte_len > 0u) {
        (void)fwrite(s->bytes, 1u, s->byte_len, stdout);
    }
    (void)fputc('\n', stdout);
    (void)fflush(stdout);
    shard_conc_io_unlock();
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
    shard_io_ps()->unwind_enabled = enabled;
}

static void shard_io_set_pending_owned(ShardString* owned_msg, bool is_assertion) {
    ShardPanicState* ps = shard_io_ps();
    if (!ps->unwind_enabled) {
        const char* text = (owned_msg && owned_msg->bytes) ? owned_msg->bytes : "panic";
        fprintf(stderr, "panic: %s\n", text);
        fflush(stderr);
        shard_str_release(owned_msg);
        exit(101);
    }
    if (!ps->pending) {
        ps->pending = true;
        ps->is_assertion = is_assertion;
        ps->msg = owned_msg ? owned_msg : shard_str_from_cstr("panic");
    } else {
        shard_str_release(owned_msg);
    }
}

void shard_panic_cstr(const char* msg) {
    const char* text = msg ? msg : "panic";
    ShardPanicState* ps = shard_io_ps();
    if (!ps->unwind_enabled) {
        fprintf(stderr, "panic: %s\n", text);
        fflush(stderr);
        exit(101);
    }
    shard_io_set_pending_owned(shard_str_from_cstr(text), false);
}

void shard_panic_str(const ShardString* msg) {
    ShardPanicState* ps = shard_io_ps();
    if (!ps->unwind_enabled) {
        const char* text = (msg && msg->bytes) ? msg->bytes : "panic";
        fprintf(stderr, "panic: %s\n", text);
        fflush(stderr);
        exit(101);
    }
    ShardString* retained = msg ? shard_str_retain((ShardString*)msg) : shard_str_from_cstr("panic");
    shard_io_set_pending_owned(retained, false);
}

bool shard_panic_is_pending(void) {
    return shard_io_ps()->pending;
}

bool shard_panic_is_assertion(void) {
    ShardPanicState* ps = shard_io_ps();
    return ps->pending && ps->is_assertion;
}

const ShardString* shard_panic_peek_message(void) {
    ShardPanicState* ps = shard_io_ps();
    return ps->pending ? ps->msg : NULL;
}

ShardString* shard_panic_take_message(void) {
    ShardPanicState* ps = shard_io_ps();
    if (!ps->pending) {
        return NULL;
    }
    ShardString* msg = ps->msg;
    ps->msg = NULL;
    ps->pending = false;
    ps->is_assertion = false;
    return msg;
}

void shard_panic_state_clear(ShardPanicState* ps) {
    if (!ps) {
        return;
    }
    if (ps->msg) {
        shard_str_release(ps->msg);
        ps->msg = NULL;
    }
    ps->pending = false;
    ps->is_assertion = false;
}

void shard_panic_clear(void) {
    shard_panic_state_clear(shard_io_ps());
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
    ShardPanicState* ps = shard_io_ps();
    bool prev_unwind = ps->unwind_enabled;
    ps->unwind_enabled = true;
    if (action) {
        action(env);
    }
    ps = shard_io_ps();
    ps->unwind_enabled = prev_unwind;
    if (!ps->pending) {
        return NULL;
    }
    if (ps->is_assertion) {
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
    ShardTestState* ts = shard_io_ts();
    ShardTestNode* node = (ShardTestNode*)calloc(1u, sizeof(ShardTestNode));
    if (!node) {
        shard_io_oom();
    }
    node->name = shard_io_dup_cstr(name);
    node->location = shard_io_dup_cstr(location);

    if (ts->stack_len > 0u) {
        ShardTestNode* parent = ts->stack[ts->stack_len - 1u];
        shard_io_push_node(&parent->children, &parent->children_len, &parent->children_cap, node);
    } else {
        shard_io_push_node(&ts->roots, &ts->roots_len, &ts->roots_cap, node);
    }

    shard_io_push_node(&ts->stack, &ts->stack_len, &ts->stack_cap, node);

    ShardPanicState* ps = shard_io_ps();
    bool prev_unwind = ps->unwind_enabled;
    ps->unwind_enabled = true;
    if (body) {
        body(env);
    }
    ps = shard_io_ps();
    ps->unwind_enabled = prev_unwind;

    if (ps->pending) {
        bool was_assertion = ps->is_assertion;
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

    ts = shard_io_ts();
    ts->stack_len--;
}

int shard_tests_report(void) {
    ShardTestState* ts = shard_io_ts();
    int passed = 0;
    int failed = 0;
    for (size_t i = 0u; i < ts->roots_len; i++) {
        shard_io_print_node(ts->roots[i], 0, &passed, &failed);
    }
    printf("%d passed, %d failed\n", passed, failed);
    (void)fflush(stdout);

    for (size_t i = 0u; i < ts->roots_len; i++) {
        shard_io_free_node(ts->roots[i]);
    }
    free(ts->roots);
    free(ts->stack);
    ts->roots = NULL;
    ts->roots_len = 0u;
    ts->roots_cap = 0u;
    ts->stack = NULL;
    ts->stack_len = 0u;
    ts->stack_cap = 0u;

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

/* ============================================================================
 * Environment (std/env)
 * ============================================================================ */

static _Atomic bool shard_env_initialized = false;
static char** shard_env_argv = NULL;
static int shard_env_argc = 0;

#ifdef _WIN32
static char* shard_win_wide_to_utf8(const wchar_t* ws, int wlen) {
    if (!ws || wlen == 0) {
        return shard_io_dup_cstr("");
    }
    int needed = WideCharToMultiByte(CP_UTF8, 0, ws, wlen, NULL, 0, NULL, NULL);
    if (needed <= 0) {
        return shard_io_dup_cstr("");
    }
    char* out = (char*)malloc((size_t)needed + 1u);
    if (!out) {
        shard_io_oom();
    }
    int written = WideCharToMultiByte(CP_UTF8, 0, ws, wlen, out, needed, NULL, NULL);
    if (written <= 0) {
        out[0] = '\0';
    } else if (wlen > 0) {
        out[written] = '\0';
    } else {
        out[needed - 1] = '\0';
    }
    return out;
}

static wchar_t* shard_win_utf8_to_wide(const char* s, size_t len) {
    if (!s || len == 0u) {
        wchar_t* empty = (wchar_t*)malloc(sizeof(wchar_t));
        if (!empty) shard_io_oom();
        empty[0] = L'\0';
        return empty;
    }
    int needed = MultiByteToWideChar(CP_UTF8, 0, s, (int)len, NULL, 0);
    if (needed <= 0) {
        return NULL;
    }
    wchar_t* out = (wchar_t*)malloc(((size_t)needed + 1u) * sizeof(wchar_t));
    if (!out) {
        shard_io_oom();
    }
    int written = MultiByteToWideChar(CP_UTF8, 0, s, (int)len, out, needed);
    if (written <= 0) {
        free(out);
        return NULL;
    }
    out[written] = L'\0';
    return out;
}
#endif

void shard_rt_env_init(int argc, char** argv) {
    bool expected = false;
    if (!atomic_compare_exchange_strong_explicit(
            &shard_env_initialized, &expected, true, memory_order_acq_rel, memory_order_relaxed)) {
        return;
    }
#ifdef _WIN32
    (void)argc;
    (void)argv;
    int wargc = 0;
    LPWSTR* wargv = CommandLineToArgvW(GetCommandLineW(), &wargc);
    if (wargv != NULL && wargc > 0) {
        shard_env_argv = (char**)calloc((size_t)wargc, sizeof(char*));
        if (!shard_env_argv) {
            LocalFree(wargv);
            shard_io_oom();
        }
        shard_env_argc = wargc;
        for (int i = 0; i < wargc; i++) {
            int wlen = (int)wcslen(wargv[i]);
            shard_env_argv[i] = shard_win_wide_to_utf8(wargv[i], wlen);
        }
        LocalFree(wargv);
    }
#else
    if (argv != NULL && argc > 0) {
        shard_env_argv = (char**)calloc((size_t)argc, sizeof(char*));
        if (!shard_env_argv) {
            shard_io_oom();
        }
        shard_env_argc = argc;
        for (int i = 0; i < argc; i++) {
            shard_env_argv[i] = shard_io_dup_cstr(argv[i] ? argv[i] : "");
        }
    }
#endif
}

int64_t shard_env_args_count(void) {
    if (shard_env_argc <= 1) {
        return INT64_C(0);
    }
    return (int64_t)(shard_env_argc - 1);
}

ShardString* shard_env_arg_at(int64_t index) {
    if (index < 0 || index >= shard_env_args_count()) {
        return shard_str_empty();
    }
    return shard_str_from_cstr(shard_env_argv[index + 1]);
}

ShardString* shard_env_program_path(void) {
    if (shard_env_argc <= 0 || shard_env_argv == NULL || shard_env_argv[0] == NULL) {
        return shard_str_empty();
    }
    return shard_str_from_cstr(shard_env_argv[0]);
}

ShardString* shard_env_get(const ShardString* key) {
    if (!key || !key->bytes || key->byte_len == 0u) {
        return NULL;
    }
#ifdef _WIN32
    wchar_t* wkey = shard_win_utf8_to_wide(key->bytes, key->byte_len);
    if (!wkey) {
        return NULL;
    }
    DWORD needed = GetEnvironmentVariableW(wkey, NULL, 0);
    if (needed == 0) {
        DWORD err = GetLastError();
        if (err == ERROR_ENVVAR_NOT_FOUND) {
            free(wkey);
            return NULL;
        }
        /* Exists with empty string value */
        free(wkey);
        return shard_str_empty();
    }
    wchar_t* wbuf = (wchar_t*)malloc((size_t)needed * sizeof(wchar_t));
    if (!wbuf) {
        free(wkey);
        shard_io_oom();
    }
    DWORD written = GetEnvironmentVariableW(wkey, wbuf, needed);
    free(wkey);
    if (written == 0 && GetLastError() == ERROR_ENVVAR_NOT_FOUND) {
        free(wbuf);
        return NULL;
    }
    char* utf8 = shard_win_wide_to_utf8(wbuf, (int)written);
    free(wbuf);
    ShardString* result = shard_str_from_cstr(utf8);
    free(utf8);
    return result;
#else
    const char* val = getenv(key->bytes);
    if (!val) {
        return NULL;
    }
    return shard_str_from_cstr(val);
#endif
}

static void shard_env_push_kv(
    ShardString*** keys,
    ShardString*** vals,
    size_t* len,
    size_t* cap,
    ShardString* k,
    ShardString* v) {
    if (*len == *cap) {
        size_t next_cap = *cap == 0u ? 16u : (*cap * 2u);
        ShardString** nk = (ShardString**)realloc(*keys, next_cap * sizeof(ShardString*));
        ShardString** nv = (ShardString**)realloc(*vals, next_cap * sizeof(ShardString*));
        if (!nk || !nv) {
            free(nk ? nk : *keys);
            free(nv ? nv : *vals);
            shard_io_oom();
        }
        *keys = nk;
        *vals = nv;
        *cap = next_cap;
    }
    (*keys)[*len] = k;
    (*vals)[*len] = v;
    (*len)++;
}

void shard_env_all(ShardString*** out_keys, ShardString*** out_vals, int64_t* out_count) {
    ShardString** keys = NULL;
    ShardString** vals = NULL;
    size_t len = 0u;
    size_t cap = 0u;

#ifdef _WIN32
    LPWCH block = GetEnvironmentStringsW();
    if (block != NULL) {
        const wchar_t* p = block;
        while (*p != L'\0') {
            size_t elen = wcslen(p);
            if (p[0] != L'=') {
                const wchar_t* eq = wcschr(p, L'=');
                if (eq != NULL && eq > p) {
                    char* k_utf8 = shard_win_wide_to_utf8(p, (int)(eq - p));
                    char* v_utf8 = shard_win_wide_to_utf8(eq + 1, (int)(elen - (size_t)(eq - p) - 1u));
                    shard_env_push_kv(&keys, &vals, &len, &cap, shard_str_from_cstr(k_utf8), shard_str_from_cstr(v_utf8));
                    free(k_utf8);
                    free(v_utf8);
                }
            }
            p += elen + 1u;
        }
        FreeEnvironmentStringsW(block);
    }
#else
#ifdef __APPLE__
    char** envp = *_NSGetEnviron();
#else
    char** envp = environ;
#endif
    if (envp != NULL) {
        for (size_t i = 0u; envp[i] != NULL; i++) {
            const char* entry = envp[i];
            const char* eq = strchr(entry, '=');
            if (eq != NULL && eq > entry) {
                ShardString* k = shard_str_from_utf8(entry, (size_t)(eq - entry));
                ShardString* v = shard_str_from_cstr(eq + 1);
                shard_env_push_kv(&keys, &vals, &len, &cap, k, v);
            }
        }
    }
#endif

    *out_keys = keys;
    *out_vals = vals;
    *out_count = (int64_t)len;
}

ShardString* shard_env_current_dir(void) {
#ifdef _WIN32
    DWORD needed = GetCurrentDirectoryW(0, NULL);
    if (needed == 0) {
        return shard_str_empty();
    }
    wchar_t* wbuf = (wchar_t*)malloc((size_t)needed * sizeof(wchar_t));
    if (!wbuf) {
        shard_io_oom();
    }
    DWORD written = GetCurrentDirectoryW(needed, wbuf);
    if (written == 0) {
        free(wbuf);
        return shard_str_empty();
    }
    char* utf8 = shard_win_wide_to_utf8(wbuf, (int)written);
    free(wbuf);
    ShardString* result = shard_str_from_cstr(utf8);
    free(utf8);
    return result;
#else
    size_t cap = 256u;
    for (;;) {
        char* buf = (char*)malloc(cap);
        if (!buf) {
            shard_io_oom();
        }
        if (getcwd(buf, cap) != NULL) {
            ShardString* result = shard_str_from_cstr(buf);
            free(buf);
            return result;
        }
        free(buf);
        if (cap > 65536u) {
            return shard_str_empty();
        }
        cap *= 2u;
    }
#endif
}

int64_t shard_env_os(void) {
#if defined(_WIN32)
    return SHARD_OS_WINDOWS;
#elif defined(__APPLE__)
    return SHARD_OS_MACOS;
#elif defined(__linux__)
    return SHARD_OS_LINUX;
#else
    return SHARD_OS_UNKNOWN;
#endif
}

int64_t shard_env_arch(void) {
#if defined(__x86_64__) || defined(_M_X64)
    return SHARD_ARCH_X86_64;
#elif defined(__aarch64__) || defined(_M_ARM64)
    return SHARD_ARCH_ARM64;
#else
    return SHARD_ARCH_UNKNOWN;
#endif
}
