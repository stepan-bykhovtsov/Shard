#include "shard_rt.h"

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
typedef int shard_socklen_t;
#define SHARD_CLOSESOCK(fd) closesocket((SOCKET)(fd))
#define SHARD_SHUT_WR SD_SEND
#define SHARD_SHUT_RDWR SD_BOTH
#else
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <pthread.h>
#include <sys/socket.h>
#include <sys/types.h>
#include <unistd.h>
typedef socklen_t shard_socklen_t;
#define SHARD_CLOSESOCK(fd) close((int)(fd))
#define SHARD_SHUT_WR SHUT_WR
#define SHARD_SHUT_RDWR SHUT_RDWR
#endif

/* ============================================================================
 * Platform mutex & Winsock initialization
 * ============================================================================ */

#ifdef _WIN32
typedef SRWLOCK ShardNetMutex;
#define SHARD_NET_MUTEX_INIT SRWLOCK_INIT
static void shard_net_mu_init(ShardNetMutex* m) { InitializeSRWLock(m); }
static void shard_net_mu_destroy(ShardNetMutex* m) { (void)m; }
static void shard_net_mu_lock(ShardNetMutex* m) { AcquireSRWLockExclusive(m); }
static void shard_net_mu_unlock(ShardNetMutex* m) { ReleaseSRWLockExclusive(m); }

static _Atomic int32_t shard_wsa_state = 0; /* 0 = uninit, 1 = initing, 2 = ready */
static void shard_net_ensure_init(void) {
    shard_conc_init();
    int32_t st = atomic_load_explicit(&shard_wsa_state, memory_order_acquire);
    if (st == 2) {
        return;
    }
    int32_t exp = 0;
    if (atomic_compare_exchange_strong_explicit(
            &shard_wsa_state, &exp, 1, memory_order_acq_rel, memory_order_relaxed)) {
        WSADATA wsa;
        (void)WSAStartup(MAKEWORD(2, 2), &wsa);
        atomic_store_explicit(&shard_wsa_state, 2, memory_order_release);
    } else {
        while (atomic_load_explicit(&shard_wsa_state, memory_order_acquire) != 2) {
            Sleep(0);
        }
    }
}

static int32_t shard_net_last_err(void) {
    return (int32_t)WSAGetLastError();
}

static bool shard_net_is_would_block(int32_t err) {
    return err == WSAEWOULDBLOCK || err == WSAEINPROGRESS;
}

static bool shard_net_is_in_progress(int32_t err) {
    return err == WSAEWOULDBLOCK || err == WSAEINPROGRESS || err == WSAEALREADY;
}

static bool shard_net_set_nonblocking(shard_os_socket_t fd) {
    u_long mode = 1;
    return ioctlsocket((SOCKET)fd, FIONBIO, &mode) == 0;
}
#else
typedef pthread_mutex_t ShardNetMutex;
#define SHARD_NET_MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
static void shard_net_mu_init(ShardNetMutex* m) { (void)pthread_mutex_init(m, NULL); }
static void shard_net_mu_destroy(ShardNetMutex* m) { (void)pthread_mutex_destroy(m); }
static void shard_net_mu_lock(ShardNetMutex* m) { (void)pthread_mutex_lock(m); }
static void shard_net_mu_unlock(ShardNetMutex* m) { (void)pthread_mutex_unlock(m); }

static void shard_net_ensure_init(void) {
    shard_conc_init();
}

static int32_t shard_net_last_err(void) {
    return (int32_t)errno;
}

static bool shard_net_is_would_block(int32_t err) {
    return err == EAGAIN || err == EWOULDBLOCK;
}

static bool shard_net_is_in_progress(int32_t err) {
    return err == EINPROGRESS || err == EALREADY || err == EAGAIN || err == EWOULDBLOCK;
}

static bool shard_net_set_nonblocking(shard_os_socket_t fd) {
    int flags = fcntl(fd, F_GETFL, 0);
    if (flags < 0) return false;
    return fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0;
}
#endif

static void shard_net_oom(void) {
    fprintf(stderr, "panic: out of memory\n");
    fflush(stderr);
    exit(101);
}

void shard_net_err_release(ShardNetErrInfo* err) {
    if (err && err->msg) {
        shard_str_release(err->msg);
        err->msg = NULL;
    }
}

static void shard_net_set_err(ShardNetErrInfo* out_err, int32_t kind, int32_t os_code, ShardString* msg_owned) {
    if (!out_err) {
        if (msg_owned) shard_str_release(msg_owned);
        return;
    }
    out_err->kind = kind;
    out_err->os_code = os_code;
    out_err->msg = msg_owned;
}

static ShardString* shard_net_format_host_port(const ShardString* host, int64_t port) {
    ShardStringBuilder sb;
    shard_sb_init(&sb);
    if (host) shard_sb_append_str(&sb, host);
    shard_sb_append_cstr(&sb, ":");
    shard_sb_append_int(&sb, port);
    return shard_sb_finish(&sb);
}

static int32_t shard_net_map_os_err(int32_t code, ShardString* addr_owned, ShardNetErrInfo* out_err) {
#ifdef _WIN32
    if (code == WSAEADDRINUSE) {
        shard_net_set_err(out_err, SHARD_NET_ERR_ADDR_IN_USE, code, addr_owned ? addr_owned : shard_str_from_cstr("address in use"));
        return SHARD_NET_ERR_ADDR_IN_USE;
    }
    if (code == WSAECONNREFUSED) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CONN_REFUSED, code, addr_owned ? addr_owned : shard_str_from_cstr("connection refused"));
        return SHARD_NET_ERR_CONN_REFUSED;
    }
    if (code == WSAECONNRESET || code == WSAENETRESET) {
        if (addr_owned) shard_str_release(addr_owned);
        shard_net_set_err(out_err, SHARD_NET_ERR_CONN_RESET, code, NULL);
        return SHARD_NET_ERR_CONN_RESET;
    }
    if (code == WSAECONNABORTED || code == WSAESHUTDOWN) {
        if (addr_owned) shard_str_release(addr_owned);
        shard_net_set_err(out_err, SHARD_NET_ERR_BROKEN_PIPE, code, NULL);
        return SHARD_NET_ERR_BROKEN_PIPE;
    }
    if (code == WSAETIMEDOUT) {
        if (addr_owned) shard_str_release(addr_owned);
        shard_net_set_err(out_err, SHARD_NET_ERR_TIMED_OUT, code, NULL);
        return SHARD_NET_ERR_TIMED_OUT;
    }
