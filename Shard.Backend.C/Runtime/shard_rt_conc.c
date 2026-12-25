#include "shard_rt.h"

#ifdef _WIN32
#include <windows.h>
typedef SRWLOCK ShardConcMutex;
#define SHARD_CONC_MUTEX_INIT SRWLOCK_INIT
static void shard_cmutex_init(ShardConcMutex* m) { InitializeSRWLock(m); }
static void shard_cmutex_destroy(ShardConcMutex* m) { (void)m; }
static void shard_cmutex_lock(ShardConcMutex* m) { AcquireSRWLockExclusive(m); }
static void shard_cmutex_unlock(ShardConcMutex* m) { ReleaseSRWLockExclusive(m); }
#else
#include <pthread.h>
typedef pthread_mutex_t ShardConcMutex;
#define SHARD_CONC_MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
static void shard_cmutex_init(ShardConcMutex* m) { (void)pthread_mutex_init(m, NULL); }
static void shard_cmutex_destroy(ShardConcMutex* m) { (void)pthread_mutex_destroy(m); }
static void shard_cmutex_lock(ShardConcMutex* m) { (void)pthread_mutex_lock(m); }
static void shard_cmutex_unlock(ShardConcMutex* m) { (void)pthread_mutex_unlock(m); }
#endif

static void shard_conc2_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

/* ============================================================================
 * Deep-copy memoization context (open-addressing pointer hash map)
 * ============================================================================ */

static size_t shard_dc_hash(const void* p) {
    uint64_t x = (uint64_t)(uintptr_t)p;
    x = (x ^ (x >> 30)) * UINT64_C(0xBF58476D1CE4E5B9);
    x = (x ^ (x >> 27)) * UINT64_C(0x94D049BB133111EB);
    x = x ^ (x >> 31);
    return (size_t)x;
}

void shard_deepcopy_init(ShardDeepCopyCtx* ctx, bool atomic_alloc) {
    ctx->entries = NULL;
    ctx->cap = 0u;
    ctx->len = 0u;
    ctx->atomic_alloc = atomic_alloc;
}

void shard_deepcopy_free(ShardDeepCopyCtx* ctx) {
    free(ctx->entries);
    ctx->entries = NULL;
    ctx->cap = 0u;
    ctx->len = 0u;
}

void* shard_deepcopy_lookup(const ShardDeepCopyCtx* ctx, const void* src) {
    if (!ctx || !src || ctx->cap == 0u) {
        return NULL;
    }
    size_t mask = ctx->cap - 1u;
    size_t idx = shard_dc_hash(src) & mask;
    for (size_t probe = 0u; probe < ctx->cap; probe++) {
        const ShardDeepCopyEntry* e = &ctx->entries[idx];
        if (!e->used) {
            return NULL;
        }
        if (e->src == src) {
            return e->dst;
        }
        idx = (idx + 1u) & mask;
    }
    return NULL;
}

static void shard_deepcopy_grow(ShardDeepCopyCtx* ctx) {
    size_t new_cap = ctx->cap == 0u ? 32u : ctx->cap * 2u;
    ShardDeepCopyEntry* next = (ShardDeepCopyEntry*)calloc(new_cap, sizeof(ShardDeepCopyEntry));
    if (!next) {
        shard_conc2_oom();
    }
    size_t mask = new_cap - 1u;
    for (size_t i = 0u; i < ctx->cap; i++) {
        if (!ctx->entries[i].used) {
            continue;
        }
        size_t idx = shard_dc_hash(ctx->entries[i].src) & mask;
        while (next[idx].used) {
            idx = (idx + 1u) & mask;
        }
        next[idx] = ctx->entries[i];
    }
    free(ctx->entries);
    ctx->entries = next;
    ctx->cap = new_cap;
}

void shard_deepcopy_insert(ShardDeepCopyCtx* ctx, const void* src, void* dst) {
    if (!ctx || !src) {
        return;
    }
    if (ctx->len * 2u >= ctx->cap) {
        shard_deepcopy_grow(ctx);
    }
    size_t mask = ctx->cap - 1u;
    size_t idx = shard_dc_hash(src) & mask;
    while (ctx->entries[idx].used) {
        if (ctx->entries[idx].src == src) {
            ctx->entries[idx].dst = dst;
            return;
        }
        idx = (idx + 1u) & mask;
    }
    ctx->entries[idx].src = src;
    ctx->entries[idx].dst = dst;
    ctx->entries[idx].used = 1u;
    ctx->len++;
}

ShardRcHeader* shard_deepcopy_alloc(size_t size, const ShardTypeInfo* info, bool atomic_alloc) {
    return atomic_alloc ? shard_alloc_atomic(size, info) : shard_alloc(size, info);
}

/* ============================================================================
 * Smart Channel<T> (fast single-worker mode + safe cross-thread mode)
 * ============================================================================ */

struct ShardSelectState {
    _Atomic int32_t winner;
    ShardFiber* fiber;
};

typedef struct ShardChanWaiter {
    ShardFiber* fiber;
    ShardSelectState* select_state;
    int32_t arm_index;
    void* slot_ptr;
    _Atomic int32_t standalone_status; /* 0 = waiting, 1 = done, 2 = closed, 3 = cancelled */
    bool linked;
    struct ShardChanWaiter* prev;
    struct ShardChanWaiter* next;
} ShardChanWaiter;

struct ShardChannel {
    ShardRcHeader header;
    ShardWorker* home_worker;
    _Atomic bool is_shared;
    ShardConcMutex mu;
    int64_t capacity; /* -1 = unbounded, 0 = rendezvous, >0 = bounded */
    size_t elem_size;
    ShardValueDropFn elem_drop;
    ShardValueCopyFn elem_deep_copy;
    uint8_t* buf;
    size_t buf_cap;
    size_t head;
    size_t tail;
    size_t count;
    bool closed;
    ShardChanWaiter* send_waiters_head;
    ShardChanWaiter* send_waiters_tail;
    ShardChanWaiter* recv_waiters_head;
    ShardChanWaiter* recv_waiters_tail;
};

