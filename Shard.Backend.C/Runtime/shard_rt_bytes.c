#include "shard_rt.h"

static void shard_bytes_buf_drop(ShardRcHeader* obj, bool release_children) {
    (void)obj;
    (void)release_children;
}

static void shard_bytes_view_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardBytesView* v = (ShardBytesView*)obj;
    if (v->buf != NULL) {
        shard_release(&v->buf->header);
        v->buf = NULL;
    }
}

static void shard_bb_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardByteBuffer* bb = (ShardByteBuffer*)obj;
    if (bb->buf != NULL) {
        shard_release(&bb->buf->header);
        bb->buf = NULL;
    }
}

static const ShardTypeInfo shard_ti_bytes_buf = {
    "BytesBuf",
    0u,
    NULL,
    shard_bytes_buf_drop
};

static const ShardTypeInfo shard_ti_bytes_view = {
    "Bytes",
    0u,
    NULL,
    shard_bytes_view_drop
};

static const ShardTypeInfo shard_ti_byte_buffer = {
    "ByteBuffer",
    0u,
    NULL,
    shard_bb_drop
};

static ShardBytesBuf shard_bytes_empty_buf = {
    SHARD_RC_HEADER_IMMORTAL,
    0u
};

static ShardBytesView shard_bytes_empty_view = {
    SHARD_RC_HEADER_IMMORTAL,
    &shard_bytes_empty_buf,
    0u,
    0u
};

static void shard_bytes_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

static ShardBytesBuf* shard_bytes_buf_alloc(size_t cap) {
    if (cap == 0u) {
        return &shard_bytes_empty_buf;
    }
    if (cap > ((size_t)-1) - sizeof(ShardBytesBuf)) {
        shard_bytes_oom();
    }
    ShardBytesBuf* buf = (ShardBytesBuf*)shard_alloc_atomic(sizeof(ShardBytesBuf) + cap, &shard_ti_bytes_buf);
    buf->cap = cap;
    return buf;
}

static ShardBytesView* shard_bytes_view_alloc(ShardBytesBuf* buf, size_t offset, size_t len) {
    if (len == 0u) {
        return &shard_bytes_empty_view;
    }
    shard_retain(&buf->header);
    ShardBytesView* v = (ShardBytesView*)shard_alloc_atomic(sizeof(ShardBytesView), &shard_ti_bytes_view);
    v->buf = buf;
    v->offset = offset;
    v->len = len;
    return v;
}

static ShardBytesView* shard_bytes_view_take_buf(ShardBytesBuf* owned_buf, size_t offset, size_t len) {
    if (len == 0u) {
        shard_release(&owned_buf->header);
        return &shard_bytes_empty_view;
    }
    ShardBytesView* v = (ShardBytesView*)shard_alloc_atomic(sizeof(ShardBytesView), &shard_ti_bytes_view);
    v->buf = owned_buf;
    v->offset = offset;
    v->len = len;
    return v;
}

static bool shard_bytes_find_sub(
    const uint8_t* hay,
    size_t hay_len,
    const uint8_t* needle,
    size_t needle_len,
    int64_t from,
    int64_t* out) {
    if (from < 0) {
        from = 0;
    }
    size_t start = (size_t)from;
    if (start > hay_len) {
        return false;
    }
    if (needle_len == 0u) {
        *out = (int64_t)start;
        return true;
    }
    if (needle_len > hay_len - start) {
        return false;
    }
    size_t limit = hay_len - needle_len;
    uint8_t first = needle[0];
    for (size_t i = start; i <= limit; i++) {
        if (hay[i] == first && memcmp(hay + i, needle, needle_len) == 0) {
            *out = (int64_t)i;
            return true;
        }
    }
    return false;
}

ShardBytesView* shard_bytes_empty(void) {
    return &shard_bytes_empty_view;
}

ShardBytesView* shard_bytes_from_raw(const uint8_t* data, size_t len) {
    if (len == 0u || data == NULL) {
        return &shard_bytes_empty_view;
    }
    ShardBytesBuf* buf = shard_bytes_buf_alloc(len);
    memcpy(buf->data, data, len);
    return shard_bytes_view_take_buf(buf, 0u, len);
}

ShardBytesView* shard_bytes_from_utf8(const ShardString* value) {
    if (!value || value->byte_len == 0u || value->bytes == NULL) {
        return &shard_bytes_empty_view;
    }
    return shard_bytes_from_raw((const uint8_t*)value->bytes, value->byte_len);
}

