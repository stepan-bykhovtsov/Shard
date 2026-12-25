#include "shard_rt.h"

#include <signal.h>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#else
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <time.h>
#include <unistd.h>
#include "ThirdParty/minicoro.h"
#if defined(__linux__)
#include <sys/epoll.h>
#include <sys/eventfd.h>
#elif defined(__APPLE__) || defined(__FreeBSD__) || defined(__OpenBSD__) || defined(__NetBSD__)
#include <sys/event.h>
#define SHARD_USE_KQUEUE 1
#endif
#endif

/* ============================================================================
 * Platform lock / wake primitives (shared internally with shard_rt_conc.c)
 * ============================================================================ */

#ifdef _WIN32
typedef SRWLOCK ShardOsMutex;
#define SHARD_OS_MUTEX_INIT SRWLOCK_INIT
static void shard_os_mutex_init(ShardOsMutex* m) { InitializeSRWLock(m); }
static void shard_os_mutex_destroy(ShardOsMutex* m) { (void)m; }
static void shard_os_mutex_lock(ShardOsMutex* m) { AcquireSRWLockExclusive(m); }
static void shard_os_mutex_unlock(ShardOsMutex* m) { ReleaseSRWLockExclusive(m); }
#else
typedef pthread_mutex_t ShardOsMutex;
#define SHARD_OS_MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
static void shard_os_mutex_init(ShardOsMutex* m) { (void)pthread_mutex_init(m, NULL); }
static void shard_os_mutex_destroy(ShardOsMutex* m) { (void)pthread_mutex_destroy(m); }
static void shard_os_mutex_lock(ShardOsMutex* m) { (void)pthread_mutex_lock(m); }
static void shard_os_mutex_unlock(ShardOsMutex* m) { (void)pthread_mutex_unlock(m); }
#endif

static ShardOsMutex shard_global_io_mutex = SHARD_OS_MUTEX_INIT;
static _Atomic bool shard_conc_initialized = false;
static _Atomic bool shard_root_cancelled = false;
static _Atomic size_t shard_root_cancel_watchers = 0u;

static void shard_sig_cancel_handler(int sig) {
    (void)sig;
    atomic_store_explicit(&shard_root_cancelled, true, memory_order_release);
}

void shard_conc_init(void) {
    bool expected = false;
    if (atomic_compare_exchange_strong_explicit(
            &shard_conc_initialized, &expected, true, memory_order_acq_rel, memory_order_relaxed)) {
        (void)signal(SIGINT, shard_sig_cancel_handler);
#ifdef SIGTERM
        (void)signal(SIGTERM, shard_sig_cancel_handler);
#endif
#ifndef _WIN32
        (void)signal(SIGPIPE, SIG_IGN);
#endif
    }
}

void shard_conc_io_lock(void) {
    shard_os_mutex_lock(&shard_global_io_mutex);
}

void shard_conc_io_unlock(void) {
    shard_os_mutex_unlock(&shard_global_io_mutex);
}

int64_t shard_monotonic_ms(void) {
#ifdef _WIN32
    static _Atomic int64_t qpc_freq = 0;
    int64_t freq = atomic_load_explicit(&qpc_freq, memory_order_relaxed);
    if (freq == 0) {
        LARGE_INTEGER f;
        if (QueryPerformanceFrequency(&f) && f.QuadPart > 0) {
            freq = (int64_t)f.QuadPart;
            atomic_store_explicit(&qpc_freq, freq, memory_order_relaxed);
        } else {
            return (int64_t)GetTickCount64();
        }
    }
    LARGE_INTEGER now;
    (void)QueryPerformanceCounter(&now);
    int64_t sec = (int64_t)(now.QuadPart / freq);
    int64_t rem = (int64_t)(now.QuadPart % freq);
    return sec * INT64_C(1000) + (rem * INT64_C(1000)) / freq;
#else
    struct timespec ts;
    (void)clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * INT64_C(1000) + (int64_t)(ts.tv_nsec / 1000000L);
#endif
}

int64_t shard_cpu_count(void) {
#ifdef _WIN32
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    return si.dwNumberOfProcessors > 0 ? (int64_t)si.dwNumberOfProcessors : INT64_C(1);
#else
    long n = sysconf(_SC_NPROCESSORS_ONLN);
    return n > 0 ? (int64_t)n : INT64_C(1);
#endif
}

static void shard_conc_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

/* ============================================================================
 * Internal fiber / timer / cancel / worker structs
 * ============================================================================ */

#define SHARD_FIBER_READY     0
#define SHARD_FIBER_RUNNING   1
#define SHARD_FIBER_SUSPENDED 2
#define SHARD_FIBER_DONE      3

#define SHARD_FIBER_STACK_SIZE ((size_t)(256u * 1024u))
#define SHARD_FIBER_FREELIST_MAX ((size_t)128u)

struct ShardTimerEntry {
    int64_t deadline_ms;
    size_t heap_index;
    bool active;
    uint8_t refs;
    ShardTimerCb cb;
    void* arg;
};

struct ShardCancelNode {
    ShardRcHeader header;
    _Atomic bool cancelled;
    bool is_root;
    ShardCancelNode* parent;
    ShardOsMutex mu;
    ShardCancelNode** children;
    size_t children_len;
    size_t children_cap;
    ShardCancelWaiter* waiters;
    ShardTimerEntry* timeout_timer;
    ShardWorker* timer_worker;
};

struct ShardFiber {
    ShardWorker* worker;
#ifdef _WIN32
    LPVOID os_fiber;
#else
    mco_coro* mco;
#endif
    bool is_main;
    int32_t state;
    bool in_ready_queue;
    ShardPanicState panic;
    ShardTestState tests;
    ShardCancelNode* task_cancel;
    ShardCancelNode* active_cancel;
    ShardTaskScope* active_scope;
    ShardTask* task;
    struct ShardFiber* queue_next;
    struct ShardFiber* remote_next;
    struct ShardFiber* dead_next;
};

typedef struct ShardTaskWaiter {
    ShardFiber* fiber;
    struct ShardTaskWaiter* next;
} ShardTaskWaiter;

struct ShardTask {
    ShardRcHeader header;
    ShardTaskScope* scope;
    ShardFiber* fiber;
    ShardCancelNode* cancel_node;
    void* closure_env;
    ShardTaskEntryFn entry_fn;
    ShardValueDropFn closure_drop;
    ShardValueDropFn result_drop;
    size_t result_size;
    uint8_t* result_buf;
    bool done;
    bool panicked;
    ShardString* panic_msg;
    ShardTaskWaiter* waiters;
};

/* ShardTaskScope is defined in shard_rt.h so link units can stack-allocate it. */

typedef struct ShardIoEntry {
    shard_os_socket_t fd;
    uint32_t events;
    ShardIoReadyCb read_cb;
    void* read_arg;
    ShardIoReadyCb write_cb;
    void* write_arg;
} ShardIoEntry;

struct ShardWorker {
    ShardFiber* main_fiber;
    ShardFiber* current_fiber;
    bool converted_main_fiber;
    ShardFiber* ready_head;
    ShardFiber* ready_tail;
    ShardFiber* dead_head;
    ShardFiber* freelist_head;
    size_t freelist_len;
    ShardOsMutex remote_mu;
    ShardFiber* remote_head;
    ShardFiber* remote_tail;
    ShardTimerEntry** timers;
    size_t timers_len;
    size_t timers_cap;
    ShardIoEntry* io_entries;
    size_t io_len;
    size_t io_cap;
    uint64_t rng_state;
#ifdef _WIN32
    HANDLE wake_event;
    ShardOsMutex io_wake_mu;
    SOCKET wake_sock_r;
    SOCKET wake_sock_w;
    _Atomic bool io_wake_ready;
#elif defined(__linux__)
    int epoll_fd;
    int wake_efd;
#elif defined(SHARD_USE_KQUEUE)
    int kq_fd;
    int wake_pipe[2];
#else
    int wake_pipe[2];
#endif
};

static _Thread_local ShardWorker* shard_tl_worker = NULL;

/* ============================================================================
 * Worker creation, wakeup, OS I/O poller, and destruction
 * ============================================================================ */