static void shard_chan_list_push(ShardChanWaiter** head, ShardChanWaiter** tail, ShardChanWaiter* w) {
    w->prev = *tail;
    w->next = NULL;
    w->linked = true;
    if (*tail != NULL) {
        (*tail)->next = w;
    } else {
        *head = w;
    }
    *tail = w;
}

static void shard_chan_list_remove(ShardChanWaiter** head, ShardChanWaiter** tail, ShardChanWaiter* w) {
    if (!w->linked) {
        return;
    }
    if (w->prev != NULL) {
        w->prev->next = w->next;
    } else {
        *head = w->next;
    }
    if (w->next != NULL) {
        w->next->prev = w->prev;
    } else {
        *tail = w->prev;
    }
    w->prev = NULL;
    w->next = NULL;
    w->linked = false;
}

static bool shard_chan_waiter_claim(ShardChanWaiter* w) {
    if (w->select_state != NULL) {
        int32_t expected = -1;
        return atomic_compare_exchange_strong_explicit(
            &w->select_state->winner, &expected, w->arm_index, memory_order_acq_rel, memory_order_relaxed);
    }
    int32_t expected = 0;
    return atomic_compare_exchange_strong_explicit(
        &w->standalone_status, &expected, 1, memory_order_acq_rel, memory_order_relaxed);
}

static void shard_chan_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardChannel* ch = (ShardChannel*)obj;
    if (ch->buf != NULL && ch->elem_drop != NULL && ch->elem_size > 0u) {
        for (size_t i = 0u; i < ch->count; i++) {
            size_t idx = (ch->head + i) % ch->buf_cap;
            ch->elem_drop(ch->buf + idx * ch->elem_size);
        }
    }
    free(ch->buf);
    ch->buf = NULL;
    shard_cmutex_destroy(&ch->mu);
}

static const ShardTypeInfo shard_ti_channel = {
    "Channel",
    0u,
    NULL,
    shard_chan_drop
};

ShardChannel* shard_channel_new(
    int64_t capacity,
    size_t elem_size,
    ShardValueDropFn elem_drop,
    ShardValueCopyFn elem_deep_copy) {
    ShardChannel* ch = (ShardChannel*)shard_alloc_atomic(sizeof(ShardChannel), &shard_ti_channel);
    ch->home_worker = shard_worker_current();
    atomic_init(&ch->is_shared, false);
    shard_cmutex_init(&ch->mu);
    ch->capacity = capacity < 0 ? INT64_C(-1) : capacity;
    ch->elem_size = elem_size;
    ch->elem_drop = elem_drop;
    ch->elem_deep_copy = elem_deep_copy;
    if (ch->capacity > 0 && elem_size > 0u) {
        ch->buf_cap = (size_t)ch->capacity;
        ch->buf = (uint8_t*)calloc(ch->buf_cap, elem_size);
        if (!ch->buf) {
            shard_conc2_oom();
        }
    } else if (ch->capacity < 0 && elem_size > 0u) {
        ch->buf_cap = 8u;
        ch->buf = (uint8_t*)calloc(ch->buf_cap, elem_size);
        if (!ch->buf) {
            shard_conc2_oom();
        }
    }
    return ch;
}

void shard_channel_mark_shared(ShardChannel* ch) {
    if (ch) {
        atomic_store_explicit(&ch->is_shared, true, memory_order_release);
    }
}

bool shard_channel_is_shared(const ShardChannel* ch) {
    return ch != NULL && atomic_load_explicit(&ch->is_shared, memory_order_acquire);
}

static bool shard_chan_lock_if_shared(ShardChannel* ch) {
    bool shared = atomic_load_explicit(&ch->is_shared, memory_order_acquire);
    if (shared) {
        shard_cmutex_lock(&ch->mu);
    }
    return shared;
}

static void shard_chan_unlock_if_shared(ShardChannel* ch, bool locked) {
    if (locked) {
        shard_cmutex_unlock(&ch->mu);
    }
}

static void shard_chan_buf_push(ShardChannel* ch, const void* val_ptr) {
    if (ch->elem_size == 0u) {
        ch->count++;
        return;
    }
    if (ch->capacity < 0 && ch->count == ch->buf_cap) {
        size_t new_cap = ch->buf_cap == 0u ? 8u : ch->buf_cap * 2u;
        uint8_t* next = (uint8_t*)calloc(new_cap, ch->elem_size);
        if (!next) {
            shard_conc2_oom();
        }
        for (size_t i = 0u; i < ch->count; i++) {
            size_t src_idx = (ch->head + i) % ch->buf_cap;
            memcpy(next + i * ch->elem_size, ch->buf + src_idx * ch->elem_size, ch->elem_size);
        }
        free(ch->buf);
        ch->buf = next;
        ch->buf_cap = new_cap;
        ch->head = 0u;
        ch->tail = ch->count;
    }
    memcpy(ch->buf + ch->tail * ch->elem_size, val_ptr, ch->elem_size);
    ch->tail = (ch->tail + 1u) % ch->buf_cap;
    ch->count++;
}

static void shard_chan_buf_pop(ShardChannel* ch, void* out_ptr) {
    if (ch->elem_size > 0u && out_ptr != NULL) {
        memcpy(out_ptr, ch->buf + ch->head * ch->elem_size, ch->elem_size);
    }
    ch->head = (ch->buf_cap > 0u) ? ((ch->head + 1u) % ch->buf_cap) : 0u;
    ch->count--;
}

static ShardChanWaiter* shard_chan_pop_live_waiter(ShardChanWaiter** head, ShardChanWaiter** tail) {
    while (*head != NULL) {
        ShardChanWaiter* w = *head;
        shard_chan_list_remove(head, tail, w);
        if (shard_chan_waiter_claim(w)) {
            return w;
        }
    }
    return NULL;
}

