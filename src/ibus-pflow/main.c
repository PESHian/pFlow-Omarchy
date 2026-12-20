#define _GNU_SOURCE
#include "pflow_ime_protocol.h"
#include "gnome_restore.h"
#include "commit.h"
#include "focus.h"

#include <errno.h>
#include <glib-unix.h>
#include <ibus.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>

#define PFLOW_TYPE_IBUS_ENGINE (pflow_ibus_engine_get_type())

typedef struct {
    IBusEngine parent;
    bool has_focus;
    bool enabled;
    guint purpose;
    guint hints;
    guint capabilities;
    bool has_selection;
    char left_char[8];
    char right_char[8];
} PFlowIBusEngine;

typedef struct {
    IBusEngineClass parent_class;
} PFlowIBusEngineClass;

G_DEFINE_TYPE(PFlowIBusEngine, pflow_ibus_engine, IBUS_TYPE_ENGINE)

static int g_sock_fd = -1;
static guint g_sock_watch_id = 0;
static guint g_reconnect_timer_id = 0;
static char g_socket_path[256];
static char g_read_buf[PFLOW_IME_MAX_TEXT + 512];
static size_t g_read_len = 0;
static pflow_ime_guard_t g_guard;
static uint64_t g_focus_epoch;
static PFlowIBusEngine *g_focused_engine = NULL;
static PFlowIBusEngine *g_last_focused_engine = NULL;

static bool engine_is_password(const PFlowIBusEngine *self)
{
    if (!self) return false;
    return self->purpose == IBUS_INPUT_PURPOSE_PASSWORD ||
           self->purpose == IBUS_INPUT_PURPOSE_PIN ||
           (self->hints & IBUS_INPUT_HINT_PRIVATE) != 0;
}

static bool engine_is_terminal(const PFlowIBusEngine *self)
{
    if (!self) return false;
    return self->purpose == IBUS_INPUT_PURPOSE_TERMINAL;
}

static bool engine_preedit_cap(const PFlowIBusEngine *self)
{
    if (!self) return false;
    return (self->capabilities & IBUS_CAP_PREEDIT_TEXT) != 0;
}

static void engine_commit_text(PFlowIBusEngine *self, const char *utf8)
{
    if (!self || !utf8) return;
    IBusText *text = ibus_text_new_from_string(utf8);
    ibus_engine_commit_text(IBUS_ENGINE(self), text);
}

static void engine_update_preedit(PFlowIBusEngine *self, const char *utf8)
{
    if (!self || !utf8) return;
    IBusText *text = ibus_text_new_from_string(utf8);
    guint len = (guint)g_utf8_strlen(utf8, -1);
    if (len > 0) {
        ibus_text_append_attribute(text, IBUS_ATTR_TYPE_UNDERLINE, IBUS_ATTR_UNDERLINE_SINGLE, 0, (gint)len);
    }
    ibus_engine_update_preedit_text_with_mode(
        IBUS_ENGINE(self), text, len, len > 0 ? TRUE : FALSE, IBUS_ENGINE_PREEDIT_CLEAR);
}

static void engine_clear_preedit(PFlowIBusEngine *self)
{
    if (!self) return;
    IBusText *empty = ibus_text_new_from_string("");
    ibus_engine_update_preedit_text_with_mode(
        IBUS_ENGINE(self), empty, 0, FALSE, IBUS_ENGINE_PREEDIT_CLEAR);
    ibus_engine_hide_preedit_text(IBUS_ENGINE(self));
}

static gboolean on_watchdog_restore(gpointer user_data)
{
    (void)user_data;
    const char *cfg = getenv("XDG_CONFIG_HOME");
    const char *home = getenv("HOME");
    char base[512];
    if (cfg && cfg[0] == '/') {
        snprintf(base, sizeof(base), "%s", cfg);
    } else if (home && home[0] == '/') {
        snprintf(base, sizeof(base), "%s/.config", home);
    } else {
        return G_SOURCE_REMOVE;
    }
    char path[768];
    snprintf(path, sizeof(path), "%s/pflow/gnome-input-restore.json", base);
    pflow_gnome_restore_file(path, true, false);
    snprintf(path, sizeof(path), "%s/pflow-dev/gnome-input-restore.json", base);
    pflow_gnome_restore_file(path, true, false);
    return G_SOURCE_REMOVE;
}

