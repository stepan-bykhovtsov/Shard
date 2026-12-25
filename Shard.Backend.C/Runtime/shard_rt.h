#ifndef SHARD_RT_H
#define SHARD_RT_H

#include <stdatomic.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ============================================================================
 * 1. Memory management: RC + thread-local Bacon-Rajan CC + GREEN + weak
 * ============================================================================ */

#define SHARD_RC_COLOR_MASK  ((uint8_t)0x03u)
#define SHARD_RC_BLACK       ((uint8_t)0x00u)
#define SHARD_RC_PURPLE      ((uint8_t)0x01u)
#define SHARD_RC_GRAY        ((uint8_t)0x02u)
#define SHARD_RC_WHITE       ((uint8_t)0x03u)
#define SHARD_RC_BUFFERED    ((uint8_t)0x04u)
#define SHARD_RC_IS_CYCLIC   ((uint8_t)0x08u)
#define SHARD_RC_IMMORTAL    ((uint8_t)0x10u)
#define SHARD_RC_IS_ATOMIC   ((uint8_t)0x20u)

#ifndef SHARD_RC_DROP_DEPTH_LIMIT
#define SHARD_RC_DROP_DEPTH_LIMIT ((size_t)64u)
#endif

typedef struct ShardRcHeader ShardRcHeader;
typedef struct ShardObjStack ShardObjStack;
typedef struct ShardTypeInfo ShardTypeInfo;

typedef void (*ShardVisitFn)(ShardRcHeader* child, ShardObjStack* stack);
typedef void (*ShardTraceFn)(ShardRcHeader* obj, ShardVisitFn visit, ShardObjStack* stack);
typedef void (*ShardDropFn)(ShardRcHeader* obj, bool release_children);

struct ShardTypeInfo {
    const char* type_name;
    uint8_t is_cyclic;
    ShardTraceFn trace_fn;
    ShardDropFn drop_fn;
};

struct ShardRcHeader {
    _Atomic int64_t strong_rc;
    _Atomic int64_t weak_rc;
    uint8_t flags;
    const ShardTypeInfo* type_info;
};

#define SHARD_RC_HEADER_IMMORTAL \
    { INT64_C(1), INT64_C(1), (uint8_t)(SHARD_RC_IMMORTAL | SHARD_RC_IS_ATOMIC), NULL }

#define SHARD_ALLOC(T, info) ((T*)shard_alloc(sizeof(T), (info)))
#define SHARD_ALLOC_ATOMIC(T, info) ((T*)shard_alloc_atomic(sizeof(T), (info)))
#define SHARD_RC_OF(ptr) ((ShardRcHeader*)(ptr))
#define SHARD_RETAIN(ptr) shard_retain(SHARD_RC_OF(ptr))
#define SHARD_RELEASE(ptr) shard_release(SHARD_RC_OF(ptr))
#define SHARD_RELEASE_GREEN(ptr) shard_release_green(SHARD_RC_OF(ptr))

ShardRcHeader* shard_alloc(size_t size, const ShardTypeInfo* info);
ShardRcHeader* shard_alloc_atomic(size_t size, const ShardTypeInfo* info);
bool shard_rc_is_atomic(const ShardRcHeader* obj);
void shard_rc_mark_atomic(ShardRcHeader* obj);
void shard_retain(ShardRcHeader* obj);
void shard_release(ShardRcHeader* obj);
void shard_drop_and_free_non_cyclic(ShardRcHeader* obj);

