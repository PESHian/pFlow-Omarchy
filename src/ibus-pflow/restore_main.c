#include "../no-core.h"
#include "gnome_restore.h"
#include <string.h>

int main(int argc, char **argv)
{
    pflow_disable_dumps();
    if (argc == 4 && strcmp(argv[1], "--switch") == 0)
        return pflow_gnome_switch(argv[2], argv[3]) ? 0 : 1;
    if (argc >= 3 && strcmp(argv[1], "--restore") == 0)
        return pflow_gnome_restore_file(argv[2], argc >= 4 && strcmp(argv[3], "--check-pid") == 0, false) ? 0 : 1;
    if (argc >= 3 && strcmp(argv[1], "--uninstall") == 0)
        return pflow_gnome_restore_file(argv[2], false, true) ? 0 : 1;
    return 2;
}