static int shard_hex_nibble(unsigned char c) {
    if (c >= '0' && c <= '9') return (int)(c - '0');
    if (c >= 'a' && c <= 'f') return 10 + (int)(c - 'a');
    if (c >= 'A' && c <= 'F') return 10 + (int)(c - 'A');
    return -1;
}

ShardBytesView* shard_bytes_from_hex(const ShardString* hex) {
    if (!hex || hex->bytes == NULL) {
        return NULL;
    }
    if (hex->byte_len == 0u) {
        return &shard_bytes_empty_view;
    }
    if ((hex->byte_len & 1u) != 0u) {
        return NULL;
    }
    size_t out_len = hex->byte_len / 2u;
    ShardBytesBuf* buf = shard_bytes_buf_alloc(out_len);
    for (size_t i = 0u; i < out_len; i++) {
        int hi = shard_hex_nibble((unsigned char)hex->bytes[i * 2u]);
        int lo = shard_hex_nibble((unsigned char)hex->bytes[i * 2u + 1u]);
        if (hi < 0 || lo < 0) {
            shard_release(&buf->header);
            return NULL;
        }
        buf->data[i] = (uint8_t)((hi << 4) | lo);
    }
    return shard_bytes_view_take_buf(buf, 0u, out_len);
}

ShardBytesView* shard_bytes_concat(ShardBytesView* const* parts, int64_t count) {
    if (!parts || count <= 0) {
        return &shard_bytes_empty_view;
    }
    size_t total = 0u;
    for (int64_t i = 0; i < count; i++) {
        if (parts[i] != NULL) {
            if (parts[i]->len > ((size_t)-1) - total) {
                shard_bytes_oom();
            }
            total += parts[i]->len;
        }
    }
    if (total == 0u) {
        return &shard_bytes_empty_view;
    }
    ShardBytesBuf* buf = shard_bytes_buf_alloc(total);
    size_t pos = 0u;
    for (int64_t i = 0; i < count; i++) {
        const ShardBytesView* p = parts[i];
        if (p != NULL && p->len > 0u) {
            memcpy(buf->data + pos, shard_bytes_data(p), p->len);
            pos += p->len;
        }
    }
    return shard_bytes_view_take_buf(buf, 0u, total);
}

ShardBytesView* shard_bytes_retain(ShardBytesView* v) {
    if (v != NULL) {
        shard_retain(&v->header);
    }
    return v;
}

void shard_bytes_release(ShardBytesView* v) {
    if (v != NULL) {
        shard_release(&v->header);
    }
}

int64_t shard_bytes_length(const ShardBytesView* v) {
    return v ? (int64_t)v->len : INT64_C(0);
}

bool shard_bytes_is_empty(const ShardBytesView* v) {
    return !v || v->len == 0u;
}

const uint8_t* shard_bytes_data(const ShardBytesView* v) {
    if (!v || !v->buf || v->len == 0u) {
        return (const uint8_t*)"";
    }
    return v->buf->data + v->offset;
}

uint8_t shard_bytes_get(const ShardBytesView* v, int64_t index) {
    int64_t len = shard_bytes_length(v);
    shard_check_bounds(index, len, "Bytes index out of bounds");
    if (index < 0 || index >= len) {
        return 0u;
    }
    return shard_bytes_data(v)[(size_t)index];
}

bool shard_bytes_get_or_null(const ShardBytesView* v, int64_t index, uint8_t* out) {
    if (!v || index < 0 || (size_t)index >= v->len) {
        return false;
    }
    *out = shard_bytes_data(v)[(size_t)index];
    return true;
}

ShardBytesView* shard_bytes_slice(const ShardBytesView* v, int64_t from, int64_t to) {
    int64_t len = shard_bytes_length(v);
    if (from < 0 || to < from || to > len) {
        shard_panic_cstr("Bytes.slice bounds out of range");
        return &shard_bytes_empty_view;
    }
    size_t slice_len = (size_t)(to - from);
    if (slice_len == 0u || !v || !v->buf) {
        return &shard_bytes_empty_view;
    }
    return shard_bytes_view_alloc(v->buf, v->offset + (size_t)from, slice_len);
}