void shard_channel_close(ShardChannel* ch) {
    if (!ch) {
        return;
    }
    bool locked = shard_chan_lock_if_shared(ch);
    ch->closed = true;
    size_t wake_cap = 0u;
    size_t wake_len = 0u;
    ShardFiber** to_wake = NULL;

    while (ch->send_waiters_head != NULL) {
        ShardChanWaiter* w = ch->send_waiters_head;
        shard_chan_list_remove(&ch->send_waiters_head, &ch->send_waiters_tail, w);
        bool wake = false;
        if (w->select_state != NULL) {
            /* Do not win a closed arm; let select re-check if all arms closed */
            wake = true;
        } else {
            int32_t exp = 0;
            if (atomic_compare_exchange_strong_explicit(
                    &w->standalone_status, &exp, 2, memory_order_acq_rel, memory_order_relaxed)) {
                wake = true;
            }
        }
        if (wake) {
            if (wake_len == wake_cap) {
                wake_cap = wake_cap == 0u ? 8u : wake_cap * 2u;
                ShardFiber** nw = (ShardFiber**)realloc(to_wake, wake_cap * sizeof(ShardFiber*));
                if (!nw) {
                    shard_conc2_oom();
                }
                to_wake = nw;
            }
            to_wake[wake_len++] = w->fiber;
        }
    }
    while (ch->recv_waiters_head != NULL) {
        ShardChanWaiter* w = ch->recv_waiters_head;
        shard_chan_list_remove(&ch->recv_waiters_head, &ch->recv_waiters_tail, w);
        bool wake = false;
        if (w->select_state != NULL) {
            wake = true;
        } else {
            int32_t exp = 0;
            if (atomic_compare_exchange_strong_explicit(
                    &w->standalone_status, &exp, 2, memory_order_acq_rel, memory_order_relaxed)) {
                wake = true;
            }
        }
        if (wake) {
            if (wake_len == wake_cap) {
                wake_cap = wake_cap == 0u ? 8u : wake_cap * 2u;
                ShardFiber** nw = (ShardFiber**)realloc(to_wake, wake_cap * sizeof(ShardFiber*));
                if (!nw) {
                    shard_conc2_oom();
                }
                to_wake = nw;
            }
            to_wake[wake_len++] = w->fiber;
        }
    }
    shard_chan_unlock_if_shared(ch, locked);

    for (size_t i = 0u; i < wake_len; i++) {
        shard_worker_wake_fiber(to_wake[i]);
    }
    free(to_wake);
}

bool shard_channel_is_closed(ShardChannel* ch) {
    if (!ch) {
        return true;
    }
    bool locked = shard_chan_lock_if_shared(ch);
    bool closed = ch->closed;
    shard_chan_unlock_if_shared(ch, locked);
    return closed;
}

static void shard_chan_prepare_send_value(ShardChannel* ch, bool is_shared, const void* src, uint8_t* local_copy) {
    if (ch->elem_size == 0u) {
        return;
    }
    if (is_shared && ch->elem_deep_copy != NULL) {
        ch->elem_deep_copy(src, local_copy, false);
    } else {
        memcpy(local_copy, src, ch->elem_size);
    }
}

static void shard_chan_discard_prepared(ShardChannel* ch, bool is_shared, uint8_t* local_copy) {
    if (is_shared && ch->elem_size > 0u && ch->elem_deep_copy != NULL && ch->elem_drop != NULL) {
        ch->elem_drop(local_copy);
    }
}

bool shard_channel_try_send(ShardChannel* ch, void* value_ptr) {
    bool is_shared = atomic_load_explicit(&ch->is_shared, memory_order_acquire);
    uint8_t stack_buf[64];
    uint8_t* tmp = ch->elem_size <= sizeof(stack_buf) ? stack_buf : (uint8_t*)malloc(ch->elem_size);
    if (!tmp && ch->elem_size > 0u) {
        shard_conc2_oom();
    }
    shard_chan_prepare_send_value(ch, is_shared, value_ptr, tmp);

    bool locked = shard_chan_lock_if_shared(ch);
    if (ch->closed) {
        shard_chan_unlock_if_shared(ch, locked);
        shard_chan_discard_prepared(ch, is_shared, tmp);
        if (tmp != stack_buf) free(tmp);
        return false;
    }

    ShardChanWaiter* rw = shard_chan_pop_live_waiter(&ch->recv_waiters_head, &ch->recv_waiters_tail);
    if (rw != NULL) {
        if (ch->elem_size > 0u && rw->slot_ptr != NULL) {
            memcpy(rw->slot_ptr, tmp, ch->elem_size);
        }
        ShardFiber* wake = rw->fiber;
        shard_chan_unlock_if_shared(ch, locked);
        if (tmp != stack_buf) free(tmp);
        shard_chan_discard_prepared(ch, is_shared, (uint8_t*)value_ptr);
        shard_worker_wake_fiber(wake);
        return true;
    }

    if (ch->capacity < 0 || (ch->capacity > 0 && ch->count < (size_t)ch->capacity)) {
        shard_chan_buf_push(ch, tmp);
        shard_chan_unlock_if_shared(ch, locked);
        if (tmp != stack_buf) free(tmp);
        shard_chan_discard_prepared(ch, is_shared, (uint8_t*)value_ptr);
        return true;
    }

    shard_chan_unlock_if_shared(ch, locked);
    shard_chan_discard_prepared(ch, is_shared, tmp);
    if (tmp != stack_buf) free(tmp);
    return false;
}