#else
    if (code == EADDRINUSE) {
        shard_net_set_err(out_err, SHARD_NET_ERR_ADDR_IN_USE, code, addr_owned ? addr_owned : shard_str_from_cstr("address in use"));
        return SHARD_NET_ERR_ADDR_IN_USE;
    }
    if (code == ECONNREFUSED) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CONN_REFUSED, code, addr_owned ? addr_owned : shard_str_from_cstr("connection refused"));
        return SHARD_NET_ERR_CONN_REFUSED;
    }
    if (code == ECONNRESET) {
        if (addr_owned) shard_str_release(addr_owned);
        shard_net_set_err(out_err, SHARD_NET_ERR_CONN_RESET, code, NULL);
        return SHARD_NET_ERR_CONN_RESET;
    }
    if (code == EPIPE || code == ECONNABORTED) {
        if (addr_owned) shard_str_release(addr_owned);
        shard_net_set_err(out_err, SHARD_NET_ERR_BROKEN_PIPE, code, NULL);
        return SHARD_NET_ERR_BROKEN_PIPE;
    }
    if (code == ETIMEDOUT) {
        if (addr_owned) shard_str_release(addr_owned);
        shard_net_set_err(out_err, SHARD_NET_ERR_TIMED_OUT, code, NULL);
        return SHARD_NET_ERR_TIMED_OUT;
    }
#endif
    if (addr_owned) shard_str_release(addr_owned);
    char buf[128];
#ifdef _WIN32
    snprintf(buf, sizeof(buf), "socket error %d", (int)code);
#else
    const char* txt = strerror(code);
    snprintf(buf, sizeof(buf), "%s", txt ? txt : "socket error");
#endif
    shard_net_set_err(out_err, SHARD_NET_ERR_IO, code, shard_str_from_cstr(buf));
    return SHARD_NET_ERR_IO;
}

static void shard_net_sockaddr_to_parts(const struct sockaddr_storage* ss, ShardString** out_host, int64_t* out_port) {
    char ip[INET6_ADDRSTRLEN];
    ip[0] = '\0';
    int64_t port = 0;
    if (ss->ss_family == AF_INET) {
        const struct sockaddr_in* sin = (const struct sockaddr_in*)ss;
        if (!inet_ntop(AF_INET, &sin->sin_addr, ip, sizeof(ip))) {
            ip[0] = '\0';
        }
        port = (int64_t)ntohs(sin->sin_port);
    } else if (ss->ss_family == AF_INET6) {
        const struct sockaddr_in6* sin6 = (const struct sockaddr_in6*)ss;
        if (!inet_ntop(AF_INET6, &sin6->sin6_addr, ip, sizeof(ip))) {
            ip[0] = '\0';
        }
        port = (int64_t)ntohs(sin6->sin6_port);
    }
    *out_host = shard_str_from_cstr(ip);
    *out_port = port;
}

static void shard_net_set_nosigpipe(shard_os_socket_t fd) {
#if defined(SO_NOSIGPIPE) && !defined(_WIN32)
    int one = 1;
    (void)setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof(one));
#else
    (void)fd;
#endif
}

/* ============================================================================
 * Waiter & Socket Structs
 * ============================================================================ */

typedef struct ShardNetWaiter {
    ShardFiber* fiber;
    _Atomic bool woken;
} ShardNetWaiter;

static void shard_net_waiter_wake(void* arg) {
    ShardNetWaiter* w = (ShardNetWaiter*)arg;
    bool expected = false;
    if (atomic_compare_exchange_strong_explicit(
            &w->woken, &expected, true, memory_order_acq_rel, memory_order_relaxed)) {
        shard_worker_wake_fiber(w->fiber);
    }
}

static void shard_net_io_ready_cb(uint32_t revents, void* arg) {
    (void)revents;
    shard_net_waiter_wake(arg);
}

struct ShardTcpStream {
    ShardRcHeader header;
    ShardNetMutex mu;
    shard_os_socket_t fd;
    bool closed;
    int32_t active_waiters;
    ShardNetWaiter* read_waiter;
    ShardNetWaiter* write_waiter;
    ShardString* local_host;
    int64_t local_port;
    ShardString* peer_host;
    int64_t peer_port;
};

struct ShardTcpListener {
    ShardRcHeader header;
    ShardNetMutex mu;
    shard_os_socket_t fd;
    bool closed;
    int32_t active_waiters;
    ShardNetWaiter* accept_waiter;
    ShardString* local_host;
    int64_t local_port;
};

static void shard_tcp_stream_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardTcpStream* s = (ShardTcpStream*)obj;
    if (s->fd != SHARD_INVALID_SOCKET) {
        (void)SHARD_CLOSESOCK(s->fd);
        s->fd = SHARD_INVALID_SOCKET;
    }
    if (s->local_host) shard_str_release(s->local_host);
    if (s->peer_host) shard_str_release(s->peer_host);
    shard_net_mu_destroy(&s->mu);
}

static void shard_tcp_listener_drop(ShardRcHeader* obj, bool release_children) {
    (void)release_children;
    ShardTcpListener* l = (ShardTcpListener*)obj;
    if (l->fd != SHARD_INVALID_SOCKET) {
        (void)SHARD_CLOSESOCK(l->fd);
        l->fd = SHARD_INVALID_SOCKET;
    }
    if (l->local_host) shard_str_release(l->local_host);
    shard_net_mu_destroy(&l->mu);
}

static const ShardTypeInfo shard_ti_tcp_stream = {
    "TcpStream",
    0u,
    NULL,
    shard_tcp_stream_drop
};

static const ShardTypeInfo shard_ti_tcp_listener = {
    "TcpListener",
    0u,
    NULL,
    shard_tcp_listener_drop
};