static size_t shard_worker_io_find(const ShardWorker* w, shard_os_socket_t fd) {
    for (size_t i = 0u; i < w->io_len; i++) {
        if (w->io_entries[i].fd == fd) {
            return i;
        }
    }
    return (size_t)-1;
}

#ifdef _WIN32
static void shard_worker_ensure_win_wake_socks(ShardWorker* w) {
    if (atomic_load_explicit(&w->io_wake_ready, memory_order_acquire)) {
        return;
    }
    SOCKET lst = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (lst == INVALID_SOCKET) {
        return;
    }
    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = 0;
    if (bind(lst, (struct sockaddr*)&addr, (int)sizeof(addr)) != 0 || listen(lst, 1) != 0) {
        (void)closesocket(lst);
        return;
    }
    int alen = (int)sizeof(addr);
    if (getsockname(lst, (struct sockaddr*)&addr, &alen) != 0) {
        (void)closesocket(lst);
        return;
    }
    SOCKET wr = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (wr == INVALID_SOCKET) {
        (void)closesocket(lst);
        return;
    }
    if (connect(wr, (struct sockaddr*)&addr, (int)sizeof(addr)) != 0) {
        (void)closesocket(wr);
        (void)closesocket(lst);
        return;
    }
    SOCKET rd = accept(lst, NULL, NULL);
    (void)closesocket(lst);
    if (rd == INVALID_SOCKET) {
        (void)closesocket(wr);
        return;
    }
    u_long nb = 1;
    (void)ioctlsocket(rd, FIONBIO, &nb);
    (void)ioctlsocket(wr, FIONBIO, &nb);
    int one = 1;
    (void)setsockopt(rd, IPPROTO_TCP, TCP_NODELAY, (const char*)&one, (int)sizeof(one));
    (void)setsockopt(wr, IPPROTO_TCP, TCP_NODELAY, (const char*)&one, (int)sizeof(one));

    shard_os_mutex_lock(&w->io_wake_mu);
    w->wake_sock_r = rd;
    w->wake_sock_w = wr;
    atomic_store_explicit(&w->io_wake_ready, true, memory_order_release);
    shard_os_mutex_unlock(&w->io_wake_mu);
}
#endif

static void shard_worker_wake_signal(ShardWorker* w) {
#ifdef _WIN32
    (void)SetEvent(w->wake_event);
    if (atomic_load_explicit(&w->io_wake_ready, memory_order_acquire)) {
        shard_os_mutex_lock(&w->io_wake_mu);
        SOCKET s = w->wake_sock_w;
        if (s != INVALID_SOCKET) {
            char b = 1;
            (void)send(s, &b, 1, 0);
        }
        shard_os_mutex_unlock(&w->io_wake_mu);
    }
#elif defined(__linux__)
    uint64_t one = 1u;
    ssize_t r = write(w->wake_efd, &one, sizeof(one));
    (void)r;
#else
    char b = 1;
    ssize_t r = write(w->wake_pipe[1], &b, 1u);
    (void)r;
#endif
}

#ifdef __linux__
static uint32_t shard_to_epoll_events(uint32_t ev) {
    uint32_t out = EPOLLERR | EPOLLHUP;
    if ((ev & SHARD_IO_READ) != 0u) out |= EPOLLIN;
    if ((ev & SHARD_IO_WRITE) != 0u) out |= EPOLLOUT;
    return out;
}
#endif

void shard_worker_io_set(ShardWorker* w, shard_os_socket_t fd, uint32_t event, ShardIoReadyCb cb, void* arg) {
    if (!w || fd == SHARD_INVALID_SOCKET || event == 0u) {
        return;
    }
#ifdef _WIN32
    shard_worker_ensure_win_wake_socks(w);
#endif
    size_t idx = shard_worker_io_find(w, fd);
    bool is_new = (idx == (size_t)-1);
    if (is_new) {
        if (w->io_len == w->io_cap) {
            size_t next_cap = w->io_cap == 0u ? 16u : w->io_cap * 2u;
            ShardIoEntry* next = (ShardIoEntry*)realloc(w->io_entries, next_cap * sizeof(ShardIoEntry));
            if (!next) {
                shard_conc_oom();
            }
            w->io_entries = next;
            w->io_cap = next_cap;
        }
        idx = w->io_len++;
        memset(&w->io_entries[idx], 0, sizeof(ShardIoEntry));
        w->io_entries[idx].fd = fd;
    }
    ShardIoEntry* e = &w->io_entries[idx];
    if ((event & SHARD_IO_READ) != 0u) {
        e->read_cb = cb;
        e->read_arg = arg;
    }
    if ((event & SHARD_IO_WRITE) != 0u) {
        e->write_cb = cb;
        e->write_arg = arg;
    }
    e->events |= event;

#if defined(__linux__)
    struct epoll_event ev;
    memset(&ev, 0, sizeof(ev));
    ev.events = shard_to_epoll_events(e->events);
    ev.data.fd = fd;
    (void)epoll_ctl(w->epoll_fd, is_new ? EPOLL_CTL_ADD : EPOLL_CTL_MOD, fd, &ev);
#elif defined(SHARD_USE_KQUEUE)
    struct kevent kev[2];
    int n = 0;
    if ((event & SHARD_IO_READ) != 0u) {
        EV_SET(&kev[n++], fd, EVFILT_READ, EV_ADD | EV_ENABLE, 0, 0, NULL);
    }
    if ((event & SHARD_IO_WRITE) != 0u) {
        EV_SET(&kev[n++], fd, EVFILT_WRITE, EV_ADD | EV_ENABLE, 0, 0, NULL);
    }
    if (n > 0) {
        (void)kevent(w->kq_fd, kev, n, NULL, 0, NULL);
    }
#endif
}

void shard_worker_io_clear(ShardWorker* w, shard_os_socket_t fd, uint32_t event) {
    if (!w || fd == SHARD_INVALID_SOCKET || event == 0u) {
        return;
    }
    size_t idx = shard_worker_io_find(w, fd);
    if (idx == (size_t)-1) {
        return;
    }
    ShardIoEntry* e = &w->io_entries[idx];
    if ((event & SHARD_IO_READ) != 0u) {
        e->read_cb = NULL;
        e->read_arg = NULL;
    }
    if ((event & SHARD_IO_WRITE) != 0u) {
        e->write_cb = NULL;
        e->write_arg = NULL;
    }
    e->events &= ~event;

#if defined(__linux__)
    if (e->events == 0u) {
        (void)epoll_ctl(w->epoll_fd, EPOLL_CTL_DEL, fd, NULL);
    } else {
        struct epoll_event ev;
        memset(&ev, 0, sizeof(ev));
        ev.events = shard_to_epoll_events(e->events);
        ev.data.fd = fd;
        (void)epoll_ctl(w->epoll_fd, EPOLL_CTL_MOD, fd, &ev);
    }
#elif defined(SHARD_USE_KQUEUE)
    struct kevent kev[2];
    int n = 0;
    if ((event & SHARD_IO_READ) != 0u) {
        EV_SET(&kev[n++], fd, EVFILT_READ, EV_DELETE, 0, 0, NULL);
    }
    if ((event & SHARD_IO_WRITE) != 0u) {
        EV_SET(&kev[n++], fd, EVFILT_WRITE, EV_DELETE, 0, 0, NULL);
    }
    if (n > 0) {
        (void)kevent(w->kq_fd, kev, n, NULL, 0, NULL);
    }
#endif

    if (e->events == 0u) {
        size_t last = --w->io_len;
        if (idx < last) {
            w->io_entries[idx] = w->io_entries[last];
        }
    }
}

void shard_worker_io_remove_fd(ShardWorker* w, shard_os_socket_t fd) {
    shard_worker_io_clear(w, fd, SHARD_IO_READ | SHARD_IO_WRITE);
}

typedef struct ShardPendingIoCb {
    ShardIoReadyCb cb;
    void* arg;
    uint32_t revents;
} ShardPendingIoCb;

static void shard_worker_dispatch_pending(ShardPendingIoCb* cbs, size_t n) {
    for (size_t i = 0u; i < n; i++) {
        if (cbs[i].cb != NULL) {
            cbs[i].cb(cbs[i].revents, cbs[i].arg);
        }
    }
}