bool shard_channel_try_recv(ShardChannel* ch, void* out_ptr) {
    bool locked = shard_chan_lock_if_shared(ch);
    if (ch->count > 0u) {
        shard_chan_buf_pop(ch, out_ptr);
        ShardChanWaiter* sw = shard_chan_pop_live_waiter(&ch->send_waiters_head, &ch->send_waiters_tail);
        ShardFiber* wake = NULL;
        if (sw != NULL) {
            shard_chan_buf_push(ch, sw->slot_ptr);
            wake = sw->fiber;
        }
        shard_chan_unlock_if_shared(ch, locked);
        if (wake != NULL) {
            shard_worker_wake_fiber(wake);
        }
        return true;
    }

    ShardChanWaiter* sw = shard_chan_pop_live_waiter(&ch->send_waiters_head, &ch->send_waiters_tail);
    if (sw != NULL) {
        if (ch->elem_size > 0u && out_ptr != NULL && sw->slot_ptr != NULL) {
            memcpy(out_ptr, sw->slot_ptr, ch->elem_size);
        }
        ShardFiber* wake = sw->fiber;
        shard_chan_unlock_if_shared(ch, locked);
        shard_worker_wake_fiber(wake);
        return true;
    }

    shard_chan_unlock_if_shared(ch, locked);
    return false;
}

static void shard_chan_cancel_cb(void* arg) {
    ShardChanWaiter* w = (ShardChanWaiter*)arg;
    int32_t expected = 0;
    if (atomic_compare_exchange_strong_explicit(
            &w->standalone_status, &expected, 3, memory_order_acq_rel, memory_order_relaxed)) {
        shard_worker_wake_fiber(w->fiber);
    }
}

/* Blocking send: 0 = ok (value consumed), 1 = closed, 2 = cancelled */
int32_t shard_channel_send(ShardChannel* ch, void* value_ptr, ShardCancelNode* cap_cancel) {
    ShardFiber* cur = shard_fiber_current();
    if (shard_cancel_is_active(cap_cancel, shard_fiber_active_cancel())) {
        return 2;
    }

    bool is_shared = atomic_load_explicit(&ch->is_shared, memory_order_acquire);
    uint8_t stack_buf[64];
    uint8_t* tmp = ch->elem_size <= sizeof(stack_buf) ? stack_buf : (uint8_t*)malloc(ch->elem_size);
    if (!tmp && ch->elem_size > 0u) {
        shard_conc2_oom();
    }
    shard_chan_prepare_send_value(ch, is_shared, value_ptr, tmp);

    bool locked = shard_chan_lock_if_shared(ch);
    if (ch->closed) {
        shard_chan_unlock_if_shared(ch, locked);
        shard_chan_discard_prepared(ch, is_shared, tmp);
        if (tmp != stack_buf) free(tmp);
        return 1;
    }

    ShardChanWaiter* rw = shard_chan_pop_live_waiter(&ch->recv_waiters_head, &ch->recv_waiters_tail);
    if (rw != NULL) {
        if (ch->elem_size > 0u && rw->slot_ptr != NULL) {
            memcpy(rw->slot_ptr, tmp, ch->elem_size);
        }
        ShardFiber* wake = rw->fiber;
        shard_chan_unlock_if_shared(ch, locked);
        if (tmp != stack_buf) free(tmp);
        shard_chan_discard_prepared(ch, is_shared, (uint8_t*)value_ptr);
        shard_worker_wake_fiber(wake);
        return 0;
    }

    if (ch->capacity < 0 || (ch->capacity > 0 && ch->count < (size_t)ch->capacity)) {
        shard_chan_buf_push(ch, tmp);
        shard_chan_unlock_if_shared(ch, locked);
        if (tmp != stack_buf) free(tmp);
        shard_chan_discard_prepared(ch, is_shared, (uint8_t*)value_ptr);
        return 0;
    }

    ShardChanWaiter waiter;
    memset(&waiter, 0, sizeof(waiter));
    waiter.fiber = cur;
    waiter.slot_ptr = tmp;
    atomic_init(&waiter.standalone_status, 0);
    shard_chan_list_push(&ch->send_waiters_head, &ch->send_waiters_tail, &waiter);
    shard_chan_unlock_if_shared(ch, locked);

    ShardCancelWaiter cw1 = { 0 };
    ShardCancelWaiter cw2 = { 0 };
    ShardCancelNode* active_c = shard_fiber_active_cancel();
    bool reg1 = false, reg2 = false;
    if (cap_cancel) {
        shard_cancel_register_waiter(cap_cancel, &cw1, shard_chan_cancel_cb, &waiter);
        reg1 = true;
    }
    if (active_c && active_c != cap_cancel) {
        shard_cancel_register_waiter(active_c, &cw2, shard_chan_cancel_cb, &waiter);
        reg2 = true;
    }

    while (atomic_load_explicit(&waiter.standalone_status, memory_order_acquire) == 0) {
        shard_fiber_set_suspended(cur);
        shard_worker_schedule(shard_fiber_worker(cur));
    }

    if (reg1) shard_cancel_unregister_waiter(cap_cancel, &cw1);
    if (reg2) shard_cancel_unregister_waiter(active_c, &cw2);

    locked = shard_chan_lock_if_shared(ch);
    shard_chan_list_remove(&ch->send_waiters_head, &ch->send_waiters_tail, &waiter);
    shard_chan_unlock_if_shared(ch, locked);

    int32_t st = atomic_load_explicit(&waiter.standalone_status, memory_order_acquire);
    if (st != 1) {
        shard_chan_discard_prepared(ch, is_shared, tmp);
    } else {
        shard_chan_discard_prepared(ch, is_shared, (uint8_t*)value_ptr);
    }
    if (tmp != stack_buf) free(tmp);
    if (st == 1) return 0;
    if (st == 2) return 1;
    return 2;
}