static bool replaced_engine(void)
{
    static const char removed[] = "/usr/lib/pflow/ibus-engine-pflow (deleted)";
    char path[sizeof(removed)];
    ssize_t length = readlink("/proc/self/exe", path, sizeof(path));
    return length == (ssize_t)sizeof(removed) - 1 && !memcmp(path, removed, sizeof(removed) - 1);
}

static void disconnect_socket(void)
{
    bool retire = g_sock_fd >= 0 && replaced_engine();
    if (g_sock_watch_id != 0) {
        g_source_remove(g_sock_watch_id);
        g_sock_watch_id = 0;
    }
    if (g_sock_fd >= 0) {
        close(g_sock_fd);
        g_sock_fd = -1;
    }
    g_read_len = 0;
    if (g_guard.preedit_open && g_focused_engine) {
        engine_clear_preedit(g_focused_engine);
    }
    if (g_guard.active_take || g_guard.preedit_open) {
        g_guard.active_take = false;
        g_guard.active_nonce[0] = '\0';
        g_guard.preedit_open = false;
        g_guard.live_stopped = false;
        g_guard.ended_by_app = false;
        g_guard.preedit_chars = 0;
    }
    on_watchdog_restore(NULL);
    if (retire) {
        ibus_quit();
        return;
    }
    g_timeout_add(150, on_watchdog_restore, NULL);
}

static void write_all(const char *data, size_t len)
{
    if (g_sock_fd < 0 || !data || len == 0) return;
    size_t sent = 0;
    while (sent < len) {
        ssize_t n = send(g_sock_fd, data + sent, len - sent, MSG_NOSIGNAL);
        if (n > 0) {
            sent += (size_t)n;
        } else if (n < 0 && errno == EINTR) {
            continue;
        } else {
            disconnect_socket();
            return;
        }
    }
}

static void send_focus_state(void)
{
    char buf[512];
    bool focused = g_focused_engine != NULL;
    bool pw = engine_is_password(g_focused_engine);
    bool term = engine_is_terminal(g_focused_engine);
    bool preedit_cap = focused && engine_preedit_cap(g_focused_engine);
    bool has_sel = focused && g_focused_engine->has_selection;
    g_guard.preedit_cap = preedit_cap;
    g_guard.has_selection = has_sel;
    g_guard.other_composing = false;
    const char *left = (focused && !pw && !term) ? g_focused_engine->left_char : "";
    const char *right = (focused && !pw && !term) ? g_focused_engine->right_char : "";
    size_t n = pflow_ime_make_focus_with_gen(
        focused, pw, term, preedit_cap, has_sel, false,
        "", left, right, g_guard.focus_gen, buf, sizeof(buf));
    if (n > 0) write_all(buf, n);
}

static void refresh_surrounding(PFlowIBusEngine *self)
{
    if (!self) return;
    self->left_char[0] = '\0';
    self->right_char[0] = '\0';
    self->has_selection = false;
    if (engine_is_password(self) || engine_is_terminal(self)) return;
    if ((self->capabilities & IBUS_CAP_SURROUNDING_TEXT) == 0) return;

    IBusText *text = NULL;
    guint cursor_pos = 0;
    guint anchor_pos = 0;
    ibus_engine_get_surrounding_text(IBUS_ENGINE(self), &text, &cursor_pos, &anchor_pos);
    self->has_selection = (anchor_pos != cursor_pos);
    if (text && text->text) {
        pflow_ime_extract_boundary_chars(
            text->text, cursor_pos,
            self->left_char, sizeof(self->left_char),
            self->right_char, sizeof(self->right_char));
    }
}

/* One consumed nonce, one acknowledgement. Yield to input-context changes
 * between signals. IBus exposes bytes submitted, not an app-side receipt. */
typedef struct {
    PFlowIBusEngine *engine;
    uint64_t focus_epoch;
    guint socket_watch;
    char nonce[PFLOW_IME_MAX_NONCE];
    char *text;
    size_t size;
    size_t sent;
} PendingCommit;

static void free_commit(gpointer data)
{
    PendingCommit *delivery = data;
    g_object_unref(delivery->engine);
    g_free(delivery->text);
    g_free(delivery);
}