static ShardTcpStream* shard_tcp_stream_wrap(shard_os_socket_t fd) {
    ShardTcpStream* s = (ShardTcpStream*)shard_alloc_atomic(sizeof(ShardTcpStream), &shard_ti_tcp_stream);
    shard_net_mu_init(&s->mu);
    s->fd = fd;
    s->closed = false;
    s->active_waiters = 0;
    s->read_waiter = NULL;
    s->write_waiter = NULL;

    struct sockaddr_storage ss;
    shard_socklen_t slen = (shard_socklen_t)sizeof(ss);
    memset(&ss, 0, sizeof(ss));
    if (getsockname(fd, (struct sockaddr*)&ss, &slen) == 0) {
        shard_net_sockaddr_to_parts(&ss, &s->local_host, &s->local_port);
    } else {
        s->local_host = shard_str_empty();
        s->local_port = 0;
    }
    slen = (shard_socklen_t)sizeof(ss);
    memset(&ss, 0, sizeof(ss));
    if (getpeername(fd, (struct sockaddr*)&ss, &slen) == 0) {
        shard_net_sockaddr_to_parts(&ss, &s->peer_host, &s->peer_port);
    } else {
        s->peer_host = shard_str_empty();
        s->peer_port = 0;
    }
    return s;
}

static int32_t shard_net_wait_socket(
    ShardNetMutex* mu,
    shard_os_socket_t* fd_ptr,
    bool* closed_ptr,
    int32_t* active_waiters_ptr,
    ShardNetWaiter** waiter_slot,
    uint32_t event,
    ShardCancelNode* cap_cancel) {
    ShardFiber* f = shard_fiber_current();
    ShardWorker* w = shard_fiber_worker(f);
    ShardCancelNode* task_cancel = shard_fiber_task_cancel(f);

    if (shard_cancel_is_active(cap_cancel, task_cancel)) {
        return SHARD_NET_ERR_CANCELLED;
    }

    shard_net_mu_lock(mu);
    if (*closed_ptr || *fd_ptr == SHARD_INVALID_SOCKET) {
        shard_net_mu_unlock(mu);
        return SHARD_NET_ERR_CLOSED;
    }
    shard_os_socket_t fd = *fd_ptr;
    ShardNetWaiter st;
    st.fiber = f;
    atomic_init(&st.woken, false);
    (*active_waiters_ptr)++;
    *waiter_slot = &st;
    shard_net_mu_unlock(mu);

    ShardCancelWaiter cw1 = { 0 };
    ShardCancelWaiter cw2 = { 0 };
    bool reg1 = false;
    bool reg2 = false;
    if (cap_cancel) {
        shard_cancel_register_waiter(cap_cancel, &cw1, shard_net_waiter_wake, &st);
        reg1 = true;
    }
    if (task_cancel && task_cancel != cap_cancel) {
        shard_cancel_register_waiter(task_cancel, &cw2, shard_net_waiter_wake, &st);
        reg2 = true;
    }

    shard_worker_io_set(w, fd, event, shard_net_io_ready_cb, &st);

    shard_net_mu_lock(mu);
    bool closed_now = *closed_ptr;
    shard_net_mu_unlock(mu);

    if (!closed_now
        && !atomic_load_explicit(&st.woken, memory_order_acquire)
        && !shard_cancel_is_active(cap_cancel, task_cancel)) {
        shard_fiber_set_suspended(f);
        shard_worker_schedule(w);
    }

    shard_worker_io_clear(w, fd, event);
    if (reg1) {
        shard_cancel_unregister_waiter(cap_cancel, &cw1);
    }
    if (reg2) {
        shard_cancel_unregister_waiter(task_cancel, &cw2);
    }

    shard_os_socket_t fd_to_close = SHARD_INVALID_SOCKET;
    shard_net_mu_lock(mu);
    if (*waiter_slot == &st) {
        *waiter_slot = NULL;
    }
    if (*active_waiters_ptr > 0) {
        (*active_waiters_ptr)--;
    }
    bool is_closed = *closed_ptr;
    if (is_closed && *active_waiters_ptr == 0 && *fd_ptr != SHARD_INVALID_SOCKET) {
        fd_to_close = *fd_ptr;
        *fd_ptr = SHARD_INVALID_SOCKET;
    }
    shard_net_mu_unlock(mu);

    if (fd_to_close != SHARD_INVALID_SOCKET) {
        (void)SHARD_CLOSESOCK(fd_to_close);
    }
    if (is_closed) {
        return SHARD_NET_ERR_CLOSED;
    }
    if (shard_cancel_is_active(cap_cancel, task_cancel)) {
        return SHARD_NET_ERR_CANCELLED;
    }
    return SHARD_NET_OK;
}

static void shard_net_close_generic(
    ShardNetMutex* mu,
    shard_os_socket_t* fd_ptr,
    bool* closed_ptr,
    int32_t* active_waiters_ptr,
    ShardNetWaiter** slot1,
    ShardNetWaiter** slot2) {
    shard_net_mu_lock(mu);
    *closed_ptr = true;
    ShardNetWaiter* w1 = slot1 ? *slot1 : NULL;
    ShardNetWaiter* w2 = slot2 ? *slot2 : NULL;
    shard_os_socket_t fd = *fd_ptr;
    shard_os_socket_t fd_to_close = SHARD_INVALID_SOCKET;
    if (fd != SHARD_INVALID_SOCKET) {
        (void)shutdown(fd, SHARD_SHUT_RDWR);
        if (*active_waiters_ptr == 0) {
            fd_to_close = fd;
            *fd_ptr = SHARD_INVALID_SOCKET;
        }
    }
    shard_net_mu_unlock(mu);

    if (w1) shard_net_waiter_wake(w1);
    if (w2) shard_net_waiter_wake(w2);
    if (fd_to_close != SHARD_INVALID_SOCKET) {
        (void)SHARD_CLOSESOCK(fd_to_close);
    }
}

/* ============================================================================
 * Async DNS resolution (AI_NUMERICHOST fast path + background thread fallback)
 * ============================================================================ */

typedef struct ShardDnsReq {
    _Atomic int32_t refs;
    char* host;
    char* port_str;
    bool numeric_only;
    _Atomic bool done;
    int gai_rc;
    struct addrinfo* result;
    ShardNetMutex mu;
    ShardFiber* waiter;
} ShardDnsReq;

