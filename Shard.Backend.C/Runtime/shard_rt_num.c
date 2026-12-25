#include "shard_rt.h"

#include <math.h>

/* ============================================================================
 * Portable UB-free wrapping integer arithmetic & checked/wrapping conversions
 * ============================================================================ */

static inline int8_t shard_bits_u8_to_i8(uint8_t u) {
    int8_t r;
    memcpy(&r, &u, sizeof(r));
    return r;
}

static inline int16_t shard_bits_u16_to_i16(uint16_t u) {
    int16_t r;
    memcpy(&r, &u, sizeof(r));
    return r;
}

static inline int32_t shard_bits_u32_to_i32(uint32_t u) {
    int32_t r;
    memcpy(&r, &u, sizeof(r));
    return r;
}

static inline int64_t shard_bits_u64_to_i64(uint64_t u) {
    int64_t r;
    memcpy(&r, &u, sizeof(r));
    return r;
}

/* Signed 8-bit */
int8_t shard_i8_add(int8_t a, int8_t b) { return shard_bits_u8_to_i8((uint8_t)((uint8_t)a + (uint8_t)b)); }
int8_t shard_i8_sub(int8_t a, int8_t b) { return shard_bits_u8_to_i8((uint8_t)((uint8_t)a - (uint8_t)b)); }
int8_t shard_i8_mul(int8_t a, int8_t b) { return shard_bits_u8_to_i8((uint8_t)((uint8_t)a * (uint8_t)b)); }
int8_t shard_i8_neg(int8_t a) { return shard_bits_u8_to_i8((uint8_t)(0u - (uint8_t)a)); }
int8_t shard_i8_div(int8_t a, int8_t b) {
    if (b == 0) { shard_panic_cstr("division by zero"); return 0; }
    if (a == INT8_MIN && b == -1) { shard_panic_cstr("integer overflow in division"); return 0; }
    return (int8_t)(a / b);
}
int8_t shard_i8_mod(int8_t a, int8_t b) {
    if (b == 0) { shard_panic_cstr("remainder by zero"); return 0; }
    if (a == INT8_MIN && b == -1) { shard_panic_cstr("integer overflow in remainder"); return 0; }
    return (int8_t)(a % b);
}

/* Signed 16-bit */
int16_t shard_i16_add(int16_t a, int16_t b) { return shard_bits_u16_to_i16((uint16_t)((uint16_t)a + (uint16_t)b)); }
int16_t shard_i16_sub(int16_t a, int16_t b) { return shard_bits_u16_to_i16((uint16_t)((uint16_t)a - (uint16_t)b)); }
int16_t shard_i16_mul(int16_t a, int16_t b) { return shard_bits_u16_to_i16((uint16_t)((uint16_t)a * (uint16_t)b)); }
int16_t shard_i16_neg(int16_t a) { return shard_bits_u16_to_i16((uint16_t)(0u - (uint16_t)a)); }
int16_t shard_i16_div(int16_t a, int16_t b) {
    if (b == 0) { shard_panic_cstr("division by zero"); return 0; }
    if (a == INT16_MIN && b == -1) { shard_panic_cstr("integer overflow in division"); return 0; }
    return (int16_t)(a / b);
}
int16_t shard_i16_mod(int16_t a, int16_t b) {
    if (b == 0) { shard_panic_cstr("remainder by zero"); return 0; }
    if (a == INT16_MIN && b == -1) { shard_panic_cstr("integer overflow in remainder"); return 0; }
    return (int16_t)(a % b);
}

/* Signed 32-bit */
int32_t shard_i32_add(int32_t a, int32_t b) { return shard_bits_u32_to_i32((uint32_t)a + (uint32_t)b); }
int32_t shard_i32_sub(int32_t a, int32_t b) { return shard_bits_u32_to_i32((uint32_t)a - (uint32_t)b); }
int32_t shard_i32_mul(int32_t a, int32_t b) { return shard_bits_u32_to_i32((uint32_t)a * (uint32_t)b); }
int32_t shard_i32_neg(int32_t a) { return shard_bits_u32_to_i32(UINT32_C(0) - (uint32_t)a); }
int32_t shard_i32_div(int32_t a, int32_t b) {
    if (b == 0) { shard_panic_cstr("division by zero"); return 0; }
    if (a == INT32_MIN && b == -1) { shard_panic_cstr("integer overflow in division"); return 0; }
    return a / b;
}
int32_t shard_i32_mod(int32_t a, int32_t b) {
    if (b == 0) { shard_panic_cstr("remainder by zero"); return 0; }
    if (a == INT32_MIN && b == -1) { shard_panic_cstr("integer overflow in remainder"); return 0; }
    return a % b;
}

