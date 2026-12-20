#include "keyd_core.h"

#include <ctype.h>
#include <errno.h>
#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define EVDEV_F1         59u
#define EVDEV_F10        68u
#define EVDEV_F11        87u
#define EVDEV_F12        88u
#define EVDEV_RIGHTCTRL  97u
#define EVDEV_RIGHTALT   100u
#define EVDEV_RIGHTMETA  126u
#define EVDEV_F13        183u
#define EVDEV_F24        194u

bool keyd_is_allowed_key(uint32_t code, bool altgr)
{
    if (code == EVDEV_RIGHTCTRL || code == EVDEV_RIGHTMETA) return true;
    if (code == EVDEV_RIGHTALT) return !altgr;
    if (code >= EVDEV_F1 && code <= EVDEV_F10) return true;
    if (code == EVDEV_F11 || code == EVDEV_F12) return true;
    if (code >= EVDEV_F13 && code <= EVDEV_F24) return true;
    return false;
}

void keyd_rate_table_init(keyd_rate_table_t *table)
{
    memset(table, 0, sizeof(*table));
}

void keyd_client_init(keyd_client_state_t *client, uid_t uid)
{
    memset(client, 0, sizeof(*client));
    client->uid = uid;
    client->watched_key = KEYD_DEFAULT_KEY;
}

static keyd_uid_rate_t *find_or_alloc_rate(keyd_rate_table_t *table, uid_t uid, int64_t now_ms)
{
    int free_idx = -1;
    int oldest_idx = 0;
    int64_t oldest_ms = INT64_MAX;

    for (int i = 0; i < KEYD_MAX_UID_TRACK; i++) {
        if (table->uids[i].used && table->uids[i].uid == uid) {
            return &table->uids[i];
        }
        if (!table->uids[i].used && free_idx < 0) {
            free_idx = i;
        }
        if (table->uids[i].used && table->uids[i].last_learn_ms < oldest_ms) {
            oldest_ms = table->uids[i].last_learn_ms;
            oldest_idx = i;
        }
    }

    int idx = free_idx >= 0 ? free_idx : oldest_idx;
    memset(&table->uids[idx], 0, sizeof(table->uids[idx]));
    table->uids[idx].used = true;
    table->uids[idx].uid = uid;
    table->uids[idx].last_learn_ms = now_ms - KEYD_LEARN_COOLDOWN_MS;
    return &table->uids[idx];
}

static size_t write_msg(char *out, size_t cap, const char *msg)
{
    if (!out || cap == 0) return 0;
    int n = snprintf(out, cap, "%s", msg);
    if (n < 0) return 0;
    return (size_t)n < cap ? (size_t)n : cap - 1;
}