static void shard_dns_req_release(ShardDnsReq* req) {
    if (atomic_fetch_sub_explicit(&req->refs, 1, memory_order_acq_rel) == 1) {
        if (req->result) freeaddrinfo(req->result);
        free(req->host);
        free(req->port_str);
        shard_net_mu_destroy(&req->mu);
        free(req);
    }
}

static void shard_dns_run_worker(ShardDnsReq* req) {
    struct addrinfo hints;
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_protocol = IPPROTO_TCP;
    if (req->numeric_only) {
        hints.ai_flags = AI_NUMERICHOST;
    }
    req->gai_rc = getaddrinfo(req->host, req->port_str, &hints, &req->result);
    atomic_store_explicit(&req->done, true, memory_order_release);

    shard_net_mu_lock(&req->mu);
    ShardFiber* f = req->waiter;
    req->waiter = NULL;
    shard_net_mu_unlock(&req->mu);
    if (f) {
        shard_worker_wake_fiber(f);
    }
    shard_dns_req_release(req);
}

#ifdef _WIN32
static DWORD WINAPI shard_dns_thread_proc(LPVOID param) {
    shard_dns_run_worker((ShardDnsReq*)param);
    return 0;
}
#else
static void* shard_dns_thread_proc(void* param) {
    shard_dns_run_worker((ShardDnsReq*)param);
    return NULL;
}
#endif

static void shard_dns_cancel_cb(void* arg) {
    shard_net_waiter_wake(arg);
}

static int32_t shard_net_resolve_addrinfo(
    const ShardString* host,
    int64_t port,
    ShardCancelNode* cap_cancel,
    struct addrinfo** out_ai,
    ShardNetErrInfo* out_err) {
    *out_ai = NULL;
    if (!host || host->byte_len == 0u || !host->bytes) {
        shard_net_set_err(out_err, SHARD_NET_ERR_INVALID_ADDR, 0, shard_str_from_cstr("empty host"));
        return SHARD_NET_ERR_INVALID_ADDR;
    }
    char port_buf[16];
    snprintf(port_buf, sizeof(port_buf), "%d", (int)port);

    /* Fast path: numeric IP literal (zero blocking!) */
    struct addrinfo num_hints;
    memset(&num_hints, 0, sizeof(num_hints));
    num_hints.ai_family = AF_UNSPEC;
    num_hints.ai_socktype = SOCK_STREAM;
    num_hints.ai_protocol = IPPROTO_TCP;
    num_hints.ai_flags = AI_NUMERICHOST;
    struct addrinfo* res = NULL;
    int rc = getaddrinfo(host->bytes, port_buf, &num_hints, &res);
    if (rc == 0) {
        *out_ai = res;
        return SHARD_NET_OK;
    }

    ShardFiber* f = shard_fiber_current();
    ShardWorker* w = shard_fiber_worker(f);
    ShardCancelNode* task_cancel = shard_fiber_task_cancel(f);
    if (shard_cancel_is_active(cap_cancel, task_cancel)) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
        return SHARD_NET_ERR_CANCELLED;
    }

    /* Slow path: hostname DNS lookup on background OS thread */
    ShardDnsReq* req = (ShardDnsReq*)calloc(1u, sizeof(ShardDnsReq));
    if (!req) shard_net_oom();
    atomic_init(&req->refs, 2);
    atomic_init(&req->done, false);
    shard_net_mu_init(&req->mu);
    size_t hlen = host->byte_len;
    req->host = (char*)malloc(hlen + 1u);
    if (!req->host) shard_net_oom();
    memcpy(req->host, host->bytes, hlen);
    req->host[hlen] = '\0';
    size_t plen = strlen(port_buf);
    req->port_str = (char*)malloc(plen + 1u);
    if (!req->port_str) shard_net_oom();
    memcpy(req->port_str, port_buf, plen + 1u);
    req->waiter = f;

#ifdef _WIN32
    HANDLE th = CreateThread(NULL, 0, shard_dns_thread_proc, req, 0, NULL);
    if (!th) {
        req->waiter = NULL;
        shard_dns_req_release(req);
        shard_dns_req_release(req);
        shard_net_set_err(out_err, SHARD_NET_ERR_IO, (int32_t)GetLastError(), shard_str_from_cstr("failed to spawn DNS thread"));
        return SHARD_NET_ERR_IO;
    }
    CloseHandle(th);
#else
    pthread_t th;
    pthread_attr_t attr;
    (void)pthread_attr_init(&attr);
    (void)pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    int trc = pthread_create(&th, &attr, shard_dns_thread_proc, req);
    (void)pthread_attr_destroy(&attr);
    if (trc != 0) {
        req->waiter = NULL;
        shard_dns_req_release(req);
        shard_dns_req_release(req);
        shard_net_set_err(out_err, SHARD_NET_ERR_IO, trc, shard_str_from_cstr("failed to spawn DNS thread"));
        return SHARD_NET_ERR_IO;
    }
#endif

    ShardNetWaiter st;
    st.fiber = f;
    atomic_init(&st.woken, false);
    ShardCancelWaiter cw1 = { 0 };
    ShardCancelWaiter cw2 = { 0 };
    bool reg1 = false;
    bool reg2 = false;
    if (cap_cancel) {
        shard_cancel_register_waiter(cap_cancel, &cw1, shard_dns_cancel_cb, &st);
        reg1 = true;
    }
    if (task_cancel && task_cancel != cap_cancel) {
        shard_cancel_register_waiter(task_cancel, &cw2, shard_dns_cancel_cb, &st);
        reg2 = true;
    }

    while (!atomic_load_explicit(&req->done, memory_order_acquire)
        && !shard_cancel_is_active(cap_cancel, task_cancel)) {
        shard_fiber_set_suspended(f);
        shard_worker_schedule(w);
    }

    if (reg1) shard_cancel_unregister_waiter(cap_cancel, &cw1);
    if (reg2) shard_cancel_unregister_waiter(task_cancel, &cw2);

    shard_net_mu_lock(&req->mu);
    req->waiter = NULL;
    shard_net_mu_unlock(&req->mu);

    if (!atomic_load_explicit(&req->done, memory_order_acquire)) {
        shard_dns_req_release(req);
        shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
        return SHARD_NET_ERR_CANCELLED;
    }
    if (req->gai_rc != 0 || !req->result) {
        shard_dns_req_release(req);
        shard_net_set_err(out_err, SHARD_NET_ERR_HOST_NOT_FOUND, req->gai_rc, shard_str_retain((ShardString*)host));
        return SHARD_NET_ERR_HOST_NOT_FOUND;
    }
    *out_ai = req->result;
    req->result = NULL;
    shard_dns_req_release(req);
    return SHARD_NET_OK;
}

