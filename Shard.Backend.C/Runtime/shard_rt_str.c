#include "shard_rt.h"

#include <errno.h>
#include <limits.h>
#include <locale.h>
#include <math.h>

static _Atomic size_t shard_str_impl_live_count = 0;
static ShardString shard_str_impl_empty_val = SHARD_STR_LIT("");

static void shard_str_impl_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

static size_t shard_str_impl_decode_one(
    const char* s,
    size_t len,
    size_t pos,
    shard_char* out_cp) {
    unsigned char b0 = (unsigned char)s[pos];
    if (b0 < 0x80u) {
        *out_cp = (shard_char)b0;
        return 1u;
    }
    if ((b0 & 0xE0u) == 0xC0u && pos + 1u < len) {
        unsigned char b1 = (unsigned char)s[pos + 1u];
        if ((b1 & 0xC0u) == 0x80u) {
            uint32_t cp = (((uint32_t)(b0 & 0x1Fu)) << 6) | (uint32_t)(b1 & 0x3Fu);
            if (cp >= 0x80u) {
                *out_cp = cp;
                return 2u;
            }
        }
    } else if ((b0 & 0xF0u) == 0xE0u && pos + 2u < len) {
        unsigned char b1 = (unsigned char)s[pos + 1u];
        unsigned char b2 = (unsigned char)s[pos + 2u];
        if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u) {
            uint32_t cp = (((uint32_t)(b0 & 0x0Fu)) << 12) |
                          (((uint32_t)(b1 & 0x3Fu)) << 6) |
                          (uint32_t)(b2 & 0x3Fu);
            if (cp >= 0x800u && (cp < 0xD800u || cp > 0xDFFFu)) {
                *out_cp = cp;
                return 3u;
            }
        }
    } else if ((b0 & 0xF8u) == 0xF0u && pos + 3u < len) {
        unsigned char b1 = (unsigned char)s[pos + 1u];
        unsigned char b2 = (unsigned char)s[pos + 2u];
        unsigned char b3 = (unsigned char)s[pos + 3u];
        if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u && (b3 & 0xC0u) == 0x80u) {
            uint32_t cp = (((uint32_t)(b0 & 0x07u)) << 18) |
                          (((uint32_t)(b1 & 0x3Fu)) << 12) |
                          (((uint32_t)(b2 & 0x3Fu)) << 6) |
                          (uint32_t)(b3 & 0x3Fu);
            if (cp >= 0x10000u && cp <= 0x10FFFFu) {
                *out_cp = cp;
                return 4u;
            }
        }
    }
    *out_cp = 0xFFFDu;
    return 1u;
}

static size_t shard_str_impl_encode_one(shard_char cp, char out[4]) {
    if (cp > 0x10FFFFu || (cp >= 0xD800u && cp <= 0xDFFFu)) {
        cp = 0xFFFDu;
    }
    if (cp < 0x80u) {
        out[0] = (char)cp;
        return 1u;
    }
    if (cp < 0x800u) {
        out[0] = (char)(0xC0u | (cp >> 6));
        out[1] = (char)(0x80u | (cp & 0x3Fu));
        return 2u;
    }
    if (cp < 0x10000u) {
        out[0] = (char)(0xE0u | (cp >> 12));
        out[1] = (char)(0x80u | ((cp >> 6) & 0x3Fu));
        out[2] = (char)(0x80u | (cp & 0x3Fu));
        return 3u;
    }
    out[0] = (char)(0xF0u | (cp >> 18));
    out[1] = (char)(0x80u | ((cp >> 12) & 0x3Fu));
    out[2] = (char)(0x80u | ((cp >> 6) & 0x3Fu));
    out[3] = (char)(0x80u | (cp & 0x3Fu));
    return 4u;
}

static void shard_str_impl_measure(
    const char* bytes,
    size_t byte_len,
    size_t* out_char_len,
    uint8_t* out_is_ascii) {
    uint8_t is_ascii = 1u;
    size_t chars = 0u;
    size_t pos = 0u;
    while (pos < byte_len) {
        unsigned char b = (unsigned char)bytes[pos];
        if (b < 0x80u) {
            pos++;
            chars++;
        } else {
            is_ascii = 0u;
            shard_char cp = 0u;
            pos += shard_str_impl_decode_one(bytes, byte_len, pos, &cp);
            chars++;
        }
    }
    *out_char_len = chars;
    *out_is_ascii = is_ascii;
}

static size_t shard_str_impl_cp_to_byte(const ShardString* s, size_t cp_idx) {
    if (s->is_ascii != 0u) {
        return cp_idx;
    }
    size_t pos = 0u;
    size_t cp_pos = 0u;
    while (pos < s->byte_len && cp_pos < cp_idx) {
        shard_char cp = 0u;
        pos += shard_str_impl_decode_one(s->bytes, s->byte_len, pos, &cp);
        cp_pos++;
    }
    return pos;
}

static size_t shard_str_impl_byte_to_cp(const ShardString* s, size_t target_byte) {
    if (s->is_ascii != 0u) {
        return target_byte;
    }
    size_t pos = 0u;
    size_t cp_pos = 0u;
    while (pos < s->byte_len && pos < target_byte) {
        shard_char cp = 0u;
        pos += shard_str_impl_decode_one(s->bytes, s->byte_len, pos, &cp);
        cp_pos++;
    }
    return cp_pos;
}

static void shard_str_impl_drop(ShardRcHeader* obj, bool release_children) {
    (void)obj;
    (void)release_children;
    atomic_fetch_sub_explicit(&shard_str_impl_live_count, 1u, memory_order_relaxed);
}

static const ShardTypeInfo shard_str_type_info = {
    "string",
    0u,
    NULL,
    shard_str_impl_drop
};

static ShardString* shard_str_impl_alloc_obj(
    size_t extra_bytes,
    size_t byte_len,
    size_t char_len,
    uint8_t is_ascii,
    const char* bytes) {
    if (extra_bytes > ((size_t)-1) - sizeof(ShardString)) {
        shard_str_impl_oom();
    }
    ShardString* s = (ShardString*)shard_alloc_atomic(sizeof(ShardString) + extra_bytes, &shard_str_type_info);
    s->byte_len = byte_len;
    s->char_len = char_len;
    s->is_ascii = is_ascii;
    s->bytes = bytes;
    atomic_fetch_add_explicit(&shard_str_impl_live_count, 1u, memory_order_relaxed);
    return s;
}

