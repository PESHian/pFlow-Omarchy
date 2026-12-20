#ifndef PFLOW_IBUS_COMMIT_H
#define PFLOW_IBUS_COMMIT_H

#include <stddef.h>

/* Wayland carries the IBus commit through a size-limited message. Leave ordinary
 * deliveries alone. Once split, even the last fragment stays within 3000 bytes. */
#define PFLOW_SINGLE_COMMIT_BYTES 3500
#define PFLOW_COMMIT_FRAGMENT_BYTES 3000

static inline size_t pflow_commit_cut(const char *text, size_t remaining)
{
    if (remaining <= PFLOW_COMMIT_FRAGMENT_BYTES) return remaining;
    size_t cut = PFLOW_COMMIT_FRAGMENT_BYTES;
    for (size_t i = cut; i > cut - 200; --i) {
        if (text[i - 1] == ' ') return i;
    }
    while (cut && ((unsigned char)text[cut] & 0xc0) == 0x80) --cut;
    return cut;
}
#endif