static void shard_worker_wait_os(ShardWorker* w, int32_t timeout_ms) {
    if (timeout_ms < 0) {
        timeout_ms = 0;
    }
#ifdef _WIN32
    if (w->io_len > 0u && atomic_load_explicit(&w->io_wake_ready, memory_order_acquire)) {
        shard_os_mutex_lock(&w->remote_mu);
        bool has_remote = (w->remote_head != NULL);
        shard_os_mutex_unlock(&w->remote_mu);
        if (has_remote) {
            return;
        }
        size_t nfds = 1u + w->io_len;
        WSAPOLLFD stack_pfds[65];
        WSAPOLLFD* pfds = nfds <= 65u ? stack_pfds : (WSAPOLLFD*)malloc(nfds * sizeof(WSAPOLLFD));
        if (!pfds) {
            shard_conc_oom();
        }
        pfds[0].fd = w->wake_sock_r;
        pfds[0].events = POLLIN;
        pfds[0].revents = 0;
        for (size_t i = 0u; i < w->io_len; i++) {
            SHORT ev = 0;
            if ((w->io_entries[i].events & SHARD_IO_READ) != 0u) ev |= POLLIN;
            if ((w->io_entries[i].events & SHARD_IO_WRITE) != 0u) ev |= POLLOUT;
            pfds[1u + i].fd = (SOCKET)w->io_entries[i].fd;
            pfds[1u + i].events = ev;
            pfds[1u + i].revents = 0;
        }
        int r = WSAPoll(pfds, (ULONG)nfds, (INT)timeout_ms);
        if (r > 0) {
            if ((pfds[0].revents & (POLLIN | POLLERR | POLLHUP)) != 0) {
                char drain[64];
                while (recv(w->wake_sock_r, drain, (int)sizeof(drain), 0) > 0) {
                }
            }
            ShardPendingIoCb stack_cbs[128];
            size_t max_cbs = w->io_len * 2u;
            ShardPendingIoCb* cbs = max_cbs <= 128u ? stack_cbs : (ShardPendingIoCb*)malloc(max_cbs * sizeof(ShardPendingIoCb));
            size_t cb_count = 0u;
            if (cbs) {
                for (size_t i = 0u; i < w->io_len; i++) {
                    SHORT rev = pfds[1u + i].revents;
                    if (rev == 0) continue;
                    ShardIoEntry* e = &w->io_entries[i];
                    uint32_t mask = 0u;
                    if ((rev & (POLLIN | POLLERR | POLLHUP | POLLNVAL)) != 0) mask |= SHARD_IO_READ;
                    if ((rev & (POLLOUT | POLLERR | POLLHUP | POLLNVAL)) != 0) mask |= SHARD_IO_WRITE;
                    if ((mask & SHARD_IO_READ) != 0u && e->read_cb != NULL) {
                        cbs[cb_count++] = (ShardPendingIoCb){ e->read_cb, e->read_arg, mask };
                    }
                    if ((mask & SHARD_IO_WRITE) != 0u && e->write_cb != NULL) {
                        cbs[cb_count++] = (ShardPendingIoCb){ e->write_cb, e->write_arg, mask };
                    }
                }
                shard_worker_dispatch_pending(cbs, cb_count);
                if (cbs != stack_cbs) free(cbs);
            }
        }
        if (pfds != stack_pfds) free(pfds);
        return;
    }
    (void)WaitForSingleObject(w->wake_event, (DWORD)timeout_ms);
#elif defined(__linux__)
    struct epoll_event evs[64];
    int n = epoll_wait(w->epoll_fd, evs, 64, timeout_ms);
    if (n > 0) {
        ShardPendingIoCb cbs[128];
        size_t cb_count = 0u;
        for (int i = 0; i < n; i++) {
            int fd = evs[i].data.fd;
            if (fd == w->wake_efd) {
                uint64_t val = 0u;
                while (read(w->wake_efd, &val, sizeof(val)) > 0) {
                }
                continue;
            }
            size_t idx = shard_worker_io_find(w, fd);
            if (idx == (size_t)-1) continue;
            ShardIoEntry* e = &w->io_entries[idx];
            uint32_t rev = evs[i].events;
            uint32_t mask = 0u;
            if ((rev & (EPOLLIN | EPOLLERR | EPOLLHUP)) != 0u) mask |= SHARD_IO_READ;
            if ((rev & (EPOLLOUT | EPOLLERR | EPOLLHUP)) != 0u) mask |= SHARD_IO_WRITE;
            if ((mask & SHARD_IO_READ) != 0u && e->read_cb != NULL && cb_count < 128u) {
                cbs[cb_count++] = (ShardPendingIoCb){ e->read_cb, e->read_arg, mask };
            }
            if ((mask & SHARD_IO_WRITE) != 0u && e->write_cb != NULL && cb_count < 128u) {
                cbs[cb_count++] = (ShardPendingIoCb){ e->write_cb, e->write_arg, mask };
            }
        }
        shard_worker_dispatch_pending(cbs, cb_count);
    }
#elif defined(SHARD_USE_KQUEUE)
    struct kevent evs[64];
    struct timespec ts;
    ts.tv_sec = timeout_ms / 1000;
    ts.tv_nsec = (long)(timeout_ms % 1000) * 1000000L;
    int n = kevent(w->kq_fd, NULL, 0, evs, 64, &ts);
    if (n > 0) {
        ShardPendingIoCb cbs[128];
        size_t cb_count = 0u;
        for (int i = 0; i < n; i++) {
            int fd = (int)evs[i].ident;
            if (fd == w->wake_pipe[0]) {
                char drain[64];
                while (read(w->wake_pipe[0], drain, sizeof(drain)) > 0) {
                }
                continue;
            }
            size_t idx = shard_worker_io_find(w, fd);
            if (idx == (size_t)-1) continue;
            ShardIoEntry* e = &w->io_entries[idx];
            uint32_t mask = 0u;
            if (evs[i].filter == EVFILT_READ) mask |= SHARD_IO_READ;
            if (evs[i].filter == EVFILT_WRITE) mask |= SHARD_IO_WRITE;
            if ((evs[i].flags & EV_EOF) != 0 || (evs[i].flags & EV_ERROR) != 0) mask |= (SHARD_IO_READ | SHARD_IO_WRITE);
            if ((mask & SHARD_IO_READ) != 0u && e->read_cb != NULL && cb_count < 128u) {
                cbs[cb_count++] = (ShardPendingIoCb){ e->read_cb, e->read_arg, mask };
            }
            if ((mask & SHARD_IO_WRITE) != 0u && e->write_cb != NULL && cb_count < 128u) {
                cbs[cb_count++] = (ShardPendingIoCb){ e->write_cb, e->write_arg, mask };
            }
        }
        shard_worker_dispatch_pending(cbs, cb_count);
    }
#else
    struct pollfd pfd;
    pfd.fd = w->wake_pipe[0];
    pfd.events = POLLIN;
    pfd.revents = 0;
    (void)poll(&pfd, 1, timeout_ms);
    char drain[64];
    while (read(w->wake_pipe[0], drain, sizeof(drain)) > 0) {
    }
#endif
}

static ShardFiber* shard_fiber_alloc_struct(ShardWorker* w, bool is_main) {
    ShardFiber* f = (ShardFiber*)calloc(1u, sizeof(ShardFiber));
    if (!f) {
        shard_conc_oom();
    }
    f->worker = w;
    f->is_main = is_main;
    f->state = is_main ? SHARD_FIBER_RUNNING : SHARD_FIBER_READY;
    return f;
}

static void shard_worker_ensure_main_os_fiber(ShardWorker* w) {
#ifdef _WIN32
    if (w->main_fiber->os_fiber != NULL) {
        return;
    }
    if (IsThreadAFiber()) {
        w->main_fiber->os_fiber = GetCurrentFiber();
        w->converted_main_fiber = false;
    } else {
        w->main_fiber->os_fiber = ConvertThreadToFiberEx(NULL, FIBER_FLAG_FLOAT_SWITCH);
        if (!w->main_fiber->os_fiber) {
            shard_panic_cstr("failed to initialize Win32 fiber");
            exit(101);
        }
        w->converted_main_fiber = true;
    }
#else
    (void)w;
#endif
}