static ShardString* shard_str_impl_alloc_copy(const char* bytes, size_t byte_len) {
    if (byte_len == 0u) {
        return shard_str_empty();
    }
    if (byte_len > ((size_t)-1) - sizeof(ShardString) - 1u) {
        shard_str_impl_oom();
    }
    ShardString* s = shard_str_impl_alloc_obj(byte_len + 1u, byte_len, 0u, 1u, NULL);
    char* dst = (char*)(s + 1);
    memcpy(dst, bytes, byte_len);
    dst[byte_len] = '\0';

    size_t char_len = 0u;
    uint8_t is_ascii = 1u;
    shard_str_impl_measure(dst, byte_len, &char_len, &is_ascii);

    s->char_len = char_len;
    s->is_ascii = is_ascii;
    s->bytes = dst;
    return s;
}

static bool shard_str_impl_is_utf8_boundary(const char* bytes, size_t len, size_t pos) {
    if (pos == 0u || pos == len) {
        return true;
    }
    if (pos > len) {
        return false;
    }
    unsigned char b = (unsigned char)bytes[pos];
    if ((b & 0xC0u) != 0x80u) {
        return true;
    }
    size_t back = pos - 1u;
    size_t limit = pos > 3u ? pos - 3u : 0u;
    while (back > limit && (((unsigned char)bytes[back]) & 0xC0u) == 0x80u) {
        back--;
    }
    shard_char cp = 0u;
    size_t adv = shard_str_impl_decode_one(bytes, len, back, &cp);
    return back + adv <= pos;
}

static size_t shard_str_impl_decode_prev(
    const char* bytes,
    size_t min_start,
    size_t end,
    shard_char* out_cp) {
    size_t prev = end - 1u;
    size_t limit = end > 4u ? end - 4u : 0u;
    if (limit < min_start) {
        limit = min_start;
    }
    while (prev > limit && (((unsigned char)bytes[prev]) & 0xC0u) == 0x80u) {
        prev--;
    }
    shard_char cp = 0u;
    size_t adv = shard_str_impl_decode_one(bytes, end, prev, &cp);
    if (prev + adv != end) {
        prev = end - 1u;
        cp = 0xFFFDu;
    }
    if (out_cp) {
        *out_cp = cp;
    }
    return prev;
}

ShardString* shard_str_empty(void) {
    return &shard_str_impl_empty_val;
}

ShardString* shard_str_from_utf8(const char* bytes, size_t byte_len) {
    if (!bytes || byte_len == 0u) {
        return shard_str_empty();
    }
    return shard_str_impl_alloc_copy(bytes, byte_len);
}

ShardString* shard_str_from_cstr(const char* cstr) {
    if (!cstr || cstr[0] == '\0') {
        return shard_str_empty();
    }
    return shard_str_impl_alloc_copy(cstr, strlen(cstr));
}

ShardString* shard_str_from_literal(const char* s, size_t byte_len) {
    if (!s || byte_len == 0u) {
        return shard_str_empty();
    }
    size_t char_len = 0u;
    uint8_t is_ascii = 1u;
    shard_str_impl_measure(s, byte_len, &char_len, &is_ascii);
    return shard_str_impl_alloc_obj(0u, byte_len, char_len, is_ascii, s);
}

ShardString* shard_str_retain(ShardString* s) {
    shard_retain((ShardRcHeader*)s);
    return s;
}

void shard_str_release(ShardString* s) {
    shard_release((ShardRcHeader*)s);
}

size_t shard_str_live_count(void) {
    return atomic_load_explicit(&shard_str_impl_live_count, memory_order_relaxed);
}

size_t shard_str_byte_len(const ShardString* s) {
    return s ? s->byte_len : 0u;
}

const char* shard_str_bytes(const ShardString* s) {
    return (s && s->bytes) ? s->bytes : "";
}

bool shard_str_is_ascii(const ShardString* s) {
    return !s || s->is_ascii != 0u;
}

uint8_t shard_str_byte_at(const ShardString* s, int64_t byte_index) {
    uint8_t b = 0u;
    if (!shard_str_byte_at_or_null(s, byte_index, &b)) {
        shard_panic_cstr("string byte index out of bounds");
        return 0u;
    }
    return b;
}

bool shard_str_byte_at_or_null(const ShardString* s, int64_t byte_index, uint8_t* out) {
    if (!s || byte_index < 0 || (size_t)byte_index >= s->byte_len) {
        return false;
    }
    if (out) {
        *out = (uint8_t)(unsigned char)s->bytes[byte_index];
    }
    return true;
}

ShardString* shard_str_slice_bytes(const ShardString* s, int64_t start_byte, int64_t end_byte) {
    if (!s || start_byte < 0 || end_byte < start_byte || (size_t)end_byte > s->byte_len) {
        shard_panic_cstr("string byte slice range out of bounds");
        return shard_str_empty();
    }
    size_t start = (size_t)start_byte;
    size_t end = (size_t)end_byte;
    if (s->is_ascii == 0u &&
        (!shard_str_impl_is_utf8_boundary(s->bytes, s->byte_len, start) ||
         !shard_str_impl_is_utf8_boundary(s->bytes, s->byte_len, end))) {
        shard_panic_cstr("string byte slice is not on a UTF-8 character boundary");
        return shard_str_empty();
    }
    if (start == end) {
        return shard_str_empty();
    }
    return shard_str_impl_alloc_copy(s->bytes + start, end - start);
}

size_t shard_utf8_decode_one(const char* bytes, size_t byte_len, size_t pos, shard_char* out_cp) {
    if (!bytes || pos >= byte_len) {
        if (out_cp) {
            *out_cp = 0u;
        }
        return 0u;
    }
    shard_char cp = 0u;
    size_t adv = shard_str_impl_decode_one(bytes, byte_len, pos, &cp);
    if (out_cp) {
        *out_cp = cp;
    }
    return adv;
}

ShardStrCursor shard_str_cursor_new(const ShardString* s) {
    ShardStrCursor cur = { s, 0u, 0u };
    return cur;
}

ShardStrCursor shard_str_cursor_at_byte(const ShardString* s, size_t byte_pos) {
    if (!s) {
        if (byte_pos != 0u) {
            shard_panic_cstr("string cursor byte index out of bounds");
        }
        ShardStrCursor empty = { NULL, 0u, 0u };
        return empty;
    }
    if (byte_pos > s->byte_len) {
        shard_panic_cstr("string cursor byte index out of bounds");
        ShardStrCursor end_cur = { s, s->byte_len, s->char_len };
        return end_cur;
    }
    if (s->is_ascii == 0u && !shard_str_impl_is_utf8_boundary(s->bytes, s->byte_len, byte_pos)) {
        shard_panic_cstr("string cursor byte index is not on a UTF-8 character boundary");
        ShardStrCursor zero_cur = { s, 0u, 0u };
        return zero_cur;
    }
    ShardStrCursor cur = { s, byte_pos, shard_str_impl_byte_to_cp(s, byte_pos) };
    return cur;
}

