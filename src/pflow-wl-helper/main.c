#define _GNU_SOURCE

#include "../no-core.h"
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include <wayland-client.h>

#include "virtual-keyboard-unstable-v1-client-protocol.h"
#include "wlr-data-control-unstable-v1-client-protocol.h"
#include "wl_snapshot.h"

#define READ_TIMEOUT_MS   500

#include "paste_keymap.h"

typedef struct {
    struct zwlr_data_control_offer_v1 *offer;
    char *mimes[MAX_MIME_ITEMS];
    int mime_count;
    bool overflowed;
} pending_offer_t;

typedef struct {
    struct wl_display *display;
    struct wl_registry *registry;
    struct wl_seat *seat;
    uint32_t seat_name;
    bool keyboard, lost_keyboard;
    struct zwlr_data_control_manager_v1 *dc_manager;
    struct zwlr_data_control_device_v1 *dc_device;
    struct zwp_virtual_keyboard_manager_v1 *vk_manager;
    struct zwp_virtual_keyboard_v1 *vk;

    pending_offer_t *current_offer;
    struct zwlr_data_control_source_v1 *our_source;
    struct zwlr_data_control_source_v1 *retiring_source;
    mime_item_t *our_items;
    int our_item_count;

    uint32_t seq;
    bool setting_selection;
} wl_state_t;

static void free_items(mime_item_t *items, int count)
{
    if (!items) return;
    for (int i = 0; i < count; i++) {
        free(items[i].mime);
        free(items[i].data);
    }
    free(items);
}

static void free_offer(pending_offer_t *po)
{
    if (!po) return;
    if (po->offer) zwlr_data_control_offer_v1_destroy(po->offer);
    for (int i = 0; i < po->mime_count; i++) free(po->mimes[i]);
    free(po);
}

static bool is_meta_mime(const char *mime)
{
    return strcmp(mime, "TARGETS") == 0 ||
           strcmp(mime, "MULTIPLE") == 0 ||
           strcmp(mime, "TIMESTAMP") == 0 ||
           strcmp(mime, "SAVE_TARGETS") == 0 ||
           strcmp(mime, "DELETE") == 0 ||
           strcmp(mime, "INSERT_SELECTION") == 0 ||
           strcmp(mime, "INSERT_PROPERTY") == 0;
}

static void offer_handle_mime(void *data, struct zwlr_data_control_offer_v1 *offer, const char *mime_type)
{
    (void)offer;
    pending_offer_t *po = (pending_offer_t *)data;
    if (!po || !mime_type || mime_type[0] == '\0') return;
    if (is_meta_mime(mime_type)) return;
    for (int i = 0; i < po->mime_count; i++) {
        if (strcmp(po->mimes[i], mime_type) == 0) return;
    }
    if (po->mime_count >= MAX_MIME_ITEMS) {
        po->overflowed = true;
        return;
    }
    char *dup = strdup(mime_type);
    if (!dup) {
        po->overflowed = true;
        return;
    }
    po->mimes[po->mime_count++] = dup;
}

static const struct zwlr_data_control_offer_v1_listener kOfferListener = {
    .offer = offer_handle_mime,
};

static void device_data_offer(void *data, struct zwlr_data_control_device_v1 *device, struct zwlr_data_control_offer_v1 *offer)
{
    (void)data;
    (void)device;
    pending_offer_t *po = calloc(1, sizeof(*po));
    if (!po) {
        zwlr_data_control_offer_v1_destroy(offer);
        return;
    }
    po->offer = offer;
    zwlr_data_control_offer_v1_add_listener(offer, &kOfferListener, po);
}

static void device_selection(void *data, struct zwlr_data_control_device_v1 *device, struct zwlr_data_control_offer_v1 *offer)
{
    (void)device;
    wl_state_t *st = (wl_state_t *)data;
    if (st->current_offer) {
        free_offer(st->current_offer);
        st->current_offer = NULL;
    }
    if (offer) {
        st->current_offer = (pending_offer_t *)zwlr_data_control_offer_v1_get_user_data(offer);
    }
    /* While our own source is still live, selection echoes are from our own set_selection;
       any external takeover fires source_cancelled first, clearing our_source and bumping seq. */
    if (!st->setting_selection && st->our_source == NULL) {
        st->seq++;
    }
}