static gboolean send_fragment(gpointer data)
{
    PendingCommit *delivery = data;
    if (!g_sock_watch_id || delivery->socket_watch != g_sock_watch_id) return G_SOURCE_REMOVE;
    char reply[PFLOW_IME_MAX_REPLY];
    if (delivery->engine != g_focused_engine || delivery->focus_epoch != g_focus_epoch ||
        engine_is_password(g_focused_engine) || engine_is_terminal(g_focused_engine) ||
        g_guard.active_take) {
        char reason[64];
        snprintf(reason, sizeof(reason), "incomplete_bytes_sent_%zu", delivery->sent);
        pflow_ime_make_ack(delivery->nonce, false, reason, reply, sizeof(reply));
    } else {
        char *next = delivery->text + delivery->sent;
        size_t count = pflow_commit_cut(next, delivery->size - delivery->sent);
        char saved = next[count];
        next[count] = '\0';
        engine_commit_text(delivery->engine, next);
        next[count] = saved;
        delivery->sent += count;
        if (delivery->sent < delivery->size) return G_SOURCE_CONTINUE;
        pflow_ime_make_ack(delivery->nonce, true, NULL, reply, sizeof(reply));
    }
    write_all(reply, strlen(reply));
    return G_SOURCE_REMOVE;
}

static void handle_socket_line(const char *line)
{
    if (g_focused_engine && strstr(line, "\"begin_take\"")) {
        refresh_surrounding(g_focused_engine);
        g_guard.has_selection = g_focused_engine->has_selection;
    }
    static pflow_ime_actions_t act;
    pflow_ime_guard_handle_frame(&g_guard, line, &act);

    if (act.update_preedit && g_focused_engine) {
        engine_update_preedit(g_focused_engine, act.text);
    }
    if (act.clear_preedit && g_focused_engine) {
        engine_clear_preedit(g_focused_engine);
    }
    if (act.commit_text && !pflow_ibus_commit_matches(line, g_guard.focus_gen)) {
        char nonce[PFLOW_IME_MAX_NONCE] = {0};
        pflow_ime_json_get_string(line, "nonce", nonce, sizeof(nonce));
        pflow_ime_make_ack(nonce, false, "focus_changed", act.reply, sizeof(act.reply));
        act.commit_text = false;
    }
    if (act.commit_text && g_focused_engine) {
        size_t size = strlen(act.text);
        if (size > PFLOW_SINGLE_COMMIT_BYTES) {
            PendingCommit *delivery = g_new0(PendingCommit, 1);
            delivery->engine = g_object_ref(g_focused_engine);
            delivery->focus_epoch = g_focus_epoch;
            delivery->socket_watch = g_sock_watch_id;
            delivery->size = size;
            delivery->text = g_strdup(act.text);
            pflow_ime_json_get_string(line, "nonce", delivery->nonce, sizeof(delivery->nonce));
            if (send_fragment(delivery) == G_SOURCE_CONTINUE)
                g_timeout_add_full(G_PRIORITY_DEFAULT_IDLE, 8, send_fragment, delivery, free_commit);
            else
                free_commit(delivery);
            return;
        }
        engine_commit_text(g_focused_engine, act.text);
    }
    if (act.reply[0] != '\0') {
        write_all(act.reply, strlen(act.reply));
    }
}

static gboolean on_socket_readable(gint fd, GIOCondition condition, gpointer user_data)
{
    (void)user_data;
    if (condition & (G_IO_ERR | G_IO_HUP | G_IO_NVAL)) {
        disconnect_socket();
        return G_SOURCE_REMOVE;
    }

    for (;;) {
        if (g_read_len >= sizeof(g_read_buf) - 1) {
            disconnect_socket();
            return G_SOURCE_REMOVE;
        }
        ssize_t n = recv(fd, g_read_buf + g_read_len, sizeof(g_read_buf) - 1 - g_read_len, 0);
        if (n > 0) {
            g_read_len += (size_t)n;
            g_read_buf[g_read_len] = '\0';

            char *nl = NULL;
            while ((nl = memchr(g_read_buf, '\n', g_read_len)) != NULL) {
                *nl = '\0';
                size_t line_len = (size_t)(nl - g_read_buf);
                if (line_len > 0 && g_read_buf[line_len - 1] == '\r') {
                    g_read_buf[line_len - 1] = '\0';
                }
                if (g_read_buf[0] != '\0') {
                    handle_socket_line(g_read_buf);
                }
                if (g_sock_fd < 0) return G_SOURCE_REMOVE;
                size_t rem = g_read_len - (line_len + 1);
                if (rem > 0) memmove(g_read_buf, nl + 1, rem);
                g_read_len = rem;
                g_read_buf[g_read_len] = '\0';
            }
        } else if (n == 0) {
            disconnect_socket();
            return G_SOURCE_REMOVE;
        } else {
            if (errno == EAGAIN || errno == EWOULDBLOCK) break;
            if (errno == EINTR) continue;
            disconnect_socket();
            return G_SOURCE_REMOVE;
        }
    }
    return G_SOURCE_CONTINUE;
}