static inline void shard_release_green(ShardRcHeader* obj) {
    if (!obj || (obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    if ((obj->flags & SHARD_RC_IS_ATOMIC) != 0u) {
        shard_release(obj);
        return;
    }
    int64_t rc = atomic_load_explicit(&obj->strong_rc, memory_order_relaxed) - 1;
    atomic_store_explicit(&obj->strong_rc, rc, memory_order_relaxed);
    if (rc <= 0) {
        shard_drop_and_free_non_cyclic(obj);
    }
}

void shard_weak_retain(ShardRcHeader* obj);
void shard_weak_release(ShardRcHeader* obj);
ShardRcHeader* shard_weak_upgrade(ShardRcHeader* obj);

void shard_cc_collect_now(void);
void shard_cc_set_threshold(size_t n);
size_t shard_live_alloc_count(void);
void shard_cc_free_thread_state(void);

void shard_check_bounds(int64_t idx, int64_t len, const char* msg);
bool shard_raw_array_check_copy(
    int64_t src_len,
    int64_t src_idx,
    int64_t dst_len,
    int64_t dst_idx,
    int64_t count);

/* ============================================================================
 * 2. Unicode tables (generated from Unicode via Python unicodedata)
 * ============================================================================ */

typedef uint32_t shard_char;

uint32_t shard_unicode_to_lower(uint32_t cp);
uint32_t shard_unicode_to_upper(uint32_t cp);
bool shard_unicode_is_whitespace(uint32_t cp);

/* ============================================================================
 * 3. Strings (UTF-8, unified ShardRcHeader with IS_ATOMIC, immortal literals)
 * ============================================================================ */

typedef struct ShardString {
    ShardRcHeader header;
    size_t byte_len;
    size_t char_len;
    uint8_t is_ascii;
    const char* bytes;
} ShardString;

#define SHARD_STR_LIT(lit) \
    { SHARD_RC_HEADER_IMMORTAL, (sizeof(lit) - 1u), (sizeof(lit) - 1u), 1u, (lit) }

typedef struct ShardStrCursor {
    const ShardString* str;
    size_t byte_pos;
    size_t char_pos;
} ShardStrCursor;

ShardString* shard_str_empty(void);
ShardString* shard_str_from_utf8(const char* bytes, size_t byte_len);
ShardString* shard_str_from_cstr(const char* cstr);
ShardString* shard_str_from_literal(const char* s, size_t byte_len);
ShardString* shard_str_retain(ShardString* s);
void shard_str_release(ShardString* s);
size_t shard_str_live_count(void);

size_t shard_str_byte_len(const ShardString* s);
const char* shard_str_bytes(const ShardString* s);
bool shard_str_is_ascii(const ShardString* s);
uint8_t shard_str_byte_at(const ShardString* s, int64_t byte_index);
bool shard_str_byte_at_or_null(const ShardString* s, int64_t byte_index, uint8_t* out);
ShardString* shard_str_slice_bytes(const ShardString* s, int64_t start_byte, int64_t end_byte);
size_t shard_utf8_decode_one(const char* bytes, size_t byte_len, size_t pos, shard_char* out_cp);

ShardStrCursor shard_str_cursor_new(const ShardString* s);
ShardStrCursor shard_str_cursor_at_byte(const ShardString* s, size_t byte_pos);
bool shard_str_cursor_has_next(const ShardStrCursor* cur);
bool shard_str_cursor_next(ShardStrCursor* cur, shard_char* out_cp);
bool shard_str_cursor_peek(const ShardStrCursor* cur, shard_char* out_cp);
bool shard_str_cursor_prev(ShardStrCursor* cur, shard_char* out_cp);
size_t shard_str_cursor_byte_pos(const ShardStrCursor* cur);
size_t shard_str_cursor_char_pos(const ShardStrCursor* cur);

ShardString* shard_str_from_int(int64_t v);
ShardString* shard_str_from_double(double v);
ShardString* shard_str_from_bool(bool v);
ShardString* shard_str_from_char(shard_char cp);
ShardString* shard_str_char_repeated(shard_char cp, int64_t times);
ShardString* shard_str_from_chars(const shard_char* chars, int64_t count);

bool shard_str_parse_int(const ShardString* s, int64_t* out);
bool shard_str_parse_double(const ShardString* s, double* out);
bool shard_str_parse_bool(const ShardString* s, bool* out);

bool shard_str_eq(const ShardString* a, const ShardString* b);
int64_t shard_str_hash(const ShardString* s);
int64_t shard_str_compare(const ShardString* a, const ShardString* b);
bool shard_str_equals_ignore_case(const ShardString* a, const ShardString* b);

ShardString* shard_str_concat2(const ShardString* a, const ShardString* b);
ShardString* shard_str_join(const ShardString* sep, ShardString* const* parts, int64_t count);
ShardString* shard_str_concat_many(ShardString* const* parts, int64_t count);
bool shard_str_is_null_or_empty(const ShardString* s);
bool shard_str_is_null_or_blank(const ShardString* s);

int64_t shard_str_length(const ShardString* s);
bool shard_str_is_empty(const ShardString* s);
bool shard_str_is_blank(const ShardString* s);
shard_char shard_str_char_at(const ShardString* s, int64_t index);
bool shard_str_char_at_or_null(const ShardString* s, int64_t index, shard_char* out);
shard_char* shard_str_to_chars(const ShardString* s, int64_t* out_len);

bool shard_str_contains(const ShardString* s, const ShardString* sub);
bool shard_str_starts_with(const ShardString* s, const ShardString* prefix);
bool shard_str_ends_with(const ShardString* s, const ShardString* suffix);
bool shard_str_index_of(const ShardString* s, const ShardString* sub, int64_t* out);
bool shard_str_index_of_from(const ShardString* s, const ShardString* sub, int64_t start_cp, int64_t* out);
bool shard_str_last_index_of(const ShardString* s, const ShardString* sub, int64_t* out);

ShardString* shard_str_substring_from(const ShardString* s, int64_t start_cp);
ShardString* shard_str_substring(const ShardString* s, int64_t start_cp, int64_t len_cp);

ShardString* shard_str_to_lower(const ShardString* s);
ShardString* shard_str_to_upper(const ShardString* s);
ShardString* shard_str_trim(const ShardString* s);
ShardString* shard_str_trim_start(const ShardString* s);
ShardString* shard_str_trim_end(const ShardString* s);
ShardString* shard_str_pad_left(const ShardString* s, int64_t total_width, shard_char pad_cp);
ShardString* shard_str_pad_right(const ShardString* s, int64_t total_width, shard_char pad_cp);
ShardString* shard_str_replace(const ShardString* s, const ShardString* old_val, const ShardString* new_val);
ShardString* shard_str_remove(const ShardString* s, int64_t start_cp, int64_t count_cp);
ShardString* shard_str_insert(const ShardString* s, int64_t start_cp, const ShardString* val);

ShardString** shard_str_split(const ShardString* s, const ShardString* sep, int64_t* out_count);
ShardString** shard_str_split_char(const ShardString* s, shard_char sep, int64_t* out_count);
ShardString** shard_str_split_lines(const ShardString* s, int64_t* out_count);

typedef struct ShardStringBuilder {
    char* buf;
    size_t len;
    size_t cap;
} ShardStringBuilder;

void shard_sb_init(ShardStringBuilder* sb);
void shard_sb_append_str(ShardStringBuilder* sb, const ShardString* s);
void shard_sb_append_cstr(ShardStringBuilder* sb, const char* cstr);
void shard_sb_append_utf8(ShardStringBuilder* sb, const char* bytes, size_t byte_len);
void shard_sb_append_char(ShardStringBuilder* sb, shard_char cp);
void shard_sb_append_int(ShardStringBuilder* sb, int64_t v);
void shard_sb_append_double(ShardStringBuilder* sb, double v);
void shard_sb_append_bool(ShardStringBuilder* sb, bool v);
ShardString* shard_sb_finish(ShardStringBuilder* sb);
void shard_sb_destroy(ShardStringBuilder* sb);

/* ============================================================================
 * 4. I/O, Arithmetic, Hash, Panic/Unwind, Display, and Test Runner
 * ============================================================================ */

void shard_io_init(void);
ShardString* shard_console_read_line(void);
void shard_console_write_line(const ShardString* s);
int64_t shard_clock_now(void);

int64_t shard_i64_add(int64_t a, int64_t b);
int64_t shard_i64_sub(int64_t a, int64_t b);
int64_t shard_i64_mul(int64_t a, int64_t b);
int64_t shard_i64_neg(int64_t a);
int64_t shard_i64_div(int64_t a, int64_t b);
int64_t shard_i64_mod(int64_t a, int64_t b);

/* Explicit-width integer wrapping arithmetic & checked/wrapping conversions */
int8_t shard_i8_add(int8_t a, int8_t b);
int8_t shard_i8_sub(int8_t a, int8_t b);
int8_t shard_i8_mul(int8_t a, int8_t b);
int8_t shard_i8_neg(int8_t a);
int8_t shard_i8_div(int8_t a, int8_t b);
int8_t shard_i8_mod(int8_t a, int8_t b);

int16_t shard_i16_add(int16_t a, int16_t b);
int16_t shard_i16_sub(int16_t a, int16_t b);
int16_t shard_i16_mul(int16_t a, int16_t b);
int16_t shard_i16_neg(int16_t a);
int16_t shard_i16_div(int16_t a, int16_t b);
int16_t shard_i16_mod(int16_t a, int16_t b);

int32_t shard_i32_add(int32_t a, int32_t b);
int32_t shard_i32_sub(int32_t a, int32_t b);
int32_t shard_i32_mul(int32_t a, int32_t b);
int32_t shard_i32_neg(int32_t a);
int32_t shard_i32_div(int32_t a, int32_t b);
int32_t shard_i32_mod(int32_t a, int32_t b);

uint8_t shard_u8_add(uint8_t a, uint8_t b);
uint8_t shard_u8_sub(uint8_t a, uint8_t b);
uint8_t shard_u8_mul(uint8_t a, uint8_t b);
uint8_t shard_u8_div(uint8_t a, uint8_t b);
uint8_t shard_u8_mod(uint8_t a, uint8_t b);

uint16_t shard_u16_add(uint16_t a, uint16_t b);
uint16_t shard_u16_sub(uint16_t a, uint16_t b);
uint16_t shard_u16_mul(uint16_t a, uint16_t b);
uint16_t shard_u16_div(uint16_t a, uint16_t b);
uint16_t shard_u16_mod(uint16_t a, uint16_t b);

uint32_t shard_u32_add(uint32_t a, uint32_t b);
uint32_t shard_u32_sub(uint32_t a, uint32_t b);
uint32_t shard_u32_mul(uint32_t a, uint32_t b);
uint32_t shard_u32_div(uint32_t a, uint32_t b);
uint32_t shard_u32_mod(uint32_t a, uint32_t b);

uint64_t shard_u64_add(uint64_t a, uint64_t b);
uint64_t shard_u64_sub(uint64_t a, uint64_t b);
uint64_t shard_u64_mul(uint64_t a, uint64_t b);
uint64_t shard_u64_div(uint64_t a, uint64_t b);
uint64_t shard_u64_mod(uint64_t a, uint64_t b);

bool shard_i64_to_i8(int64_t v, int8_t* out);
bool shard_i64_to_i16(int64_t v, int16_t* out);
bool shard_i64_to_i32(int64_t v, int32_t* out);
bool shard_i64_to_u8(int64_t v, uint8_t* out);
bool shard_i64_to_u16(int64_t v, uint16_t* out);
bool shard_i64_to_u32(int64_t v, uint32_t* out);
bool shard_i64_to_u64(int64_t v, uint64_t* out);

bool shard_u64_to_i8(uint64_t v, int8_t* out);
bool shard_u64_to_i16(uint64_t v, int16_t* out);
bool shard_u64_to_i32(uint64_t v, int32_t* out);
bool shard_u64_to_i64(uint64_t v, int64_t* out);
bool shard_u64_to_u8(uint64_t v, uint8_t* out);
bool shard_u64_to_u16(uint64_t v, uint16_t* out);
bool shard_u64_to_u32(uint64_t v, uint32_t* out);

int8_t shard_wrap_u64_to_i8(uint64_t u);
int16_t shard_wrap_u64_to_i16(uint64_t u);
int32_t shard_wrap_u64_to_i32(uint64_t u);
int64_t shard_wrap_u64_to_i64(uint64_t u);

bool shard_double_to_i64_checked(double v, int64_t* out);
bool shard_double_to_i8_checked(double v, int8_t* out);
bool shard_double_to_i16_checked(double v, int16_t* out);
bool shard_double_to_i32_checked(double v, int32_t* out);
bool shard_double_to_i64_trunc_checked(double v, int64_t* out);
bool shard_double_to_u8_checked(double v, uint8_t* out);
bool shard_double_to_u16_checked(double v, uint16_t* out);
bool shard_double_to_u32_checked(double v, uint32_t* out);
bool shard_double_to_u64_checked(double v, uint64_t* out);
uint64_t shard_double_to_u64_wrap(double v);

int64_t shard_hash_u64(uint64_t v);
ShardString* shard_str_from_uint(uint64_t v);
void shard_sb_append_uint(ShardStringBuilder* sb, uint64_t v);
ShardString* shard_display_uint(uint64_t v);

/* std/math intrinsics */
double shard_math_floor(double x);
double shard_math_ceil(double x);
double shard_math_round(double x);
double shard_math_trunc(double x);
bool shard_math_floor_to_int(double x, int64_t* out);
bool shard_math_ceil_to_int(double x, int64_t* out);
bool shard_math_round_to_int(double x, int64_t* out);
bool shard_math_trunc_to_int(double x, int64_t* out);
int64_t shard_math_min_i64(int64_t a, int64_t b);
double shard_math_min_double(double a, double b);
int64_t shard_math_max_i64(int64_t a, int64_t b);
double shard_math_max_double(double a, double b);
int64_t shard_math_clamp_i64(int64_t v, int64_t min_v, int64_t max_v);
double shard_math_clamp_double(double v, double min_v, double max_v);
int64_t shard_math_abs_i64(int64_t x);
double shard_math_abs_double(double x);
double shard_math_pow(double base_val, double exp_val);
double shard_math_sqrt(double x);

int64_t shard_hash_i64(int64_t v);
int64_t shard_hash_double(double v);
int64_t shard_hash_bool(bool v);
int64_t shard_hash_char(shard_char v);
int64_t shard_hash_combine(int64_t seed, int64_t h);

void shard_panic_set_unwind(bool enabled);
void shard_panic_cstr(const char* msg);
void shard_panic_str(const ShardString* msg);
bool shard_panic_is_pending(void);
bool shard_panic_is_assertion(void);
const ShardString* shard_panic_peek_message(void);
ShardString* shard_panic_take_message(void);
void shard_panic_clear(void);

void shard_test_runner_assert(const ShardString* stmt, const ShardString* msg, bool pass);
void shard_test_runner_fail(const ShardString* msg);
ShardString* shard_test_runner_run_catching_panic(void (*action)(void*), void* env);

void shard_tests_run(const char* name, const char* location, void (*body)(void*), void* env);
int shard_tests_report(void);

ShardString* shard_display_double(double v);
ShardString* shard_display_int(int64_t v);
ShardString* shard_display_bool(bool v);
ShardString* shard_display_char(shard_char v);
ShardString* shard_format_bool_opt(bool has_value, bool value);

/* ============================================================================
 * 5. Concurrency: Thread-Pinned Fibers, Cancellation, Channels, Shared, Threads
 * ============================================================================ */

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

typedef struct ShardFiber ShardFiber;
typedef struct ShardWorker ShardWorker;
typedef struct ShardCancelNode ShardCancelNode;
typedef struct ShardTask ShardTask;
typedef struct ShardTaskScope ShardTaskScope;
typedef struct ShardChannel ShardChannel;
typedef struct ShardShared ShardShared;
typedef struct ShardThreadHandle ShardThreadHandle;
typedef struct ShardSelectState ShardSelectState;

typedef void (*ShardValueDropFn)(void* slot);
typedef void (*ShardValueCopyFn)(const void* src, void* dst, bool atomic_alloc);

/* Per-fiber panic/test state accessors used by shard_rt_io.c */
ShardPanicState* shard_current_panic_state(void);
ShardTestState* shard_current_test_state(void);
void shard_panic_state_clear(ShardPanicState* ps);

/* Global runtime concurrency initialization & console/IO lock */
void shard_conc_init(void);
void shard_conc_io_lock(void);
void shard_conc_io_unlock(void);
void shard_conc_shutdown_thread(void);
int64_t shard_monotonic_ms(void);
int64_t shard_cpu_count(void);

/* Worker & Fiber API */
typedef struct ShardTimerEntry ShardTimerEntry;
typedef void (*ShardTimerCb)(void* arg);

typedef struct ShardCancelWaiter {
    ShardCancelNode* node;
    void (*cb)(void* arg);
    void* arg;
    struct ShardCancelWaiter* prev;
    struct ShardCancelWaiter* next;
} ShardCancelWaiter;

ShardWorker* shard_worker_current(void);
ShardFiber* shard_fiber_current(void);
ShardWorker* shard_fiber_worker(ShardFiber* f);
ShardCancelNode* shard_fiber_task_cancel(ShardFiber* f);
void shard_fiber_set_suspended(ShardFiber* f);
uint64_t shard_worker_rand_u64(ShardWorker* w);
void shard_worker_schedule(ShardWorker* w);
ShardTimerEntry* shard_worker_add_timer(ShardWorker* w, int64_t deadline_ms, ShardTimerCb cb, void* arg);
void shard_worker_cancel_timer(ShardWorker* w, ShardTimerEntry* e);
void shard_cancel_register_waiter(ShardCancelNode* node, ShardCancelWaiter* w, void (*cb)(void*), void* arg);
void shard_cancel_unregister_waiter(ShardCancelNode* node, ShardCancelWaiter* w);
void shard_worker_yield(void);
void shard_worker_wake_fiber(ShardFiber* fiber);
bool shard_sleep_ms(int64_t duration_ms, ShardCancelNode* cap_cancel);
void shard_fiber_mark_dead_and_switch(void);

/* Cancellation API */
ShardCancelNode* shard_cancel_root_node(void);
ShardCancelNode* shard_cancel_node_new(ShardCancelNode* parent);
ShardCancelNode* shard_cancel_node_retain(ShardCancelNode* node);
void shard_cancel_node_release(ShardCancelNode* node);
void shard_cancel_node_cancel(ShardCancelNode* node);
bool shard_cancel_node_is_cancelled(const ShardCancelNode* node);
bool shard_cancel_is_active(const ShardCancelNode* cap_cancel, const ShardCancelNode* task_cancel);
ShardCancelNode* shard_cancel_with_timeout(int64_t timeout_ms, ShardCancelNode* parent);
ShardCancelNode* shard_fiber_active_cancel(void);
ShardCancelNode* shard_fiber_set_active_cancel(ShardCancelNode* node);

struct ShardTaskScope {
    ShardWorker* home_worker;
    ShardCancelNode* cancel_node;
    ShardTaskScope* prev_scope;
    ShardTask** tasks;
    size_t tasks_len;
    size_t tasks_cap;
    size_t active_count;
    bool early_return;
    bool has_panic;
    ShardString* first_panic_msg;
    ShardFiber* join_waiter;
};

/* Structured concurrency: Task & TaskScope */
typedef void (*ShardTaskEntryFn)(void* closure_env, void* result_out);

void shard_scope_init(ShardTaskScope* scope, ShardCancelNode* parent_cancel);
void shard_scope_mark_early_return(void);
void shard_scope_finish(ShardTaskScope* scope, bool force_cancel);
ShardTask* shard_scope_spawn(
    ShardTaskScope* scope,
    size_t result_size,
    void* closure_env,
    ShardTaskEntryFn entry_fn,
    ShardValueDropFn closure_drop,
    ShardValueDropFn result_drop);
void shard_task_await(ShardTask* task, void* result_out, ShardValueCopyFn result_copy);
void shard_task_cancel(ShardTask* task);
bool shard_task_is_done(const ShardTask* task);
void shard_task_retain(ShardTask* task);
void shard_task_release(ShardTask* task);

/* Channels */
ShardChannel* shard_channel_new(
    int64_t capacity,
    size_t elem_size,
    ShardValueDropFn elem_drop,
    ShardValueCopyFn elem_deep_copy);
void shard_channel_mark_shared(ShardChannel* ch);
bool shard_channel_is_shared(const ShardChannel* ch);
void shard_channel_close(ShardChannel* ch);
bool shard_channel_is_closed(ShardChannel* ch);
/* Return codes for send/recv: 0 = ok, 1 = closed, 2 = cancelled */
int32_t shard_channel_send(ShardChannel* ch, void* value_ptr, ShardCancelNode* cap_cancel);
int32_t shard_channel_recv(ShardChannel* ch, void* out_ptr, ShardCancelNode* cap_cancel);
bool shard_channel_try_send(ShardChannel* ch, void* value_ptr);
bool shard_channel_try_recv(ShardChannel* ch, void* out_ptr);

/* Select */
#define SHARD_SELECT_RECV      1
#define SHARD_SELECT_SEND      2
#define SHARD_SELECT_AFTER     3
#define SHARD_SELECT_CANCELLED 4
#define SHARD_SELECT_ELSE      5

typedef struct ShardSelectOp {
    int32_t kind;
    ShardChannel* chan;
    void* value_ptr;
    int64_t duration_ms;
} ShardSelectOp;

int32_t shard_select(ShardSelectOp* ops, int32_t count, ShardCancelNode* cap_cancel);

/* Shared<T> */
ShardShared* shard_shared_new(size_t value_size, const void* copied_value_ptr, ShardValueDropFn value_drop);
const void* shard_shared_data(const ShardShared* shared);

/* Threads */
typedef void (*ShardThreadEntryFn)(void* closure_env, void* result_out);

ShardThreadHandle* shard_thread_spawn(
    size_t result_size,
    void* copied_closure_env,
    ShardThreadEntryFn entry_fn,
    ShardValueDropFn closure_drop,
    ShardValueDropFn result_drop,
    ShardValueCopyFn result_deep_copy);
/* Returns 0 = ok (result copied to out_ptr), 1 = panicked (*panic_msg_out retained) */
int32_t shard_thread_join(ShardThreadHandle* handle, void* out_ptr, ShardString** panic_msg_out);

/* Deep-copy memoization context */
typedef struct ShardDeepCopyEntry {
    const void* src;
    void* dst;
    uint8_t used;
} ShardDeepCopyEntry;

typedef struct ShardDeepCopyCtx {
    ShardDeepCopyEntry* entries;
    size_t cap;
    size_t len;
    bool atomic_alloc;
} ShardDeepCopyCtx;

void shard_deepcopy_init(ShardDeepCopyCtx* ctx, bool atomic_alloc);
void shard_deepcopy_free(ShardDeepCopyCtx* ctx);
void* shard_deepcopy_lookup(const ShardDeepCopyCtx* ctx, const void* src);
void shard_deepcopy_insert(ShardDeepCopyCtx* ctx, const void* src, void* dst);
ShardRcHeader* shard_deepcopy_alloc(size_t size, const ShardTypeInfo* info, bool atomic_alloc);

/* ============================================================================
 * 6. Bytes & ByteBuffer (std/bytes)
 * ============================================================================ */

typedef struct ShardBytesBuf {
    ShardRcHeader header;
    size_t cap;
    uint8_t data[];
} ShardBytesBuf;

typedef struct ShardBytesView {
    ShardRcHeader header;
    ShardBytesBuf* buf;
    size_t offset;
    size_t len;
} ShardBytesView;

typedef struct ShardByteBuffer {
    ShardRcHeader header;
    ShardBytesBuf* buf;
    size_t offset;
    size_t len;
} ShardByteBuffer;

ShardBytesView* shard_bytes_empty(void);
ShardBytesView* shard_bytes_from_raw(const uint8_t* data, size_t len);
ShardBytesView* shard_bytes_from_utf8(const ShardString* value);
ShardBytesView* shard_bytes_from_hex(const ShardString* hex);
ShardBytesView* shard_bytes_concat(ShardBytesView* const* parts, int64_t count);
ShardBytesView* shard_bytes_retain(ShardBytesView* v);
void shard_bytes_release(ShardBytesView* v);

int64_t shard_bytes_length(const ShardBytesView* v);
bool shard_bytes_is_empty(const ShardBytesView* v);
const uint8_t* shard_bytes_data(const ShardBytesView* v);
uint8_t shard_bytes_get(const ShardBytesView* v, int64_t index);
bool shard_bytes_get_or_null(const ShardBytesView* v, int64_t index, uint8_t* out);
ShardBytesView* shard_bytes_slice(const ShardBytesView* v, int64_t from, int64_t to);
ShardBytesView* shard_bytes_slice_from(const ShardBytesView* v, int64_t from);
bool shard_bytes_index_of(const ShardBytesView* v, uint8_t target, int64_t from, int64_t* out);
bool shard_bytes_index_of_bytes(const ShardBytesView* v, const ShardBytesView* needle, int64_t from, int64_t* out);
bool shard_bytes_starts_with(const ShardBytesView* v, const ShardBytesView* prefix);
bool shard_bytes_ends_with(const ShardBytesView* v, const ShardBytesView* suffix);
bool shard_bytes_to_utf8(const ShardBytesView* v, ShardString** out_str, int64_t* out_err_offset);
ShardString* shard_bytes_to_utf8_lossy(const ShardBytesView* v);
ShardString* shard_bytes_to_hex(const ShardBytesView* v);

bool shard_bytes_read_u16_be(const ShardBytesView* v, int64_t offset, uint16_t* out);
bool shard_bytes_read_u32_be(const ShardBytesView* v, int64_t offset, uint32_t* out);
bool shard_bytes_read_u64_be(const ShardBytesView* v, int64_t offset, uint64_t* out);
bool shard_bytes_read_u16_le(const ShardBytesView* v, int64_t offset, uint16_t* out);
bool shard_bytes_read_u32_le(const ShardBytesView* v, int64_t offset, uint32_t* out);
bool shard_bytes_read_u64_le(const ShardBytesView* v, int64_t offset, uint64_t* out);

bool shard_bytes_eq(const ShardBytesView* a, const ShardBytesView* b);
int64_t shard_bytes_hash(const ShardBytesView* v);
int64_t shard_bytes_compare(const ShardBytesView* a, const ShardBytesView* b);
ShardString* shard_bytes_display(const ShardBytesView* v);

ShardByteBuffer* shard_bb_new(int64_t initial_cap);
int64_t shard_bb_length(const ShardByteBuffer* bb);
int64_t shard_bb_capacity(const ShardByteBuffer* bb);
bool shard_bb_is_empty(const ShardByteBuffer* bb);
uint8_t shard_bb_get(const ShardByteBuffer* bb, int64_t index);
bool shard_bb_get_or_null(const ShardByteBuffer* bb, int64_t index, uint8_t* out);
void shard_bb_set(ShardByteBuffer* bb, int64_t index, uint8_t value);
void shard_bb_reserve(ShardByteBuffer* bb, int64_t additional);
void shard_bb_clear(ShardByteBuffer* bb);
void shard_bb_append_byte(ShardByteBuffer* bb, uint8_t value);
void shard_bb_append_bytes(ShardByteBuffer* bb, const ShardBytesView* src);
void shard_bb_append_raw(ShardByteBuffer* bb, const uint8_t* data, size_t len);
void shard_bb_append_utf8(ShardByteBuffer* bb, const ShardString* value);
void shard_bb_append_u16_be(ShardByteBuffer* bb, uint16_t value);
void shard_bb_append_u32_be(ShardByteBuffer* bb, uint32_t value);
void shard_bb_append_u64_be(ShardByteBuffer* bb, uint64_t value);
void shard_bb_append_u16_le(ShardByteBuffer* bb, uint16_t value);
void shard_bb_append_u32_le(ShardByteBuffer* bb, uint32_t value);
void shard_bb_append_u64_le(ShardByteBuffer* bb, uint64_t value);
bool shard_bb_index_of_bytes(const ShardByteBuffer* bb, const ShardBytesView* needle, int64_t from, int64_t* out);
ShardBytesView* shard_bb_drain_prefix(ShardByteBuffer* bb, int64_t count);
ShardBytesView* shard_bb_to_bytes(const ShardByteBuffer* bb);
ShardBytesView* shard_bb_freeze(ShardByteBuffer* bb);

/* ============================================================================
 * 7. Environment (std/env)
 * ============================================================================ */

#define SHARD_OS_LINUX   0
#define SHARD_OS_MACOS   1
#define SHARD_OS_WINDOWS 2
#define SHARD_OS_UNKNOWN 3

#define SHARD_ARCH_X86_64  0
#define SHARD_ARCH_ARM64   1
#define SHARD_ARCH_UNKNOWN 2

void shard_rt_env_init(int argc, char** argv);
int64_t shard_env_args_count(void);
ShardString* shard_env_arg_at(int64_t index);
ShardString* shard_env_program_path(void);
ShardString* shard_env_get(const ShardString* key);
/* Allocates parallel arrays of retained ShardString* keys and values. Caller frees arrays and releases strings. */
void shard_env_all(ShardString*** out_keys, ShardString*** out_vals, int64_t* out_count);
ShardString* shard_env_current_dir(void);
int64_t shard_env_os(void);
int64_t shard_env_arch(void);

/* ============================================================================
 * 8. OS I/O Poller Hooks & Non-Blocking TCP Networking (std/net)
 * ============================================================================ */

#ifdef _WIN32
typedef uintptr_t shard_os_socket_t;
#define SHARD_INVALID_SOCKET ((shard_os_socket_t)(~(uintptr_t)0))
#else
typedef int shard_os_socket_t;
#define SHARD_INVALID_SOCKET (-1)
#endif

#define SHARD_IO_READ  ((uint32_t)1u)
#define SHARD_IO_WRITE ((uint32_t)2u)

typedef void (*ShardIoReadyCb)(uint32_t revents, void* arg);

void shard_worker_io_set(ShardWorker* w, shard_os_socket_t fd, uint32_t event, ShardIoReadyCb cb, void* arg);
void shard_worker_io_clear(ShardWorker* w, shard_os_socket_t fd, uint32_t event);
void shard_worker_io_remove_fd(ShardWorker* w, shard_os_socket_t fd);

typedef struct ShardTcpStream ShardTcpStream;
typedef struct ShardTcpListener ShardTcpListener;

#define SHARD_NET_OK                 0
#define SHARD_NET_ERR_ADDR_IN_USE    1
#define SHARD_NET_ERR_CONN_REFUSED   2
#define SHARD_NET_ERR_CONN_RESET     3
#define SHARD_NET_ERR_BROKEN_PIPE    4
#define SHARD_NET_ERR_TIMED_OUT      5
#define SHARD_NET_ERR_CANCELLED      6
#define SHARD_NET_ERR_HOST_NOT_FOUND 7
#define SHARD_NET_ERR_INVALID_ADDR   8
#define SHARD_NET_ERR_CLOSED         9
#define SHARD_NET_ERR_IO             10

typedef struct ShardNetErrInfo {
    int32_t kind;
    int32_t os_code;
    ShardString* msg;
} ShardNetErrInfo;

void shard_net_err_release(ShardNetErrInfo* err);

int32_t shard_net_listen(const ShardString* host, int64_t port, bool reuse_port, ShardTcpListener** out_listener, ShardNetErrInfo* out_err);
int32_t shard_net_connect(const ShardString* host, int64_t port, ShardCancelNode* cap_cancel, ShardTcpStream** out_stream, ShardNetErrInfo* out_err);
int32_t shard_net_resolve(const ShardString* host, ShardCancelNode* cap_cancel, ShardString*** out_ips, int64_t* out_count, ShardNetErrInfo* out_err);

int32_t shard_tcp_listener_accept(ShardTcpListener* listener, ShardCancelNode* cap_cancel, ShardTcpStream** out_stream, ShardNetErrInfo* out_err);
void shard_tcp_listener_local_addr(ShardTcpListener* listener, ShardString** out_host, int64_t* out_port);
void shard_tcp_listener_close(ShardTcpListener* listener);
bool shard_tcp_listener_is_closed(ShardTcpListener* listener);

int32_t shard_tcp_stream_read(ShardTcpStream* stream, int64_t max_bytes, ShardCancelNode* cap_cancel, ShardBytesView** out_bytes, ShardNetErrInfo* out_err);
int32_t shard_tcp_stream_read_exact(ShardTcpStream* stream, int64_t count, ShardCancelNode* cap_cancel, ShardBytesView** out_bytes, ShardNetErrInfo* out_err);
int32_t shard_tcp_stream_write(ShardTcpStream* stream, const ShardBytesView* data, ShardCancelNode* cap_cancel, int64_t* out_written, ShardNetErrInfo* out_err);
int32_t shard_tcp_stream_write_all(ShardTcpStream* stream, const ShardBytesView* data, ShardCancelNode* cap_cancel, ShardNetErrInfo* out_err);
void shard_tcp_stream_peer_addr(ShardTcpStream* stream, ShardString** out_host, int64_t* out_port);
void shard_tcp_stream_local_addr(ShardTcpStream* stream, ShardString** out_host, int64_t* out_port);
int32_t shard_tcp_stream_set_nodelay(ShardTcpStream* stream, bool enabled, ShardNetErrInfo* out_err);
int32_t shard_tcp_stream_shutdown_write(ShardTcpStream* stream, ShardNetErrInfo* out_err);
void shard_tcp_stream_close(ShardTcpStream* stream);
bool shard_tcp_stream_is_closed(ShardTcpStream* stream);

#ifdef __cplusplus
}
#endif

#endif /* SHARD_RT_H */