ShardWorker* shard_worker_current(void) {
    if (shard_tl_worker != NULL) {
        return shard_tl_worker;
    }
    shard_conc_init();
    ShardWorker* w = (ShardWorker*)calloc(1u, sizeof(ShardWorker));
    if (!w) {
        shard_conc_oom();
    }
    shard_os_mutex_init(&w->remote_mu);
    uint64_t seed = (uint64_t)(uintptr_t)w ^ ((uint64_t)shard_monotonic_ms() * UINT64_C(0x9E3779B97F4A7C15));
    w->rng_state = seed != 0u ? seed : UINT64_C(0x2545F4914F6CDD1D);
#ifdef _WIN32
    w->wake_event = CreateEventW(NULL, FALSE, FALSE, NULL);
    if (!w->wake_event) {
        shard_conc_oom();
    }
    shard_os_mutex_init(&w->io_wake_mu);
    w->wake_sock_r = INVALID_SOCKET;
    w->wake_sock_w = INVALID_SOCKET;
    atomic_init(&w->io_wake_ready, false);
#elif defined(__linux__)
    w->epoll_fd = epoll_create1(EPOLL_CLOEXEC);
    w->wake_efd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
    if (w->epoll_fd < 0 || w->wake_efd < 0) {
        shard_conc_oom();
    }
    struct epoll_event ev;
    memset(&ev, 0, sizeof(ev));
    ev.events = EPOLLIN;
    ev.data.fd = w->wake_efd;
    (void)epoll_ctl(w->epoll_fd, EPOLL_CTL_ADD, w->wake_efd, &ev);
#elif defined(SHARD_USE_KQUEUE)
    if (pipe(w->wake_pipe) != 0) {
        shard_conc_oom();
    }
    (void)fcntl(w->wake_pipe[0], F_SETFL, O_NONBLOCK);
    (void)fcntl(w->wake_pipe[1], F_SETFL, O_NONBLOCK);
    w->kq_fd = kqueue();
    if (w->kq_fd < 0) {
        shard_conc_oom();
    }
    struct kevent kev;
    EV_SET(&kev, w->wake_pipe[0], EVFILT_READ, EV_ADD | EV_ENABLE, 0, 0, NULL);
    (void)kevent(w->kq_fd, &kev, 1, NULL, 0, NULL);
#else
    if (pipe(w->wake_pipe) != 0) {
        shard_conc_oom();
    }
    (void)fcntl(w->wake_pipe[0], F_SETFL, O_NONBLOCK);
    (void)fcntl(w->wake_pipe[1], F_SETFL, O_NONBLOCK);
#endif
    w->main_fiber = shard_fiber_alloc_struct(w, true);
    w->current_fiber = w->main_fiber;
    shard_tl_worker = w;
    return w;
}

ShardFiber* shard_fiber_current(void) {
    return shard_worker_current()->current_fiber;
}

ShardWorker* shard_fiber_worker(ShardFiber* f) {
    return f ? f->worker : NULL;
}

ShardCancelNode* shard_fiber_task_cancel(ShardFiber* f) {
    return f ? f->task_cancel : NULL;
}

void shard_fiber_set_suspended(ShardFiber* f) {
    if (f) {
        f->state = SHARD_FIBER_SUSPENDED;
    }
}

ShardPanicState* shard_current_panic_state(void) {
    ShardWorker* w = shard_tl_worker;
    if (w != NULL && w->current_fiber != NULL) {
        return &w->current_fiber->panic;
    }
    return NULL;
}

ShardTestState* shard_current_test_state(void) {
    ShardWorker* w = shard_tl_worker;
    if (w != NULL && w->current_fiber != NULL) {
        return &w->current_fiber->tests;
    }
    return NULL;
}

uint64_t shard_worker_rand_u64(ShardWorker* w) {
    uint64_t x = w->rng_state;
    x ^= x >> 12;
    x ^= x << 25;
    x ^= x >> 27;
    w->rng_state = x;
    return x * UINT64_C(0x2545F4914F6CDD1D);
}

static void shard_worker_push_ready_local(ShardWorker* w, ShardFiber* f) {
    if (f->state == SHARD_FIBER_DONE || f->in_ready_queue) {
        return;
    }
    f->state = SHARD_FIBER_READY;
    f->in_ready_queue = true;
    f->queue_next = NULL;
    if (w->ready_tail != NULL) {
        w->ready_tail->queue_next = f;
    } else {
        w->ready_head = f;
    }
    w->ready_tail = f;
}

static ShardFiber* shard_worker_pop_ready_local(ShardWorker* w) {
    ShardFiber* f = w->ready_head;
    if (!f) {
        return NULL;
    }
    w->ready_head = f->queue_next;
    if (!w->ready_head) {
        w->ready_tail = NULL;
    }
    f->queue_next = NULL;
    f->in_ready_queue = false;
    return f;
}

static void shard_worker_drain_remote(ShardWorker* w) {
    shard_os_mutex_lock(&w->remote_mu);
    ShardFiber* list = w->remote_head;
    w->remote_head = NULL;
    w->remote_tail = NULL;
    shard_os_mutex_unlock(&w->remote_mu);

    while (list != NULL) {
        ShardFiber* next = list->remote_next;
        list->remote_next = NULL;
        shard_worker_push_ready_local(w, list);
        list = next;
    }
}

void shard_worker_wake_fiber(ShardFiber* fiber) {
    if (!fiber) {
        return;
    }
    ShardWorker* target = fiber->worker;
    ShardWorker* cur = shard_tl_worker;
    if (cur == target) {
        if (fiber == target->current_fiber) {
            fiber->state = SHARD_FIBER_READY;
        } else {
            shard_worker_push_ready_local(target, fiber);
        }
        return;
    }
    shard_os_mutex_lock(&target->remote_mu);
    if (fiber->remote_next == NULL && target->remote_tail != fiber) {
        if (target->remote_tail != NULL) {
            target->remote_tail->remote_next = fiber;
        } else {
            target->remote_head = fiber;
        }
        target->remote_tail = fiber;
    }
    shard_os_mutex_unlock(&target->remote_mu);
    shard_worker_wake_signal(target);
}

/* ============================================================================
 * Timer min-heap (per worker)
 * ============================================================================ */

static void shard_timer_swap(ShardWorker* w, size_t i, size_t j) {
    ShardTimerEntry* tmp = w->timers[i];
    w->timers[i] = w->timers[j];
    w->timers[j] = tmp;
    w->timers[i]->heap_index = i;
    w->timers[j]->heap_index = j;
}

static void shard_timer_sift_up(ShardWorker* w, size_t i) {
    while (i > 0u) {
        size_t parent = (i - 1u) / 2u;
        if (w->timers[i]->deadline_ms >= w->timers[parent]->deadline_ms) {
            break;
        }
        shard_timer_swap(w, i, parent);
        i = parent;
    }
}

static void shard_timer_sift_down(ShardWorker* w, size_t i) {
    for (;;) {
        size_t left = 2u * i + 1u;
        size_t right = 2u * i + 2u;
        size_t smallest = i;
        if (left < w->timers_len && w->timers[left]->deadline_ms < w->timers[smallest]->deadline_ms) {
            smallest = left;
        }
        if (right < w->timers_len && w->timers[right]->deadline_ms < w->timers[smallest]->deadline_ms) {
            smallest = right;
        }
        if (smallest == i) {
            break;
        }
        shard_timer_swap(w, i, smallest);
        i = smallest;
    }
}

static void shard_timer_release_entry(ShardTimerEntry* e) {
    if (e->refs > 0u) {
        e->refs--;
    }
    if (e->refs == 0u) {
        free(e);
    }
}