static bool resolve_socket_path(const char *override_path)
{
    if (override_path && override_path[0] == '/') {
        if (strlen(override_path) >= sizeof(g_socket_path)) return false;
        strcpy(g_socket_path, override_path);
        return true;
    }
    const char *runtime = getenv("XDG_RUNTIME_DIR");
    if (!runtime || runtime[0] != '/') return false;
    size_t len = strlen(runtime);
    while (len > 1 && runtime[len - 1] == '/') len--;
    int n = snprintf(g_socket_path, sizeof(g_socket_path), "%.*s/pflow-ime.sock", (int)len, runtime);
    return n > 0 && (size_t)n < sizeof(g_socket_path);
}

static void try_connect_socket(void)
{
    if (g_sock_fd >= 0 || g_socket_path[0] == '\0') return;
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    size_t path_len = strlen(g_socket_path);
    if (path_len >= sizeof(addr.sun_path)) return;

    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    if (fd < 0) return;

    addr.sun_family = AF_UNIX;
    memcpy(addr.sun_path, g_socket_path, path_len + 1);
    if (connect(fd, (struct sockaddr *)&addr, sizeof(addr)) != 0) {
        close(fd);
        return;
    }

    g_sock_fd = fd;
    g_read_len = 0;
    g_sock_watch_id = g_unix_fd_add(g_sock_fd, G_IO_IN | G_IO_HUP | G_IO_ERR, on_socket_readable, NULL);

    char hello[128];
    size_t n = pflow_ime_make_hello("ibus", hello, sizeof(hello));
    if (n > 0) write_all(hello, n);
    if (g_sock_fd >= 0 && g_focused_engine) {
        send_focus_state();
    }
}

static gboolean on_reconnect_tick(gpointer user_data)
{
    (void)user_data;
    if (g_sock_fd < 0) try_connect_socket();
    return G_SOURCE_CONTINUE;
}

static void update_focused_engine(PFlowIBusEngine *self)
{
    bool switched = (g_last_focused_engine != NULL && g_last_focused_engine != self);
    bool pw = engine_is_password(self);
    bool term = engine_is_terminal(self);
    if (switched || pw || term) ++g_focus_epoch;
    if (pw || term) {
        self->left_char[0] = '\0';
        self->right_char[0] = '\0';
    } else {
        refresh_surrounding(self);
    }

    (void)pflow_ime_guard_on_focus_changed(&g_guard, true, pw, term, switched);
    g_last_focused_engine = self;
    g_focused_engine = self;
    send_focus_state();
}

static void clear_focused_engine(PFlowIBusEngine *self)
{
    if (g_focused_engine != self) return;
    ++g_focus_epoch;
    pflow_ibus_blur(&g_guard);
    g_focused_engine = NULL;
    send_focus_state();
}

static bool is_trigger_key(guint keyval, guint keycode, uint32_t trigger_evdev)
{
    if (keycode == trigger_evdev) return true;
    switch (trigger_evdev) {
        case 97u: return keyval == IBUS_KEY_Control_R;
        case 126u: return keyval == IBUS_KEY_Super_R || keyval == IBUS_KEY_Meta_R;
        case 100u: return keyval == IBUS_KEY_Alt_R || keyval == IBUS_KEY_ISO_Level3_Shift;
        default: break;
    }
    if (trigger_evdev >= 59u && trigger_evdev <= 68u) {
        return keyval == (guint)(IBUS_KEY_F1 + (trigger_evdev - 59u));
    }
    if (trigger_evdev == 87u) return keyval == IBUS_KEY_F11;
    if (trigger_evdev == 88u) return keyval == IBUS_KEY_F12;
    if (trigger_evdev >= 183u && trigger_evdev <= 194u) {
        return keyval == (guint)(IBUS_KEY_F13 + (trigger_evdev - 183u));
    }
    return false;
}

static void notify_composition_ended(PFlowIBusEngine *self, const char *reason, bool mark_leftover)
{
    if (!g_guard.preedit_open) return;
    if (self) engine_clear_preedit(self);
    char ev[256];
    size_t n = pflow_ime_guard_on_composition_ended(&g_guard, reason, mark_leftover, ev, sizeof(ev));
    if (n > 0) write_all(ev, n);
}

