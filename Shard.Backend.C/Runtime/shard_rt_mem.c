#include "shard_rt.h"

#define SHARD_MEM_DEFAULT_THRESHOLD ((size_t)1024u)

struct ShardObjStack {
    ShardRcHeader** items;
    size_t len;
    size_t cap;
};

typedef struct ShardCcState {
    ShardRcHeader** roots;
    size_t roots_len;
    size_t roots_cap;
    size_t threshold;
    bool collecting;
    size_t drop_depth;
} ShardCcState;

static _Atomic size_t shard_mem_live_allocs = 0;
static _Thread_local ShardCcState shard_mem_cc = {
    NULL,
    0,
    0,
    SHARD_MEM_DEFAULT_THRESHOLD,
    false,
    0
};

static uint8_t shard_mem_color(const ShardRcHeader* obj) {
    return (uint8_t)(obj->flags & SHARD_RC_COLOR_MASK);
}

static void shard_mem_set_color(ShardRcHeader* obj, uint8_t color) {
    obj->flags = (uint8_t)((obj->flags & (uint8_t)~SHARD_RC_COLOR_MASK) | (color & SHARD_RC_COLOR_MASK));
}

static void shard_mem_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

static void shard_mem_stack_push(ShardObjStack* stack, ShardRcHeader* obj) {
    if (stack->len == stack->cap) {
        size_t new_cap = stack->cap == 0 ? 16u : stack->cap * 2u;
        if (new_cap < stack->cap || new_cap > ((size_t)-1) / sizeof(ShardRcHeader*)) {
            shard_mem_oom();
        }
        ShardRcHeader** next = (ShardRcHeader**)realloc(stack->items, new_cap * sizeof(ShardRcHeader*));
        if (!next) {
            shard_mem_oom();
        }
        stack->items = next;
        stack->cap = new_cap;
    }
    stack->items[stack->len++] = obj;
}

static ShardRcHeader* shard_mem_stack_pop(ShardObjStack* stack) {
    return stack->items[--stack->len];
}

static void shard_mem_stack_free(ShardObjStack* stack) {
    free(stack->items);
    stack->items = NULL;
    stack->len = 0;
    stack->cap = 0;
}

static void shard_mem_roots_push(ShardCcState* cc, ShardRcHeader* obj) {
    if (cc->roots_len == cc->roots_cap) {
        size_t new_cap = cc->roots_cap == 0 ? 64u : cc->roots_cap * 2u;
        if (new_cap < cc->roots_cap || new_cap > ((size_t)-1) / sizeof(ShardRcHeader*)) {
            shard_mem_oom();
        }
        ShardRcHeader** next = (ShardRcHeader**)realloc(cc->roots, new_cap * sizeof(ShardRcHeader*));
        if (!next) {
            shard_mem_oom();
        }
        cc->roots = next;
        cc->roots_cap = new_cap;
    }
    cc->roots[cc->roots_len++] = obj;
}

