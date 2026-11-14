/*
 * Gives every thread that installs a small alternate signal stack through libc a large one in its place.
 *
 * The .NET runtime installs a 16 KiB alternate stack on each thread it creates and handles only SIGSEGV on it. Proton's
 * cryptography is a Go shared library, and when it loads, Go's runtime adds SA_ONSTACK to the handler already installed
 * for each signal it does not take over, so that no handler runs on a goroutine's small stack. From then on the
 * runtime's thread suspension signal is handled on that 16 KiB stack, and its handler runs the suspension work there,
 * which needs more than the stack holds: the process dies with the kernel's "overflowed sigaltstack". Neither runtime
 * can be changed here, and clearing the flag again would let the handler run on a goroutine's stack instead, so the
 * stack is made large enough.
 *
 * Preloaded, this library answers the runtime's call to sigaltstack: a stack smaller than FLOOR is replaced by a
 * mapping of FLOOR bytes above a guard page, and when the caller later disables its stack, the caller is told the stack
 * it installed was disabled, so it unmaps only its own mapping, and the replacement is unmapped here. Queries are
 * answered with the stack actually installed, which is the stack the kernel itself reports to a handler in its context,
 * so the two never disagree. A thread that exits with a replacement still installed has it unmapped by a
 * thread-specific destructor, which defers itself to the last round of destructors: the runtime frees its own stack
 * from a destructor of its own, and if this one ran first, the runtime would find its stack already disabled and keep
 * the mapping it allocated. Without that destructor's key a replacement would outlive its thread, so where the key
 * cannot be created no stack is replaced: the runtime keeps its small stacks, and the service's own check of every
 * thread's stack refuses a session command rather than run with them.
 *
 * The real sigaltstack is resolved at load time, and a query touches nothing but that call and thread-local state,
 * because the runtime queries its stack from inside its signal handlers; mapping and unmapping happen only when a
 * thread installs or disables its stack, at its start and its end. Go reaches the kernel directly, never through here,
 * so its own signal stacks are unchanged.
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <limits.h>
#include <pthread.h>
#include <signal.h>
#include <stddef.h>
#include <sys/mman.h>
#include <unistd.h>

/* The size of the stack a thread gets in place of a smaller one: well above the deepest handler path the runtime takes,
 * and committed only as it is touched, so an idle stack costs address space and no memory. */
#define FLOOR ((size_t)1 << 20)

typedef int (*sigaltstack_function)(const stack_t *, stack_t *);

static sigaltstack_function libc_sigaltstack;
static pthread_key_t exit_key;
static int exit_key_ready;
static size_t page_size;

/* The replacement this thread has installed, and the stack its caller asked for, which is what the caller is told it
 * had when it disables it. */
static __thread __attribute__((tls_model("initial-exec"))) void *replacement;
static __thread __attribute__((tls_model("initial-exec"))) stack_t requested;
static __thread __attribute__((tls_model("initial-exec"))) int exit_rounds;

static void release(void)
{
    munmap(replacement, page_size + FLOOR);
    replacement = NULL;
}

static void on_thread_exit(void *value)
{
    if (replacement == NULL)
    {
        return;
    }

    if (++exit_rounds < PTHREAD_DESTRUCTOR_ITERATIONS)
    {
        pthread_setspecific(exit_key, value);
        return;
    }

    /* A stack the kernel will not disable is still this thread's, so it is left mapped rather than unmapped under it. */
    stack_t disable = {.ss_sp = NULL, .ss_size = (size_t)MINSIGSTKSZ, .ss_flags = SS_DISABLE};
    if (libc_sigaltstack(&disable, NULL) == 0)
    {
        release();
    }
}

__attribute__((constructor)) static void resolve(void)
{
    libc_sigaltstack = (sigaltstack_function)dlsym(RTLD_NEXT, "sigaltstack");
    page_size = (size_t)sysconf(_SC_PAGESIZE);
    exit_key_ready = pthread_key_create(&exit_key, on_thread_exit) == 0;
}

static int is_replacement(const stack_t *stack)
{
    return replacement != NULL && stack->ss_sp == (char *)replacement + page_size;
}

/* Installs a FLOOR-sized stack in place of the one asked for; the caller's own mapping is left to the caller. */
static int install_replacement(const stack_t *asked, stack_t *previous)
{
    void *mapping = mmap(NULL, page_size + FLOOR, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_STACK | MAP_NORESERVE, -1, 0);
    if (mapping == MAP_FAILED)
    {
        return libc_sigaltstack(asked, previous);
    }

    if (mprotect(mapping, page_size, PROT_NONE) != 0)
    {
        munmap(mapping, page_size + FLOOR);
        return libc_sigaltstack(asked, previous);
    }

    stack_t larger = {.ss_sp = (char *)mapping + page_size, .ss_size = FLOOR, .ss_flags = asked->ss_flags};
    stack_t before;
    if (libc_sigaltstack(&larger, &before) != 0)
    {
        int failure = errno;
        munmap(mapping, page_size + FLOOR);
        errno = failure;
        return -1;
    }

    if (is_replacement(&before))
    {
        before.ss_sp = requested.ss_sp;
        before.ss_size = requested.ss_size;
        release();
    }

    replacement = mapping;
    requested = *asked;
    pthread_setspecific(exit_key, mapping);
    if (previous != NULL)
    {
        *previous = before;
    }

    return 0;
}

int sigaltstack(const stack_t *stack, stack_t *previous)
{
    if (libc_sigaltstack == NULL)
    {
        errno = ENOSYS;
        return -1;
    }

    if (exit_key_ready && stack != NULL && (stack->ss_flags & SS_DISABLE) == 0 && stack->ss_size < FLOOR)
    {
        return install_replacement(stack, previous);
    }

    stack_t before;
    if (libc_sigaltstack(stack, &before) != 0)
    {
        return -1;
    }

    /* A caller restoring the stack a query returned has installed the replacement again, so it stays mapped. */
    if (stack != NULL && is_replacement(&before) && ((stack->ss_flags & SS_DISABLE) != 0 || !is_replacement(stack)))
    {
        /* The caller disabled or replaced the stack it believes it installed: it is told that one was in place, and
         * the replacement, no longer installed, is unmapped. */
        before.ss_sp = requested.ss_sp;
        before.ss_size = requested.ss_size;
        release();
        pthread_setspecific(exit_key, NULL);
    }

    if (previous != NULL)
    {
        *previous = before;
    }

    return 0;
}
