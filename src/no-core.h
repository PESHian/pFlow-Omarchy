#ifndef PFLOW_NO_CORE_H
#define PFLOW_NO_CORE_H

#include <sys/prctl.h>
#include <sys/resource.h>
#include <unistd.h>

/* A piped core_pattern can bypass RLIMIT_CORE. Refuse to handle private
 * data if the kernel cannot also make this process non-dumpable. */
static inline void pflow_disable_dumps(void)
{
    const struct rlimit zero = {0, 0};
    if (setrlimit(RLIMIT_CORE, &zero) || prctl(PR_SET_DUMPABLE, 0L, 0L, 0L, 0L))
        _exit(125);
}
#endif