/* Blocking recv: 0 = ok, 1 = closed, 2 = cancelled */
int32_t shard_channel_recv(ShardChannel* ch, void* out_ptr, ShardCancelNode* cap_cancel) {
    ShardFiber* cur = shard_fiber_current();
    if (shard_cancel_is_active(cap_cancel, shard_fiber_active_cancel())) {
        return 2;
    }

    bool locked = shard_chan_lock_if_shared(ch);
    if (ch->count > 0u) {
        shard_chan_buf_pop(ch, out_ptr);
        ShardChanWaiter* sw = shard_chan_pop_live_waiter(&ch->send_waiters_head, &ch->send_waiters_tail);
        ShardFiber* wake = NULL;
        if (sw != NULL) {
            shard_chan_buf_push(ch, sw->slot_ptr);
            wake = sw->fiber;
        }
        shard_chan_unlock_if_shared(ch, locked);
        if (wake != NULL) {
            shard_worker_wake_fiber(wake);
        }
        return 0;
    }

    ShardChanWaiter* sw = shard_chan_pop_live_waiter(&ch->send_waiters_head, &ch->send_waiters_tail);
    if (sw != NULL) {
        if (ch->elem_size > 0u && out_ptr != NULL && sw->slot_ptr != NULL) {
            memcpy(out_ptr, sw->slot_ptr, ch->elem_size);
        }
        ShardFiber* wake = sw->fiber;
        shard_chan_unlock_if_shared(ch, locked);
        shard_worker_wake_fiber(wake);
        return 0;
    }

    if (ch->closed) {
        shard_chan_unlock_if_shared(ch, locked);
        return 1;
    }

    ShardChanWaiter waiter;
    memset(&waiter, 0, sizeof(waiter));
    waiter.fiber = cur;
    waiter.slot_ptr = out_ptr;
    atomic_init(&waiter.standalone_status, 0);
    shard_chan_list_push(&ch->recv_waiters_head, &ch->recv_waiters_tail, &waiter);
    shard_chan_unlock_if_shared(ch, locked);

    ShardCancelWaiter cw1 = { 0 };
    ShardCancelWaiter cw2 = { 0 };
    ShardCancelNode* active_c = shard_fiber_active_cancel();
    bool reg1 = false, reg2 = false;
    if (cap_cancel) {
        shard_cancel_register_waiter(cap_cancel, &cw1, shard_chan_cancel_cb, &waiter);
        reg1 = true;
    }
    if (active_c && active_c != cap_cancel) {
        shard_cancel_register_waiter(active_c, &cw2, shard_chan_cancel_cb, &waiter);
        reg2 = true;
    }

    while (atomic_load_explicit(&waiter.standalone_status, memory_order_acquire) == 0) {
        shard_fiber_set_suspended(cur);
        shard_worker_schedule(shard_fiber_worker(cur));
    }

    if (reg1) shard_cancel_unregister_waiter(cap_cancel, &cw1);
    if (reg2) shard_cancel_unregister_waiter(active_c, &cw2);

    locked = shard_chan_lock_if_shared(ch);
    shard_chan_list_remove(&ch->recv_waiters_head, &ch->recv_waiters_tail, &waiter);
    shard_chan_unlock_if_shared(ch, locked);

    int32_t st = atomic_load_explicit(&waiter.standalone_status, memory_order_acquire);
    if (st == 1) return 0;
    if (st == 2) return 1;
    return 2;
}

/* ============================================================================
 * Multi-arm select with fairness & atomic winner arbitration
 * ============================================================================ */

typedef struct ShardSelectEventArg {
    ShardSelectState* sel;
    int32_t arm_index;
} ShardSelectEventArg;

static void shard_select_event_cb(void* arg) {
    ShardSelectEventArg* ev = (ShardSelectEventArg*)arg;
    int32_t expected = -1;
    if (atomic_compare_exchange_strong_explicit(
            &ev->sel->winner, &expected, ev->arm_index, memory_order_acq_rel, memory_order_relaxed)) {
        shard_worker_wake_fiber(ev->sel->fiber);
    }
}