bool shard_str_cursor_has_next(const ShardStrCursor* cur) {
    return cur != NULL && cur->str != NULL && cur->byte_pos < cur->str->byte_len;
}

bool shard_str_cursor_peek(const ShardStrCursor* cur, shard_char* out_cp) {
    if (!shard_str_cursor_has_next(cur)) {
        return false;
    }
    const ShardString* s = cur->str;
    shard_char cp = 0u;
    if (s->is_ascii != 0u) {
        cp = (shard_char)(unsigned char)s->bytes[cur->byte_pos];
    } else {
        (void)shard_str_impl_decode_one(s->bytes, s->byte_len, cur->byte_pos, &cp);
    }
    if (out_cp) {
        *out_cp = cp;
    }
    return true;
}

bool shard_str_cursor_next(ShardStrCursor* cur, shard_char* out_cp) {
    if (!shard_str_cursor_has_next(cur)) {
        return false;
    }
    const ShardString* s = cur->str;
    shard_char cp = 0u;
    if (s->is_ascii != 0u) {
        cp = (shard_char)(unsigned char)s->bytes[cur->byte_pos++];
    } else {
        size_t adv = shard_str_impl_decode_one(s->bytes, s->byte_len, cur->byte_pos, &cp);
        cur->byte_pos += adv;
    }
    cur->char_pos++;
    if (out_cp) {
        *out_cp = cp;
    }
    return true;
}

bool shard_str_cursor_prev(ShardStrCursor* cur, shard_char* out_cp) {
    if (!cur || !cur->str || cur->byte_pos == 0u) {
        return false;
    }
    const ShardString* s = cur->str;
    shard_char cp = 0u;
    if (s->is_ascii != 0u) {
        cur->byte_pos--;
        cp = (shard_char)(unsigned char)s->bytes[cur->byte_pos];
    } else {
        cur->byte_pos = shard_str_impl_decode_prev(s->bytes, 0u, cur->byte_pos, &cp);
    }
    if (cur->char_pos > 0u) {
        cur->char_pos--;
    }
    if (out_cp) {
        *out_cp = cp;
    }
    return true;
}

size_t shard_str_cursor_byte_pos(const ShardStrCursor* cur) {
    return cur ? cur->byte_pos : 0u;
}

size_t shard_str_cursor_char_pos(const ShardStrCursor* cur) {
    return cur ? cur->char_pos : 0u;
}

static size_t shard_str_impl_format_double_buf(double v, char* out, size_t out_cap);

ShardString* shard_str_from_int(int64_t v) {
    char buf[32];
    int neg = v < 0;
    uint64_t mag = neg ? (UINT64_C(0) - (uint64_t)v) : (uint64_t)v;
    size_t pos = sizeof(buf);
    buf[--pos] = '\0';
    do {
        buf[--pos] = (char)('0' + (mag % 10u));
        mag /= 10u;
    } while (mag != 0u);
    if (neg) {
        buf[--pos] = '-';
    }
    return shard_str_impl_alloc_copy(&buf[pos], (sizeof(buf) - 1u) - pos);
}

static void shard_str_impl_normalize_decimal(const char* src, char* dst, size_t dst_cap) {
    const struct lconv* lc = localeconv();
    const char* dp = (lc && lc->decimal_point && lc->decimal_point[0] != '\0') ? lc->decimal_point : ".";
    size_t dp_len = strlen(dp);
    size_t i = 0u;
    size_t j = 0u;
    while (src[i] != '\0' && j + 1u < dst_cap) {
        if (dp_len == 1u) {
            dst[j++] = (src[i] == dp[0]) ? '.' : src[i];
            i++;
        } else if (strncmp(&src[i], dp, dp_len) == 0) {
            dst[j++] = '.';
            i += dp_len;
        } else {
            dst[j++] = src[i++];
        }
    }
    dst[j] = '\0';
}

static bool shard_str_impl_parse_double_span(const char* bytes, size_t len, double* out) {
    size_t start = 0u;
    size_t end = len;
    while (start < end) {
        shard_char cp = 0u;
        size_t adv = shard_str_impl_decode_one(bytes, end, start, &cp);
        if (!shard_unicode_is_whitespace(cp)) {
            break;
        }
        start += adv;
    }
    while (end > start) {
        shard_char cp = 0u;
        size_t prev = shard_str_impl_decode_prev(bytes, start, end, &cp);
        if (!shard_unicode_is_whitespace(cp)) {
            break;
        }
        end = prev;
    }

    size_t n = end - start;
    if (n == 0u) {
        return false;
    }
    const char* p = bytes + start;

    size_t idx = 0u;
    bool neg = false;
    if (p[idx] == '+' || p[idx] == '-') {
        neg = (p[idx] == '-');
        idx++;
        if (idx == n) {
            return false;
        }
    }

    size_t rem = n - idx;
    if (rem == 3u &&
        (p[idx] == 'N' || p[idx] == 'n') &&
        (p[idx + 1u] == 'A' || p[idx + 1u] == 'a') &&
        (p[idx + 2u] == 'N' || p[idx + 2u] == 'n')) {
        if (out) {
            *out = (double)NAN;
        }
        return true;
    }
    if (rem == 8u &&
        (p[idx] == 'I' || p[idx] == 'i') &&
        (p[idx + 1u] == 'N' || p[idx + 1u] == 'n') &&
        (p[idx + 2u] == 'F' || p[idx + 2u] == 'f') &&
        (p[idx + 3u] == 'I' || p[idx + 3u] == 'i') &&
        (p[idx + 4u] == 'N' || p[idx + 4u] == 'n') &&
        (p[idx + 5u] == 'I' || p[idx + 5u] == 'i') &&
        (p[idx + 6u] == 'T' || p[idx + 6u] == 't') &&
        (p[idx + 7u] == 'Y' || p[idx + 7u] == 'y')) {
        if (out) {
            *out = neg ? -(double)INFINITY : (double)INFINITY;
        }
        return true;
    }

    size_t num_start = idx;
    size_t digits = 0u;
    while (idx < n && p[idx] >= '0' && p[idx] <= '9') {
        digits++;
        idx++;
    }
    size_t dot_pos = (size_t)-1;
    if (idx < n && p[idx] == '.') {
        dot_pos = idx;
        idx++;
        while (idx < n && p[idx] >= '0' && p[idx] <= '9') {
            digits++;
            idx++;
        }
    }
    if (digits == 0u) {
        return false;
    }
    if (idx < n && (p[idx] == 'e' || p[idx] == 'E')) {
        idx++;
        if (idx < n && (p[idx] == '+' || p[idx] == '-')) {
            idx++;
        }
        size_t exp_digits = 0u;
        while (idx < n && p[idx] >= '0' && p[idx] <= '9') {
            exp_digits++;
            idx++;
        }
        if (exp_digits == 0u) {
            return false;
        }
    }
    if (idx != n) {
        return false;
    }

    const struct lconv* lc = localeconv();
    const char* dp = (lc && lc->decimal_point && lc->decimal_point[0] != '\0') ? lc->decimal_point : ".";
    size_t dp_len = strlen(dp);

    size_t body_start = (num_start > 0u) ? (num_start - 1u) : 0u;
    size_t body_len = n - body_start;
    size_t conv_cap = body_len + dp_len + 2u;
    char stack_buf[128];
    char* conv = (conv_cap <= sizeof(stack_buf)) ? stack_buf : (char*)malloc(conv_cap);
    if (!conv) {
        shard_str_impl_oom();
    }

    size_t out_pos = 0u;
    for (size_t k = body_start; k < n; k++) {
        if (k == dot_pos) {
            memcpy(conv + out_pos, dp, dp_len);
            out_pos += dp_len;
        } else {
            conv[out_pos++] = p[k];
        }
    }
    conv[out_pos] = '\0';

    errno = 0;
    char* end_ptr = NULL;
    double val = strtod(conv, &end_ptr);
    bool ok = (end_ptr == conv + out_pos) && !(errno == ERANGE && isinf(val));
    if (conv != stack_buf) {
        free(conv);
    }
    if (!ok) {
        return false;
    }
    if (out) {
        *out = val;
    }
    return true;
}