static void device_primary_selection(void *data, struct zwlr_data_control_device_v1 *device, struct zwlr_data_control_offer_v1 *offer)
{
    (void)data;
    (void)device;
    if (offer) {
        pending_offer_t *po = (pending_offer_t *)zwlr_data_control_offer_v1_get_user_data(offer);
        free_offer(po);
    }
}

static void device_finished(void *data, struct zwlr_data_control_device_v1 *device)
{
    (void)device;
    wl_state_t *st = (wl_state_t *)data;
    if (st->dc_device) {
        zwlr_data_control_device_v1_destroy(st->dc_device);
        st->dc_device = NULL;
    }
}

static const struct zwlr_data_control_device_v1_listener kDeviceListener = {
    .data_offer = device_data_offer,
    .selection = device_selection,
    .finished = device_finished,
    .primary_selection = device_primary_selection,
};

static void source_send(void *data, struct zwlr_data_control_source_v1 *source, const char *mime_type, int32_t fd)
{
    (void)source;
    wl_state_t *st = (wl_state_t *)data;
    if (mime_type) {
        int fl = fcntl(fd, F_GETFL, 0);
        if (fl >= 0) fcntl(fd, F_SETFL, fl | O_NONBLOCK);
        for (int i = 0; i < st->our_item_count; i++) {
            if (strcmp(st->our_items[i].mime, mime_type) == 0) {
                size_t off = 0;
                while (off < st->our_items[i].len) {
                    struct pollfd pfd = { .fd = fd, .events = POLLOUT };
                    if (poll(&pfd, 1, READ_TIMEOUT_MS) <= 0) break;
                    ssize_t w = write(fd, st->our_items[i].data + off, st->our_items[i].len - off);
                    if (w <= 0) {
                        if (w < 0 && (errno == EINTR || errno == EAGAIN || errno == EWOULDBLOCK)) continue;
                        break;
                    }
                    off += (size_t)w;
                }
                break;
            }
        }
    }
    close(fd);
}

static void source_cancelled(void *data, struct zwlr_data_control_source_v1 *source)
{
    wl_state_t *st = (wl_state_t *)data;
    if (st->retiring_source == source) {
        st->retiring_source = NULL;
    } else if (st->our_source == source) {
        st->our_source = NULL;
        free_items(st->our_items, st->our_item_count);
        st->our_items = NULL;
        st->our_item_count = 0;
        if (!st->setting_selection) {
            st->seq++;
        }
    }
    zwlr_data_control_source_v1_destroy(source);
}

static const struct zwlr_data_control_source_v1_listener kSourceListener = {
    .send = source_send,
    .cancelled = source_cancelled,
};

static bool ensure_virtual_keyboard(wl_state_t *st);
#include "paste_dispatch.h"

static const struct wl_seat_listener seat_listener = { .capabilities = capabilities };

static void registry_global(void *data, struct wl_registry *reg, uint32_t name, const char *iface, uint32_t version)
{
    wl_state_t *st = (wl_state_t *)data;
    if (strcmp(iface, wl_seat_interface.name) == 0 && !st->seat) {
        st->seat = wl_registry_bind(reg, name, &wl_seat_interface, 1);
        st->seat_name = name;
        wl_seat_add_listener(st->seat, &seat_listener, st);
    } else if (strcmp(iface, zwlr_data_control_manager_v1_interface.name) == 0 && !st->dc_manager) {
        uint32_t bind_ver = version >= 2 ? 2 : 1;
        st->dc_manager = wl_registry_bind(reg, name, &zwlr_data_control_manager_v1_interface, bind_ver);
    } else if (strcmp(iface, zwp_virtual_keyboard_manager_v1_interface.name) == 0 && !st->vk_manager) {
        st->vk_manager = wl_registry_bind(reg, name, &zwp_virtual_keyboard_manager_v1_interface, 1);
    }
}

static void registry_global_remove(void *data, struct wl_registry *reg, uint32_t name)
{
    (void)reg;
    wl_state_t *st = data;
    if (name == st->seat_name) {
        st->seat_name = 0;
        capabilities(st, st->seat, 0);
    }
}

static const struct wl_registry_listener kRegistryListener = {
    .global = registry_global,
    .global_remove = registry_global_remove,
};

static void pump_wayland(wl_state_t *st)
{
    wl_display_roundtrip(st->display);
}