int32_t shard_select(ShardSelectOp* ops, int32_t count, ShardCancelNode* cap_cancel) {
    if (count <= 0) {
        shard_panic_cstr("select requires at least one arm");
        return -1;
    }
    ShardFiber* cur = shard_fiber_current();
    ShardWorker* w = shard_fiber_worker(cur);
    ShardCancelNode* active_c = shard_fiber_active_cancel();

    for (;;) {
        int32_t start = (int32_t)(shard_worker_rand_u64(w) % (uint64_t)count);
        int32_t else_idx = -1;
        int32_t after_idx = -1;
        int64_t min_after_ms = 0;
        int32_t cancelled_idx = -1;

        for (int32_t i = 0; i < count; i++) {
            int32_t idx = (start + i) % count;
            ShardSelectOp* op = &ops[idx];
            switch (op->kind) {
                case SHARD_SELECT_RECV:
                    if (shard_channel_try_recv(op->chan, op->value_ptr)) {
                        return idx;
                    }
                    break;
                case SHARD_SELECT_SEND:
                    if (shard_channel_try_send(op->chan, op->value_ptr)) {
                        return idx;
                    }
                    break;
                case SHARD_SELECT_AFTER:
                    if (op->duration_ms <= 0) {
                        return idx;
                    }
                    if (after_idx < 0 || op->duration_ms < min_after_ms) {
                        after_idx = idx;
                        min_after_ms = op->duration_ms;
                    }
                    break;
                case SHARD_SELECT_CANCELLED:
                    if (shard_cancel_is_active(cap_cancel, active_c)) {
                        return idx;
                    }
                    cancelled_idx = idx;
                    break;
                case SHARD_SELECT_ELSE:
                    else_idx = idx;
                    break;
                default:
                    break;
            }
        }

        if (else_idx >= 0) {
            return else_idx;
        }

        ShardSelectState sel;
        atomic_init(&sel.winner, -1);
        sel.fiber = cur;

        ShardChanWaiter* waiters = (ShardChanWaiter*)calloc((size_t)count, sizeof(ShardChanWaiter));
        uint8_t** send_tmps = (uint8_t**)calloc((size_t)count, sizeof(uint8_t*));
        bool* send_is_shared = (bool*)calloc((size_t)count, sizeof(bool));
        if (!waiters || !send_tmps || !send_is_shared) {
            shard_conc2_oom();
        }

        bool any_live_wait = false;
        int32_t immediate_win = -1;

        for (int32_t i = 0; i < count && immediate_win < 0; i++) {
            int32_t idx = (start + i) % count;
            ShardSelectOp* op = &ops[idx];
            if (op->kind != SHARD_SELECT_RECV && op->kind != SHARD_SELECT_SEND) {
                continue;
            }
            ShardChannel* ch = op->chan;
            if (op->kind == SHARD_SELECT_SEND) {
                bool is_sh = atomic_load_explicit(&ch->is_shared, memory_order_acquire);
                send_is_shared[idx] = is_sh;
                if (ch->elem_size > 0u) {
                    send_tmps[idx] = (uint8_t*)malloc(ch->elem_size);
                    if (!send_tmps[idx]) shard_conc2_oom();
                }
                shard_chan_prepare_send_value(ch, is_sh, op->value_ptr, send_tmps[idx]);
                bool locked = shard_chan_lock_if_shared(ch);
                if (ch->closed) {
                    shard_chan_unlock_if_shared(ch, locked);
                    shard_chan_discard_prepared(ch, is_sh, send_tmps[idx]);
                    free(send_tmps[idx]);
                    send_tmps[idx] = NULL;
                    continue;
                }
                ShardChanWaiter* rw = shard_chan_pop_live_waiter(&ch->recv_waiters_head, &ch->recv_waiters_tail);
                if (rw != NULL) {
                    int32_t exp = -1;
                    if (atomic_compare_exchange_strong_explicit(&sel.winner, &exp, idx, memory_order_acq_rel, memory_order_relaxed)) {
                        if (ch->elem_size > 0u && rw->slot_ptr != NULL) {
                            memcpy(rw->slot_ptr, send_tmps[idx], ch->elem_size);
                        }
                        ShardFiber* wake = rw->fiber;
                        shard_chan_unlock_if_shared(ch, locked);
                        free(send_tmps[idx]);
                        send_tmps[idx] = NULL;
                        shard_worker_wake_fiber(wake);
                        immediate_win = idx;
                        break;
                    }
                }
                if (ch->capacity < 0 || (ch->capacity > 0 && ch->count < (size_t)ch->capacity)) {
                    int32_t exp = -1;
                    if (atomic_compare_exchange_strong_explicit(&sel.winner, &exp, idx, memory_order_acq_rel, memory_order_relaxed)) {
                        shard_chan_buf_push(ch, send_tmps[idx]);
                        shard_chan_unlock_if_shared(ch, locked);
                        free(send_tmps[idx]);
                        send_tmps[idx] = NULL;
                        immediate_win = idx;
                        break;
                    }
                }
                waiters[idx].fiber = cur;
                waiters[idx].select_state = &sel;
                waiters[idx].arm_index = idx;
                waiters[idx].slot_ptr = send_tmps[idx];
                shard_chan_list_push(&ch->send_waiters_head, &ch->send_waiters_tail, &waiters[idx]);
                shard_chan_unlock_if_shared(ch, locked);
                any_live_wait = true;
            } else {
                bool locked = shard_chan_lock_if_shared(ch);
                if (ch->count > 0u) {
                    int32_t exp = -1;
                    if (atomic_compare_exchange_strong_explicit(&sel.winner, &exp, idx, memory_order_acq_rel, memory_order_relaxed)) {
                        shard_chan_buf_pop(ch, op->value_ptr);
                        ShardChanWaiter* sw = shard_chan_pop_live_waiter(&ch->send_waiters_head, &ch->send_waiters_tail);
                        ShardFiber* wake = NULL;
                        if (sw != NULL) {
                            shard_chan_buf_push(ch, sw->slot_ptr);
                            wake = sw->fiber;
                        }
                        shard_chan_unlock_if_shared(ch, locked);
                        if (wake) shard_worker_wake_fiber(wake);
                        immediate_win = idx;
                        break;
                    }
                }
                ShardChanWaiter* sw = shard_chan_pop_live_waiter(&ch->send_waiters_head, &ch->send_waiters_tail);
                if (sw != NULL) {
                    int32_t exp = -1;
                    if (atomic_compare_exchange_strong_explicit(&sel.winner, &exp, idx, memory_order_acq_rel, memory_order_relaxed)) {
                        if (ch->elem_size > 0u && op->value_ptr != NULL && sw->slot_ptr != NULL) {
                            memcpy(op->value_ptr, sw->slot_ptr, ch->elem_size);
                        }
                        ShardFiber* wake = sw->fiber;
                        shard_chan_unlock_if_shared(ch, locked);
                        shard_worker_wake_fiber(wake);
                        immediate_win = idx;
                        break;
                    }
                }
                if (ch->closed) {
                    shard_chan_unlock_if_shared(ch, locked);
                    continue;
                }
                waiters[idx].fiber = cur;
                waiters[idx].select_state = &sel;
                waiters[idx].arm_index = idx;
                waiters[idx].slot_ptr = op->value_ptr;
                shard_chan_list_push(&ch->recv_waiters_head, &ch->recv_waiters_tail, &waiters[idx]);
                shard_chan_unlock_if_shared(ch, locked);
                any_live_wait = true;
            }
        }

        ShardTimerEntry* te = NULL;
        ShardSelectEventArg timer_ev = { &sel, after_idx };
        if (immediate_win < 0 && after_idx >= 0) {
            te = shard_worker_add_timer(w, shard_monotonic_ms() + min_after_ms, shard_select_event_cb, &timer_ev);
            any_live_wait = true;
        }

        int32_t cancel_arm_val = cancelled_idx >= 0 ? cancelled_idx : -2;
        ShardSelectEventArg cancel_ev = { &sel, cancel_arm_val };
        ShardCancelWaiter cw1 = { 0 };
        ShardCancelWaiter cw2 = { 0 };
        bool reg1 = false, reg2 = false;
        if (immediate_win < 0 && (cancelled_idx >= 0 || cap_cancel != NULL || active_c != NULL)) {
            if (cap_cancel) {
                shard_cancel_register_waiter(cap_cancel, &cw1, shard_select_event_cb, &cancel_ev);
                reg1 = true;
                any_live_wait = true;
            }
            if (active_c && active_c != cap_cancel) {
                shard_cancel_register_waiter(active_c, &cw2, shard_select_event_cb, &cancel_ev);
                reg2 = true;
                any_live_wait = true;
            }
        }

        if (immediate_win < 0 && any_live_wait && atomic_load_explicit(&sel.winner, memory_order_acquire) == -1) {
            shard_fiber_set_suspended(cur);
            shard_worker_schedule(w);
        }

        if (te != NULL) shard_worker_cancel_timer(w, te);
        if (reg1) shard_cancel_unregister_waiter(cap_cancel, &cw1);
        if (reg2) shard_cancel_unregister_waiter(active_c, &cw2);

        int32_t won = immediate_win >= 0 ? immediate_win : atomic_load_explicit(&sel.winner, memory_order_acquire);

        for (int32_t i = 0; i < count; i++) {
            if (ops[i].kind != SHARD_SELECT_RECV && ops[i].kind != SHARD_SELECT_SEND) {
                continue;
            }
            ShardChannel* ch = ops[i].chan;
            bool locked = shard_chan_lock_if_shared(ch);
            if (ops[i].kind == SHARD_SELECT_SEND) {
                shard_chan_list_remove(&ch->send_waiters_head, &ch->send_waiters_tail, &waiters[i]);
            } else {
                shard_chan_list_remove(&ch->recv_waiters_head, &ch->recv_waiters_tail, &waiters[i]);
            }
            shard_chan_unlock_if_shared(ch, locked);

            if (send_tmps[i] != NULL) {
                if (won != i) {
                    shard_chan_discard_prepared(ch, send_is_shared[i], send_tmps[i]);
                }
                free(send_tmps[i]);
            }
        }
        free(waiters);
        free(send_tmps);
        free(send_is_shared);

        if (won >= 0) {
            return won;
        }
        if (won == -2) {
            shard_panic_cstr("cancelled");
            return -2;
        }
        if (!any_live_wait) {
            shard_panic_cstr("select: all channels closed");
            return -1;
        }
        /* All closed check: if every channel arm is closed and no after/cancelled arm exists, panic */
        bool has_open_chan = false;
        for (int32_t i = 0; i < count; i++) {
            if ((ops[i].kind == SHARD_SELECT_RECV || ops[i].kind == SHARD_SELECT_SEND) && !shard_channel_is_closed(ops[i].chan)) {
                has_open_chan = true;
                break;
            }
        }
        if (!has_open_chan && after_idx < 0 && cancelled_idx < 0) {
            shard_panic_cstr("select: all channels closed");
            return -1;
        }
    }
}