ShardTimerEntry* shard_worker_add_timer(ShardWorker* w, int64_t deadline_ms, ShardTimerCb cb, void* arg) {
    ShardTimerEntry* e = (ShardTimerEntry*)calloc(1u, sizeof(ShardTimerEntry));
    if (!e) {
        shard_conc_oom();
    }
    e->deadline_ms = deadline_ms;
    e->active = true;
    e->refs = 2u; /* 1 owned by heap, 1 owned by caller */
    e->cb = cb;
    e->arg = arg;
    if (w->timers_len == w->timers_cap) {
        size_t next_cap = w->timers_cap == 0u ? 16u : w->timers_cap * 2u;
        ShardTimerEntry** next = (ShardTimerEntry**)realloc(w->timers, next_cap * sizeof(ShardTimerEntry*));
        if (!next) {
            shard_conc_oom();
        }
        w->timers = next;
        w->timers_cap = next_cap;
    }
    e->heap_index = w->timers_len;
    w->timers[w->timers_len++] = e;
    shard_timer_sift_up(w, e->heap_index);
    return e;
}

void shard_worker_cancel_timer(ShardWorker* w, ShardTimerEntry* e) {
    if (!e) {
        return;
    }
    if (e->active) {
        e->active = false;
        e->cb = NULL;
        e->arg = NULL;
        if (w != NULL) {
            size_t idx = e->heap_index;
            if (idx < w->timers_len && w->timers[idx] == e) {
                size_t last = --w->timers_len;
                if (idx < last) {
                    w->timers[idx] = w->timers[last];
                    w->timers[idx]->heap_index = idx;
                    shard_timer_sift_up(w, idx);
                    shard_timer_sift_down(w, idx);
                }
                shard_timer_release_entry(e); /* heap ref */
            }
        }
    }
    shard_timer_release_entry(e); /* caller ref */
}

static void shard_worker_fire_timers(ShardWorker* w) {
    int64_t now = shard_monotonic_ms();
    while (w->timers_len > 0u && w->timers[0]->deadline_ms <= now) {
        ShardTimerEntry* top = w->timers[0];
        size_t last = --w->timers_len;
        if (last > 0u) {
            w->timers[0] = w->timers[last];
            w->timers[0]->heap_index = 0u;
            shard_timer_sift_down(w, 0u);
        }
        if (top->active) {
            ShardTimerCb cb = top->cb;
            void* arg = top->arg;
            top->active = false;
            top->cb = NULL;
            top->arg = NULL;
            if (cb) {
                cb(arg);
            }
        }
        shard_timer_release_entry(top); /* heap ref */
    }
}

/* ============================================================================
 * Fiber context switch & dead fiber reaping
 * ============================================================================ */

static void shard_fiber_destroy_os(ShardFiber* f) {
#ifdef _WIN32
    if (f->os_fiber != NULL) {
        DeleteFiber(f->os_fiber);
        f->os_fiber = NULL;
    }
#else
    if (f->mco != NULL) {
        (void)mco_destroy(f->mco);
        f->mco = NULL;
    }
#endif
}

static void shard_worker_reap_dead(ShardWorker* w) {
    while (w->dead_head != NULL) {
        ShardFiber* dead = w->dead_head;
        w->dead_head = dead->dead_next;
        dead->dead_next = NULL;
        if (!dead->is_main) {
            shard_panic_state_clear(&dead->panic);
            memset(&dead->panic, 0, sizeof(dead->panic));
            free(dead->tests.roots);
            free(dead->tests.stack);
            memset(&dead->tests, 0, sizeof(dead->tests));
            if (dead->task_cancel) {
                shard_cancel_node_release(dead->task_cancel);
                dead->task_cancel = NULL;
            }
            dead->active_cancel = NULL;
            dead->active_scope = NULL;
            if (dead->task) {
                shard_task_release(dead->task);
                dead->task = NULL;
            }
            dead->queue_next = NULL;
            dead->remote_next = NULL;
            dead->in_ready_queue = false;
            if (w->freelist_len < SHARD_FIBER_FREELIST_MAX) {
                dead->state = SHARD_FIBER_DONE;
                dead->dead_next = w->freelist_head;
                w->freelist_head = dead;
                w->freelist_len++;
            } else {
                shard_fiber_destroy_os(dead);
                free(dead);
            }
        }
    }
}

#ifdef _WIN32
static void shard_fiber_switch(ShardFiber* from, ShardFiber* to) {
    if (from == to) {
        return;
    }
    ShardWorker* w = from->worker;
    w->current_fiber = to;
    to->state = SHARD_FIBER_RUNNING;
    SwitchToFiber(to->os_fiber);
    shard_worker_reap_dead(w);
}
#endif

void shard_worker_schedule(ShardWorker* w) {
    shard_worker_ensure_main_os_fiber(w);
    ShardFiber* cur = w->current_fiber;

#ifndef _WIN32
    if (!cur->is_main) {
        if (cur->state == SHARD_FIBER_RUNNING) {
            return;
        }
        if (cur->state == SHARD_FIBER_READY && !cur->in_ready_queue) {
            shard_worker_push_ready_local(w, cur);
        }
        (void)mco_yield(cur->mco);
        return;
    }
#endif

    for (;;) {
        shard_worker_drain_remote(w);
        shard_worker_fire_timers(w);

        ShardFiber* next = shard_worker_pop_ready_local(w);
        if (next != NULL) {
            if (next == cur) {
                cur->state = SHARD_FIBER_RUNNING;
                return;
            }
            if (cur->state == SHARD_FIBER_READY && !cur->in_ready_queue) {
                shard_worker_push_ready_local(w, cur);
            }
#ifdef _WIN32
            shard_fiber_switch(cur, next);
            return;
#else
            w->current_fiber = next;
            next->state = SHARD_FIBER_RUNNING;
            mco_result res = mco_resume(next->mco);
            w->current_fiber = cur;
            if (res != MCO_SUCCESS) {
                shard_panic_cstr(mco_result_description(res));
                exit(101);
            }
            shard_worker_reap_dead(w);
            continue;
#endif
        }

        if (cur->state == SHARD_FIBER_RUNNING || cur->state == SHARD_FIBER_READY) {
            cur->state = SHARD_FIBER_RUNNING;
            return;
        }

        int32_t timeout_ms = 50;
        if (w->timers_len > 0u) {
            int64_t diff = w->timers[0]->deadline_ms - shard_monotonic_ms();
            if (diff <= 0) {
                continue;
            }
            timeout_ms = diff > INT64_C(60000) ? 60000 : (int32_t)diff;
        }
        if (atomic_load_explicit(&shard_root_cancel_watchers, memory_order_relaxed) > 0u && timeout_ms > 50) {
            timeout_ms = 50;
        }
        shard_worker_wait_os(w, timeout_ms);
    }
}

void shard_worker_yield(void) {
    ShardWorker* w = shard_worker_current();
    shard_worker_drain_remote(w);
    shard_worker_fire_timers(w);
    if (w->ready_head == NULL) {
        return;
    }
    ShardFiber* cur = w->current_fiber;
    shard_worker_push_ready_local(w, cur);
    shard_worker_schedule(w);
}

void shard_fiber_mark_dead_and_switch(void) {
    ShardWorker* w = shard_worker_current();
    ShardFiber* cur = w->current_fiber;
    cur->state = SHARD_FIBER_DONE;
    cur->dead_next = w->dead_head;
    w->dead_head = cur;
#ifdef _WIN32
    shard_worker_schedule(w);
#else
    (void)mco_yield(cur->mco);
#endif
}