static bool read_exact(int fd, void *buf, size_t len)
{
    uint8_t *p = (uint8_t *)buf;
    size_t off = 0;
    while (off < len) {
        ssize_t r = read(fd, p + off, len - off);
        if (r < 0) {
            if (errno == EINTR) continue;
            return false;
        }
        if (r == 0) return false;
        off += (size_t)r;
    }
    return true;
}

static bool read_line(int fd, char *buf, size_t cap)
{
    size_t n = 0;
    while (n + 1 < cap) {
        char c = 0;
        ssize_t r = read(fd, &c, 1);
        if (r < 0) {
            if (errno == EINTR) continue;
            return false;
        }
        if (r == 0) return false;
        if (c == '\r') continue;
        if (c == '\n') {
            buf[n] = '\0';
            return true;
        }
        buf[n++] = c;
    }
    return false;
}

static bool write_all(int fd, const void *buf, size_t len)
{
    const uint8_t *p = (const uint8_t *)buf;
    size_t off = 0;
    while (off < len) {
        ssize_t w = write(fd, p + off, len - off);
        if (w <= 0) {
            if (w < 0 && errno == EINTR) continue;
            return false;
        }
        off += (size_t)w;
    }
    return true;
}

static bool read_offer_mime(wl_state_t *st, const char *mime, uint8_t **out_data, size_t *out_len)
{
    *out_data = NULL;
    *out_len = 0;
    if (!st->current_offer || !st->current_offer->offer) return false;

    int pipefd[2];
    if (pipe2(pipefd, O_CLOEXEC) != 0) return false;

    zwlr_data_control_offer_v1_receive(st->current_offer->offer, mime, pipefd[1]);
    wl_display_flush(st->display);
    close(pipefd[1]);

    int flags = fcntl(pipefd[0], F_GETFL, 0);
    if (flags >= 0) fcntl(pipefd[0], F_SETFL, flags | O_NONBLOCK);

    size_t cap = 4096;
    size_t len = 0;
    uint8_t *buf = malloc(cap);
    if (!buf) {
        close(pipefd[0]);
        return false;
    }

    struct timespec start_ts;
    clock_gettime(CLOCK_MONOTONIC, &start_ts);
    int64_t deadline = (int64_t)start_ts.tv_sec * 1000 + start_ts.tv_nsec / 1000000 + READ_TIMEOUT_MS;

    bool ok = true;
    int wl_fd = wl_display_get_fd(st->display);
    for (;;) {
        struct timespec now_ts;
        clock_gettime(CLOCK_MONOTONIC, &now_ts);
        int64_t now_ms = (int64_t)now_ts.tv_sec * 1000 + now_ts.tv_nsec / 1000000;
        int remain = (int)(deadline - now_ms);
        if (remain <= 0) {
            ok = false;
            break;
        }

        /* Service our own Wayland fd too in case our own helper currently owns the selection. */
        while (wl_display_prepare_read(st->display) != 0) {
            wl_display_dispatch_pending(st->display);
        }
        wl_display_flush(st->display);

        struct pollfd pfds[2] = {
            { .fd = pipefd[0], .events = POLLIN },
            { .fd = wl_fd, .events = POLLIN },
        };
        int prc = poll(pfds, 2, remain);
        if (prc <= 0) {
            wl_display_cancel_read(st->display);
            if (prc < 0 && errno == EINTR) continue;
            ok = false;
            break;
        }
        if (pfds[1].revents & POLLIN) {
            wl_display_read_events(st->display);
            wl_display_dispatch_pending(st->display);
        } else {
            wl_display_cancel_read(st->display);
        }

        if (pfds[0].revents & (POLLIN | POLLHUP | POLLERR)) {
            for (;;) {
                if (len == cap) {
                    if (cap >= MAX_ITEM_BYTES) {
                        uint8_t extra = 0;
                        ssize_t pr = read(pipefd[0], &extra, 1);
                        if (pr == 0) {
                            close(pipefd[0]);
                            *out_data = buf;
                            *out_len = len;
                            return true;
                        }
                        if (pr < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) break;
                        ok = false;
                        break;
                    }
                    size_t next_cap = cap * 2;
                    if (next_cap > MAX_ITEM_BYTES) next_cap = MAX_ITEM_BYTES;
                    uint8_t *nb = realloc(buf, next_cap);
                    if (!nb) {
                        ok = false;
                        break;
                    }
                    buf = nb;
                    cap = next_cap;
                }
                ssize_t r = read(pipefd[0], buf + len, cap - len);
                if (r > 0) {
                    len += (size_t)r;
                    continue;
                }
                if (r == 0) {
                    close(pipefd[0]);
                    *out_data = buf;
                    *out_len = len;
                    return true;
                }
                if (errno == EAGAIN || errno == EWOULDBLOCK) break;
                ok = false;
                break;
            }
            if (!ok) break;
        }
    }

    close(pipefd[0]);
    free(buf);
    return false;
}

