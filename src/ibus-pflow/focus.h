#ifndef PFLOW_IBUS_FOCUS_H
#define PFLOW_IBUS_FOCUS_H

#include "pflow_ime_protocol.h"

/* GNOME Shell owns one IBus context for many native windows. Losing focus
 * invalidates further marks, even before the first mark of a take. */
static inline void pflow_ibus_blur(pflow_ime_guard_t *guard)
{
    if (guard->active_take) guard->live_stopped = true;
    pflow_ime_guard_on_focus_changed(guard, false, false, false, true);
}

/* A later blur can race the already approved commit in the socket. Never
 * transfer that approval to a different generation. */
static inline bool pflow_ibus_commit_matches(const char *line, uint64_t generation)
{
    uint64_t approved;
    return pflow_ime_json_get_uint64(line, "focusGen", &approved) && approved == generation;
}
#endif