static size_t shard_str_impl_format_double_buf(double v, char* out, size_t out_cap) {
    if (isnan(v)) {
        const char* nan_s = "NaN";
        memcpy(out, nan_s, 4u);
        return 3u;
    }
    if (isinf(v)) {
        const char* inf_s = signbit(v) ? "-Infinity" : "Infinity";
        size_t len = strlen(inf_s);
        memcpy(out, inf_s, len + 1u);
        return len;
    }
    char raw[96];
    snprintf(raw, sizeof(raw), "%.15g", v);
    shard_str_impl_normalize_decimal(raw, out, out_cap);

    double round_trip = 0.0;
    if (v != 0.0 && (!shard_str_impl_parse_double_span(out, strlen(out), &round_trip) || round_trip != v)) {
        snprintf(raw, sizeof(raw), "%.17g", v);
        shard_str_impl_normalize_decimal(raw, out, out_cap);
    }
    return strlen(out);
}

ShardString* shard_str_from_double(double v) {
    char buf[128];
    size_t len = shard_str_impl_format_double_buf(v, buf, sizeof(buf));
    return shard_str_impl_alloc_copy(buf, len);
}

ShardString* shard_str_from_bool(bool v) {
    return shard_str_impl_alloc_copy(v ? "true" : "false", v ? 4u : 5u);
}

ShardString* shard_str_from_char(shard_char cp) {
    char buf[4];
    size_t len = shard_str_impl_encode_one(cp, buf);
    return shard_str_impl_alloc_copy(buf, len);
}

ShardString* shard_str_char_repeated(shard_char cp, int64_t times) {
    if (times < 0) {
        shard_panic_cstr("String::charRepeated count must be non-negative");
        return shard_str_empty();
    }
    if (times == 0) {
        return shard_str_empty();
    }
    char enc[4];
    size_t enc_len = shard_str_impl_encode_one(cp, enc);
    size_t count = (size_t)times;
    if (count > ((size_t)-1) / enc_len) {
        shard_str_impl_oom();
    }
    size_t total = count * enc_len;
    if (total > ((size_t)-1) - sizeof(ShardString) - 1u) {
        shard_str_impl_oom();
    }
    ShardString* s = shard_str_impl_alloc_obj(total + 1u, total, count, (enc_len == 1u) ? 1u : 0u, NULL);
    char* dst = (char*)(s + 1);
    if (enc_len == 1u) {
        memset(dst, (unsigned char)enc[0], count);
    } else {
        for (size_t i = 0u; i < count; i++) {
            memcpy(dst + i * enc_len, enc, enc_len);
        }
    }
    dst[total] = '\0';
    s->bytes = dst;
    return s;
}

ShardString* shard_str_from_chars(const shard_char* chars, int64_t count) {
    if (count < 0) {
        shard_panic_cstr("String::fromChars count must be non-negative");
        return shard_str_empty();
    }
    if (!chars || count == 0) {
        return shard_str_empty();
    }
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    for (int64_t i = 0; i < count; i++) {
        shard_sb_append_char(&sb, chars[i]);
    }
    return shard_sb_finish(&sb);
}

static void shard_str_impl_trim_span(
    const ShardString* s,
    bool trim_left,
    bool trim_right,
    size_t* out_start,
    size_t* out_end) {
    size_t start = 0u;
    size_t end = s->byte_len;
    if (trim_left) {
        while (start < end) {
            shard_char cp = 0u;
            size_t adv = shard_str_impl_decode_one(s->bytes, end, start, &cp);
            if (!shard_unicode_is_whitespace(cp)) {
                break;
            }
            start += adv;
        }
    }
    if (trim_right) {
        while (end > start) {
            shard_char cp = 0u;
            size_t prev = shard_str_impl_decode_prev(s->bytes, start, end, &cp);
            if (!shard_unicode_is_whitespace(cp)) {
                break;
            }
            end = prev;
        }
    }
    *out_start = start;
    *out_end = end;
}

bool shard_str_parse_int(const ShardString* s, int64_t* out) {
    if (!s) {
        return false;
    }
    size_t start = 0u;
    size_t end = 0u;
    shard_str_impl_trim_span(s, true, true, &start, &end);
    if (start == end) {
        return false;
    }
    size_t idx = start;
    bool neg = false;
    if (s->bytes[idx] == '+' || s->bytes[idx] == '-') {
        neg = (s->bytes[idx] == '-');
        idx++;
        if (idx == end) {
            return false;
        }
    }
    uint64_t limit = neg ? ((uint64_t)INT64_MAX + UINT64_C(1)) : (uint64_t)INT64_MAX;
    uint64_t acc = 0u;
    while (idx < end) {
        char ch = s->bytes[idx];
        if (ch < '0' || ch > '9') {
            return false;
        }
        uint64_t digit = (uint64_t)(ch - '0');
        if (acc > (limit - digit) / 10u) {
            return false;
        }
        acc = acc * 10u + digit;
        idx++;
    }
    if (out) {
        *out = neg ? (int64_t)(UINT64_C(0) - acc) : (int64_t)acc;
    }
    return true;
}