static bool read_offer_mime_cb(void *ctx, const char *mime, uint8_t **out_data, size_t *out_len)
{
    return read_offer_mime((wl_state_t *)ctx, mime, out_data, out_len);
}

static bool install_source(wl_state_t *st, mime_item_t *items, int count)
{
    st->setting_selection = true;
    st->retiring_source = st->our_source;
    mime_item_t *old_items = st->our_items;
    int old_count = st->our_item_count;

    if (count == 0) {
        st->our_source = NULL;
        st->our_items = NULL;
        st->our_item_count = 0;
        zwlr_data_control_device_v1_set_selection(st->dc_device, NULL);
        wl_display_roundtrip(st->display);
        wl_display_roundtrip(st->display);
        if (st->retiring_source) {
            zwlr_data_control_source_v1_destroy(st->retiring_source);
            st->retiring_source = NULL;
        }
        free_items(old_items, old_count);
        free_items(items, count);
        st->seq++;
        st->setting_selection = false;
        return true;
    }

    struct zwlr_data_control_source_v1 *src = zwlr_data_control_manager_v1_create_data_source(st->dc_manager);
    if (!src) {
        st->retiring_source = NULL;
        st->setting_selection = false;
        free_items(items, count);
        return false;
    }
    zwlr_data_control_source_v1_add_listener(src, &kSourceListener, st);
    for (int i = 0; i < count; i++) {
        zwlr_data_control_source_v1_offer(src, items[i].mime);
    }

    st->our_source = src;
    st->our_items = items;
    st->our_item_count = count;
    zwlr_data_control_device_v1_set_selection(st->dc_device, src);
    wl_display_roundtrip(st->display);
    wl_display_roundtrip(st->display);
    if (st->retiring_source) {
        zwlr_data_control_source_v1_destroy(st->retiring_source);
        st->retiring_source = NULL;
    }
    free_items(old_items, old_count);
    st->seq++;
    st->setting_selection = false;
    return true;
}

static bool ensure_virtual_keyboard(wl_state_t *st)
{
    if (!st->vk_manager || !st->seat) return false;

    int fd = memfd_create("pflow-keymap", MFD_CLOEXEC);
    if (fd < 0) return false;
    size_t len = sizeof(kMinimalKeymap);
    if (!write_all(fd, kMinimalKeymap, len)) {
        close(fd);
        return false;
    }
    lseek(fd, 0, SEEK_SET);

    st->vk = zwp_virtual_keyboard_manager_v1_create_virtual_keyboard(st->vk_manager, st->seat);
    if (!st->vk) {
        close(fd);
        return false;
    }
    zwp_virtual_keyboard_v1_keymap(st->vk, WL_KEYBOARD_KEYMAP_FORMAT_XKB_V1, fd, (uint32_t)len);
    close(fd);
    return wl_display_roundtrip(st->display) >= 0;
}