void shard_conc_shutdown_thread(void) {
    ShardWorker* w = shard_tl_worker;
    if (!w) {
        return;
    }
    shard_worker_reap_dead(w);
    while (w->freelist_head != NULL) {
        ShardFiber* f = w->freelist_head;
        w->freelist_head = f->dead_next;
        f->dead_next = NULL;
        shard_fiber_destroy_os(f);
        free(f);
    }
    w->freelist_len = 0u;
    if (w->timers_len > 0u) {
        for (size_t i = 0u; i < w->timers_len; i++) {
            shard_timer_release_entry(w->timers[i]);
        }
    }
    free(w->timers);
    free(w->io_entries);
#ifdef _WIN32
    if (w->converted_main_fiber) {
        (void)ConvertFiberToThread();
    }
    if (atomic_load_explicit(&w->io_wake_ready, memory_order_acquire)) {
        shard_os_mutex_lock(&w->io_wake_mu);
        if (w->wake_sock_r != INVALID_SOCKET) {
            (void)closesocket(w->wake_sock_r);
            w->wake_sock_r = INVALID_SOCKET;
        }
        if (w->wake_sock_w != INVALID_SOCKET) {
            (void)closesocket(w->wake_sock_w);
            w->wake_sock_w = INVALID_SOCKET;
        }
        atomic_store_explicit(&w->io_wake_ready, false, memory_order_release);
        shard_os_mutex_unlock(&w->io_wake_mu);
    }
    shard_os_mutex_destroy(&w->io_wake_mu);
    if (w->wake_event) {
        (void)CloseHandle(w->wake_event);
    }
#elif defined(__linux__)
    if (w->wake_efd >= 0) {
        (void)close(w->wake_efd);
    }
    if (w->epoll_fd >= 0) {
        (void)close(w->epoll_fd);
    }
#elif defined(SHARD_USE_KQUEUE)
    if (w->kq_fd >= 0) {
        (void)close(w->kq_fd);
    }
    if (w->wake_pipe[0] >= 0) {
        (void)close(w->wake_pipe[0]);
    }
    if (w->wake_pipe[1] >= 0) {
        (void)close(w->wake_pipe[1]);
    }
#else
    if (w->wake_pipe[0] >= 0) {
        (void)close(w->wake_pipe[0]);
    }
    if (w->wake_pipe[1] >= 0) {
        (void)close(w->wake_pipe[1]);
    }
#endif
    if (w->main_fiber) {
        shard_panic_state_clear(&w->main_fiber->panic);
        free(w->main_fiber->tests.roots);
        free(w->main_fiber->tests.stack);
        free(w->main_fiber);
    }
    shard_os_mutex_destroy(&w->remote_mu);
    free(w);
    shard_tl_worker = NULL;
}

/* ============================================================================
 * Sleep helper
 * ============================================================================ */

typedef struct ShardSleepState {
    ShardFiber* fiber;
    _Atomic bool woken;
} ShardSleepState;

static void shard_sleep_wake_cb(void* arg) {
    ShardSleepState* st = (ShardSleepState*)arg;
    bool expected = false;
    if (atomic_compare_exchange_strong_explicit(
            &st->woken, &expected, true, memory_order_acq_rel, memory_order_relaxed)) {
        shard_worker_wake_fiber(st->fiber);
    }
}

bool shard_sleep_ms(int64_t duration_ms, ShardCancelNode* cap_cancel) {
    ShardFiber* f = shard_fiber_current();
    ShardWorker* w = f->worker;
    if (shard_cancel_is_active(cap_cancel, f->task_cancel)) {
        return false;
    }
    if (duration_ms <= 0) {
        shard_worker_yield();
        return !shard_cancel_is_active(cap_cancel, f->task_cancel);
    }

    ShardSleepState st;
    st.fiber = f;
    atomic_init(&st.woken, false);

    ShardCancelWaiter cw1 = { 0 };
    ShardCancelWaiter cw2 = { 0 };
    bool reg1 = false;
    bool reg2 = false;
    if (cap_cancel) {
        shard_cancel_register_waiter(cap_cancel, &cw1, shard_sleep_wake_cb, &st);
        reg1 = true;
    }
    if (f->task_cancel && f->task_cancel != cap_cancel) {
        shard_cancel_register_waiter(f->task_cancel, &cw2, shard_sleep_wake_cb, &st);
        reg2 = true;
    }

    int64_t deadline = shard_monotonic_ms() + duration_ms;
    ShardTimerEntry* te = shard_worker_add_timer(w, deadline, shard_sleep_wake_cb, &st);

    if (!atomic_load_explicit(&st.woken, memory_order_acquire)
        && !shard_cancel_is_active(cap_cancel, f->task_cancel)) {
        f->state = SHARD_FIBER_SUSPENDED;
        shard_worker_schedule(w);
    }

    shard_worker_cancel_timer(w, te);
    if (reg1) {
        shard_cancel_unregister_waiter(cap_cancel, &cw1);
    }
    if (reg2) {
        shard_cancel_unregister_waiter(f->task_cancel, &cw2);
    }

    return !shard_cancel_is_active(cap_cancel, f->task_cancel);
}

/* ============================================================================
 * Cancellation tree (atomic RC, thread-safe, cycle-free)
 * ============================================================================ */

static void shard_cancel_drop(ShardRcHeader* obj, bool release_children);

static const ShardTypeInfo shard_ti_cancel_node = {
    "CancellationNode",
    0u,
    NULL,
    shard_cancel_drop
};

static ShardCancelNode shard_root_cancel_node_obj = {
    SHARD_RC_HEADER_IMMORTAL,
    false,
    true,
    NULL,
    SHARD_OS_MUTEX_INIT,
    NULL,
    0u,
    0u,
    NULL,
    NULL,
    NULL
};

ShardCancelNode* shard_cancel_root_node(void) {
    shard_conc_init();
    return &shard_root_cancel_node_obj;
}

static void shard_cancel_remove_child(ShardCancelNode* parent, ShardCancelNode* child) {
    bool found = false;
    shard_os_mutex_lock(&parent->mu);
    for (size_t i = 0u; i < parent->children_len; i++) {
        if (parent->children[i] == child) {
            parent->children[i] = parent->children[--parent->children_len];
            found = true;
            break;
        }
    }
    shard_os_mutex_unlock(&parent->mu);
    if (found) {
        shard_weak_release(&child->header);
    }
}

static void shard_cancel_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardCancelNode* node = (ShardCancelNode*)obj;
    if (node->timeout_timer != NULL) {
        if (node->timer_worker != NULL && node->timer_worker == shard_tl_worker) {
            shard_worker_cancel_timer(node->timer_worker, node->timeout_timer);
        }
        node->timeout_timer = NULL;
        node->timer_worker = NULL;
    }
    if (node->parent != NULL) {
        if (node->parent->is_root) {
            atomic_fetch_sub_explicit(&shard_root_cancel_watchers, 1u, memory_order_relaxed);
        } else {
            shard_cancel_remove_child(node->parent, node);
            shard_cancel_node_release(node->parent);
        }
        node->parent = NULL;
    }
    for (size_t i = 0u; i < node->children_len; i++) {
        shard_weak_release(&node->children[i]->header);
    }
    free(node->children);
    node->children = NULL;
    shard_os_mutex_destroy(&node->mu);
}

ShardCancelNode* shard_cancel_node_new(ShardCancelNode* parent) {
    shard_conc_init();
    ShardCancelNode* node = (ShardCancelNode*)shard_alloc_atomic(sizeof(ShardCancelNode), &shard_ti_cancel_node);
    atomic_init(&node->cancelled, false);
    node->is_root = false;
    shard_os_mutex_init(&node->mu);
    if (parent != NULL) {
        if (parent->is_root) {
            node->parent = parent;
            atomic_fetch_add_explicit(&shard_root_cancel_watchers, 1u, memory_order_relaxed);
            if (atomic_load_explicit(&shard_root_cancelled, memory_order_acquire)) {
                atomic_store_explicit(&node->cancelled, true, memory_order_release);
            }
        } else {
            node->parent = shard_cancel_node_retain(parent);
            shard_os_mutex_lock(&parent->mu);
            if (atomic_load_explicit(&parent->cancelled, memory_order_acquire)) {
                atomic_store_explicit(&node->cancelled, true, memory_order_release);
            } else {
                if (parent->children_len == parent->children_cap) {
                    size_t next_cap = parent->children_cap == 0u ? 8u : parent->children_cap * 2u;
                    ShardCancelNode** next = (ShardCancelNode**)realloc(parent->children, next_cap * sizeof(ShardCancelNode*));
                    if (!next) {
                        shard_conc_oom();
                    }
                    parent->children = next;
                    parent->children_cap = next_cap;
                }
                shard_weak_retain(&node->header);
                parent->children[parent->children_len++] = node;
            }
            shard_os_mutex_unlock(&parent->mu);
        }
    }
    return node;
}

ShardCancelNode* shard_cancel_node_retain(ShardCancelNode* node) {
    if (node) {
        shard_retain(&node->header);
    }
    return node;
}