static gboolean pflow_engine_process_key_event(
    IBusEngine *engine,
    guint keyval,
    guint keycode,
    guint state)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    if ((state & IBUS_RELEASE_MASK) == 0 && g_guard.preedit_open &&
        !is_trigger_key(keyval, keycode, g_guard.trigger_key)) {
        const char *reason = "key";
        if (state == 0) {
            switch (keyval) {
            case IBUS_KEY_Return: reason = "editor_return"; break;
            case IBUS_KEY_KP_Enter: reason = "editor_keypad"; break;
            case IBUS_KEY_Shift_L: reason = "editor_left"; break;
            case IBUS_KEY_Shift_R: reason = "editor_right"; break;
            }
        }
        notify_composition_ended(self, reason, false);
    }
    /* Pure passthrough: normal typing on every layout stays untouched. */
    return FALSE;
}

static void pflow_engine_focus_in(IBusEngine *engine)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    if (g_focused_engine && g_focused_engine != self) {
        notify_composition_ended(g_focused_engine, "focus_out", true);
        clear_focused_engine(g_focused_engine);
    }
    ++g_focus_epoch;
    self->has_focus = true;
    self->enabled = true;
    update_focused_engine(self);
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->focus_in(engine);
}

static void pflow_engine_focus_out(IBusEngine *engine)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    if (g_focused_engine == self) {
        notify_composition_ended(self, "focus_out", true);
    }
    self->has_focus = false;
    self->has_selection = false;
    clear_focused_engine(self);
    self->purpose = IBUS_INPUT_PURPOSE_FREE_FORM;
    self->hints = IBUS_INPUT_HINT_NONE;
    self->left_char[0] = '\0';
    self->right_char[0] = '\0';
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->focus_out(engine);
}

static void pflow_engine_enable(IBusEngine *engine)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    self->enabled = true;
    if (self->has_focus) {
        update_focused_engine(self);
    }
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->enable(engine);
}

static void pflow_engine_disable(IBusEngine *engine)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    if (g_focused_engine == self) {
        notify_composition_ended(self, "disable", true);
    }
    self->enabled = false;
    self->has_selection = false;
    clear_focused_engine(self);
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->disable(engine);
}

static void pflow_engine_reset(IBusEngine *engine)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    if (g_focused_engine == self) {
        notify_composition_ended(self, "reset", false);
    }
    /* An app resetting its own input context mid-take must not abort the take;
     * the coordinator verifies whether the front window changed at release. */
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->reset(engine);
}

static void pflow_engine_set_capabilities(IBusEngine *engine, guint caps)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    bool prev_cap = engine_preedit_cap(self);
    bool had_surr = (self->capabilities & IBUS_CAP_SURROUNDING_TEXT) != 0;
    self->capabilities = caps;
    bool now_surr = (caps & IBUS_CAP_SURROUNDING_TEXT) != 0;
    if (g_focused_engine == self) {
        if (now_surr && !had_surr) refresh_surrounding(self);
        if (engine_preedit_cap(self) != prev_cap || (now_surr && !had_surr)) send_focus_state();
    }
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->set_capabilities(engine, caps);
}

static void pflow_engine_set_content_type(IBusEngine *engine, guint purpose, guint hints)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    self->purpose = purpose;
    self->hints = hints;
    if (g_focused_engine == self) {
        update_focused_engine(self);
    }
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->set_content_type(engine, purpose, hints);
}

static void pflow_engine_set_surrounding_text(
    IBusEngine *engine,
    IBusText *text,
    guint cursor_pos,
    guint anchor_pos)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)engine;
    bool new_sel = (anchor_pos != cursor_pos);
    bool sel_changed = (new_sel != self->has_selection);
    self->has_selection = new_sel;
    if (!engine_is_password(self) && !engine_is_terminal(self) && text && text->text) {
        char new_left[8];
        char new_right[8];
        pflow_ime_extract_boundary_chars(
            text->text, cursor_pos,
            new_left, sizeof(new_left),
            new_right, sizeof(new_right));
        if (sel_changed || strcmp(new_left, self->left_char) != 0 || strcmp(new_right, self->right_char) != 0) {
            strcpy(self->left_char, new_left);
            strcpy(self->right_char, new_right);
            if (g_focused_engine == self) send_focus_state();
        }
    } else {
        self->left_char[0] = '\0';
        self->right_char[0] = '\0';
        if (sel_changed && g_focused_engine == self) send_focus_state();
    }
    IBUS_ENGINE_CLASS(pflow_ibus_engine_parent_class)->set_surrounding_text(engine, text, cursor_pos, anchor_pos);
}