static void shard_mem_free_shell(ShardRcHeader* obj) {
    if (!obj || (obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    atomic_fetch_sub_explicit(&shard_mem_live_allocs, 1u, memory_order_relaxed);
    free(obj);
}

static void shard_mem_visit_mark_gray(ShardRcHeader* child, ShardObjStack* work) {
    if (!child || (child->flags & SHARD_RC_IMMORTAL) != 0u || (child->flags & SHARD_RC_IS_CYCLIC) == 0u) {
        return;
    }
    child->strong_rc--;
    if (shard_mem_color(child) != SHARD_RC_GRAY) {
        shard_mem_set_color(child, SHARD_RC_GRAY);
        shard_mem_stack_push(work, child);
    }
}

static void shard_mem_mark_gray(ShardRcHeader* root, ShardObjStack* work) {
    if (shard_mem_color(root) == SHARD_RC_GRAY) {
        return;
    }
    shard_mem_set_color(root, SHARD_RC_GRAY);
    shard_mem_stack_push(work, root);
    while (work->len > 0) {
        ShardRcHeader* u = shard_mem_stack_pop(work);
        if (u->type_info && u->type_info->trace_fn) {
            u->type_info->trace_fn(u, shard_mem_visit_mark_gray, work);
        }
    }
}

static void shard_mem_visit_scan_black(ShardRcHeader* child, ShardObjStack* work) {
    if (!child || (child->flags & SHARD_RC_IMMORTAL) != 0u || (child->flags & SHARD_RC_IS_CYCLIC) == 0u) {
        return;
    }
    child->strong_rc++;
    if (shard_mem_color(child) != SHARD_RC_BLACK) {
        shard_mem_set_color(child, SHARD_RC_BLACK);
        shard_mem_stack_push(work, child);
    }
}

static void shard_mem_scan_black(ShardRcHeader* root, ShardObjStack* black_work) {
    if (shard_mem_color(root) == SHARD_RC_BLACK) {
        return;
    }
    shard_mem_set_color(root, SHARD_RC_BLACK);
    shard_mem_stack_push(black_work, root);
    while (black_work->len > 0) {
        ShardRcHeader* u = shard_mem_stack_pop(black_work);
        if (u->type_info && u->type_info->trace_fn) {
            u->type_info->trace_fn(u, shard_mem_visit_scan_black, black_work);
        }
    }
}

static void shard_mem_visit_scan(ShardRcHeader* child, ShardObjStack* work) {
    if (!child || (child->flags & SHARD_RC_IMMORTAL) != 0u || (child->flags & SHARD_RC_IS_CYCLIC) == 0u) {
        return;
    }
    if (shard_mem_color(child) == SHARD_RC_GRAY) {
        shard_mem_stack_push(work, child);
    }
}

static void shard_mem_scan(ShardRcHeader* root, ShardObjStack* work, ShardObjStack* black_work) {
    if (shard_mem_color(root) != SHARD_RC_GRAY) {
        return;
    }
    shard_mem_stack_push(work, root);
    while (work->len > 0) {
        ShardRcHeader* u = shard_mem_stack_pop(work);
        if (shard_mem_color(u) != SHARD_RC_GRAY) {
            continue;
        }
        if (u->strong_rc > 0) {
            shard_mem_scan_black(u, black_work);
        } else {
            shard_mem_set_color(u, SHARD_RC_WHITE);
            if (u->type_info && u->type_info->trace_fn) {
                u->type_info->trace_fn(u, shard_mem_visit_scan, work);
            }
        }
    }
}

typedef struct ShardCollectContext {
    ShardObjStack work;
    ShardObjStack to_free;
    ShardObjStack green_to_release;
} ShardCollectContext;

static _Thread_local ShardCollectContext* shard_mem_active_collect = NULL;

static void shard_mem_visit_collect_white(ShardRcHeader* child, ShardObjStack* work) {
    if (!child || (child->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    if ((child->flags & SHARD_RC_IS_CYCLIC) == 0u) {
        shard_mem_stack_push(&shard_mem_active_collect->green_to_release, child);
        return;
    }
    if (shard_mem_color(child) == SHARD_RC_WHITE && (child->flags & SHARD_RC_BUFFERED) == 0u) {
        shard_mem_set_color(child, SHARD_RC_BLACK);
        shard_mem_stack_push(&shard_mem_active_collect->to_free, child);
        shard_mem_stack_push(work, child);
    }
}

static void shard_mem_collect_white(ShardRcHeader* root, ShardCollectContext* ctx) {
    if (shard_mem_color(root) != SHARD_RC_WHITE || (root->flags & SHARD_RC_BUFFERED) != 0u) {
        return;
    }
    ctx->work.len = 0;
    ctx->to_free.len = 0;
    ctx->green_to_release.len = 0;

    shard_mem_set_color(root, SHARD_RC_BLACK);
    shard_mem_stack_push(&ctx->to_free, root);
    shard_mem_stack_push(&ctx->work, root);

    ShardCollectContext* prev = shard_mem_active_collect;
    shard_mem_active_collect = ctx;
    while (ctx->work.len > 0) {
        ShardRcHeader* u = shard_mem_stack_pop(&ctx->work);
        if (u->type_info && u->type_info->trace_fn) {
            u->type_info->trace_fn(u, shard_mem_visit_collect_white, &ctx->work);
        }
    }
    shard_mem_active_collect = prev;

    for (size_t i = 0; i < ctx->green_to_release.len; i++) {
        shard_release(ctx->green_to_release.items[i]);
    }
    for (size_t i = 0; i < ctx->to_free.len; i++) {
        ShardRcHeader* obj = ctx->to_free.items[i];
        if (obj->type_info && obj->type_info->drop_fn) {
            obj->type_info->drop_fn(obj, false);
        }
    }
    for (size_t i = 0; i < ctx->to_free.len; i++) {
        ShardRcHeader* obj = ctx->to_free.items[i];
        if (obj->weak_rc == 0) {
            shard_mem_free_shell(obj);
        }
    }
}

static void shard_mem_collect_cycles(void) {
    ShardCcState* cc = &shard_mem_cc;
    if (cc->collecting || cc->drop_depth > 0u || cc->roots_len == 0u) {
        return;
    }
    cc->collecting = true;

    ShardRcHeader** local_roots = cc->roots;
    size_t count = cc->roots_len;
    cc->roots = NULL;
    cc->roots_len = 0u;
    cc->roots_cap = 0u;

    ShardObjStack work = { NULL, 0u, 0u };
    ShardObjStack black_work = { NULL, 0u, 0u };
    ShardCollectContext collect_ctx = {
        { NULL, 0u, 0u },
        { NULL, 0u, 0u },
        { NULL, 0u, 0u }
    };

    /* Pass 1: MarkRoots / MarkGray */
    for (size_t i = 0; i < count; i++) {
        ShardRcHeader* s = local_roots[i];
        if (shard_mem_color(s) == SHARD_RC_PURPLE) {
            shard_mem_mark_gray(s, &work);
        } else {
            s->flags &= (uint8_t)~SHARD_RC_BUFFERED;
            if (shard_mem_color(s) == SHARD_RC_BLACK && s->strong_rc == 0 && s->weak_rc == 0) {
                shard_mem_free_shell(s);
            }
            local_roots[i] = NULL;
        }
    }

    /* Pass 2: ScanRoots / Scan / ScanBlack */
    for (size_t i = 0; i < count; i++) {
        ShardRcHeader* s = local_roots[i];
        if (s != NULL) {
            shard_mem_scan(s, &work, &black_work);
        }
    }

    /* Pass 3: CollectRoots / CollectWhite */
    for (size_t i = 0; i < count; i++) {
        ShardRcHeader* s = local_roots[i];
        if (s == NULL) {
            continue;
        }
        s->flags &= (uint8_t)~SHARD_RC_BUFFERED;
        if (shard_mem_color(s) == SHARD_RC_WHITE) {
            shard_mem_collect_white(s, &collect_ctx);
        } else if (shard_mem_color(s) == SHARD_RC_PURPLE) {
            s->flags |= SHARD_RC_BUFFERED;
            shard_mem_roots_push(cc, s);
        } else if (shard_mem_color(s) == SHARD_RC_BLACK && s->strong_rc == 0 && s->weak_rc == 0) {
            shard_mem_free_shell(s);
        }
    }

    shard_mem_stack_free(&work);
    shard_mem_stack_free(&black_work);
    shard_mem_stack_free(&collect_ctx.work);
    shard_mem_stack_free(&collect_ctx.to_free);
    shard_mem_stack_free(&collect_ctx.green_to_release);
    free(local_roots);

    cc->collecting = false;
}

ShardRcHeader* shard_alloc(size_t size, const ShardTypeInfo* info) {
    if (size < sizeof(ShardRcHeader)) {
        size = sizeof(ShardRcHeader);
    }
    ShardRcHeader* obj = (ShardRcHeader*)calloc(1u, size);
    if (!obj) {
        shard_mem_oom();
    }
    obj->strong_rc = 1;
    obj->weak_rc = 0;
    obj->flags = (uint8_t)(SHARD_RC_BLACK | ((info && info->is_cyclic != 0u) ? SHARD_RC_IS_CYCLIC : 0u));
    obj->type_info = info;
    atomic_fetch_add_explicit(&shard_mem_live_allocs, 1u, memory_order_relaxed);
    return obj;
}

void shard_retain(ShardRcHeader* obj) {
    if (!obj || (obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    obj->strong_rc++;
    shard_mem_set_color(obj, SHARD_RC_BLACK);
}

void shard_release(ShardRcHeader* obj) {
    if (!obj || (obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    if (obj->strong_rc <= 0) {
        shard_panic_cstr("internal error: release on object with strong_rc <= 0");
        return;
    }
    obj->strong_rc--;
    if (obj->strong_rc == 0) {
        shard_mem_set_color(obj, SHARD_RC_BLACK);
        shard_mem_cc.drop_depth++;
        if (obj->type_info && obj->type_info->drop_fn) {
            obj->type_info->drop_fn(obj, true);
        }
        shard_mem_cc.drop_depth--;
        if ((obj->flags & SHARD_RC_BUFFERED) == 0u && obj->weak_rc == 0) {
            shard_mem_free_shell(obj);
        }
        if (shard_mem_cc.drop_depth == 0u &&
            !shard_mem_cc.collecting &&
            shard_mem_cc.roots_len >= shard_mem_cc.threshold &&
            shard_mem_cc.roots_len > 0u) {
            shard_mem_collect_cycles();
        }
    } else if ((obj->flags & SHARD_RC_IS_CYCLIC) != 0u) {
        if (shard_mem_color(obj) != SHARD_RC_PURPLE) {
            shard_mem_set_color(obj, SHARD_RC_PURPLE);
            if ((obj->flags & SHARD_RC_BUFFERED) == 0u) {
                obj->flags |= SHARD_RC_BUFFERED;
                shard_mem_roots_push(&shard_mem_cc, obj);
                if (shard_mem_cc.drop_depth == 0u &&
                    !shard_mem_cc.collecting &&
                    shard_mem_cc.roots_len >= shard_mem_cc.threshold) {
                    shard_mem_collect_cycles();
                }
            }
        }
    }
}

void shard_weak_retain(ShardRcHeader* obj) {
    if (!obj || (obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    obj->weak_rc++;
}

void shard_weak_release(ShardRcHeader* obj) {
    if (!obj || (obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return;
    }
    if (obj->weak_rc <= 0) {
        shard_panic_cstr("internal error: weak release on object with weak_rc <= 0");
        return;
    }
    obj->weak_rc--;
    if (obj->strong_rc == 0 && obj->weak_rc == 0 && (obj->flags & SHARD_RC_BUFFERED) == 0u) {
        shard_mem_free_shell(obj);
    }
}

ShardRcHeader* shard_weak_upgrade(ShardRcHeader* obj) {
    if (!obj) {
        return NULL;
    }
    if ((obj->flags & SHARD_RC_IMMORTAL) != 0u) {
        return obj;
    }
    if (obj->strong_rc > 0) {
        shard_retain(obj);
        return obj;
    }
    return NULL;
}

void shard_cc_collect_now(void) {
    shard_mem_collect_cycles();
}

void shard_cc_set_threshold(size_t n) {
    shard_mem_cc.threshold = n;
}

size_t shard_live_alloc_count(void) {
    return atomic_load_explicit(&shard_mem_live_allocs, memory_order_relaxed);
}

void shard_cc_free_thread_state(void) {
    free(shard_mem_cc.roots);
    shard_mem_cc.roots = NULL;
    shard_mem_cc.roots_len = 0u;
    shard_mem_cc.roots_cap = 0u;
}

void shard_check_bounds(int64_t idx, int64_t len, const char* msg) {
    if (idx < 0 || idx >= len) {
        shard_panic_cstr(msg ? msg : "index out of bounds");
    }
}

bool shard_raw_array_check_copy(
    int64_t src_len,
    int64_t src_idx,
    int64_t dst_len,
    int64_t dst_idx,
    int64_t count) {
    if (src_len < 0 || dst_len < 0 || src_idx < 0 || dst_idx < 0 || count < 0 ||
        src_idx > src_len || count > src_len - src_idx ||
        dst_idx > dst_len || count > dst_len - dst_idx) {
        shard_panic_cstr("RawArray::copy range out of bounds");
        return false;
    }
    return true;
}