/* Unsigned 8-bit */
uint8_t shard_u8_add(uint8_t a, uint8_t b) { return (uint8_t)((uint8_t)a + (uint8_t)b); }
uint8_t shard_u8_sub(uint8_t a, uint8_t b) { return (uint8_t)((uint8_t)a - (uint8_t)b); }
uint8_t shard_u8_mul(uint8_t a, uint8_t b) { return (uint8_t)((uint8_t)a * (uint8_t)b); }
uint8_t shard_u8_div(uint8_t a, uint8_t b) {
    if (b == 0u) { shard_panic_cstr("division by zero"); return 0u; }
    return (uint8_t)(a / b);
}
uint8_t shard_u8_mod(uint8_t a, uint8_t b) {
    if (b == 0u) { shard_panic_cstr("remainder by zero"); return 0u; }
    return (uint8_t)(a % b);
}

/* Unsigned 16-bit */
uint16_t shard_u16_add(uint16_t a, uint16_t b) { return (uint16_t)((uint16_t)a + (uint16_t)b); }
uint16_t shard_u16_sub(uint16_t a, uint16_t b) { return (uint16_t)((uint16_t)a - (uint16_t)b); }
uint16_t shard_u16_mul(uint16_t a, uint16_t b) { return (uint16_t)((uint16_t)a * (uint16_t)b); }
uint16_t shard_u16_div(uint16_t a, uint16_t b) {
    if (b == 0u) { shard_panic_cstr("division by zero"); return 0u; }
    return (uint16_t)(a / b);
}
uint16_t shard_u16_mod(uint16_t a, uint16_t b) {
    if (b == 0u) { shard_panic_cstr("remainder by zero"); return 0u; }
    return (uint16_t)(a % b);
}

/* Unsigned 32-bit */
uint32_t shard_u32_add(uint32_t a, uint32_t b) { return a + b; }
uint32_t shard_u32_sub(uint32_t a, uint32_t b) { return a - b; }
uint32_t shard_u32_mul(uint32_t a, uint32_t b) { return a * b; }
uint32_t shard_u32_div(uint32_t a, uint32_t b) {
    if (b == 0u) { shard_panic_cstr("division by zero"); return 0u; }
    return a / b;
}
uint32_t shard_u32_mod(uint32_t a, uint32_t b) {
    if (b == 0u) { shard_panic_cstr("remainder by zero"); return 0u; }
    return a % b;
}

/* Unsigned 64-bit */
uint64_t shard_u64_add(uint64_t a, uint64_t b) { return a + b; }
uint64_t shard_u64_sub(uint64_t a, uint64_t b) { return a - b; }
uint64_t shard_u64_mul(uint64_t a, uint64_t b) { return a * b; }
uint64_t shard_u64_div(uint64_t a, uint64_t b) {
    if (b == UINT64_C(0)) { shard_panic_cstr("division by zero"); return UINT64_C(0); }
    return a / b;
}
uint64_t shard_u64_mod(uint64_t a, uint64_t b) {
    if (b == UINT64_C(0)) { shard_panic_cstr("remainder by zero"); return UINT64_C(0); }
    return a % b;
}

