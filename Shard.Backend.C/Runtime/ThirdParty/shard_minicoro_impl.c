#ifndef _WIN32

#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#define MCO_USE_VMEM_ALLOCATOR
#define MCO_DEFAULT_STORAGE_SIZE 0
#define MCO_NO_DEBUG
#define MINICORO_IMPL

#if defined(__GNUC__) || defined(__clang__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-function"
#pragma GCC diagnostic ignored "-Wunused-parameter"
#pragma GCC diagnostic ignored "-Wsign-compare"
#pragma GCC diagnostic ignored "-Wcast-function-type"
#pragma GCC diagnostic ignored "-Wmissing-field-initializers"
#pragma GCC diagnostic ignored "-Wimplicit-fallthrough"
#endif

#include "ThirdParty/minicoro.h"

#if defined(__GNUC__) || defined(__clang__)
#pragma GCC diagnostic pop
#endif

#else
/* Keep translation unit non-empty on Windows where Win32 Fibers are used. */
typedef int shard_minicoro_win32_stub_t;
#endif /* !_WIN32 */