/* ============================================================================
 * Public Net API
 * ============================================================================ */

int32_t shard_net_listen(
    const ShardString* host,
    int64_t port,
    bool reuse_port,
    ShardTcpListener** out_listener,
    ShardNetErrInfo* out_err) {
    shard_net_ensure_init();
    *out_listener = NULL;
    if (port < 0 || port > 65535 || !host || host->byte_len == 0u) {
        shard_net_set_err(out_err, SHARD_NET_ERR_INVALID_ADDR, 0, shard_net_format_host_port(host, port));
        return SHARD_NET_ERR_INVALID_ADDR;
    }

    struct addrinfo* ai = NULL;
    int32_t rrc = shard_net_resolve_addrinfo(host, port, NULL, &ai, out_err);
    if (rrc != SHARD_NET_OK) {
        return rrc;
    }

    shard_os_socket_t fd = (shard_os_socket_t)socket(ai->ai_family, ai->ai_socktype, ai->ai_protocol);
    if (fd == SHARD_INVALID_SOCKET) {
        int32_t code = shard_net_last_err();
        freeaddrinfo(ai);
        return shard_net_map_os_err(code, shard_net_format_host_port(host, port), out_err);
    }

    int one = 1;
    (void)setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, (const char*)&one, (shard_socklen_t)sizeof(one));
#if defined(SO_REUSEPORT) && !defined(_WIN32)
    if (reuse_port) {
        (void)setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &one, (shard_socklen_t)sizeof(one));
    }
#else
    (void)reuse_port;
#endif
    (void)shard_net_set_nonblocking(fd);

    if (bind(fd, ai->ai_addr, (shard_socklen_t)ai->ai_addrlen) != 0) {
        int32_t code = shard_net_last_err();
        (void)SHARD_CLOSESOCK(fd);
        freeaddrinfo(ai);
        return shard_net_map_os_err(code, shard_net_format_host_port(host, port), out_err);
    }
    freeaddrinfo(ai);

    if (listen(fd, 128) != 0) {
        int32_t code = shard_net_last_err();
        (void)SHARD_CLOSESOCK(fd);
        return shard_net_map_os_err(code, shard_net_format_host_port(host, port), out_err);
    }

    ShardTcpListener* listener = (ShardTcpListener*)shard_alloc_atomic(sizeof(ShardTcpListener), &shard_ti_tcp_listener);
    shard_net_mu_init(&listener->mu);
    listener->fd = fd;
    listener->closed = false;
    listener->active_waiters = 0;
    listener->accept_waiter = NULL;

    struct sockaddr_storage ss;
    shard_socklen_t slen = (shard_socklen_t)sizeof(ss);
    memset(&ss, 0, sizeof(ss));
    if (getsockname(fd, (struct sockaddr*)&ss, &slen) == 0) {
        shard_net_sockaddr_to_parts(&ss, &listener->local_host, &listener->local_port);
    } else {
        listener->local_host = shard_str_retain((ShardString*)host);
        listener->local_port = port;
    }

    *out_listener = listener;
    return SHARD_NET_OK;
}

int32_t shard_net_connect(
    const ShardString* host,
    int64_t port,
    ShardCancelNode* cap_cancel,
    ShardTcpStream** out_stream,
    ShardNetErrInfo* out_err) {
    shard_net_ensure_init();
    *out_stream = NULL;
    if (port <= 0 || port > 65535 || !host || host->byte_len == 0u) {
        shard_net_set_err(out_err, SHARD_NET_ERR_INVALID_ADDR, 0, shard_net_format_host_port(host, port));
        return SHARD_NET_ERR_INVALID_ADDR;
    }

    struct addrinfo* ai = NULL;
    int32_t rrc = shard_net_resolve_addrinfo(host, port, cap_cancel, &ai, out_err);
    if (rrc != SHARD_NET_OK) {
        return rrc;
    }

    int32_t last_code = 0;
    for (struct addrinfo* p = ai; p != NULL; p = p->ai_next) {
        shard_os_socket_t fd = (shard_os_socket_t)socket(p->ai_family, p->ai_socktype, p->ai_protocol);
        if (fd == SHARD_INVALID_SOCKET) {
            last_code = shard_net_last_err();
            continue;
        }
        shard_net_set_nosigpipe(fd);
        (void)shard_net_set_nonblocking(fd);

        int rc = connect(fd, p->ai_addr, (shard_socklen_t)p->ai_addrlen);
        if (rc == 0) {
            freeaddrinfo(ai);
            *out_stream = shard_tcp_stream_wrap(fd);
            return SHARD_NET_OK;
        }
        int32_t code = shard_net_last_err();
        if (!shard_net_is_in_progress(code)) {
            last_code = code;
            (void)SHARD_CLOSESOCK(fd);
            continue;
        }

        /* Non-blocking connect in progress: wait for WRITE (or POLLERR/POLLHUP on Windows WSAPoll) */
        ShardNetMutex dummy_mu = SHARD_NET_MUTEX_INIT;
        shard_net_mu_init(&dummy_mu);
        bool dummy_closed = false;
        int32_t dummy_waiters = 0;
        ShardNetWaiter* dummy_slot = NULL;
        shard_os_socket_t fd_holder = fd;
        int32_t wrc = shard_net_wait_socket(
            &dummy_mu, &fd_holder, &dummy_closed, &dummy_waiters, &dummy_slot, SHARD_IO_WRITE, cap_cancel);
        shard_net_mu_destroy(&dummy_mu);
        if (wrc != SHARD_NET_OK) {
            (void)SHARD_CLOSESOCK(fd);
            freeaddrinfo(ai);
            shard_net_set_err(out_err, wrc, 0, NULL);
            return wrc;
        }

        int so_err = 0;
        shard_socklen_t so_len = (shard_socklen_t)sizeof(so_err);
        if (getsockopt(fd, SOL_SOCKET, SO_ERROR, (char*)&so_err, &so_len) == 0 && so_err == 0) {
            freeaddrinfo(ai);
            *out_stream = shard_tcp_stream_wrap(fd);
            return SHARD_NET_OK;
        }
        last_code = so_err != 0 ? (int32_t)so_err : shard_net_last_err();
        (void)SHARD_CLOSESOCK(fd);
    }

    freeaddrinfo(ai);
    return shard_net_map_os_err(last_code, shard_net_format_host_port(host, port), out_err);
}

