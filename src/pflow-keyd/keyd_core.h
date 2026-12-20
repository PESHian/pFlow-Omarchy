#ifndef PFLOW_KEYD_CORE_H
#define PFLOW_KEYD_CORE_H

#include <poll.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <sys/types.h>

#define KEYD_MAX_CLIENTS       16
#define KEYD_MAX_KEYBOARDS     64
#define KEYD_CLIENT_BUF_CAP    256

#define KEYD_DEFAULT_KEY       97u   /* KEY_RIGHTCTRL */
#define KEYD_LEARN_WINDOW_MS   10000
#define KEYD_LEARN_COOLDOWN_MS 15000
#define KEYD_LEARN_PER_MIN_MS  60000
#define KEYD_LEARN_MAX_PER_MIN 3
#define KEYD_MAX_UID_TRACK     32

typedef struct {
    uid_t uid;
    bool used;
    bool has_last;
    int64_t last_learn_ms;
    int64_t stamps[KEYD_LEARN_MAX_PER_MIN];
    int stamp_count;
} keyd_uid_rate_t;

typedef struct {
    keyd_uid_rate_t uids[KEYD_MAX_UID_TRACK];
} keyd_rate_table_t;

typedef struct {
    uid_t uid;
    uint32_t watched_key;
    bool watched_down;
    unsigned held_ms;
    int64_t pressed_ms;
    bool chord_aborted;
    bool learning;
    bool learn_altgr;
    int64_t learn_deadline_ms;
    bool l5_armed;
    bool l5_touch_is_click;
    int32_t l5_motion_px;
    int32_t l5_acc_x;
    int32_t l5_acc_y;
} keyd_client_state_t;

bool keyd_is_allowed_key(uint32_t code, bool altgr);
void keyd_rate_table_init(keyd_rate_table_t *table);
void keyd_client_init(keyd_client_state_t *client, uid_t uid);

/* Returns >0 bytes written to out, 0 for no message. */
size_t keyd_handle_command(
    keyd_rate_table_t *rates,
    keyd_client_state_t *client,
    const char *line,
    int64_t now_ms,
    char *out,
    size_t out_cap);

size_t keyd_handle_evdev_key(
    keyd_client_state_t *client,
    uint32_t code,
    int32_t value,
    int64_t now_ms,
    char *out,
    size_t out_cap);

size_t keyd_handle_evdev_motion(
    keyd_client_state_t *client,
    int32_t dx,
    int32_t dy,
    int64_t now_ms,
    char *out,
    size_t out_cap);

size_t keyd_tick_client(
    keyd_client_state_t *client,
    int64_t now_ms,
    char *out,
    size_t out_cap);

typedef struct {
    int fd;
    keyd_client_state_t state;
    char in_buf[KEYD_CLIENT_BUF_CAP];
    size_t in_len;
} keyd_client_conn_t;

typedef struct {
    int fd;
    char name[256];
    bool is_direct;
    bool has_abs_x;
    bool has_abs_y;
    int32_t last_abs_x;
    int32_t last_abs_y;
} keyd_kbd_dev_t;

/* Processes touch/button/key/motion transitions on a single evdev device for one client. */
size_t keyd_handle_dev_event(
    keyd_kbd_dev_t *dev,
    keyd_client_state_t *client,
    uint16_t type,
    uint16_t code,
    int32_t value,
    int64_t now_ms,
    char *out,
    size_t out_cap);

typedef struct {
    bool test_fifo;
    keyd_rate_table_t *rates;
    keyd_client_conn_t *clients;
    int *client_count;
    keyd_kbd_dev_t *kbds;
    int *kbd_count;
    void (*on_accept)(void *ctx);
    void (*on_rescan)(void *ctx);
    void *cb_ctx;
} keyd_poll_loop_t;

void keyd_process_polled(
    const struct pollfd *pfds,
    int listen_idx,
    int inotify_idx,
    int clients_start,
    int polled_clients,
    int kbds_start,
    int polled_kbds,
    keyd_poll_loop_t *loop,
    int64_t now_ms);

#endif
