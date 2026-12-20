#include "../no-core.h"

/* exec resets dumpability. Run again before each child enters main. */
__attribute__((constructor)) static void protect_process(void)
{
    pflow_disable_dumps();
}