int32_t shard_net_resolve(
    const ShardString* host,
    ShardCancelNode* cap_cancel,
    ShardString*** out_ips,
    int64_t* out_count,
    ShardNetErrInfo* out_err) {
    shard_net_ensure_init();
    *out_ips = NULL;
    *out_count = 0;

    struct addrinfo* ai = NULL;
    int32_t rrc = shard_net_resolve_addrinfo(host, 0, cap_cancel, &ai, out_err);
    if (rrc != SHARD_NET_OK) {
        return rrc;
    }

    ShardString** ips = NULL;
    size_t len = 0u;
    size_t cap = 0u;
    for (struct addrinfo* p = ai; p != NULL; p = p->ai_next) {
        char ip[INET6_ADDRSTRLEN];
        ip[0] = '\0';
        if (p->ai_family == AF_INET) {
            const struct sockaddr_in* sin = (const struct sockaddr_in*)p->ai_addr;
            if (!inet_ntop(AF_INET, &sin->sin_addr, ip, sizeof(ip))) continue;
        } else if (p->ai_family == AF_INET6) {
            const struct sockaddr_in6* sin6 = (const struct sockaddr_in6*)p->ai_addr;
            if (!inet_ntop(AF_INET6, &sin6->sin6_addr, ip, sizeof(ip))) continue;
        } else {
            continue;
        }
        if (len == cap) {
            size_t next_cap = cap == 0u ? 4u : cap * 2u;
            ShardString** next = (ShardString**)realloc(ips, next_cap * sizeof(ShardString*));
            if (!next) {
                freeaddrinfo(ai);
                shard_net_oom();
            }
            ips = next;
            cap = next_cap;
        }
        ips[len++] = shard_str_from_cstr(ip);
    }
    freeaddrinfo(ai);
    *out_ips = ips;
    *out_count = (int64_t)len;
    return SHARD_NET_OK;
}

/* ============================================================================
 * Public TcpListener API
 * ============================================================================ */

int32_t shard_tcp_listener_accept(
    ShardTcpListener* listener,
    ShardCancelNode* cap_cancel,
    ShardTcpStream** out_stream,
    ShardNetErrInfo* out_err) {
    *out_stream = NULL;
    if (!listener) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }

    for (;;) {
        shard_net_mu_lock(&listener->mu);
        if (listener->closed || listener->fd == SHARD_INVALID_SOCKET) {
            shard_net_mu_unlock(&listener->mu);
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        shard_os_socket_t lfd = listener->fd;
        shard_net_mu_unlock(&listener->mu);

        if (shard_cancel_is_active(cap_cancel, shard_fiber_task_cancel(shard_fiber_current()))) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
            return SHARD_NET_ERR_CANCELLED;
        }

        shard_os_socket_t cfd = (shard_os_socket_t)accept(lfd, NULL, NULL);
        if (cfd != SHARD_INVALID_SOCKET) {
            shard_net_set_nosigpipe(cfd);
            (void)shard_net_set_nonblocking(cfd);
            *out_stream = shard_tcp_stream_wrap(cfd);
            return SHARD_NET_OK;
        }

        int32_t code = shard_net_last_err();
        if (shard_net_is_would_block(code)) {
            int32_t wrc = shard_net_wait_socket(
                &listener->mu, &listener->fd, &listener->closed,
                &listener->active_waiters, &listener->accept_waiter,
                SHARD_IO_READ, cap_cancel);
            if (wrc != SHARD_NET_OK) {
                shard_net_set_err(out_err, wrc, 0, NULL);
                return wrc;
            }
            continue;
        }
        if (shard_tcp_listener_is_closed(listener)) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        return shard_net_map_os_err(code, NULL, out_err);
    }
}

void shard_tcp_listener_local_addr(ShardTcpListener* listener, ShardString** out_host, int64_t* out_port) {
    if (!listener) {
        *out_host = shard_str_empty();
        *out_port = 0;
        return;
    }
    *out_host = shard_str_retain(listener->local_host);
    *out_port = listener->local_port;
}

void shard_tcp_listener_close(ShardTcpListener* listener) {
    if (!listener) return;
    shard_net_close_generic(
        &listener->mu, &listener->fd, &listener->closed,
        &listener->active_waiters, &listener->accept_waiter, NULL);
}

bool shard_tcp_listener_is_closed(ShardTcpListener* listener) {
    if (!listener) return true;
    shard_net_mu_lock(&listener->mu);
    bool closed = listener->closed;
    shard_net_mu_unlock(&listener->mu);
    return closed;
}

/* ============================================================================
 * Public TcpStream API
 * ============================================================================ */