void shard_cancel_node_release(ShardCancelNode* node) {
    if (node) {
        shard_release(&node->header);
    }
}

bool shard_cancel_node_is_cancelled(const ShardCancelNode* node) {
    if (!node) {
        return false;
    }
    if (node->is_root) {
        return atomic_load_explicit(&shard_root_cancelled, memory_order_acquire);
    }
    if (atomic_load_explicit(&node->cancelled, memory_order_acquire)) {
        return true;
    }
    if (node->parent != NULL && node->parent->is_root) {
        return atomic_load_explicit(&shard_root_cancelled, memory_order_acquire);
    }
    return false;
}

bool shard_cancel_is_active(const ShardCancelNode* cap_cancel, const ShardCancelNode* task_cancel) {
    return shard_cancel_node_is_cancelled(cap_cancel) || shard_cancel_node_is_cancelled(task_cancel);
}

void shard_cancel_register_waiter(ShardCancelNode* node, ShardCancelWaiter* w, void (*cb)(void*), void* arg) {
    if (!node) {
        return;
    }
    if (node->is_root) {
        w->node = node;
        w->cb = cb;
        w->arg = arg;
        w->prev = NULL;
        w->next = NULL;
        atomic_fetch_add_explicit(&shard_root_cancel_watchers, 1u, memory_order_relaxed);
        if (atomic_load_explicit(&shard_root_cancelled, memory_order_acquire)) {
            cb(arg);
        }
        return;
    }
    w->node = node;
    w->cb = cb;
    w->arg = arg;
    w->prev = NULL;
    w->next = NULL;
    shard_os_mutex_lock(&node->mu);
    if (shard_cancel_node_is_cancelled(node)) {
        shard_os_mutex_unlock(&node->mu);
        cb(arg);
        return;
    }
    w->next = node->waiters;
    if (node->waiters != NULL) {
        node->waiters->prev = w;
    }
    node->waiters = w;
    shard_os_mutex_unlock(&node->mu);
}

void shard_cancel_unregister_waiter(ShardCancelNode* node, ShardCancelWaiter* w) {
    if (!node || !w) {
        return;
    }
    if (node->is_root) {
        atomic_fetch_sub_explicit(&shard_root_cancel_watchers, 1u, memory_order_relaxed);
        return;
    }
    shard_os_mutex_lock(&node->mu);
    if (w->prev != NULL) {
        w->prev->next = w->next;
    } else if (node->waiters == w) {
        node->waiters = w->next;
    }
    if (w->next != NULL) {
        w->next->prev = w->prev;
    }
    w->prev = NULL;
    w->next = NULL;
    shard_os_mutex_unlock(&node->mu);
}

void shard_cancel_node_cancel(ShardCancelNode* root) {
    if (!root) {
        return;
    }
    if (root->is_root) {
        atomic_store_explicit(&shard_root_cancelled, true, memory_order_release);
        return;
    }

    /* Iterative propagation to avoid C stack overflow on deep cancel trees */
    ShardCancelNode** stack = (ShardCancelNode**)malloc(16u * sizeof(ShardCancelNode*));
    size_t cap = 16u;
    size_t len = 0u;
    if (!stack) {
        shard_conc_oom();
    }
    stack[len++] = shard_cancel_node_retain(root);

    while (len > 0u) {
        ShardCancelNode* cur = stack[--len];
        bool prev = atomic_exchange_explicit(&cur->cancelled, true, memory_order_acq_rel);
        if (!prev) {
            typedef struct PendingCb {
                void (*cb)(void*);
                void* arg;
            } PendingCb;
            PendingCb* cbs = NULL;
            size_t cbs_len = 0u;
            size_t cbs_cap = 0u;

            shard_os_mutex_lock(&cur->mu);
            ShardCancelWaiter* w = cur->waiters;
            cur->waiters = NULL;
            while (w != NULL) {
                ShardCancelWaiter* next = w->next;
                w->prev = NULL;
                w->next = NULL;
                if (cbs_len == cbs_cap) {
                    size_t ncap = cbs_cap == 0u ? 8u : cbs_cap * 2u;
                    PendingCb* nc = (PendingCb*)realloc(cbs, ncap * sizeof(PendingCb));
                    if (!nc) {
                        shard_conc_oom();
                    }
                    cbs = nc;
                    cbs_cap = ncap;
                }
                cbs[cbs_len].cb = w->cb;
                cbs[cbs_len].arg = w->arg;
                cbs_len++;
                w = next;
            }

            for (size_t i = 0u; i < cur->children_len; i++) {
                ShardCancelNode* child = cur->children[i];
                ShardRcHeader* upgraded = shard_weak_upgrade(&child->header);
                shard_weak_release(&child->header);
                if (upgraded != NULL) {
                    if (len == cap) {
                        cap *= 2u;
                        ShardCancelNode** ns = (ShardCancelNode**)realloc(stack, cap * sizeof(ShardCancelNode*));
                        if (!ns) {
                            shard_conc_oom();
                        }
                        stack = ns;
                    }
                    stack[len++] = (ShardCancelNode*)upgraded;
                }
            }
            cur->children_len = 0u;
            shard_os_mutex_unlock(&cur->mu);

            for (size_t i = 0u; i < cbs_len; i++) {
                if (cbs[i].cb) {
                    cbs[i].cb(cbs[i].arg);
                }
            }
            free(cbs);
        }
        shard_cancel_node_release(cur);
    }
    free(stack);
}

static void shard_cancel_timeout_cb(void* arg) {
    ShardCancelNode* node = (ShardCancelNode*)arg;
    ShardTimerEntry* te = node->timeout_timer;
    node->timeout_timer = NULL;
    node->timer_worker = NULL;
    if (te != NULL) {
        shard_timer_release_entry(te); /* caller ref held by node */
    }
    shard_cancel_node_cancel(node);
}

ShardCancelNode* shard_cancel_with_timeout(int64_t timeout_ms, ShardCancelNode* parent) {
    ShardCancelNode* node = shard_cancel_node_new(parent);
    if (timeout_ms <= 0) {
        shard_cancel_node_cancel(node);
        return node;
    }
    ShardWorker* w = shard_worker_current();
    node->timer_worker = w;
    node->timeout_timer = shard_worker_add_timer(w, shard_monotonic_ms() + timeout_ms, shard_cancel_timeout_cb, node);
    return node;
}

ShardCancelNode* shard_fiber_active_cancel(void) {
    ShardFiber* f = shard_fiber_current();
    return f->active_cancel ? f->active_cancel : f->task_cancel;
}

ShardCancelNode* shard_fiber_set_active_cancel(ShardCancelNode* node) {
    ShardFiber* f = shard_fiber_current();
    ShardCancelNode* prev = f->active_cancel;
    f->active_cancel = node;
    return prev;
}

/* ============================================================================
 * Structured Concurrency: Task & TaskScope
 * ============================================================================ */

static void shard_task_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardTask* t = (ShardTask*)obj;
    if (t->closure_env && t->closure_drop) {
        t->closure_drop(&t->closure_env);
        t->closure_env = NULL;
    }
    if (t->result_buf) {
        if (t->done && !t->panicked && t->result_drop) {
            t->result_drop(t->result_buf);
        }
        free(t->result_buf);
        t->result_buf = NULL;
    }
    if (t->panic_msg) {
        shard_str_release(t->panic_msg);
        t->panic_msg = NULL;
    }
    if (t->cancel_node) {
        shard_cancel_node_release(t->cancel_node);
        t->cancel_node = NULL;
    }
}

static const ShardTypeInfo shard_ti_task = {
    "Task",
    0u,
    NULL,
    shard_task_drop
};

void shard_task_retain(ShardTask* task) {
    if (task) {
        shard_retain(&task->header);
    }
}

void shard_task_release(ShardTask* task) {
    if (task) {
        shard_release(&task->header);
    }
}