size_t keyd_handle_command(
    keyd_rate_table_t *rates,
    keyd_client_state_t *client,
    const char *line,
    int64_t now_ms,
    char *out,
    size_t out_cap)
{
    if (!line || !client || !rates) return 0;

    while (*line && isspace((unsigned char)*line)) line++;
    if (*line == '\0') return 0;

    if (strncmp(line, "ping", 4) == 0 && (line[4] == '\0' || isspace((unsigned char)line[4]))) {
        return write_msg(out, out_cap, "pong\n");
    }

    if (strncmp(line, "cancel_learn", 12) == 0 && (line[12] == '\0' || isspace((unsigned char)line[12]))) {
        client->learning = false;
        client->learn_deadline_ms = 0;
        return write_msg(out, out_cap, "ok canceled\n");
    }

    if (strncmp(line, "set_key", 7) == 0 && isspace((unsigned char)line[7])) {
        const char *p = line + 7;
        while (*p && isspace((unsigned char)*p)) p++;
        if (!isdigit((unsigned char)*p)) {
            return write_msg(out, out_cap, "error refused\n");
        }
        errno = 0;
        char *end = NULL;
        unsigned long val = strtoul(p, &end, 10);
        if (errno != 0 || end == p || val > UINT32_MAX) {
            return write_msg(out, out_cap, "error refused\n");
        }
        while (*end && isspace((unsigned char)*end)) end++;
        unsigned held_ms = 0;
        bool altgr = false;
        if (*end != '\0') {
            if (strncmp(end, "altgr=1", 7) == 0) {
                altgr = true;
                end += 7;
            } else if (strncmp(end, "altgr=0", 7) == 0) {
                end += 7;
            } else {
                return write_msg(out, out_cap, "error refused\n");
            }
            while (*end && isspace((unsigned char)*end)) end++;
            if (strncmp(end, "held=", 5) == 0 && isdigit((unsigned char)end[5])) {
                unsigned long ms = strtoul(end + 5, &end, 10);
                if (ms > 1000) return write_msg(out, out_cap, "error refused\n");
                held_ms = (unsigned)ms;
            }
            if (*end != '\0') return write_msg(out, out_cap, "error refused\n");
        }

        uint32_t code = (uint32_t)val;
        if (!keyd_is_allowed_key(code, altgr)) {
            return write_msg(out, out_cap, "error refused\n");
        }
        client->held_ms = held_ms;
        client->watched_key = code;
        client->watched_down = false;
        client->chord_aborted = false;
        int n = snprintf(out, out_cap, "ok key %" PRIu32 "\n", code);
        return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
    }

    if (strncmp(line, "learn_one_key", 13) == 0 && (line[13] == '\0' || isspace((unsigned char)line[13]))) {
        const char *p = line + 13;
        while (*p && isspace((unsigned char)*p)) p++;
        bool altgr = false;
        if (*p != '\0') {
            if (strncmp(p, "altgr=1", 7) == 0) {
                altgr = true;
                p += 7;
            } else if (strncmp(p, "altgr=0", 7) == 0) {
                p += 7;
            } else {
                return write_msg(out, out_cap, "error bad_command\n");
            }
            while (*p && isspace((unsigned char)*p)) p++;
            if (*p != '\0') return write_msg(out, out_cap, "error bad_command\n");
        }

        if (client->learning) {
            return write_msg(out, out_cap, "error busy\n");
        }

        keyd_uid_rate_t *rate = find_or_alloc_rate(rates, client->uid, now_ms);
        if (rate->has_last && now_ms - rate->last_learn_ms < KEYD_LEARN_COOLDOWN_MS) {
            int64_t wait_ms = KEYD_LEARN_COOLDOWN_MS - (now_ms - rate->last_learn_ms);
            int n = snprintf(out, out_cap, "error rate_limited %" PRId64 "\n", wait_ms);
            return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
        }

        int kept = 0;
        for (int i = 0; i < rate->stamp_count; i++) {
            if (now_ms - rate->stamps[i] < KEYD_LEARN_PER_MIN_MS) {
                rate->stamps[kept++] = rate->stamps[i];
            }
        }
        rate->stamp_count = kept;

        if (rate->stamp_count >= KEYD_LEARN_MAX_PER_MIN) {
            int64_t wait_ms = KEYD_LEARN_PER_MIN_MS - (now_ms - rate->stamps[0]);
            if (wait_ms < 1) wait_ms = 1;
            int n = snprintf(out, out_cap, "error rate_limited %" PRId64 "\n", wait_ms);
            return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
        }

        rate->has_last = true;
        rate->last_learn_ms = now_ms;
        rate->stamps[rate->stamp_count++] = now_ms;

        client->learning = true;
        client->learn_altgr = altgr;
        client->learn_deadline_ms = now_ms + KEYD_LEARN_WINDOW_MS;
        return write_msg(out, out_cap, "ok learning\n");
    }

    if (strncmp(line, "disarm_l5", 9) == 0 && (line[9] == '\0' || isspace((unsigned char)line[9]))) {
        client->l5_armed = false;
        client->l5_touch_is_click = false;
        client->l5_motion_px = 0;
        client->l5_acc_x = 0;
        client->l5_acc_y = 0;
        return write_msg(out, out_cap, "ok l5\n");
    }

    if (strncmp(line, "arm_l5", 6) == 0 && (line[6] == '\0' || isspace((unsigned char)line[6]))) {
        const char *p = line + 6;
        int32_t motion_px = 0;
        bool touch_is_click = true;
        while (*p) {
            while (*p && isspace((unsigned char)*p)) p++;
            if (*p == '\0') break;
            if (strncmp(p, "motion=", 7) == 0 && isdigit((unsigned char)p[7])) {
                errno = 0;
                char *end = NULL;
                unsigned long val = strtoul(p + 7, &end, 10);
                if (errno != 0 || end == p + 7 || val > 500 || (*end != '\0' && !isspace((unsigned char)*end)))
                    return write_msg(out, out_cap, "error bad_command\n");
                motion_px = (int32_t)val;
                p = end;
            } else if (strncmp(p, "touch=", 6) == 0 && (p[6] == '0' || p[6] == '1') && (p[7] == '\0' || isspace((unsigned char)p[7]))) {
                touch_is_click = (p[6] == '1');
                p += 7;
            } else {
                return write_msg(out, out_cap, "error bad_command\n");
            }
        }
        client->l5_armed = true;
        client->l5_touch_is_click = touch_is_click;
        client->l5_motion_px = motion_px;
        client->l5_acc_x = 0;
        client->l5_acc_y = 0;
        return write_msg(out, out_cap, "ok l5\n");
    }

    return write_msg(out, out_cap, "error bad_command\n");
}