int32_t shard_tcp_stream_read(
    ShardTcpStream* stream,
    int64_t max_bytes,
    ShardCancelNode* cap_cancel,
    ShardBytesView** out_bytes,
    ShardNetErrInfo* out_err) {
    *out_bytes = NULL;
    if (!stream) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    if (max_bytes <= 0) {
        shard_panic_cstr("TcpStream.read maxBytes must be > 0");
        *out_bytes = shard_bytes_empty();
        return SHARD_NET_OK;
    }

    size_t cap = (size_t)max_bytes;
    uint8_t stack_buf[4096];
    uint8_t* buf = cap <= sizeof(stack_buf) ? stack_buf : (uint8_t*)malloc(cap);
    if (!buf) shard_net_oom();

    for (;;) {
        shard_net_mu_lock(&stream->mu);
        if (stream->closed || stream->fd == SHARD_INVALID_SOCKET) {
            shard_net_mu_unlock(&stream->mu);
            if (buf != stack_buf) free(buf);
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        shard_os_socket_t sfd = stream->fd;
        shard_net_mu_unlock(&stream->mu);

        if (shard_cancel_is_active(cap_cancel, shard_fiber_task_cancel(shard_fiber_current()))) {
            if (buf != stack_buf) free(buf);
            shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
            return SHARD_NET_ERR_CANCELLED;
        }

#ifdef _WIN32
        int req_len = cap > (size_t)0x7FFFFFFFu ? 0x7FFFFFFF : (int)cap;
        int n = recv((SOCKET)sfd, (char*)buf, req_len, 0);
#else
        ssize_t n = recv(sfd, buf, cap, 0);
#endif
        if (n > 0) {
            *out_bytes = shard_bytes_from_raw(buf, (size_t)n);
            if (buf != stack_buf) free(buf);
            return SHARD_NET_OK;
        }
        if (n == 0) {
            if (buf != stack_buf) free(buf);
            if (shard_tcp_stream_is_closed(stream)) {
                shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
                return SHARD_NET_ERR_CLOSED;
            }
            *out_bytes = shard_bytes_empty();
            return SHARD_NET_OK;
        }

        int32_t code = shard_net_last_err();
        if (shard_net_is_would_block(code)) {
            int32_t wrc = shard_net_wait_socket(
                &stream->mu, &stream->fd, &stream->closed,
                &stream->active_waiters, &stream->read_waiter,
                SHARD_IO_READ, cap_cancel);
            if (wrc != SHARD_NET_OK) {
                if (buf != stack_buf) free(buf);
                shard_net_set_err(out_err, wrc, 0, NULL);
                return wrc;
            }
            continue;
        }
#ifndef _WIN32
        if (code == EINTR) {
            continue;
        }
#endif
        if (buf != stack_buf) free(buf);
        if (shard_tcp_stream_is_closed(stream)) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        return shard_net_map_os_err(code, NULL, out_err);
    }
}

int32_t shard_tcp_stream_read_exact(
    ShardTcpStream* stream,
    int64_t count,
    ShardCancelNode* cap_cancel,
    ShardBytesView** out_bytes,
    ShardNetErrInfo* out_err) {
    *out_bytes = NULL;
    if (!stream) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    if (count < 0) {
        shard_panic_cstr("TcpStream.readExact count must be >= 0");
        *out_bytes = shard_bytes_empty();
        return SHARD_NET_OK;
    }
    if (count == 0) {
        *out_bytes = shard_bytes_empty();
        return SHARD_NET_OK;
    }

    size_t target = (size_t)count;
    size_t got = 0u;
    uint8_t* buf = (uint8_t*)malloc(target);
    if (!buf) shard_net_oom();

    while (got < target) {
        shard_net_mu_lock(&stream->mu);
        if (stream->closed || stream->fd == SHARD_INVALID_SOCKET) {
            shard_net_mu_unlock(&stream->mu);
            free(buf);
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        shard_os_socket_t sfd = stream->fd;
        shard_net_mu_unlock(&stream->mu);

        if (shard_cancel_is_active(cap_cancel, shard_fiber_task_cancel(shard_fiber_current()))) {
            free(buf);
            shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
            return SHARD_NET_ERR_CANCELLED;
        }

        size_t rem = target - got;
#ifdef _WIN32
        int req_len = rem > (size_t)0x7FFFFFFFu ? 0x7FFFFFFF : (int)rem;
        int n = recv((SOCKET)sfd, (char*)(buf + got), req_len, 0);
#else
        ssize_t n = recv(sfd, buf + got, rem, 0);
#endif
        if (n > 0) {
            got += (size_t)n;
            continue;
        }
        if (n == 0) {
            free(buf);
            shard_net_set_err(out_err, SHARD_NET_ERR_CONN_RESET, 0, NULL);
            return SHARD_NET_ERR_CONN_RESET;
        }

        int32_t code = shard_net_last_err();
        if (shard_net_is_would_block(code)) {
            int32_t wrc = shard_net_wait_socket(
                &stream->mu, &stream->fd, &stream->closed,
                &stream->active_waiters, &stream->read_waiter,
                SHARD_IO_READ, cap_cancel);
            if (wrc != SHARD_NET_OK) {
                free(buf);
                shard_net_set_err(out_err, wrc, 0, NULL);
                return wrc;
            }
            continue;
        }
#ifndef _WIN32
        if (code == EINTR) {
            continue;
        }
#endif
        free(buf);
        if (shard_tcp_stream_is_closed(stream)) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        return shard_net_map_os_err(code, NULL, out_err);
    }

    *out_bytes = shard_bytes_from_raw(buf, target);
    free(buf);
    return SHARD_NET_OK;
}

int32_t shard_tcp_stream_write(
    ShardTcpStream* stream,
    const ShardBytesView* data,
    ShardCancelNode* cap_cancel,
    int64_t* out_written,
    ShardNetErrInfo* out_err) {
    *out_written = 0;
    if (!stream) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    if (!data || data->len == 0u) {
        return SHARD_NET_OK;
    }
    const uint8_t* ptr = shard_bytes_data(data);
    size_t len = data->len;

    for (;;) {
        shard_net_mu_lock(&stream->mu);
        if (stream->closed || stream->fd == SHARD_INVALID_SOCKET) {
            shard_net_mu_unlock(&stream->mu);
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        shard_os_socket_t sfd = stream->fd;
        shard_net_mu_unlock(&stream->mu);

        if (shard_cancel_is_active(cap_cancel, shard_fiber_task_cancel(shard_fiber_current()))) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
            return SHARD_NET_ERR_CANCELLED;
        }

#ifdef _WIN32
        int req_len = len > (size_t)0x7FFFFFFFu ? 0x7FFFFFFF : (int)len;
        int n = send((SOCKET)sfd, (const char*)ptr, req_len, 0);
#elif defined(MSG_NOSIGNAL)
        ssize_t n = send(sfd, ptr, len, MSG_NOSIGNAL);
#else
        ssize_t n = send(sfd, ptr, len, 0);
#endif
        if (n >= 0) {
            *out_written = (int64_t)n;
            return SHARD_NET_OK;
        }

        int32_t code = shard_net_last_err();
        if (shard_net_is_would_block(code)) {
            int32_t wrc = shard_net_wait_socket(
                &stream->mu, &stream->fd, &stream->closed,
                &stream->active_waiters, &stream->write_waiter,
                SHARD_IO_WRITE, cap_cancel);
            if (wrc != SHARD_NET_OK) {
                shard_net_set_err(out_err, wrc, 0, NULL);
                return wrc;
            }
            continue;
        }
#ifndef _WIN32
        if (code == EINTR) {
            continue;
        }
#endif
        if (shard_tcp_stream_is_closed(stream)) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        return shard_net_map_os_err(code, NULL, out_err);
    }
}

int32_t shard_tcp_stream_write_all(
    ShardTcpStream* stream,
    const ShardBytesView* data,
    ShardCancelNode* cap_cancel,
    ShardNetErrInfo* out_err) {
    if (!stream) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    if (!data || data->len == 0u) {
        return SHARD_NET_OK;
    }
    const uint8_t* ptr = shard_bytes_data(data);
    size_t len = data->len;
    size_t sent = 0u;

    while (sent < len) {
        shard_net_mu_lock(&stream->mu);
        if (stream->closed || stream->fd == SHARD_INVALID_SOCKET) {
            shard_net_mu_unlock(&stream->mu);
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        shard_os_socket_t sfd = stream->fd;
        shard_net_mu_unlock(&stream->mu);

        if (shard_cancel_is_active(cap_cancel, shard_fiber_task_cancel(shard_fiber_current()))) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CANCELLED, 0, NULL);
            return SHARD_NET_ERR_CANCELLED;
        }

        size_t rem = len - sent;
#ifdef _WIN32
        int req_len = rem > (size_t)0x7FFFFFFFu ? 0x7FFFFFFF : (int)rem;
        int n = send((SOCKET)sfd, (const char*)(ptr + sent), req_len, 0);
#elif defined(MSG_NOSIGNAL)
        ssize_t n = send(sfd, ptr + sent, rem, MSG_NOSIGNAL);
#else
        ssize_t n = send(sfd, ptr + sent, rem, 0);
#endif
        if (n > 0) {
            sent += (size_t)n;
            continue;
        }
        if (n == 0) {
            shard_net_set_err(out_err, SHARD_NET_ERR_BROKEN_PIPE, 0, NULL);
            return SHARD_NET_ERR_BROKEN_PIPE;
        }

        int32_t code = shard_net_last_err();
        if (shard_net_is_would_block(code)) {
            int32_t wrc = shard_net_wait_socket(
                &stream->mu, &stream->fd, &stream->closed,
                &stream->active_waiters, &stream->write_waiter,
                SHARD_IO_WRITE, cap_cancel);
            if (wrc != SHARD_NET_OK) {
                shard_net_set_err(out_err, wrc, 0, NULL);
                return wrc;
            }
            continue;
        }
#ifndef _WIN32
        if (code == EINTR) {
            continue;
        }
#endif
        if (shard_tcp_stream_is_closed(stream)) {
            shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
            return SHARD_NET_ERR_CLOSED;
        }
        return shard_net_map_os_err(code, NULL, out_err);
    }
    return SHARD_NET_OK;
}

void shard_tcp_stream_peer_addr(ShardTcpStream* stream, ShardString** out_host, int64_t* out_port) {
    if (!stream) {
        *out_host = shard_str_empty();
        *out_port = 0;
        return;
    }
    *out_host = shard_str_retain(stream->peer_host);
    *out_port = stream->peer_port;
}

void shard_tcp_stream_local_addr(ShardTcpStream* stream, ShardString** out_host, int64_t* out_port) {
    if (!stream) {
        *out_host = shard_str_empty();
        *out_port = 0;
        return;
    }
    *out_host = shard_str_retain(stream->local_host);
    *out_port = stream->local_port;
}

int32_t shard_tcp_stream_set_nodelay(ShardTcpStream* stream, bool enabled, ShardNetErrInfo* out_err) {
    if (!stream) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    shard_net_mu_lock(&stream->mu);
    if (stream->closed || stream->fd == SHARD_INVALID_SOCKET) {
        shard_net_mu_unlock(&stream->mu);
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    int flag = enabled ? 1 : 0;
    int rc = setsockopt(stream->fd, IPPROTO_TCP, TCP_NODELAY, (const char*)&flag, (shard_socklen_t)sizeof(flag));
    int32_t code = rc == 0 ? 0 : shard_net_last_err();
    shard_net_mu_unlock(&stream->mu);
    if (rc != 0) {
        return shard_net_map_os_err(code, NULL, out_err);
    }
    return SHARD_NET_OK;
}

int32_t shard_tcp_stream_shutdown_write(ShardTcpStream* stream, ShardNetErrInfo* out_err) {
    if (!stream) {
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    shard_net_mu_lock(&stream->mu);
    if (stream->closed || stream->fd == SHARD_INVALID_SOCKET) {
        shard_net_mu_unlock(&stream->mu);
        shard_net_set_err(out_err, SHARD_NET_ERR_CLOSED, 0, NULL);
        return SHARD_NET_ERR_CLOSED;
    }
    int rc = shutdown(stream->fd, SHARD_SHUT_WR);
    int32_t code = rc == 0 ? 0 : shard_net_last_err();
    shard_net_mu_unlock(&stream->mu);
    if (rc != 0) {
        return shard_net_map_os_err(code, NULL, out_err);
    }
    return SHARD_NET_OK;
}

void shard_tcp_stream_close(ShardTcpStream* stream) {
    if (!stream) return;
    shard_net_close_generic(
        &stream->mu, &stream->fd, &stream->closed,
        &stream->active_waiters, &stream->read_waiter, &stream->write_waiter);
}

bool shard_tcp_stream_is_closed(ShardTcpStream* stream) {
    if (!stream) return true;
    shard_net_mu_lock(&stream->mu);
    bool closed = stream->closed;
    shard_net_mu_unlock(&stream->mu);
    return closed;
}
