#ifndef PFLOW_GNOME_RESTORE_H
#define PFLOW_GNOME_RESTORE_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    void *ctx;
    bool (*read_gs)(void *ctx, const char *key, char *out, size_t cap);
    bool (*write_gs)(void *ctx, const char *key, const char *val);
    bool (*pid_alive)(void *ctx, uint64_t pid, uint64_t start_time, const char *comm);
} pflow_gnome_io_t;

bool pflow_gnome_compute_restore(
    const char *cur_s, const char *cur_m, const char *sav_s, const char *sav_m,
    const char *act_t, const char *act_id, bool added, bool force_strip,
    char *out_s, size_t cap_s, char *out_m, size_t cap_m);

bool pflow_gnome_lists_equal(const char *a, const char *b);
bool pflow_gnome_restore_with_io(const char *path, bool check_pid, bool uninstall, const pflow_gnome_io_t *io);
bool pflow_gnome_switch(const char *sources, const char *mru);
bool pflow_gnome_restore_file(const char *path, bool check_pid, bool uninstall);

#ifdef __cplusplus
}
#endif

#endif