/* Checked conversions from signed int64_t */
bool shard_i64_to_i8(int64_t v, int8_t* out) {
    if (v < INT8_MIN || v > INT8_MAX) return false;
    *out = (int8_t)v;
    return true;
}
bool shard_i64_to_i16(int64_t v, int16_t* out) {
    if (v < INT16_MIN || v > INT16_MAX) return false;
    *out = (int16_t)v;
    return true;
}
bool shard_i64_to_i32(int64_t v, int32_t* out) {
    if (v < INT32_MIN || v > INT32_MAX) return false;
    *out = (int32_t)v;
    return true;
}
bool shard_i64_to_u8(int64_t v, uint8_t* out) {
    if (v < 0 || v > UINT8_MAX) return false;
    *out = (uint8_t)v;
    return true;
}
bool shard_i64_to_u16(int64_t v, uint16_t* out) {
    if (v < 0 || v > UINT16_MAX) return false;
    *out = (uint16_t)v;
    return true;
}
bool shard_i64_to_u32(int64_t v, uint32_t* out) {
    if (v < 0 || v > (int64_t)UINT32_MAX) return false;
    *out = (uint32_t)v;
    return true;
}
bool shard_i64_to_u64(int64_t v, uint64_t* out) {
    if (v < 0) return false;
    *out = (uint64_t)v;
    return true;
}

/* Checked conversions from unsigned uint64_t */
bool shard_u64_to_i8(uint64_t v, int8_t* out) {
    if (v > (uint64_t)INT8_MAX) return false;
    *out = (int8_t)v;
    return true;
}
bool shard_u64_to_i16(uint64_t v, int16_t* out) {
    if (v > (uint64_t)INT16_MAX) return false;
    *out = (int16_t)v;
    return true;
}
bool shard_u64_to_i32(uint64_t v, int32_t* out) {
    if (v > (uint64_t)INT32_MAX) return false;
    *out = (int32_t)v;
    return true;
}
bool shard_u64_to_i64(uint64_t v, int64_t* out) {
    if (v > (uint64_t)INT64_MAX) return false;
    *out = (int64_t)v;
    return true;
}
bool shard_u64_to_u8(uint64_t v, uint8_t* out) {
    if (v > (uint64_t)UINT8_MAX) return false;
    *out = (uint8_t)v;
    return true;
}
bool shard_u64_to_u16(uint64_t v, uint16_t* out) {
    if (v > (uint64_t)UINT16_MAX) return false;
    *out = (uint16_t)v;
    return true;
}
bool shard_u64_to_u32(uint64_t v, uint32_t* out) {
    if (v > (uint64_t)UINT32_MAX) return false;
    *out = (uint32_t)v;
    return true;
}

/* Wrapping conversions from uint64_t bit pattern */
int8_t shard_wrap_u64_to_i8(uint64_t u) { return shard_bits_u8_to_i8((uint8_t)u); }
int16_t shard_wrap_u64_to_i16(uint64_t u) { return shard_bits_u16_to_i16((uint16_t)u); }
int32_t shard_wrap_u64_to_i32(uint64_t u) { return shard_bits_u32_to_i32((uint32_t)u); }
int64_t shard_wrap_u64_to_i64(uint64_t u) { return shard_bits_u64_to_i64(u); }

/* Checked double -> integer conversions (strict upper bound for 2^63 and 2^64 avoids UB!) */
bool shard_double_to_i64_checked(double v, int64_t* out) {
    if (!isfinite(v) || v < -9223372036854775808.0 || v >= 9223372036854775808.0) {
        return false;
    }
    *out = (int64_t)v;
    return true;
}

bool shard_double_to_i8_checked(double v, int8_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < -128.0 || t > 127.0) return false;
    *out = (int8_t)t;
    return true;
}
bool shard_double_to_i16_checked(double v, int16_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < -32768.0 || t > 32767.0) return false;
    *out = (int16_t)t;
    return true;
}
bool shard_double_to_i32_checked(double v, int32_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < -2147483648.0 || t > 2147483647.0) return false;
    *out = (int32_t)t;
    return true;
}
bool shard_double_to_i64_trunc_checked(double v, int64_t* out) {
    return shard_double_to_i64_checked(trunc(v), out);
}
bool shard_double_to_u8_checked(double v, uint8_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < 0.0 || t > 255.0) return false;
    *out = (uint8_t)t;
    return true;
}
bool shard_double_to_u16_checked(double v, uint16_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < 0.0 || t > 65535.0) return false;
    *out = (uint16_t)t;
    return true;
}
bool shard_double_to_u32_checked(double v, uint32_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < 0.0 || t > 4294967295.0) return false;
    *out = (uint32_t)t;
    return true;
}
bool shard_double_to_u64_checked(double v, uint64_t* out) {
    double t = trunc(v);
    if (!isfinite(t) || t < 0.0 || t >= 18446744073709551616.0) return false;
    *out = (uint64_t)t;
    return true;
}