ShardBytesView* shard_bytes_slice_from(const ShardBytesView* v, int64_t from) {
    return shard_bytes_slice(v, from, shard_bytes_length(v));
}

bool shard_bytes_index_of(const ShardBytesView* v, uint8_t target, int64_t from, int64_t* out) {
    if (!v || v->len == 0u) {
        return false;
    }
    if (from < 0) {
        from = 0;
    }
    size_t start = (size_t)from;
    if (start >= v->len) {
        return false;
    }
    const uint8_t* data = shard_bytes_data(v);
    const uint8_t* found = (const uint8_t*)memchr(data + start, (int)target, v->len - start);
    if (!found) {
        return false;
    }
    *out = (int64_t)(found - data);
    return true;
}

bool shard_bytes_index_of_bytes(const ShardBytesView* v, const ShardBytesView* needle, int64_t from, int64_t* out) {
    const uint8_t* hay = shard_bytes_data(v);
    size_t hay_len = v ? v->len : 0u;
    const uint8_t* nd = shard_bytes_data(needle);
    size_t nd_len = needle ? needle->len : 0u;
    return shard_bytes_find_sub(hay, hay_len, nd, nd_len, from, out);
}

bool shard_bytes_starts_with(const ShardBytesView* v, const ShardBytesView* prefix) {
    size_t p_len = prefix ? prefix->len : 0u;
    if (p_len == 0u) {
        return true;
    }
    if (!v || v->len < p_len) {
        return false;
    }
    return memcmp(shard_bytes_data(v), shard_bytes_data(prefix), p_len) == 0;
}

bool shard_bytes_ends_with(const ShardBytesView* v, const ShardBytesView* suffix) {
    size_t s_len = suffix ? suffix->len : 0u;
    if (s_len == 0u) {
        return true;
    }
    if (!v || v->len < s_len) {
        return false;
    }
    return memcmp(shard_bytes_data(v) + (v->len - s_len), shard_bytes_data(suffix), s_len) == 0;
}

static bool shard_utf8_validate_strict(const uint8_t* data, size_t len, size_t* out_err_offset) {
    size_t i = 0u;
    while (i < len) {
        uint8_t b0 = data[i];
        if (b0 < 0x80u) {
            i += 1u;
            continue;
        }
        if (b0 >= 0xC2u && b0 <= 0xDFu) {
            if (i + 1u >= len) {
                *out_err_offset = i;
                return false;
            }
            uint8_t b1 = data[i + 1u];
            if ((b1 & 0xC0u) != 0x80u) {
                *out_err_offset = i;
                return false;
            }
            i += 2u;
            continue;
        }
        if (b0 >= 0xE0u && b0 <= 0xEFu) {
            if (i + 2u >= len) {
                *out_err_offset = i;
                return false;
            }
            uint8_t b1 = data[i + 1u];
            uint8_t b2 = data[i + 2u];
            if ((b1 & 0xC0u) != 0x80u || (b2 & 0xC0u) != 0x80u) {
                *out_err_offset = i;
                return false;
            }
            if ((b0 == 0xE0u && b1 < 0xA0u) || (b0 == 0xEDu && b1 >= 0xA0u)) {
                /* Overlong 3-byte or UTF-16 surrogate U+D800..U+DFFF */
                *out_err_offset = i;
                return false;
            }
            i += 3u;
            continue;
        }
        if (b0 >= 0xF0u && b0 <= 0xF4u) {
            if (i + 3u >= len) {
                *out_err_offset = i;
                return false;
            }
            uint8_t b1 = data[i + 1u];
            uint8_t b2 = data[i + 2u];
            uint8_t b3 = data[i + 3u];
            if ((b1 & 0xC0u) != 0x80u || (b2 & 0xC0u) != 0x80u || (b3 & 0xC0u) != 0x80u) {
                *out_err_offset = i;
                return false;
            }
            if ((b0 == 0xF0u && b1 < 0x90u) || (b0 == 0xF4u && b1 > 0x8Fu)) {
                /* Overlong 4-byte or code point > U+10FFFF */
                *out_err_offset = i;
                return false;
            }
            i += 4u;
            continue;
        }
        *out_err_offset = i;
        return false;
    }
    return true;
}