static void pflow_engine_destroy(IBusObject *object)
{
    PFlowIBusEngine *self = (PFlowIBusEngine *)object;
    clear_focused_engine(self);
    if (g_last_focused_engine == self) g_last_focused_engine = NULL;
    IBUS_OBJECT_CLASS(pflow_ibus_engine_parent_class)->destroy(object);
}

static void pflow_ibus_engine_init(PFlowIBusEngine *self)
{
    self->has_focus = false;
    self->enabled = true;
    self->purpose = IBUS_INPUT_PURPOSE_FREE_FORM;
    self->hints = IBUS_INPUT_HINT_NONE;
    self->capabilities = 0;
    self->left_char[0] = '\0';
    self->right_char[0] = '\0';
}

static void pflow_ibus_engine_class_init(PFlowIBusEngineClass *klass)
{
    IBusObjectClass *object_class = IBUS_OBJECT_CLASS(klass);
    IBusEngineClass *engine_class = IBUS_ENGINE_CLASS(klass);

    object_class->destroy = pflow_engine_destroy;
    engine_class->process_key_event = pflow_engine_process_key_event;
    engine_class->focus_in = pflow_engine_focus_in;
    engine_class->focus_out = pflow_engine_focus_out;
    engine_class->enable = pflow_engine_enable;
    engine_class->disable = pflow_engine_disable;
    engine_class->reset = pflow_engine_reset;
    engine_class->set_capabilities = pflow_engine_set_capabilities;
    engine_class->set_content_type = pflow_engine_set_content_type;
    engine_class->set_surrounding_text = pflow_engine_set_surrounding_text;
}

static void on_ibus_disconnected(IBusBus *bus, gpointer user_data)
{
    (void)bus;
    (void)user_data;
    disconnect_socket();
    ibus_quit();
}

int main(int argc, char **argv)
{
    const struct rlimit no_core = {0, 0};
    /* The same-uid bridge verifies /proc/PID/exe on every reconnect.
     * PR_SET_DUMPABLE=0 would deny that check. systemd-coredump respects
     * the zero limit even for a piped core_pattern. */
    if (setrlimit(RLIMIT_CORE, &no_core)) return 125;
    bool started_by_ibus = false;
    const char *socket_override = NULL;

    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--ibus") == 0) {
            started_by_ibus = true;
        } else if (strcmp(argv[i], "--socket") == 0 && i + 1 < argc) {
            socket_override = argv[++i];
        }
    }

    signal(SIGPIPE, SIG_IGN);
    pflow_ime_guard_init(&g_guard);
    resolve_socket_path(socket_override);

    ibus_init();
    IBusBus *bus = ibus_bus_new();
    if (!bus || !ibus_bus_is_connected(bus)) {
        fprintf(stderr, "ibus-engine-pflow: cannot connect to IBus daemon\n");
        return 1;
    }

    g_signal_connect(bus, "disconnected", G_CALLBACK(on_ibus_disconnected), NULL);

    IBusFactory *factory = ibus_factory_new(ibus_bus_get_connection(bus));
    ibus_factory_add_engine(factory, "pflow", PFLOW_TYPE_IBUS_ENGINE);

    if (started_by_ibus) {
        ibus_bus_request_name(bus, "dev.pesh.pflow", 0);
    } else {
        IBusComponent *component = ibus_component_new(
            "dev.pesh.pflow",
            "pFlow Dictation input method",
            "2026.2.0",
            "",
            "Pesh",
            "https://github.com/PESHian/pFlow-Omarchy",
            "",
            "pflow");
        IBusEngineDesc *desc = ibus_engine_desc_new(
            "pflow",
            "pFlow Dictation",
            "Local speech-to-text dictation passthrough engine",
            "en",
            "",
            "Pesh",
            "",
            "default");
        ibus_component_add_engine(component, desc);
        ibus_bus_register_component(bus, component);
    }

    try_connect_socket();
    g_reconnect_timer_id = g_timeout_add_seconds(2, on_reconnect_tick, NULL);

    ibus_main();

    if (g_reconnect_timer_id != 0) {
        g_source_remove(g_reconnect_timer_id);
        g_reconnect_timer_id = 0;
    }
    disconnect_socket();
    g_object_unref(factory);
    g_object_unref(bus);
    return 0;
}