/* ============================================================================
 * Shared<T> (immutable atomic-RC wrapper)
 * ============================================================================ */

struct ShardShared {
    ShardRcHeader header;
    size_t value_size;
    ShardValueDropFn value_drop;
    uint8_t* data;
};

static void shard_shared_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardShared* sh = (ShardShared*)obj;
    if (sh->data != NULL) {
        if (sh->value_drop != NULL) {
            sh->value_drop(sh->data);
        }
        free(sh->data);
        sh->data = NULL;
    }
}

static const ShardTypeInfo shard_ti_shared = {
    "Shared",
    0u,
    NULL,
    shard_shared_drop
};

ShardShared* shard_shared_new(size_t value_size, const void* copied_value_ptr, ShardValueDropFn value_drop) {
    ShardShared* sh = (ShardShared*)shard_alloc_atomic(sizeof(ShardShared), &shard_ti_shared);
    sh->value_size = value_size;
    sh->value_drop = value_drop;
    if (value_size > 0u) {
        sh->data = (uint8_t*)malloc(value_size);
        if (!sh->data) {
            shard_conc2_oom();
        }
        memcpy(sh->data, copied_value_ptr, value_size);
    }
    return sh;
}

const void* shard_shared_data(const ShardShared* shared) {
    return shared ? shared->data : NULL;
}

/* ============================================================================
 * Threads & ThreadHandle<T> (isolated OS threads, non-blocking fiber join)
 * ============================================================================ */

typedef struct ShardThreadWaiter {
    ShardFiber* fiber;
    struct ShardThreadWaiter* next;
} ShardThreadWaiter;

struct ShardThreadHandle {
    ShardRcHeader header;
    ShardConcMutex mu;
#ifdef _WIN32
    HANDLE os_thread;
#else
    pthread_t os_thread;
#endif
    bool thread_valid;
    bool joined_os;
    bool done;
    bool panicked;
    ShardString* panic_msg;
    void* closure_env;
    ShardThreadEntryFn entry_fn;
    ShardValueDropFn closure_drop;
    ShardValueDropFn result_drop;
    ShardValueCopyFn result_deep_copy;
    size_t result_size;
    uint8_t* result_buf;
    ShardThreadWaiter* waiters;
};

static void shard_thread_handle_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardThreadHandle* h = (ShardThreadHandle*)obj;
    if (h->thread_valid && !h->joined_os) {
#ifdef _WIN32
        (void)CloseHandle(h->os_thread);
#else
        (void)pthread_detach(h->os_thread);
#endif
        h->thread_valid = false;
    }
    if (h->result_buf != NULL) {
        if (h->done && !h->panicked && h->result_drop != NULL) {
            h->result_drop(h->result_buf);
        }
        free(h->result_buf);
        h->result_buf = NULL;
    }
    if (h->panic_msg != NULL) {
        shard_str_release(h->panic_msg);
        h->panic_msg = NULL;
    }
    shard_cmutex_destroy(&h->mu);
}