static void handle_command(wl_state_t *st, const char *line, bool *quit)
{
    pump_wayland(st);

    if (strcmp(line, "QUIT") == 0) {
        *quit = true;
        return;
    }

    if (strcmp(line, "SEQ") == 0) {
        char resp[64];
        int n = snprintf(resp, sizeof(resp), "SEQ %u\n", st->seq);
        write_all(STDOUT_FILENO, resp, (size_t)n);
        return;
    }

    if (strcmp(line, "SNAPSHOT") == 0) {
        uint32_t snap_seq = st->seq;
        mime_item_t items[MAX_MIME_ITEMS];
        int count = 0;
        bool ok = true;

        if (st->current_offer && st->current_offer->offer) {
            int n_mimes = st->current_offer->mime_count;
            bool overflowed = st->current_offer->overflowed;
            char *mimes_copy[MAX_MIME_ITEMS];
            for (int i = 0; i < n_mimes; i++) mimes_copy[i] = strdup(st->current_offer->mimes[i]);

            ok = wl_snapshot_collect(mimes_copy, n_mimes, overflowed, read_offer_mime_cb, st, items, &count);
            for (int i = 0; i < n_mimes; i++) free(mimes_copy[i]);
        }

        if (!ok) {
            write_all(STDOUT_FILENO, "ERR snapshot_failed\n", 20);
            return;
        }

        char header[64];
        int hn = snprintf(header, sizeof(header), "SNAP %u %d\n", snap_seq, count);
        write_all(STDOUT_FILENO, header, (size_t)hn);
        for (int i = 0; i < count; i++) {
            size_t mlen = strlen(items[i].mime);
            char entry_hdr[64];
            int en = snprintf(entry_hdr, sizeof(entry_hdr), "%zu %zu\n", mlen, items[i].len);
            write_all(STDOUT_FILENO, entry_hdr, (size_t)en);
            write_all(STDOUT_FILENO, items[i].mime, mlen);
            if (items[i].len > 0) write_all(STDOUT_FILENO, items[i].data, items[i].len);
            free(items[i].mime);
            free(items[i].data);
        }
        return;
    }

    if (strncmp(line, "SET_SECRET ", 11) == 0) {
        unsigned int expected_seq = 0;
        unsigned int utf8_len = 0;
        if (sscanf(line + 11, "%u %u", &expected_seq, &utf8_len) != 2 || utf8_len > MAX_ITEM_BYTES) {
            write_all(STDOUT_FILENO, "ERR bad_args\n", 13);
            return;
        }
        uint8_t *payload = malloc(utf8_len > 0 ? utf8_len : 1);
        if (!payload || (utf8_len > 0 && !read_exact(STDIN_FILENO, payload, utf8_len))) {
            free(payload);
            write_all(STDOUT_FILENO, "ERR read_failed\n", 16);
            return;
        }

        pump_wayland(st);
        if (expected_seq != 0 && st->seq != expected_seq) {
            free(payload);
            char resp[64];
            int n = snprintf(resp, sizeof(resp), "MOOT %u\n", st->seq);
            write_all(STDOUT_FILENO, resp, (size_t)n);
            return;
        }

        static const char *const kTextMimes[3] = {
            "text/plain;charset=utf-8",
            "text/plain",
            "UTF8_STRING",
        };
        mime_item_t *items = calloc(4, sizeof(*items));
        if (!items) {
            free(payload);
            write_all(STDOUT_FILENO, "ERR oom\n", 8);
            return;
        }
        for (int i = 0; i < 3; i++) {
            items[i].mime = strdup(kTextMimes[i]);
            items[i].data = malloc(utf8_len > 0 ? utf8_len : 1);
            if (utf8_len > 0) memcpy(items[i].data, payload, utf8_len);
            items[i].len = utf8_len;
        }
        items[3].mime = strdup("x-kde-passwordManagerHint");
        items[3].data = (uint8_t *)strdup("secret");
        items[3].len = 6;
        free(payload);

        if (!install_source(st, items, 4)) {
            write_all(STDOUT_FILENO, "ERR source_failed\n", 18);
            return;
        }
        char resp[64];
        int n = snprintf(resp, sizeof(resp), "OK %u\n", st->seq);
        write_all(STDOUT_FILENO, resp, (size_t)n);
        return;
    }

    if (strncmp(line, "RESTORE ", 8) == 0) {
        unsigned int expected_seq = 0;
        int count = 0;
        if (sscanf(line + 8, "%u %d", &expected_seq, &count) != 2 || count < 0 || count > MAX_MIME_ITEMS) {
            write_all(STDOUT_FILENO, "ERR bad_args\n", 13);
            return;
        }
        mime_item_t *items = count > 0 ? calloc((size_t)count, sizeof(*items)) : NULL;
        bool read_ok = true;
        size_t total = 0;
        for (int i = 0; i < count; i++) {
            char ehdr[64];
            size_t mlen = 0, dlen = 0;
            if (!read_line(STDIN_FILENO, ehdr, sizeof(ehdr)) || sscanf(ehdr, "%zu %zu", &mlen, &dlen) != 2 ||
                mlen == 0 || mlen > 256 || dlen > MAX_ITEM_BYTES || total + dlen > MAX_TOTAL_BYTES) {
                read_ok = false;
                break;
            }
            items[i].mime = malloc(mlen + 1);
            items[i].data = malloc(dlen > 0 ? dlen : 1);
            if (!items[i].mime || !items[i].data || !read_exact(STDIN_FILENO, items[i].mime, mlen) ||
                (dlen > 0 && !read_exact(STDIN_FILENO, items[i].data, dlen))) {
                read_ok = false;
                break;
            }
            items[i].mime[mlen] = '\0';
            items[i].len = dlen;
            total += dlen;
        }
        if (!read_ok) {
            free_items(items, count);
            write_all(STDOUT_FILENO, "ERR read_failed\n", 16);
            return;
        }

        pump_wayland(st);
        if (st->seq != expected_seq) {
            free_items(items, count);
            char resp[64];
            int n = snprintf(resp, sizeof(resp), "MOOT %u\n", st->seq);
            write_all(STDOUT_FILENO, resp, (size_t)n);
            return;
        }

        if (!install_source(st, items, count)) {
            write_all(STDOUT_FILENO, "ERR restore_failed\n", 19);
            return;
        }
        char resp[64];
        int n = snprintf(resp, sizeof(resp), "OK %u\n", st->seq);
        write_all(STDOUT_FILENO, resp, (size_t)n);
        return;
    }

    bool terminal = strcmp(line, "PASTE_TERMINAL") == 0;
    if (terminal || strcmp(line, "PASTE") == 0) {
        const char *reply = send_paste(st, terminal);
        write_all(STDOUT_FILENO, reply, strlen(reply));
        return;
    }

    write_all(STDOUT_FILENO, "ERR unknown\n", 12);
}