uint64_t shard_double_to_u64_wrap(double v) {
    if (!isfinite(v)) return UINT64_C(0);
    double t = trunc(v);
    if (t >= 0.0 && t < 18446744073709551616.0) return (uint64_t)t;
    if (t >= -9223372036854775808.0 && t < 0.0) return (uint64_t)(int64_t)t;
    double m = fmod(t, 18446744073709551616.0);
    if (m < 0.0) {
        if (m >= -9223372036854775808.0) return (uint64_t)(int64_t)m;
        double pos = m + 18446744073709551616.0;
        if (pos >= 0.0 && pos < 18446744073709551616.0) return (uint64_t)pos;
        return UINT64_C(0);
    }
    if (m >= 18446744073709551616.0) return UINT64_C(0);
    return (uint64_t)m;
}

/* Hash, string formatting, and Math intrinsics */
int64_t shard_hash_u64(uint64_t v) {
    return shard_hash_i64(shard_bits_u64_to_i64(v));
}

ShardString* shard_str_from_uint(uint64_t v) {
    char buf[32];
    size_t pos = sizeof(buf);
    buf[--pos] = '\0';
    do {
        buf[--pos] = (char)('0' + (v % 10u));
        v /= 10u;
    } while (v != 0u);
    return shard_str_from_utf8(&buf[pos], (sizeof(buf) - 1u) - pos);
}

void shard_sb_append_uint(ShardStringBuilder* sb, uint64_t v) {
    char buf[32];
    size_t pos = sizeof(buf);
    do {
        buf[--pos] = (char)('0' + (v % 10u));
        v /= 10u;
    } while (v != 0u);
    shard_sb_append_utf8(sb, &buf[pos], sizeof(buf) - pos);
}

ShardString* shard_display_uint(uint64_t v) {
    return shard_str_from_uint(v);
}

double shard_math_floor(double x) { return floor(x); }
double shard_math_ceil(double x) { return ceil(x); }
double shard_math_round(double x) { return round(x); }
double shard_math_trunc(double x) { return trunc(x); }

bool shard_math_floor_to_int(double x, int64_t* out) { return shard_double_to_i64_checked(floor(x), out); }
bool shard_math_ceil_to_int(double x, int64_t* out) { return shard_double_to_i64_checked(ceil(x), out); }
bool shard_math_round_to_int(double x, int64_t* out) { return shard_double_to_i64_checked(round(x), out); }
bool shard_math_trunc_to_int(double x, int64_t* out) { return shard_double_to_i64_checked(trunc(x), out); }

int64_t shard_math_min_i64(int64_t a, int64_t b) { return a <= b ? a : b; }
double shard_math_min_double(double a, double b) {
    if (isnan(a) || isnan(b)) return NAN;
    return a <= b ? a : b;
}

int64_t shard_math_max_i64(int64_t a, int64_t b) { return a >= b ? a : b; }
double shard_math_max_double(double a, double b) {
    if (isnan(a) || isnan(b)) return NAN;
    return a >= b ? a : b;
}

int64_t shard_math_clamp_i64(int64_t v, int64_t min_v, int64_t max_v) {
    if (min_v > max_v) {
        shard_panic_cstr("Math::clamp: minValue is greater than maxValue");
        return v;
    }
    if (v < min_v) return min_v;
    if (v > max_v) return max_v;
    return v;
}

double shard_math_clamp_double(double v, double min_v, double max_v) {
    if (min_v > max_v) {
        shard_panic_cstr("Math::clamp: minValue is greater than maxValue");
        return v;
    }
    if (isnan(v)) return NAN;
    if (v < min_v) return min_v;
    if (v > max_v) return max_v;
    return v;
}

int64_t shard_math_abs_i64(int64_t x) { return x < 0 ? shard_i64_neg(x) : x; }
double shard_math_abs_double(double x) { return fabs(x); }
double shard_math_pow(double base_val, double exp_val) { return pow(base_val, exp_val); }
double shard_math_sqrt(double x) { return sqrt(x); }