static const ShardTypeInfo shard_ti_thread = {
    "ThreadHandle",
    0u,
    NULL,
    shard_thread_handle_drop
};

static void shard_thread_entry_common(ShardThreadHandle* h) {
    (void)shard_worker_current();
    shard_panic_set_unwind(true);

    uint8_t* local_res = NULL;
    if (h->result_size > 0u) {
        local_res = (uint8_t*)calloc(1u, h->result_size);
        if (!local_res) {
            shard_conc2_oom();
        }
    }

    if (h->entry_fn != NULL) {
        h->entry_fn(h->closure_env, local_res);
    }
    if (h->closure_env != NULL && h->closure_drop != NULL) {
        h->closure_drop(&h->closure_env);
        h->closure_env = NULL;
    }

    bool did_panic = shard_panic_is_pending();
    ShardString* pmsg = NULL;
    if (did_panic) {
        pmsg = shard_panic_take_message();
        free(local_res);
        local_res = NULL;
    } else if (h->result_size > 0u && local_res != NULL) {
        uint8_t* detached = (uint8_t*)calloc(1u, h->result_size);
        if (!detached) {
            shard_conc2_oom();
        }
        if (h->result_deep_copy != NULL) {
            h->result_deep_copy(local_res, detached, true);
            if (h->result_drop != NULL) {
                h->result_drop(local_res);
            }
            free(local_res);
        } else {
            memcpy(detached, local_res, h->result_size);
            free(local_res);
        }
        local_res = detached;
    }

    shard_cc_collect_now();
    shard_cc_free_thread_state();
    shard_conc_shutdown_thread();

    shard_cmutex_lock(&h->mu);
    h->panicked = did_panic;
    h->panic_msg = pmsg;
    h->result_buf = local_res;
    h->done = true;
    ShardThreadWaiter* waiters = h->waiters;
    h->waiters = NULL;
    shard_cmutex_unlock(&h->mu);

    while (waiters != NULL) {
        ShardThreadWaiter* next = waiters->next;
        shard_worker_wake_fiber(waiters->fiber);
        waiters = next;
    }

    shard_release(&h->header);
}

#ifdef _WIN32
static DWORD WINAPI shard_win32_thread_proc(LPVOID param) {
    shard_thread_entry_common((ShardThreadHandle*)param);
    return 0u;
}
#else
static void* shard_posix_thread_proc(void* param) {
    shard_thread_entry_common((ShardThreadHandle*)param);
    return NULL;
}
#endif

ShardThreadHandle* shard_thread_spawn(
    size_t result_size,
    void* copied_closure_env,
    ShardThreadEntryFn entry_fn,
    ShardValueDropFn closure_drop,
    ShardValueDropFn result_drop,
    ShardValueCopyFn result_deep_copy) {
    ShardThreadHandle* h = (ShardThreadHandle*)shard_alloc_atomic(sizeof(ShardThreadHandle), &shard_ti_thread);
    shard_cmutex_init(&h->mu);
    h->closure_env = copied_closure_env;
    h->entry_fn = entry_fn;
    h->closure_drop = closure_drop;
    h->result_drop = result_drop;
    h->result_deep_copy = result_deep_copy;
    h->result_size = result_size;

    shard_retain(&h->header); /* Ref owned by spawned OS thread */
#ifdef _WIN32
    h->os_thread = CreateThread(NULL, 0u, shard_win32_thread_proc, h, 0u, NULL);
    if (!h->os_thread) {
        shard_release(&h->header);
        shard_panic_cstr("failed to spawn OS thread");
        return h;
    }
    h->thread_valid = true;
#else
    if (pthread_create(&h->os_thread, NULL, shard_posix_thread_proc, h) != 0) {
        shard_release(&h->header);
        shard_panic_cstr("failed to spawn OS thread");
        return h;
    }
    h->thread_valid = true;
#endif
    return h;
}

int32_t shard_thread_join(ShardThreadHandle* h, void* out_ptr, ShardString** panic_msg_out) {
    if (!h) {
        if (panic_msg_out) *panic_msg_out = shard_str_from_cstr("null thread handle");
        return 1;
    }
    ShardFiber* cur = shard_fiber_current();
    for (;;) {
        shard_cmutex_lock(&h->mu);
        if (h->done) {
            bool panicked = h->panicked;
            if (!h->joined_os && h->thread_valid) {
                h->joined_os = true;
#ifdef _WIN32
                HANDLE th = h->os_thread;
                h->thread_valid = false;
                shard_cmutex_unlock(&h->mu);
                (void)WaitForSingleObject(th, INFINITE);
                (void)CloseHandle(th);
#else
                pthread_t th = h->os_thread;
                h->thread_valid = false;
                shard_cmutex_unlock(&h->mu);
                (void)pthread_join(th, NULL);
#endif
                shard_cmutex_lock(&h->mu);
            }
            if (panicked) {
                if (panic_msg_out) {
                    *panic_msg_out = h->panic_msg ? shard_str_retain(h->panic_msg) : shard_str_from_cstr("panic");
                }
                shard_cmutex_unlock(&h->mu);
                return 1;
            }
            if (out_ptr != NULL && h->result_buf != NULL && h->result_size > 0u) {
                if (h->result_deep_copy != NULL) {
                    h->result_deep_copy(h->result_buf, out_ptr, false);
                } else {
                    memcpy(out_ptr, h->result_buf, h->result_size);
                }
            }
            shard_cmutex_unlock(&h->mu);
            return 0;
        }
        ShardThreadWaiter waiter;
        waiter.fiber = cur;
        waiter.next = h->waiters;
        h->waiters = &waiter;
        shard_fiber_set_suspended(cur);
        shard_cmutex_unlock(&h->mu);
        shard_worker_schedule(shard_fiber_worker(cur));
    }
}
