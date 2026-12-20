/* Exercise the actual timer callback, including the wire reply, without
 * exporting engine internals or requiring a running IBus session. */
#define readlink fixture_readlink
#define ibus_quit fixture_quit
#define main pflow_engine_main
#include "main.c"
#undef main
#undef ibus_quit
#undef readlink

static const char *exe_link;
static unsigned quits;
void fixture_quit(void) { ++quits; }
ssize_t fixture_readlink(const char *path, char *buf, size_t capacity)
{
    if (strcmp(path, "/proc/self/exe")) return -1;
    size_t n = MIN(strlen(exe_link), capacity);
    memcpy(buf, exe_link, n);
    return (ssize_t)n;
}

static int test_replacement(void)
{
    unsetenv("HOME");
    unsetenv("XDG_CONFIG_HOME");
    exe_link = "/usr/lib/pflow/ibus-engine-pflow (deleted)";
    disconnect_socket();
    if (quits) return 10;
    exe_link = "/usr/lib/pflow/ibus-engine-pflow";
    g_sock_fd = dup(STDOUT_FILENO);
    disconnect_socket();
    if (quits) return 11;
    exe_link = "/tmp/ibus-engine-pflow (deleted)";
    g_sock_fd = dup(STDOUT_FILENO);
    disconnect_socket();
    if (quits) return 12;
    exe_link = "/usr/lib/pflow/ibus-engine-pflow (deleted)";
    g_sock_fd = dup(STDOUT_FILENO);
    disconnect_socket();
    return quits == 1 ? 0 : 13;
}

int main(void)
{
    int result = test_replacement();
    if (result) return result;
    int pair[2];
    if (socketpair(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK, 0, pair)) return 1;
    g_sock_fd = pair[0];
    g_sock_watch_id = 1;
    PFlowIBusEngine engine = {0};
    g_focused_engine = &engine;
    char text[6001];
    memset(text, 'x', 6000);
    text[6000] = 0;
    PendingCommit pending = {
        .engine = &engine, .focus_epoch = g_focus_epoch, .socket_watch = 1,
        .nonce = "0123456789abcdef0123456789abcdef", .text = text,
        .size = 6000, .sent = 3000
    };
    /* GNOME can reuse the same engine even across a blur and refocus. */
    ++g_focus_epoch;
    if (send_fragment(&pending) != G_SOURCE_REMOVE || pending.sent != 3000) return 2;
    char actual[PFLOW_IME_MAX_REPLY] = {0}, expected[PFLOW_IME_MAX_REPLY];
    pflow_ime_make_ack(pending.nonce, false, "incomplete_bytes_sent_3000", expected, sizeof(expected));
    if (recv(pair[1], actual, sizeof(actual) - 1, 0) != (ssize_t)strlen(expected) ||
        strcmp(actual, expected) != 0) return 3;
    /* An approved commit queued before the blur must never reach the engine. */
    pflow_ime_guard_init(&g_guard);
    pflow_ime_guard_on_focus_changed(&g_guard, true, false, false, false);
    pflow_ime_actions_t act;
    pflow_ime_guard_handle_frame(&g_guard, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    ++g_guard.focus_gen;
    handle_socket_line("{\"type\":\"commit\",\"nonce\":\"0123456789abcdef0123456789abcdef\",\"focusGen\":0,\"text\":\"test\"}");
    pflow_ime_make_ack(pending.nonce, false, "focus_changed", expected, sizeof(expected));
    if (recv(pair[1], actual, sizeof(actual), 0) != (ssize_t)strlen(expected) ||
        memcmp(actual, expected, strlen(expected)) != 0) return 4;
    close(pair[0]);
    close(pair[1]);
    puts("IBus interrupted delivery passed");
    return 0;
}