bool shard_bytes_to_utf8(const ShardBytesView* v, ShardString** out_str, int64_t* out_err_offset) {
    if (!v || v->len == 0u) {
        *out_str = shard_str_empty();
        return true;
    }
    const uint8_t* data = shard_bytes_data(v);
    size_t err_off = 0u;
    if (!shard_utf8_validate_strict(data, v->len, &err_off)) {
        *out_err_offset = (int64_t)err_off;
        return false;
    }
    *out_str = shard_str_from_utf8((const char*)data, v->len);
    return true;
}

ShardString* shard_bytes_to_utf8_lossy(const ShardBytesView* v) {
    if (!v || v->len == 0u) {
        return shard_str_empty();
    }
    const uint8_t* data = shard_bytes_data(v);
    size_t len = v->len;
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    size_t i = 0u;
    while (i < len) {
        shard_char cp = 0u;
        size_t adv = shard_utf8_decode_one((const char*)data, len, i, &cp);
        if (cp == 0xFFFDu && !(adv == 3u && i + 2u < len && data[i] == 0xEFu && data[i + 1u] == 0xBFu && data[i + 2u] == 0xBDu)) {
            static const char repl[3] = { (char)0xEF, (char)0xBF, (char)0xBD };
            shard_sb_append_utf8(&sb, repl, 3u);
        } else {
            shard_sb_append_utf8(&sb, (const char*)(data + i), adv);
        }
        i += adv;
    }
    return shard_sb_finish(&sb);
}

ShardString* shard_bytes_to_hex(const ShardBytesView* v) {
    static const char hex_digits[] = "0123456789abcdef";
    if (!v || v->len == 0u) {
        return shard_str_empty();
    }
    const uint8_t* data = shard_bytes_data(v);
    size_t out_len = v->len * 2u;
    char* tmp = (char*)malloc(out_len);
    if (!tmp) {
        shard_bytes_oom();
    }
    for (size_t i = 0u; i < v->len; i++) {
        uint8_t b = data[i];
        tmp[i * 2u] = hex_digits[(b >> 4) & 0x0Fu];
        tmp[i * 2u + 1u] = hex_digits[b & 0x0Fu];
    }
    ShardString* s = shard_str_from_utf8(tmp, out_len);
    free(tmp);
    return s;
}

static bool shard_bytes_has_range(const ShardBytesView* v, int64_t offset, size_t width) {
    if (!v || offset < 0) {
        return false;
    }
    size_t off = (size_t)offset;
    return off <= v->len && (v->len - off) >= width;
}

bool shard_bytes_read_u16_be(const ShardBytesView* v, int64_t offset, uint16_t* out) {
    if (!shard_bytes_has_range(v, offset, 2u)) return false;
    const uint8_t* p = shard_bytes_data(v) + (size_t)offset;
    *out = (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
    return true;
}

bool shard_bytes_read_u32_be(const ShardBytesView* v, int64_t offset, uint32_t* out) {
    if (!shard_bytes_has_range(v, offset, 4u)) return false;
    const uint8_t* p = shard_bytes_data(v) + (size_t)offset;
    *out = ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) | ((uint32_t)p[2] << 8) | (uint32_t)p[3];
    return true;
}

bool shard_bytes_read_u64_be(const ShardBytesView* v, int64_t offset, uint64_t* out) {
    if (!shard_bytes_has_range(v, offset, 8u)) return false;
    const uint8_t* p = shard_bytes_data(v) + (size_t)offset;
    *out = ((uint64_t)p[0] << 56) | ((uint64_t)p[1] << 48) | ((uint64_t)p[2] << 40) | ((uint64_t)p[3] << 32) |
           ((uint64_t)p[4] << 24) | ((uint64_t)p[5] << 16) | ((uint64_t)p[6] << 8) | (uint64_t)p[7];
    return true;
}

