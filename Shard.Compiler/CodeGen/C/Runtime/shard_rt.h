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
    int64_t strong_rc;
    int64_t weak_rc;
    uint8_t flags;
    const ShardTypeInfo* type_info;
};

#define SHARD_ALLOC(T, info) ((T*)shard_alloc(sizeof(T), (info)))
#define SHARD_RC_OF(ptr) ((ShardRcHeader*)(ptr))
#define SHARD_RETAIN(ptr) shard_retain(SHARD_RC_OF(ptr))
#define SHARD_RELEASE(ptr) shard_release(SHARD_RC_OF(ptr))

ShardRcHeader* shard_alloc(size_t size, const ShardTypeInfo* info);
void shard_retain(ShardRcHeader* obj);
void shard_release(ShardRcHeader* obj);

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
 * 3. Strings (UTF-8, atomic RC for dynamic strings, immortal literals)
 * ============================================================================ */

typedef struct ShardString {
    _Atomic int64_t ref_count;
    size_t byte_len;
    size_t char_len;
    uint8_t is_ascii;
    uint8_t is_immortal;
    const char* bytes;
} ShardString;

#define SHARD_STR_LIT(lit) \
    { (int64_t)1, (sizeof(lit) - 1u), (sizeof(lit) - 1u), 1u, 1u, (lit) }

ShardString* shard_str_empty(void);
ShardString* shard_str_from_utf8(const char* bytes, size_t byte_len);
ShardString* shard_str_from_cstr(const char* cstr);
ShardString* shard_str_from_literal(const char* s, size_t byte_len);
ShardString* shard_str_retain(ShardString* s);
void shard_str_release(ShardString* s);
size_t shard_str_live_count(void);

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

#ifdef __cplusplus
}
#endif

#endif /* SHARD_RT_H */