static bool is_pointer_button(uint32_t code)
{
    /* Real mouse/clickpad buttons only (BTN_LEFT..BTN_TASK), never BTN_TOUCH or BTN_TOOL_*. */
    return code >= 0x110u && code <= 0x117u;
}

static bool is_non_button_tool_code(uint32_t code)
{
    return code >= 0x100u && code < 0x160u && !is_pointer_button(code);
}

size_t keyd_handle_evdev_key(
    keyd_client_state_t *client,
    uint32_t code,
    int32_t value,
    int64_t now_ms,
    char *out,
    size_t out_cap)
{
    if (!client || !out || out_cap == 0) return 0;
    /* Ignore key auto-repeat so holding the activation key emits one down event. */
    if (value == 2) return 0;
    if (is_non_button_tool_code(code)) return 0;

    if (is_pointer_button(code)) {
        if (value == 1 && client->l5_armed) {
            /* Keep watching through clicks on the app's own recording indicator. */
            client->l5_acc_x = 0;
            client->l5_acc_y = 0;
            int n = snprintf(out, out_cap, "l5_button %" PRId64 "\n", now_ms);
            return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
        }
        return 0;
    }

    if (client->learning) {
        if (value != 1) return 0;
        client->learning = false;
        client->learn_deadline_ms = 0;
        if (keyd_is_allowed_key(code, client->learn_altgr)) {
            int n = snprintf(out, out_cap, "learned %" PRIu32 "\n", code);
            return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
        }
        /* Never leak which non-allowlisted key was pressed. */
        return write_msg(out, out_cap, "learn_refused\n");
    }

    if (code == client->watched_key) {
        if (value == 1) {
            if (!client->watched_down) {
                client->pressed_ms = now_ms;
                client->watched_down = true;
                client->chord_aborted = false;
                int n = snprintf(out, out_cap, "down %" PRId64 "\n", now_ms);
                return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
            }
            return 0;
        }
        if (value == 0 && client->watched_down) {
            client->watched_down = false;
            client->chord_aborted = false;
            int n = snprintf(out, out_cap, "up %" PRId64 "\n", now_ms);
            return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
        }
        return 0;
    }

    if (value == 1) {
        size_t pos = 0;
        bool editor_key = false;
        if (client->watched_down && !client->chord_aborted) {
            const char *event = "chord_aborted";
            if (client->held_ms && now_ms - client->pressed_ms > client->held_ms) {
                switch (code) {
                case 28: event = "editor_return"; break;
                case 96: event = "editor_keypad"; break;
                case 42: event = "editor_left"; break;
                case 54: event = "editor_right"; break;
                }
            }
            editor_key = strcmp(event, "chord_aborted") != 0;
            client->chord_aborted = !editor_key;
            int n = snprintf(out + pos, out_cap - pos, "%s %" PRId64 "\n", event, now_ms);
            if (n > 0 && (size_t)n < out_cap - pos) pos += (size_t)n;
        }
        if (client->l5_armed) {
            client->l5_armed = false;
            client->l5_acc_x = 0;
            client->l5_acc_y = 0;
            int n = snprintf(out + pos, out_cap - pos, "%s %" PRId64 "\n", editor_key ? "l5_editor" : "l5_key", now_ms);
            if (n > 0 && (size_t)n < out_cap - pos) pos += (size_t)n;
        }
        return pos;
    }

    return 0;
}