static void shard_task_run_body(ShardFiber* f) {
    ShardTask* t = f->task;
    ShardTaskScope* sc = t->scope;
    f->panic.unwind_enabled = true;

    if (t->entry_fn) {
        t->entry_fn(t->closure_env, t->result_buf);
    }
    if (t->closure_env && t->closure_drop) {
        t->closure_drop(&t->closure_env);
        t->closure_env = NULL;
    }

    if (f->panic.pending) {
        t->panicked = true;
        t->panic_msg = shard_panic_take_message();
        if (sc && !sc->has_panic && !shard_cancel_node_is_cancelled(t->cancel_node)) {
            sc->has_panic = true;
            sc->first_panic_msg = t->panic_msg ? shard_str_retain(t->panic_msg) : shard_str_from_cstr("panic");
            shard_cancel_node_cancel(sc->cancel_node);
        } else if (sc && !sc->has_panic && t->panic_msg && strcmp(t->panic_msg->bytes, "cancelled") != 0) {
            /* Preserve explicit panic even if sibling cancel raced */
            sc->has_panic = true;
            sc->first_panic_msg = shard_str_retain(t->panic_msg);
            shard_cancel_node_cancel(sc->cancel_node);
        }
    }

    t->done = true;

    ShardTaskWaiter* waiters = t->waiters;
    t->waiters = NULL;
    while (waiters != NULL) {
        ShardTaskWaiter* next = waiters->next;
        shard_worker_wake_fiber(waiters->fiber);
        waiters = next;
    }

    if (sc != NULL) {
        if (sc->active_count > 0u) {
            sc->active_count--;
        }
        if (sc->active_count == 0u && sc->join_waiter != NULL) {
            ShardFiber* jw = sc->join_waiter;
            sc->join_waiter = NULL;
            shard_worker_wake_fiber(jw);
        }
    }

    shard_fiber_mark_dead_and_switch();
}

static void shard_fiber_entry_loop(ShardFiber* f) {
    for (;;) {
        shard_task_run_body(f);
    }
}

#ifdef _WIN32
static void WINAPI shard_win32_fiber_trampoline(LPVOID param) {
    shard_fiber_entry_loop((ShardFiber*)param);
}
#else
static void shard_mco_fiber_trampoline(mco_coro* co) {
    shard_fiber_entry_loop((ShardFiber*)mco_get_user_data(co));
}
#endif

void shard_scope_init(ShardTaskScope* scope, ShardCancelNode* parent_cancel) {
    ShardFiber* cur = shard_fiber_current();
    memset(scope, 0, sizeof(*scope));
    scope->home_worker = cur->worker;
    ShardCancelNode* effective_parent = parent_cancel ? parent_cancel : cur->task_cancel;
    scope->cancel_node = shard_cancel_node_new(effective_parent);
    scope->prev_scope = cur->active_scope;
    cur->active_scope = scope;
}

void shard_scope_mark_early_return(void) {
    ShardFiber* cur = shard_fiber_current();
    if (cur->active_scope != NULL) {
        cur->active_scope->early_return = true;
    }
}

void shard_scope_finish(ShardTaskScope* scope, bool force_cancel) {
    ShardFiber* cur = shard_fiber_current();
    cur->active_scope = scope->prev_scope;

    bool parent_panicked = cur->panic.pending;
    if (force_cancel || scope->early_return || parent_panicked || scope->has_panic) {
        shard_cancel_node_cancel(scope->cancel_node);
    }

    while (scope->active_count > 0u) {
        scope->join_waiter = cur;
        cur->state = SHARD_FIBER_SUSPENDED;
        shard_worker_schedule(cur->worker);
    }

    if (!parent_panicked && scope->has_panic && scope->first_panic_msg != NULL) {
        shard_panic_str(scope->first_panic_msg);
    }
    if (scope->first_panic_msg != NULL) {
        shard_str_release(scope->first_panic_msg);
        scope->first_panic_msg = NULL;
    }

    for (size_t i = 0u; i < scope->tasks_len; i++) {
        scope->tasks[i]->scope = NULL;
        shard_task_release(scope->tasks[i]);
    }
    free(scope->tasks);
    scope->tasks = NULL;
    scope->tasks_len = 0u;
    scope->tasks_cap = 0u;
    if (scope->cancel_node != NULL) {
        shard_cancel_node_release(scope->cancel_node);
        scope->cancel_node = NULL;
    }
}

ShardTask* shard_scope_spawn(
    ShardTaskScope* scope,
    size_t result_size,
    void* closure_env,
    ShardTaskEntryFn entry_fn,
    ShardValueDropFn closure_drop,
    ShardValueDropFn result_drop) {
    ShardWorker* w = scope->home_worker;
    shard_worker_ensure_main_os_fiber(w);

    ShardTask* task = (ShardTask*)shard_alloc_atomic(sizeof(ShardTask), &shard_ti_task);
    task->scope = scope;
    task->cancel_node = shard_cancel_node_new(scope->cancel_node);
    task->closure_env = closure_env;
    task->entry_fn = entry_fn;
    task->closure_drop = closure_drop;
    task->result_drop = result_drop;
    task->result_size = result_size;
    if (result_size > 0u) {
        task->result_buf = (uint8_t*)calloc(1u, result_size);
        if (!task->result_buf) {
            shard_conc_oom();
        }
    }

    ShardFiber* fiber = NULL;
    if (w->freelist_head != NULL) {
        fiber = w->freelist_head;
        w->freelist_head = fiber->dead_next;
        fiber->dead_next = NULL;
        w->freelist_len--;
        fiber->state = SHARD_FIBER_READY;
    } else {
        fiber = shard_fiber_alloc_struct(w, false);
#ifdef _WIN32
        fiber->os_fiber = CreateFiberEx(
            0u,
            SHARD_FIBER_STACK_SIZE,
            FIBER_FLAG_FLOAT_SWITCH,
            shard_win32_fiber_trampoline,
            fiber);
        if (!fiber->os_fiber) {
            shard_panic_cstr("failed to create Win32 fiber");
            exit(101);
        }
#else
        mco_desc desc = mco_desc_init(shard_mco_fiber_trampoline, SHARD_FIBER_STACK_SIZE);
        desc.user_data = fiber;
        mco_result res = mco_create(&fiber->mco, &desc);
        if (res != MCO_SUCCESS || !fiber->mco) {
            shard_conc_oom();
        }
#endif
    }
    fiber->task_cancel = shard_cancel_node_retain(task->cancel_node);
    fiber->active_cancel = task->cancel_node;
    fiber->active_scope = NULL;
    fiber->task = task;
    shard_task_retain(task); /* Held by fiber until reaped */

    task->fiber = fiber;
    if (scope->tasks_len == scope->tasks_cap) {
        size_t next_cap = scope->tasks_cap == 0u ? 8u : scope->tasks_cap * 2u;
        ShardTask** next = (ShardTask**)realloc(scope->tasks, next_cap * sizeof(ShardTask*));
        if (!next) {
            shard_conc_oom();
        }
        scope->tasks = next;
        scope->tasks_cap = next_cap;
    }
    shard_task_retain(task); /* Held by scope until scope finishes */
    scope->tasks[scope->tasks_len++] = task;
    scope->active_count++;

    shard_worker_push_ready_local(w, fiber);
    return task;
}

void shard_task_await(ShardTask* task, void* result_out, ShardValueCopyFn result_copy) {
    ShardFiber* cur = shard_fiber_current();
    while (!task->done) {
        ShardTaskWaiter waiter;
        waiter.fiber = cur;
        waiter.next = task->waiters;
        task->waiters = &waiter;
        cur->state = SHARD_FIBER_SUSPENDED;
        shard_worker_schedule(cur->worker);
    }
    if (task->panicked) {
        if (task->panic_msg) {
            shard_panic_str(task->panic_msg);
        } else {
            shard_panic_cstr("task panicked");
        }
        return;
    }
    if (result_out != NULL && task->result_buf != NULL && task->result_size > 0u) {
        if (result_copy) {
            result_copy(task->result_buf, result_out, false);
        } else {
            memcpy(result_out, task->result_buf, task->result_size);
        }
    }
}

void shard_task_cancel(ShardTask* task) {
    if (task && task->cancel_node) {
        shard_cancel_node_cancel(task->cancel_node);
    }
}

bool shard_task_is_done(const ShardTask* task) {
    return task != NULL && task->done;
}