bool shard_bytes_read_u16_le(const ShardBytesView* v, int64_t offset, uint16_t* out) {
    if (!shard_bytes_has_range(v, offset, 2u)) return false;
    const uint8_t* p = shard_bytes_data(v) + (size_t)offset;
    *out = (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
    return true;
}

bool shard_bytes_read_u32_le(const ShardBytesView* v, int64_t offset, uint32_t* out) {
    if (!shard_bytes_has_range(v, offset, 4u)) return false;
    const uint8_t* p = shard_bytes_data(v) + (size_t)offset;
    *out = (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
    return true;
}

bool shard_bytes_read_u64_le(const ShardBytesView* v, int64_t offset, uint64_t* out) {
    if (!shard_bytes_has_range(v, offset, 8u)) return false;
    const uint8_t* p = shard_bytes_data(v) + (size_t)offset;
    *out = (uint64_t)p[0] | ((uint64_t)p[1] << 8) | ((uint64_t)p[2] << 16) | ((uint64_t)p[3] << 24) |
           ((uint64_t)p[4] << 32) | ((uint64_t)p[5] << 40) | ((uint64_t)p[6] << 48) | ((uint64_t)p[7] << 56);
    return true;
}

bool shard_bytes_eq(const ShardBytesView* a, const ShardBytesView* b) {
    size_t la = a ? a->len : 0u;
    size_t lb = b ? b->len : 0u;
    if (la != lb) {
        return false;
    }
    if (la == 0u) {
        return true;
    }
    const uint8_t* da = shard_bytes_data(a);
    const uint8_t* db = shard_bytes_data(b);
    return da == db || memcmp(da, db, la) == 0;
}

int64_t shard_bytes_hash(const ShardBytesView* v) {
    uint64_t h = UINT64_C(14695981039346656037);
    if (v && v->len > 0u) {
        const uint8_t* data = shard_bytes_data(v);
        for (size_t i = 0u; i < v->len; i++) {
            h ^= (uint64_t)data[i];
            h *= UINT64_C(1099511628211);
        }
    }
    return (int64_t)h;
}

int64_t shard_bytes_compare(const ShardBytesView* a, const ShardBytesView* b) {
    size_t la = a ? a->len : 0u;
    size_t lb = b ? b->len : 0u;
    size_t min_len = la < lb ? la : lb;
    if (min_len > 0u) {
        int cmp = memcmp(shard_bytes_data(a), shard_bytes_data(b), min_len);
        if (cmp != 0) {
            return cmp < 0 ? INT64_C(-1) : INT64_C(1);
        }
    }
    if (la < lb) return INT64_C(-1);
    if (la > lb) return INT64_C(1);
    return INT64_C(0);
}

ShardString* shard_bytes_display(const ShardBytesView* v) {
    static const char hex_digits[] = "0123456789abcdef";
    size_t len = v ? v->len : 0u;
    const uint8_t* data = shard_bytes_data(v);
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    shard_sb_append_cstr(&sb, "Bytes(");
    shard_sb_append_int(&sb, (int64_t)len);
    if (len > 0u) {
        shard_sb_append_cstr(&sb, ": ");
        size_t show = len < 32u ? len : 32u;
        for (size_t i = 0u; i < show; i++) {
            char pair[2] = { hex_digits[(data[i] >> 4) & 0x0Fu], hex_digits[data[i] & 0x0Fu] };
            shard_sb_append_utf8(&sb, pair, 2u);
        }
        if (len > show) {
            shard_sb_append_cstr(&sb, "...");
        }
    }
    shard_sb_append_cstr(&sb, ")");
    return shard_sb_finish(&sb);
}

/* ============================================================================
 * ByteBuffer
 * ============================================================================ */

static void shard_bb_ensure_additional(ShardByteBuffer* bb, size_t additional) {
    if (additional == 0u) {
        return;
    }
    if (additional > ((size_t)-1) - bb->len) {
        shard_bytes_oom();
    }
    size_t needed = bb->len + additional;
    size_t cur_cap = (bb->buf && (bb->buf->header.flags & SHARD_RC_IMMORTAL) == 0u) ? bb->buf->cap : 0u;
    if (bb->buf != NULL && (bb->buf->header.flags & SHARD_RC_IMMORTAL) == 0u && bb->offset + needed <= cur_cap) {
        return;
    }
    if (bb->buf != NULL && (bb->buf->header.flags & SHARD_RC_IMMORTAL) == 0u && needed <= cur_cap) {
        if (bb->len > 0u && bb->offset > 0u) {
            memmove(bb->buf->data, bb->buf->data + bb->offset, bb->len);
        }
        bb->offset = 0u;
        return;
    }
    size_t next_cap = cur_cap == 0u ? 64u : cur_cap;
    while (next_cap < needed) {
        if (next_cap > ((size_t)-1) / 2u) {
            next_cap = needed;
            break;
        }
        next_cap *= 2u;
    }
    ShardBytesBuf* new_buf = shard_bytes_buf_alloc(next_cap);
    if (bb->len > 0u && bb->buf != NULL) {
        memcpy(new_buf->data, bb->buf->data + bb->offset, bb->len);
    }
    if (bb->buf != NULL) {
        shard_release(&bb->buf->header);
    }
    bb->buf = new_buf;
    bb->offset = 0u;
}

ShardByteBuffer* shard_bb_new(int64_t initial_cap) {
    if (initial_cap < 0) {
        shard_panic_cstr("ByteBuffer::withCapacity negative capacity");
        initial_cap = 0;
    }
    ShardByteBuffer* bb = (ShardByteBuffer*)shard_alloc_atomic(sizeof(ShardByteBuffer), &shard_ti_byte_buffer);
    bb->buf = initial_cap > 0 ? shard_bytes_buf_alloc((size_t)initial_cap) : NULL;
    bb->offset = 0u;
    bb->len = 0u;
    return bb;
}

int64_t shard_bb_length(const ShardByteBuffer* bb) {
    return bb ? (int64_t)bb->len : INT64_C(0);
}

int64_t shard_bb_capacity(const ShardByteBuffer* bb) {
    return (bb && bb->buf) ? (int64_t)bb->buf->cap : INT64_C(0);
}

bool shard_bb_is_empty(const ShardByteBuffer* bb) {
    return !bb || bb->len == 0u;
}

uint8_t shard_bb_get(const ShardByteBuffer* bb, int64_t index) {
    int64_t len = shard_bb_length(bb);
    shard_check_bounds(index, len, "ByteBuffer index out of bounds");
    if (index < 0 || index >= len) {
        return 0u;
    }
    return bb->buf->data[bb->offset + (size_t)index];
}

bool shard_bb_get_or_null(const ShardByteBuffer* bb, int64_t index, uint8_t* out) {
    if (!bb || !bb->buf || index < 0 || (size_t)index >= bb->len) {
        return false;
    }
    *out = bb->buf->data[bb->offset + (size_t)index];
    return true;
}

void shard_bb_set(ShardByteBuffer* bb, int64_t index, uint8_t value) {
    int64_t len = shard_bb_length(bb);
    shard_check_bounds(index, len, "ByteBuffer index out of bounds");
    if (!bb || !bb->buf || index < 0 || index >= len) {
        return;
    }
    bb->buf->data[bb->offset + (size_t)index] = value;
}

void shard_bb_reserve(ShardByteBuffer* bb, int64_t additional) {
    if (!bb || additional <= 0) {
        return;
    }
    shard_bb_ensure_additional(bb, (size_t)additional);
}

void shard_bb_clear(ShardByteBuffer* bb) {
    if (!bb) {
        return;
    }
    bb->offset = 0u;
    bb->len = 0u;
}

void shard_bb_append_raw(ShardByteBuffer* bb, const uint8_t* data, size_t len) {
    if (!bb || len == 0u || !data) {
        return;
    }
    shard_bb_ensure_additional(bb, len);
    memcpy(bb->buf->data + bb->offset + bb->len, data, len);
    bb->len += len;
}

void shard_bb_append_byte(ShardByteBuffer* bb, uint8_t value) {
    shard_bb_append_raw(bb, &value, 1u);
}

void shard_bb_append_bytes(ShardByteBuffer* bb, const ShardBytesView* src) {
    if (!bb || !src || src->len == 0u) {
        return;
    }
    shard_bb_append_raw(bb, shard_bytes_data(src), src->len);
}

void shard_bb_append_utf8(ShardByteBuffer* bb, const ShardString* value) {
    if (!bb || !value || value->byte_len == 0u || !value->bytes) {
        return;
    }
    shard_bb_append_raw(bb, (const uint8_t*)value->bytes, value->byte_len);
}

void shard_bb_append_u16_be(ShardByteBuffer* bb, uint16_t value) {
    uint8_t b[2] = { (uint8_t)(value >> 8), (uint8_t)(value & 0xFFu) };
    shard_bb_append_raw(bb, b, 2u);
}

void shard_bb_append_u32_be(ShardByteBuffer* bb, uint32_t value) {
    uint8_t b[4] = {
        (uint8_t)(value >> 24), (uint8_t)((value >> 16) & 0xFFu),
        (uint8_t)((value >> 8) & 0xFFu), (uint8_t)(value & 0xFFu)
    };
    shard_bb_append_raw(bb, b, 4u);
}

void shard_bb_append_u64_be(ShardByteBuffer* bb, uint64_t value) {
    uint8_t b[8] = {
        (uint8_t)(value >> 56), (uint8_t)((value >> 48) & 0xFFu),
        (uint8_t)((value >> 40) & 0xFFu), (uint8_t)((value >> 32) & 0xFFu),
        (uint8_t)((value >> 24) & 0xFFu), (uint8_t)((value >> 16) & 0xFFu),
        (uint8_t)((value >> 8) & 0xFFu), (uint8_t)(value & 0xFFu)
    };
    shard_bb_append_raw(bb, b, 8u);
}

void shard_bb_append_u16_le(ShardByteBuffer* bb, uint16_t value) {
    uint8_t b[2] = { (uint8_t)(value & 0xFFu), (uint8_t)(value >> 8) };
    shard_bb_append_raw(bb, b, 2u);
}

void shard_bb_append_u32_le(ShardByteBuffer* bb, uint32_t value) {
    uint8_t b[4] = {
        (uint8_t)(value & 0xFFu), (uint8_t)((value >> 8) & 0xFFu),
        (uint8_t)((value >> 16) & 0xFFu), (uint8_t)(value >> 24)
    };
    shard_bb_append_raw(bb, b, 4u);
}

void shard_bb_append_u64_le(ShardByteBuffer* bb, uint64_t value) {
    uint8_t b[8] = {
        (uint8_t)(value & 0xFFu), (uint8_t)((value >> 8) & 0xFFu),
        (uint8_t)((value >> 16) & 0xFFu), (uint8_t)((value >> 24) & 0xFFu),
        (uint8_t)((value >> 32) & 0xFFu), (uint8_t)((value >> 40) & 0xFFu),
        (uint8_t)((value >> 48) & 0xFFu), (uint8_t)(value >> 56)
    };
    shard_bb_append_raw(bb, b, 8u);
}

bool shard_bb_index_of_bytes(const ShardByteBuffer* bb, const ShardBytesView* needle, int64_t from, int64_t* out) {
    const uint8_t* hay = (bb && bb->buf && bb->len > 0u) ? (bb->buf->data + bb->offset) : (const uint8_t*)"";
    size_t hay_len = bb ? bb->len : 0u;
    const uint8_t* nd = shard_bytes_data(needle);
    size_t nd_len = needle ? needle->len : 0u;
    return shard_bytes_find_sub(hay, hay_len, nd, nd_len, from, out);
}

ShardBytesView* shard_bb_drain_prefix(ShardByteBuffer* bb, int64_t count) {
    int64_t len = shard_bb_length(bb);
    if (count < 0 || count > len) {
        shard_panic_cstr("ByteBuffer.drainPrefix count out of range");
        return &shard_bytes_empty_view;
    }
    if (count == 0) {
        return &shard_bytes_empty_view;
    }
    if (count == len) {
        return shard_bb_freeze(bb);
    }
    size_t take = (size_t)count;
    ShardBytesView* prefix = shard_bytes_from_raw(bb->buf->data + bb->offset, take);
    size_t rem = bb->len - take;
    memmove(bb->buf->data, bb->buf->data + bb->offset + take, rem);
    bb->offset = 0u;
    bb->len = rem;
    return prefix;
}

ShardBytesView* shard_bb_to_bytes(const ShardByteBuffer* bb) {
    if (!bb || !bb->buf || bb->len == 0u) {
        return &shard_bytes_empty_view;
    }
    return shard_bytes_from_raw(bb->buf->data + bb->offset, bb->len);
}

ShardBytesView* shard_bb_freeze(ShardByteBuffer* bb) {
    if (!bb || !bb->buf || bb->len == 0u) {
        if (bb) {
            bb->offset = 0u;
            bb->len = 0u;
        }
        return &shard_bytes_empty_view;
    }
    if (bb->offset == 0u) {
        ShardBytesBuf* owned = bb->buf;
        size_t len = bb->len;
        shard_rc_mark_atomic(&owned->header);
        bb->buf = NULL;
        bb->offset = 0u;
        bb->len = 0u;
        return shard_bytes_view_take_buf(owned, 0u, len);
    }
    ShardBytesView* view = shard_bytes_from_raw(bb->buf->data + bb->offset, bb->len);
    shard_release(&bb->buf->header);
    bb->buf = NULL;
    bb->offset = 0u;
    bb->len = 0u;
    return view;
}