size_t keyd_handle_evdev_motion(
    keyd_client_state_t *client,
    int32_t dx,
    int32_t dy,
    int64_t now_ms,
    char *out,
    size_t out_cap)
{
    if (!client || !out || out_cap == 0) return 0;
    if (!client->l5_armed || client->l5_motion_px <= 0) return 0;
    if (dx == 0 && dy == 0) return 0;

    client->l5_acc_x += dx;
    client->l5_acc_y += dy;
    int64_t dist2 = (int64_t)client->l5_acc_x * client->l5_acc_x +
                    (int64_t)client->l5_acc_y * client->l5_acc_y;
    int64_t thresh2 = (int64_t)client->l5_motion_px * client->l5_motion_px;
    if (dist2 >= thresh2) {
        client->l5_armed = false;
        client->l5_acc_x = 0;
        client->l5_acc_y = 0;
        int n = snprintf(out, out_cap, "l5_motion %" PRId64 "\n", now_ms);
        return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
    }
    return 0;
}

size_t keyd_handle_dev_event(
    keyd_kbd_dev_t *dev, keyd_client_state_t *client,
    uint16_t type, uint16_t code, int32_t value, int64_t now_ms, char *out, size_t out_cap)
{
    if (!client || !out || out_cap == 0) return 0;
    if (type == 1u /* EV_KEY */) {
        if (code == 0x14au /* BTN_TOUCH */) {
            if (dev) dev->has_abs_x = dev->has_abs_y = false;
            if (value == 1 && (client->l5_touch_is_click || (dev && dev->is_direct)))
                return keyd_handle_evdev_key(client, 0x110u, 1, now_ms, out, out_cap);
            return 0;
        }
        return keyd_handle_evdev_key(client, code, value, now_ms, out, out_cap);
    }
    int32_t dx = 0, dy = 0;
    if (type == 2u /* EV_REL */) {
        if (code == 0u) dx = value; else if (code == 1u) dy = value; else return 0;
    } else if (type == 3u /* EV_ABS */ && dev) {
        if (code == 0u) { if (dev->has_abs_x) dx = value - dev->last_abs_x; dev->last_abs_x = value; dev->has_abs_x = true; }
        else if (code == 1u) { if (dev->has_abs_y) dy = value - dev->last_abs_y; dev->last_abs_y = value; dev->has_abs_y = true; }
        else return 0;
    } else return 0;
    return keyd_handle_evdev_motion(client, dx, dy, now_ms, out, out_cap);
}

size_t keyd_tick_client(
    keyd_client_state_t *client,
    int64_t now_ms,
    char *out,
    size_t out_cap)
{
    if (!client || !client->learning) return 0;
    if (now_ms >= client->learn_deadline_ms) {
        client->learning = false;
        client->learn_deadline_ms = 0;
        return write_msg(out, out_cap, "learn_timeout\n");
    }
    return 0;
}