int main(void)
{
    pflow_disable_dumps();
    signal(SIGPIPE, SIG_IGN);
    wl_state_t st;
    memset(&st, 0, sizeof(st));
    st.seq = 1;

    st.display = wl_display_connect(NULL);
    if (!st.display) {
        fprintf(stderr, "pflow-wl-helper: failed to connect to Wayland display\n");
        return 1;
    }
    st.registry = wl_display_get_registry(st.display);
    wl_registry_add_listener(st.registry, &kRegistryListener, &st);
    wl_display_roundtrip(st.display);

    if (!st.seat || !st.dc_manager) {
        fprintf(stderr, "pflow-wl-helper: compositor lacks seat or zwlr_data_control_manager_v1\n");
        wl_display_disconnect(st.display);
        return 2;
    }

    st.dc_device = zwlr_data_control_manager_v1_get_data_device(st.dc_manager, st.seat);
    zwlr_data_control_device_v1_add_listener(st.dc_device, &kDeviceListener, &st);
    wl_display_roundtrip(st.display);

    write_all(STDOUT_FILENO, "READY\n", 6);

    int wl_fd = wl_display_get_fd(st.display);
    bool quit = false;
    while (!quit) {
        while (wl_display_prepare_read(st.display) != 0) {
            wl_display_dispatch_pending(st.display);
        }
        wl_display_flush(st.display);

        struct pollfd pfds[2] = {
            { .fd = wl_fd, .events = POLLIN },
            { .fd = STDIN_FILENO, .events = POLLIN },
        };
        int prc = poll(pfds, 2, -1);
        if (prc < 0) {
            wl_display_cancel_read(st.display);
            if (errno == EINTR) continue;
            break;
        }
        if (pfds[0].revents & POLLIN) {
            wl_display_read_events(st.display);
            wl_display_dispatch_pending(st.display);
        } else {
            wl_display_cancel_read(st.display);
        }
        if (pfds[0].revents & (POLLHUP | POLLERR)) break;

        if (pfds[1].revents & (POLLIN | POLLHUP | POLLERR)) {
            char line[256];
            if (!read_line(STDIN_FILENO, line, sizeof(line))) break;
            if (line[0] != '\0') handle_command(&st, line, &quit);
        }
    }

    if (st.our_source) zwlr_data_control_source_v1_destroy(st.our_source);
    free_items(st.our_items, st.our_item_count);
    free_offer(st.current_offer);
    if (st.vk) zwp_virtual_keyboard_v1_destroy(st.vk);
    if (st.vk_manager) zwp_virtual_keyboard_manager_v1_destroy(st.vk_manager);
    if (st.dc_device) zwlr_data_control_device_v1_destroy(st.dc_device);
    if (st.dc_manager) zwlr_data_control_manager_v1_destroy(st.dc_manager);
    if (st.seat) wl_seat_destroy(st.seat);
    if (st.registry) wl_registry_destroy(st.registry);
    wl_display_disconnect(st.display);
    return 0;
}