bool shard_str_parse_double(const ShardString* s, double* out) {
    if (!s) {
        return false;
    }
    return shard_str_impl_parse_double_span(s->bytes, s->byte_len, out);
}

static char shard_str_impl_ascii_lower(char c) {
    return (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
}

bool shard_str_parse_bool(const ShardString* s, bool* out) {
    if (!s) {
        return false;
    }
    size_t start = 0u;
    size_t end = 0u;
    shard_str_impl_trim_span(s, true, true, &start, &end);
    size_t n = end - start;
    const char* p = s->bytes + start;
    if (n == 4u &&
        shard_str_impl_ascii_lower(p[0]) == 't' &&
        shard_str_impl_ascii_lower(p[1]) == 'r' &&
        shard_str_impl_ascii_lower(p[2]) == 'u' &&
        shard_str_impl_ascii_lower(p[3]) == 'e') {
        if (out) {
            *out = true;
        }
        return true;
    }
    if (n == 5u &&
        shard_str_impl_ascii_lower(p[0]) == 'f' &&
        shard_str_impl_ascii_lower(p[1]) == 'a' &&
        shard_str_impl_ascii_lower(p[2]) == 'l' &&
        shard_str_impl_ascii_lower(p[3]) == 's' &&
        shard_str_impl_ascii_lower(p[4]) == 'e') {
        if (out) {
            *out = false;
        }
        return true;
    }
    return false;
}

bool shard_str_eq(const ShardString* a, const ShardString* b) {
    if (a == b) {
        return true;
    }
    if (!a || !b || a->byte_len != b->byte_len) {
        return false;
    }
    return a->byte_len == 0u || memcmp(a->bytes, b->bytes, a->byte_len) == 0;
}

int64_t shard_str_hash(const ShardString* s) {
    if (!s) {
        return 0;
    }
    uint64_t h = UINT64_C(14695981039346656037);
    for (size_t i = 0u; i < s->byte_len; i++) {
        h ^= (uint64_t)(unsigned char)s->bytes[i];
        h *= UINT64_C(1099511628211);
    }
    return (int64_t)h;
}

int64_t shard_str_compare(const ShardString* a, const ShardString* b) {
    if (a == b) {
        return 0;
    }
    if (!a) {
        return -1;
    }
    if (!b) {
        return 1;
    }
    size_t min_len = a->byte_len < b->byte_len ? a->byte_len : b->byte_len;
    if (min_len > 0u) {
        int cmp = memcmp(a->bytes, b->bytes, min_len);
        if (cmp != 0) {
            return cmp < 0 ? -1 : 1;
        }
    }
    if (a->byte_len < b->byte_len) {
        return -1;
    }
    if (a->byte_len > b->byte_len) {
        return 1;
    }
    return 0;
}

bool shard_str_equals_ignore_case(const ShardString* a, const ShardString* b) {
    if (a == b) {
        return true;
    }
    if (!a || !b) {
        return false;
    }
    if (a->is_ascii != 0u && b->is_ascii != 0u) {
        if (a->byte_len != b->byte_len) {
            return false;
        }
        for (size_t i = 0u; i < a->byte_len; i++) {
            if (shard_str_impl_ascii_lower(a->bytes[i]) != shard_str_impl_ascii_lower(b->bytes[i])) {
                return false;
            }
        }
        return true;
    }
    size_t pa = 0u;
    size_t pb = 0u;
    while (pa < a->byte_len && pb < b->byte_len) {
        shard_char ca = 0u;
        shard_char cb = 0u;
        pa += shard_str_impl_decode_one(a->bytes, a->byte_len, pa, &ca);
        pb += shard_str_impl_decode_one(b->bytes, b->byte_len, pb, &cb);
        if (shard_unicode_to_lower(ca) != shard_unicode_to_lower(cb)) {
            return false;
        }
    }
    return pa == a->byte_len && pb == b->byte_len;
}

ShardString* shard_str_concat2(const ShardString* a, const ShardString* b) {
    size_t alen = a ? a->byte_len : 0u;
    size_t blen = b ? b->byte_len : 0u;
    if (alen == 0u) {
        return b ? shard_str_retain((ShardString*)b) : shard_str_empty();
    }
    if (blen == 0u) {
        return shard_str_retain((ShardString*)a);
    }
    if (alen > ((size_t)-1) - blen || alen + blen > ((size_t)-1) - sizeof(ShardString) - 1u) {
        shard_str_impl_oom();
    }
    size_t total = alen + blen;
    ShardString* s = shard_str_impl_alloc_obj(
        total + 1u,
        total,
        a->char_len + b->char_len,
        (uint8_t)((a->is_ascii != 0u && b->is_ascii != 0u) ? 1u : 0u),
        NULL);
    char* dst = (char*)(s + 1);
    memcpy(dst, a->bytes, alen);
    memcpy(dst + alen, b->bytes, blen);
    dst[total] = '\0';
    s->bytes = dst;
    return s;
}

ShardString* shard_str_join(const ShardString* sep, ShardString* const* parts, int64_t count) {
    if (!parts || count <= 0) {
        return shard_str_empty();
    }
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    for (int64_t i = 0; i < count; i++) {
        if (i > 0 && sep) {
            shard_sb_append_str(&sb, sep);
        }
        if (parts[i]) {
            shard_sb_append_str(&sb, parts[i]);
        }
    }
    return shard_sb_finish(&sb);
}

ShardString* shard_str_concat_many(ShardString* const* parts, int64_t count) {
    return shard_str_join(NULL, parts, count);
}

bool shard_str_is_null_or_empty(const ShardString* s) {
    return !s || s->byte_len == 0u;
}

bool shard_str_is_null_or_blank(const ShardString* s) {
    return !s || shard_str_is_blank(s);
}

int64_t shard_str_length(const ShardString* s) {
    return s ? (int64_t)s->char_len : 0;
}

bool shard_str_is_empty(const ShardString* s) {
    return !s || s->byte_len == 0u;
}

bool shard_str_is_blank(const ShardString* s) {
    if (!s || s->byte_len == 0u) {
        return true;
    }
    if (s->is_ascii != 0u) {
        for (size_t i = 0u; i < s->byte_len; i++) {
            unsigned char b = (unsigned char)s->bytes[i];
            if (!(b == 0x20u || (b >= 0x09u && b <= 0x0Du))) {
                return false;
            }
        }
        return true;
    }
    size_t pos = 0u;
    while (pos < s->byte_len) {
        shard_char cp = 0u;
        pos += shard_str_impl_decode_one(s->bytes, s->byte_len, pos, &cp);
        if (!shard_unicode_is_whitespace(cp)) {
            return false;
        }
    }
    return true;
}

shard_char shard_str_char_at(const ShardString* s, int64_t index) {
    shard_char cp = 0u;
    if (!shard_str_char_at_or_null(s, index, &cp)) {
        shard_panic_cstr("string index out of bounds");
        return 0u;
    }
    return cp;
}

bool shard_str_char_at_or_null(const ShardString* s, int64_t index, shard_char* out) {
    if (!s || index < 0 || (size_t)index >= s->char_len) {
        return false;
    }
    if (s->is_ascii != 0u) {
        if (out) {
            *out = (shard_char)(unsigned char)s->bytes[index];
        }
        return true;
    }
    size_t byte_off = shard_str_impl_cp_to_byte(s, (size_t)index);
    shard_char cp = 0u;
    shard_str_impl_decode_one(s->bytes, s->byte_len, byte_off, &cp);
    if (out) {
        *out = cp;
    }
    return true;
}

shard_char* shard_str_to_chars(const ShardString* s, int64_t* out_len) {
    if (!s || s->char_len == 0u) {
        if (out_len) {
            *out_len = 0;
        }
        return NULL;
    }
    if (s->char_len > ((size_t)-1) / sizeof(shard_char)) {
        shard_str_impl_oom();
    }
    shard_char* arr = (shard_char*)malloc(s->char_len * sizeof(shard_char));
    if (!arr) {
        shard_str_impl_oom();
    }
    if (s->is_ascii != 0u) {
        for (size_t i = 0u; i < s->byte_len; i++) {
            arr[i] = (shard_char)(unsigned char)s->bytes[i];
        }
    } else {
        size_t pos = 0u;
        size_t idx = 0u;
        while (pos < s->byte_len) {
            shard_char cp = 0u;
            pos += shard_str_impl_decode_one(s->bytes, s->byte_len, pos, &cp);
            arr[idx++] = cp;
        }
    }
    if (out_len) {
        *out_len = (int64_t)s->char_len;
    }
    return arr;
}

static bool shard_str_impl_find_bytes(
    const char* hay,
    size_t hay_len,
    const char* needle,
    size_t needle_len,
    size_t start_byte,
    size_t* out_pos) {
    if (needle_len == 0u) {
        *out_pos = start_byte;
        return true;
    }
    if (start_byte > hay_len || needle_len > hay_len - start_byte) {
        return false;
    }
    size_t limit = hay_len - needle_len;
    unsigned char first = (unsigned char)needle[0];
    for (size_t i = start_byte; i <= limit; i++) {
        if ((unsigned char)hay[i] == first && memcmp(hay + i, needle, needle_len) == 0) {
            *out_pos = i;
            return true;
        }
    }
    return false;
}

bool shard_str_contains(const ShardString* s, const ShardString* sub) {
    if (!s || !sub) {
        return false;
    }
    size_t pos = 0u;
    return shard_str_impl_find_bytes(s->bytes, s->byte_len, sub->bytes, sub->byte_len, 0u, &pos);
}

bool shard_str_starts_with(const ShardString* s, const ShardString* prefix) {
    if (!s || !prefix || prefix->byte_len > s->byte_len) {
        return false;
    }
    return prefix->byte_len == 0u || memcmp(s->bytes, prefix->bytes, prefix->byte_len) == 0;
}

bool shard_str_ends_with(const ShardString* s, const ShardString* suffix) {
    if (!s || !suffix || suffix->byte_len > s->byte_len) {
        return false;
    }
    return suffix->byte_len == 0u ||
           memcmp(s->bytes + (s->byte_len - suffix->byte_len), suffix->bytes, suffix->byte_len) == 0;
}

bool shard_str_index_of(const ShardString* s, const ShardString* sub, int64_t* out) {
    return shard_str_index_of_from(s, sub, 0, out);
}

bool shard_str_index_of_from(const ShardString* s, const ShardString* sub, int64_t start_cp, int64_t* out) {
    if (!s || !sub) {
        return false;
    }
    if (start_cp < 0 || (size_t)start_cp > s->char_len) {
        shard_panic_cstr("string indexOfFrom startIndex out of bounds");
        return false;
    }
    if (sub->byte_len == 0u) {
        if (out) {
            *out = start_cp;
        }
        return true;
    }
    size_t start_byte = shard_str_impl_cp_to_byte(s, (size_t)start_cp);
    size_t found_byte = 0u;
    if (!shard_str_impl_find_bytes(s->bytes, s->byte_len, sub->bytes, sub->byte_len, start_byte, &found_byte)) {
        return false;
    }
    if (out) {
        *out = (int64_t)shard_str_impl_byte_to_cp(s, found_byte);
    }
    return true;
}

bool shard_str_last_index_of(const ShardString* s, const ShardString* sub, int64_t* out) {
    if (!s || !sub) {
        return false;
    }
    if (sub->byte_len == 0u) {
        if (out) {
            *out = (int64_t)s->char_len;
        }
        return true;
    }
    if (sub->byte_len > s->byte_len) {
        return false;
    }
    size_t i = (s->byte_len - sub->byte_len) + 1u;
    unsigned char first = (unsigned char)sub->bytes[0];
    while (i > 0u) {
        i--;
        if ((unsigned char)s->bytes[i] == first && memcmp(s->bytes + i, sub->bytes, sub->byte_len) == 0) {
            if (out) {
                *out = (int64_t)shard_str_impl_byte_to_cp(s, i);
            }
            return true;
        }
    }
    return false;
}

ShardString* shard_str_substring_from(const ShardString* s, int64_t start_cp) {
    if (!s || start_cp < 0 || (size_t)start_cp > s->char_len) {
        shard_panic_cstr("string substringFrom startIndex out of bounds");
        return shard_str_empty();
    }
    size_t start_byte = shard_str_impl_cp_to_byte(s, (size_t)start_cp);
    return shard_str_impl_alloc_copy(s->bytes + start_byte, s->byte_len - start_byte);
}

ShardString* shard_str_substring(const ShardString* s, int64_t start_cp, int64_t len_cp) {
    if (!s || start_cp < 0 || len_cp < 0 ||
        (size_t)start_cp > s->char_len ||
        (size_t)len_cp > s->char_len - (size_t)start_cp) {
        shard_panic_cstr("string substring range out of bounds");
        return shard_str_empty();
    }
    if (len_cp == 0) {
        return shard_str_empty();
    }
    size_t start_byte = shard_str_impl_cp_to_byte(s, (size_t)start_cp);
    size_t end_byte = s->is_ascii != 0u
        ? start_byte + (size_t)len_cp
        : shard_str_impl_cp_to_byte(s, (size_t)start_cp + (size_t)len_cp);
    return shard_str_impl_alloc_copy(s->bytes + start_byte, end_byte - start_byte);
}

static ShardString* shard_str_impl_map_case(const ShardString* s, uint32_t (*map_fn)(uint32_t)) {
    if (!s || s->byte_len == 0u) {
        return shard_str_empty();
    }
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    if (s->is_ascii != 0u) {
        for (size_t i = 0u; i < s->byte_len; i++) {
            char c = (char)map_fn((uint32_t)(unsigned char)s->bytes[i]);
            shard_sb_append_utf8(&sb, &c, 1u);
        }
    } else {
        size_t pos = 0u;
        while (pos < s->byte_len) {
            shard_char cp = 0u;
            pos += shard_str_impl_decode_one(s->bytes, s->byte_len, pos, &cp);
            shard_sb_append_char(&sb, map_fn(cp));
        }
    }
    return shard_sb_finish(&sb);
}

ShardString* shard_str_to_lower(const ShardString* s) {
    return shard_str_impl_map_case(s, shard_unicode_to_lower);
}

ShardString* shard_str_to_upper(const ShardString* s) {
    return shard_str_impl_map_case(s, shard_unicode_to_upper);
}

static ShardString* shard_str_impl_trim(const ShardString* s, bool left, bool right) {
    if (!s || s->byte_len == 0u) {
        return shard_str_empty();
    }
    size_t start = 0u;
    size_t end = 0u;
    shard_str_impl_trim_span(s, left, right, &start, &end);
    if (start == 0u && end == s->byte_len) {
        return shard_str_retain((ShardString*)s);
    }
    return shard_str_impl_alloc_copy(s->bytes + start, end - start);
}

ShardString* shard_str_trim(const ShardString* s) {
    return shard_str_impl_trim(s, true, true);
}

ShardString* shard_str_trim_start(const ShardString* s) {
    return shard_str_impl_trim(s, true, false);
}

ShardString* shard_str_trim_end(const ShardString* s) {
    return shard_str_impl_trim(s, false, true);
}

static ShardString* shard_str_impl_pad(
    const ShardString* s,
    int64_t total_width,
    shard_char pad_cp,
    bool pad_left) {
    if (total_width < 0) {
        shard_panic_cstr("string pad width must be non-negative");
        return shard_str_empty();
    }
    if (!s) {
        return shard_str_char_repeated(pad_cp, total_width);
    }
    if ((size_t)total_width <= s->char_len) {
        return shard_str_retain((ShardString*)s);
    }
    int64_t pad_count = total_width - (int64_t)s->char_len;
    ShardString* pad = shard_str_char_repeated(pad_cp, pad_count);
    ShardString* res = pad_left ? shard_str_concat2(pad, s) : shard_str_concat2(s, pad);
    shard_str_release(pad);
    return res;
}

ShardString* shard_str_pad_left(const ShardString* s, int64_t total_width, shard_char pad_cp) {
    return shard_str_impl_pad(s, total_width, pad_cp, true);
}

ShardString* shard_str_pad_right(const ShardString* s, int64_t total_width, shard_char pad_cp) {
    return shard_str_impl_pad(s, total_width, pad_cp, false);
}

ShardString* shard_str_replace(const ShardString* s, const ShardString* old_val, const ShardString* new_val) {
    if (!old_val || old_val->byte_len == 0u) {
        shard_panic_cstr("string replace oldValue cannot be empty");
        return shard_str_empty();
    }
    if (!s || s->byte_len == 0u || old_val->byte_len > s->byte_len) {
        return s ? shard_str_retain((ShardString*)s) : shard_str_empty();
    }
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    size_t pos = 0u;
    size_t found = 0u;
    while (shard_str_impl_find_bytes(s->bytes, s->byte_len, old_val->bytes, old_val->byte_len, pos, &found)) {
        shard_sb_append_utf8(&sb, s->bytes + pos, found - pos);
        if (new_val) {
            shard_sb_append_str(&sb, new_val);
        }
        pos = found + old_val->byte_len;
    }
    shard_sb_append_utf8(&sb, s->bytes + pos, s->byte_len - pos);
    return shard_sb_finish(&sb);
}

ShardString* shard_str_remove(const ShardString* s, int64_t start_cp, int64_t count_cp) {
    if (!s || start_cp < 0 || count_cp < 0 ||
        (size_t)start_cp > s->char_len ||
        (size_t)count_cp > s->char_len - (size_t)start_cp) {
        shard_panic_cstr("string remove range out of bounds");
        return shard_str_empty();
    }
    if (count_cp == 0) {
        return shard_str_retain((ShardString*)s);
    }
    size_t start_byte = shard_str_impl_cp_to_byte(s, (size_t)start_cp);
    size_t end_byte = s->is_ascii != 0u
        ? start_byte + (size_t)count_cp
        : shard_str_impl_cp_to_byte(s, (size_t)start_cp + (size_t)count_cp);
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    shard_sb_append_utf8(&sb, s->bytes, start_byte);
    shard_sb_append_utf8(&sb, s->bytes + end_byte, s->byte_len - end_byte);
    return shard_sb_finish(&sb);
}

ShardString* shard_str_insert(const ShardString* s, int64_t start_cp, const ShardString* val) {
    if (!s || start_cp < 0 || (size_t)start_cp > s->char_len) {
        shard_panic_cstr("string insert startIndex out of bounds");
        return shard_str_empty();
    }
    if (!val || val->byte_len == 0u) {
        return shard_str_retain((ShardString*)s);
    }
    size_t split_byte = shard_str_impl_cp_to_byte(s, (size_t)start_cp);
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    shard_sb_append_utf8(&sb, s->bytes, split_byte);
    shard_sb_append_str(&sb, val);
    shard_sb_append_utf8(&sb, s->bytes + split_byte, s->byte_len - split_byte);
    return shard_sb_finish(&sb);
}

static void shard_str_impl_push_part(
    ShardString*** arr,
    size_t* len,
    size_t* cap,
    ShardString* item) {
    if (*len == *cap) {
        size_t next_cap = *cap == 0u ? 8u : (*cap * 2u);
        if (next_cap < *cap || next_cap > ((size_t)-1) / sizeof(ShardString*)) {
            shard_str_impl_oom();
        }
        ShardString** next = (ShardString**)realloc(*arr, next_cap * sizeof(ShardString*));
        if (!next) {
            shard_str_impl_oom();
        }
        *arr = next;
        *cap = next_cap;
    }
    (*arr)[(*len)++] = item;
}

ShardString** shard_str_split(const ShardString* s, const ShardString* sep, int64_t* out_count) {
    ShardString** parts = NULL;
    size_t len = 0u;
    size_t cap = 0u;
    if (!s) {
        shard_str_impl_push_part(&parts, &len, &cap, shard_str_empty());
        if (out_count) {
            *out_count = (int64_t)len;
        }
        return parts;
    }
    if (!sep || sep->byte_len == 0u) {
        shard_str_impl_push_part(&parts, &len, &cap, shard_str_retain((ShardString*)s));
        if (out_count) {
            *out_count = (int64_t)len;
        }
        return parts;
    }
    size_t pos = 0u;
    size_t found = 0u;
    while (shard_str_impl_find_bytes(s->bytes, s->byte_len, sep->bytes, sep->byte_len, pos, &found)) {
        shard_str_impl_push_part(&parts, &len, &cap, shard_str_impl_alloc_copy(s->bytes + pos, found - pos));
        pos = found + sep->byte_len;
    }
    shard_str_impl_push_part(&parts, &len, &cap, shard_str_impl_alloc_copy(s->bytes + pos, s->byte_len - pos));
    if (out_count) {
        *out_count = (int64_t)len;
    }
    return parts;
}

ShardString** shard_str_split_char(const ShardString* s, shard_char sep, int64_t* out_count) {
    ShardString* sep_str = shard_str_from_char(sep);
    ShardString** res = shard_str_split(s, sep_str, out_count);
    shard_str_release(sep_str);
    return res;
}

ShardString** shard_str_split_lines(const ShardString* s, int64_t* out_count) {
    ShardString** parts = NULL;
    size_t len = 0u;
    size_t cap = 0u;
    if (!s || s->byte_len == 0u) {
        shard_str_impl_push_part(&parts, &len, &cap, shard_str_empty());
        if (out_count) {
            *out_count = (int64_t)len;
        }
        return parts;
    }
    size_t start = 0u;
    size_t i = 0u;
    while (i < s->byte_len) {
        char ch = s->bytes[i];
        if (ch == '\r') {
            shard_str_impl_push_part(&parts, &len, &cap, shard_str_impl_alloc_copy(s->bytes + start, i - start));
            if (i + 1u < s->byte_len && s->bytes[i + 1u] == '\n') {
                i += 2u;
            } else {
                i++;
            }
            start = i;
        } else if (ch == '\n') {
            shard_str_impl_push_part(&parts, &len, &cap, shard_str_impl_alloc_copy(s->bytes + start, i - start));
            i++;
            start = i;
        } else {
            i++;
        }
    }
    shard_str_impl_push_part(&parts, &len, &cap, shard_str_impl_alloc_copy(s->bytes + start, s->byte_len - start));
    if (out_count) {
        *out_count = (int64_t)len;
    }
    return parts;
}

static void shard_sb_impl_reserve(ShardStringBuilder* sb, size_t extra) {
    if (extra > ((size_t)-1) - sb->len) {
        shard_str_impl_oom();
    }
    size_t need = sb->len + extra;
    if (need <= sb->cap) {
        return;
    }
    size_t next_cap = sb->cap == 0u ? 32u : sb->cap;
    while (next_cap < need) {
        if (next_cap > ((size_t)-1) / 2u) {
            next_cap = need;
            break;
        }
        next_cap *= 2u;
    }
    char* next = (char*)realloc(sb->buf, next_cap);
    if (!next) {
        shard_str_impl_oom();
    }
    sb->buf = next;
    sb->cap = next_cap;
}

void shard_sb_init(ShardStringBuilder* sb) {
    sb->buf = NULL;
    sb->len = 0u;
    sb->cap = 0u;
}

void shard_sb_append_utf8(ShardStringBuilder* sb, const char* bytes, size_t byte_len) {
    if (!bytes || byte_len == 0u) {
        return;
    }
    shard_sb_impl_reserve(sb, byte_len);
    memcpy(sb->buf + sb->len, bytes, byte_len);
    sb->len += byte_len;
}

void shard_sb_append_str(ShardStringBuilder* sb, const ShardString* s) {
    if (s && s->byte_len > 0u) {
        shard_sb_append_utf8(sb, s->bytes, s->byte_len);
    }
}

void shard_sb_append_cstr(ShardStringBuilder* sb, const char* cstr) {
    if (cstr && cstr[0] != '\0') {
        shard_sb_append_utf8(sb, cstr, strlen(cstr));
    }
}

void shard_sb_append_char(ShardStringBuilder* sb, shard_char cp) {
    char enc[4];
    size_t n = shard_str_impl_encode_one(cp, enc);
    shard_sb_append_utf8(sb, enc, n);
}

void shard_sb_append_int(ShardStringBuilder* sb, int64_t v) {
    char buf[32];
    int neg = v < 0;
    uint64_t mag = neg ? (UINT64_C(0) - (uint64_t)v) : (uint64_t)v;
    size_t pos = sizeof(buf);
    do {
        buf[--pos] = (char)('0' + (mag % 10u));
        mag /= 10u;
    } while (mag != 0u);
    if (neg) {
        buf[--pos] = '-';
    }
    shard_sb_append_utf8(sb, &buf[pos], sizeof(buf) - pos);
}

void shard_sb_append_double(ShardStringBuilder* sb, double v) {
    char buf[128];
    size_t n = shard_str_impl_format_double_buf(v, buf, sizeof(buf));
    shard_sb_append_utf8(sb, buf, n);
}

void shard_sb_append_bool(ShardStringBuilder* sb, bool v) {
    shard_sb_append_utf8(sb, v ? "true" : "false", v ? 4u : 5u);
}

ShardString* shard_sb_finish(ShardStringBuilder* sb) {
    ShardString* res = (sb->len == 0u) ? shard_str_empty() : shard_str_impl_alloc_copy(sb->buf, sb->len);
    shard_sb_destroy(sb);
    return res;
}

void shard_sb_destroy(ShardStringBuilder* sb) {
    free(sb->buf);
    sb->buf = NULL;
    sb->len = 0u;
    sb->cap = 0u;
}
