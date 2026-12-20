#define _GNU_SOURCE
#include "../no-core.h"
#include "keyd_core.h"

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <linux/input.h>
#include <poll.h>
#include <signal.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/inotify.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <time.h>
#include <unistd.h>

#define DEFAULT_SOCK_PATH  "/run/pflow-keyd/events.sock"
#define DEFAULT_INPUT_DIR  "/dev/input"
#define DEFAULT_ALLOW_EXE  "/usr/lib/pflow/pflow"
#define MAX_CLIENTS        KEYD_MAX_CLIENTS
#define MAX_KEYBOARDS      KEYD_MAX_KEYBOARDS
#define CLIENT_BUF_CAP     KEYD_CLIENT_BUF_CAP

typedef keyd_client_conn_t client_conn_t;
typedef keyd_kbd_dev_t kbd_dev_t;

static int64_t monotonic_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

#ifndef PFLOW_KEYD_UNIT_TEST
static volatile sig_atomic_t g_stop = 0;

static void on_signal(int sig)
{
    (void)sig;
    g_stop = 1;
}

static bool test_bit(const unsigned long *bits, unsigned long bit)
{
    return (bits[bit / (sizeof(unsigned long) * 8)] & (1UL << (bit % (sizeof(unsigned long) * 8)))) != 0;
}

static bool is_input_evdev(int fd, bool *out_direct)
{
    unsigned long evbits[(EV_MAX / (sizeof(unsigned long) * 8)) + 1] = {0};
    unsigned long keybits[(KEY_MAX / (sizeof(unsigned long) * 8)) + 1] = {0};
    unsigned long relbits[(REL_MAX / (sizeof(unsigned long) * 8)) + 1] = {0};
    unsigned long propbits[(INPUT_PROP_MAX / (sizeof(unsigned long) * 8)) + 1] = {0};
    if (out_direct) *out_direct = false;

    if (ioctl(fd, EVIOCGBIT(0, sizeof(evbits)), evbits) < 0) return false;
    bool has_keys = test_bit(evbits, EV_KEY) && ioctl(fd, EVIOCGBIT(EV_KEY, sizeof(keybits)), keybits) >= 0;
    if (out_direct) {
        bool direct_prop = ioctl(fd, EVIOCGPROP(sizeof(propbits)), propbits) >= 0 && test_bit(propbits, INPUT_PROP_DIRECT);
        *out_direct = direct_prop || (has_keys && test_bit(keybits, BTN_TOOL_PEN));
    }
    if (has_keys && (test_bit(keybits, KEY_RIGHTCTRL) || test_bit(keybits, KEY_F8) || test_bit(keybits, KEY_A) ||
                     test_bit(keybits, BTN_LEFT) || test_bit(keybits, BTN_TOUCH))) {
        return true;
    }
    if (test_bit(evbits, EV_REL) && ioctl(fd, EVIOCGBIT(EV_REL, sizeof(relbits)), relbits) >= 0) {
        if (test_bit(relbits, REL_X) || test_bit(relbits, REL_Y)) return true;
    }
    return false;
}

static bool uid_has_active_local_seat(uid_t uid)
{
    DIR *seats = opendir("/run/systemd/seats");
    if (!seats) return false;

    bool ok = false;
    struct dirent *ent;
    while (!ok && (ent = readdir(seats)) != NULL) {
        if (ent->d_name[0] == '.') continue;
        char seat_path[PATH_MAX];
        if (snprintf(seat_path, sizeof(seat_path), "/run/systemd/seats/%s", ent->d_name) >= (int)sizeof(seat_path))
            continue;
        FILE *sf = fopen(seat_path, "r");
        if (!sf) continue;

        char active_id[256] = {0};
        char line[256];
        while (fgets(line, sizeof(line), sf)) {
            if (strncmp(line, "ACTIVE=", 7) == 0) {
                char *nl = strchr(line + 7, '\n');
                if (nl) *nl = '\0';
                snprintf(active_id, sizeof(active_id), "%s", line + 7);
                break;
            }
        }
        fclose(sf);
        if (active_id[0] == '\0' || strchr(active_id, '/') != NULL) continue;

        char sess_path[PATH_MAX];
        if (snprintf(sess_path, sizeof(sess_path), "/run/systemd/sessions/%s", active_id) >= (int)sizeof(sess_path))
            continue;
        FILE *sef = fopen(sess_path, "r");
        if (!sef) continue;

        bool uid_match = false;
        bool is_remote = false;
        bool is_user = false;
        while (fgets(line, sizeof(line), sef)) {
            if (strncmp(line, "UID=", 4) == 0) {
                unsigned long v = strtoul(line + 4, NULL, 10);
                uid_match = ((uid_t)v == uid);
            } else if (strncmp(line, "REMOTE=1", 8) == 0 || strncmp(line, "REMOTE=yes", 10) == 0) {
                is_remote = true;
            } else if (strncmp(line, "CLASS=user", 10) == 0) {
                is_user = true;
            }
        }
        fclose(sef);
        if (uid_match && is_user && !is_remote) ok = true;
    }

    closedir(seats);
    return ok;
}

static bool peer_exe_matches(pid_t pid, const char *allowed_exe)
{
    char proc_path[64];
    char resolved[PATH_MAX];
    snprintf(proc_path, sizeof(proc_path), "/proc/%ld/exe", (long)pid);
    ssize_t n = readlink(proc_path, resolved, sizeof(resolved) - 1);
    if (n > 0) {
        resolved[n] = '\0';
        return strcmp(resolved, allowed_exe) == 0;
    }

    /* Cross-UID unprivileged daemons without CAP_SYS_PTRACE receive EACCES on /proc/<pid>/exe;
       fall back to /proc/<pid>/cmdline + /proc/<pid>/comm as defense in depth. */
    if (errno != EACCES) return false;

    snprintf(proc_path, sizeof(proc_path), "/proc/%ld/cmdline", (long)pid);
    int fd = open(proc_path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) return false;
    n = read(fd, resolved, sizeof(resolved) - 1);
    close(fd);
    if (n <= 0) return false;
    resolved[n] = '\0';
    if (strcmp(resolved, allowed_exe) != 0) return false;

    snprintf(proc_path, sizeof(proc_path), "/proc/%ld/comm", (long)pid);
    fd = open(proc_path, O_RDONLY | O_CLOEXEC);
    if (fd < 0) return false;
    char comm[64];
    n = read(fd, comm, sizeof(comm) - 1);
    close(fd);
    if (n <= 0) return false;
    comm[n] = '\0';
    char *nl = strchr(comm, '\n');
    if (nl) *nl = '\0';

    const char *base = strrchr(allowed_exe, '/');
    base = base ? base + 1 : allowed_exe;
    return strcmp(comm, base) == 0;
}

static bool authorize_peer(int client_fd, const char *allowed_exe, bool test_same_uid, uid_t *out_uid)
{
    struct ucred cred;
    socklen_t len = sizeof(cred);
    if (getsockopt(client_fd, SOL_SOCKET, SO_PEERCRED, &cred, &len) != 0) return false;
    if (cred.pid <= 0) return false;

    if (test_same_uid) {
        if (cred.uid != geteuid()) return false;
        if (allowed_exe && allowed_exe[0] != '\0' && !peer_exe_matches(cred.pid, allowed_exe)) return false;
        *out_uid = cred.uid;
        return true;
    }

    if (!uid_has_active_local_seat(cred.uid)) return false;
    if (!peer_exe_matches(cred.pid, allowed_exe)) return false;
    *out_uid = cred.uid;
    return true;
}

static void scan_keyboards(const char *input_dir, kbd_dev_t *kbds, int *kbd_count)
{
    DIR *dir = opendir(input_dir);
    if (!dir) return;

    struct dirent *ent;
    while ((ent = readdir(dir)) != NULL && *kbd_count < MAX_KEYBOARDS) {
        if (strncmp(ent->d_name, "event", 5) != 0) continue;

        bool already = false;
        for (int i = 0; i < *kbd_count; i++) {
            if (strcmp(kbds[i].name, ent->d_name) == 0) {
                already = true;
                break;
            }
        }
        if (already) continue;

        char path[PATH_MAX];
        if (snprintf(path, sizeof(path), "%s/%s", input_dir, ent->d_name) >= (int)sizeof(path))
            continue;
        int fd = open(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0) continue;
        int clock_id = CLOCK_MONOTONIC;
        if (ioctl(fd, EVIOCSCLOCKID, &clock_id) < 0) { close(fd); continue; }
        bool is_direct = false;
        if (!is_input_evdev(fd, &is_direct)) {
            close(fd);
            continue;
        }
        memset(&kbds[*kbd_count], 0, sizeof(kbds[*kbd_count]));
        kbds[*kbd_count].fd = fd;
        kbds[*kbd_count].is_direct = is_direct;
        snprintf(kbds[*kbd_count].name, sizeof(kbds[*kbd_count].name), "%s", ent->d_name);
        (*kbd_count)++;
    }
    closedir(dir);
}
#endif

static void send_best_effort(int fd, const char *buf, size_t len)
{
    if (len == 0) return;
    ssize_t n = send(fd, buf, len, MSG_NOSIGNAL | MSG_DONTWAIT);
    if (n != (ssize_t)len) shutdown(fd, SHUT_RDWR);
}

static void remove_keyboard(kbd_dev_t *kbds, int *kbd_count, int idx)
{
    close(kbds[idx].fd);
    kbds[idx] = kbds[*kbd_count - 1];
    (*kbd_count)--;
}

static void remove_client(client_conn_t *clients, int *client_count, int idx)
{
    close(clients[idx].fd);
    clients[idx] = clients[*client_count - 1];
    (*client_count)--;
}

static void dispatch_evdev_event(kbd_dev_t *dev, client_conn_t *clients, int client_count, const struct input_event *ev)
{
    int64_t now_ms = (int64_t)ev->input_event_sec * 1000 + ev->input_event_usec / 1000;
    if (now_ms <= 0) now_ms = monotonic_ms();
    char out[128];
    /* Update shared device state once, then dispatch to every connected client. */
    kbd_dev_t snap = dev ? *dev : (kbd_dev_t){0};
    for (int i = 0; i < client_count; i++) {
        kbd_dev_t cur = snap;
        size_t n = keyd_handle_dev_event(dev ? &cur : NULL, &clients[i].state, ev->type, ev->code, ev->value, now_ms, out, sizeof(out));
        if (dev && i == 0) *dev = cur;
        if (n > 0) send_best_effort(clients[i].fd, out, n);
    }
    if (dev && client_count == 0) {
        keyd_client_state_t dummy;
        keyd_client_init(&dummy, 0);
        keyd_handle_dev_event(dev, &dummy, ev->type, ev->code, ev->value, now_ms, out, sizeof(out));
    }
}

void keyd_process_polled(
    const struct pollfd *pfds,
    int listen_idx,
    int inotify_idx,
    int clients_start,
    int polled_clients,
    int kbds_start,
    int polled_kbds,
    keyd_poll_loop_t *loop,
    int64_t now_ms)
{
    for (int i = 0; i < polled_clients; i++) {
        char tout[64];
        size_t tn = keyd_tick_client(&loop->clients[i].state, now_ms, tout, sizeof(tout));
        if (tn > 0) send_best_effort(loop->clients[i].fd, tout, tn);
    }

    for (int i = polled_clients - 1; i >= 0; i--) {
        short rev = pfds[clients_start + i].revents;
        if (rev & (POLLHUP | POLLERR | POLLNVAL)) {
            remove_client(loop->clients, loop->client_count, i);
            continue;
        }
        if (!(rev & POLLIN)) continue;

        char tmp[128];
        ssize_t r = read(loop->clients[i].fd, tmp, sizeof(tmp));
        if (r <= 0) {
            if (r == 0 || (errno != EAGAIN && errno != EWOULDBLOCK)) {
                remove_client(loop->clients, loop->client_count, i);
            }
            continue;
        }

        bool drop = false;
        for (ssize_t k = 0; k < r; k++) {
            char ch = tmp[k];
            if (ch == '\r') continue;
            if (ch == '\n') {
                loop->clients[i].in_buf[loop->clients[i].in_len] = '\0';
                char out[128];
                size_t n = keyd_handle_command(loop->rates, &loop->clients[i].state, loop->clients[i].in_buf, monotonic_ms(), out, sizeof(out));
                if (n > 0) send_best_effort(loop->clients[i].fd, out, n);
                loop->clients[i].in_len = 0;
            } else if (loop->clients[i].in_len + 1 < CLIENT_BUF_CAP) {
                loop->clients[i].in_buf[loop->clients[i].in_len++] = ch;
            } else {
                drop = true;
                break;
            }
        }
        if (drop) remove_client(loop->clients, loop->client_count, i);
    }

    for (int i = polled_kbds - 1; i >= 0; i--) {
        short rev = pfds[kbds_start + i].revents;
        if (rev & (POLLHUP | POLLERR | POLLNVAL)) {
            if (!loop->test_fifo) remove_keyboard(loop->kbds, loop->kbd_count, i);
            continue;
        }
        if (!(rev & POLLIN)) continue;

        struct input_event evs[16];
        ssize_t r = read(loop->kbds[i].fd, evs, sizeof(evs));
        if (r < 0) {
            if (errno != EAGAIN && errno != EWOULDBLOCK && !loop->test_fifo) {
                remove_keyboard(loop->kbds, loop->kbd_count, i);
            }
            continue;
        }
        size_t count = (size_t)r / sizeof(struct input_event);
        for (size_t e = 0; e < count; e++) {
            dispatch_evdev_event(&loop->kbds[i], loop->clients, *loop->client_count, &evs[e]);
        }
    }

    if (listen_idx >= 0 && (pfds[listen_idx].revents & POLLIN) && loop->on_accept) {
        loop->on_accept(loop->cb_ctx);
    }

    if (inotify_idx >= 0 && (pfds[inotify_idx].revents & POLLIN) && loop->on_rescan) {
        loop->on_rescan(loop->cb_ctx);
    }
}

#ifndef PFLOW_KEYD_UNIT_TEST
typedef struct {
    int listen_fd;
    int inotify_fd;
    const char *input_dir;
    const char *allowed_exe;
    bool test_same_uid;
    client_conn_t *clients;
    int *client_count;
    kbd_dev_t *kbds;
    int *kbd_count;
} daemon_cb_ctx_t;

static void daemon_accept_clients(void *vctx)
{
    daemon_cb_ctx_t *ctx = (daemon_cb_ctx_t *)vctx;
    for (;;) {
        int cfd = accept4(ctx->listen_fd, NULL, NULL, SOCK_NONBLOCK | SOCK_CLOEXEC);
        if (cfd < 0) break;
        uid_t peer_uid = 0;
        if (*ctx->client_count >= MAX_CLIENTS ||
            !authorize_peer(cfd, ctx->allowed_exe, ctx->test_same_uid, &peer_uid)) {
            close(cfd);
            continue;
        }
        memset(&ctx->clients[*ctx->client_count], 0, sizeof(ctx->clients[*ctx->client_count]));
        ctx->clients[*ctx->client_count].fd = cfd;
        keyd_client_init(&ctx->clients[*ctx->client_count].state, peer_uid);
        (*ctx->client_count)++;
    }
}

static void daemon_rescan_keyboards(void *vctx)
{
    daemon_cb_ctx_t *ctx = (daemon_cb_ctx_t *)vctx;
    char ibuf[1024];
    while (read(ctx->inotify_fd, ibuf, sizeof(ibuf)) > 0) {}
    scan_keyboards(ctx->input_dir, ctx->kbds, ctx->kbd_count);
}

int main(int argc, char **argv)
{
    pflow_disable_dumps();
    const char *sock_path = DEFAULT_SOCK_PATH;
    const char *input_dir = DEFAULT_INPUT_DIR;
    const char *allowed_exe = DEFAULT_ALLOW_EXE;
    bool test_same_uid = false;
    const char *test_fifo = NULL;

#ifdef PFLOW_KEYD_TEST_BUILD
    for (int i = 1; i < argc; i++) {
        if (strcmp(argv[i], "--socket") == 0 && i + 1 < argc) {
            sock_path = argv[++i];
        } else if (strcmp(argv[i], "--input-fifo") == 0 && i + 1 < argc) {
            test_fifo = argv[++i];
        } else if (strcmp(argv[i], "--allow-exe") == 0 && i + 1 < argc) {
            allowed_exe = argv[++i];
        } else if (strcmp(argv[i], "--same-uid") == 0) {
            test_same_uid = true;
            if (strcmp(allowed_exe, DEFAULT_ALLOW_EXE) == 0) allowed_exe = "";
        }
    }
#else
    (void)argc;
    (void)argv;
#endif

    signal(SIGINT, on_signal);
    signal(SIGTERM, on_signal);
    signal(SIGPIPE, SIG_IGN);

    int listen_fd = socket(AF_UNIX, SOCK_STREAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
    if (listen_fd < 0) {
        perror("socket");
        return 1;
    }

    struct sockaddr_un addr;
    memset(&addr, 0, sizeof(addr));
    addr.sun_family = AF_UNIX;
    if (strlen(sock_path) >= sizeof(addr.sun_path)) {
        fprintf(stderr, "socket path too long\n");
        close(listen_fd);
        return 1;
    }
    snprintf(addr.sun_path, sizeof(addr.sun_path), "%s", sock_path);
    unlink(sock_path);

    mode_t prev_umask = umask(0);
    int bind_rc = bind(listen_fd, (struct sockaddr *)&addr, sizeof(addr));
    umask(prev_umask);
    if (bind_rc != 0) {
        perror("bind");
        close(listen_fd);
        return 1;
    }
    if (chmod(sock_path, 0666) != 0) {
        perror("chmod");
        close(listen_fd);
        unlink(sock_path);
        return 1;
    }
    if (listen(listen_fd, 8) != 0) {
        perror("listen");
        close(listen_fd);
        unlink(sock_path);
        return 1;
    }

    kbd_dev_t kbds[MAX_KEYBOARDS];
    int kbd_count = 0;
    int inotify_fd = -1;

    if (test_fifo) {
        /* Keep O_RDWR so EOF is never hit between test writer opens. */
        int fifo_fd = open(test_fifo, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fifo_fd < 0) {
            perror("open test_fifo");
            close(listen_fd);
            unlink(sock_path);
            return 1;
        }
        kbds[0].fd = fifo_fd;
        snprintf(kbds[0].name, sizeof(kbds[0].name), "test_fifo");
        kbd_count = 1;
    } else {
        inotify_fd = inotify_init1(IN_NONBLOCK | IN_CLOEXEC);
        if (inotify_fd >= 0) {
            inotify_add_watch(inotify_fd, input_dir, IN_CREATE | IN_ATTRIB | IN_DELETE);
        }
        scan_keyboards(input_dir, kbds, &kbd_count);
    }

    keyd_rate_table_t rates;
    keyd_rate_table_init(&rates);
    client_conn_t clients[MAX_CLIENTS];
    int client_count = 0;

    while (!g_stop) {
        struct pollfd pfds[2 + MAX_CLIENTS + MAX_KEYBOARDS];
        int nfds = 0;

        int listen_idx = nfds++;
        pfds[listen_idx].fd = listen_fd;
        pfds[listen_idx].events = POLLIN;

        int inotify_idx = -1;
        if (inotify_fd >= 0) {
            inotify_idx = nfds++;
            pfds[inotify_idx].fd = inotify_fd;
            pfds[inotify_idx].events = POLLIN;
        }

        int clients_start = nfds;
        int polled_clients = client_count;
        for (int i = 0; i < polled_clients; i++) {
            pfds[nfds].fd = clients[i].fd;
            pfds[nfds].events = POLLIN;
            pfds[nfds].revents = 0;
            nfds++;
        }

        int kbds_start = nfds;
        int polled_kbds = kbd_count;
        for (int i = 0; i < polled_kbds; i++) {
            pfds[nfds].fd = kbds[i].fd;
            pfds[nfds].events = POLLIN;
            pfds[nfds].revents = 0;
            nfds++;
        }

        int prc = poll(pfds, (nfds_t)nfds, 250);
        if (prc < 0) {
            if (errno == EINTR) continue;
            break;
        }

        daemon_cb_ctx_t cb_ctx = {
            .listen_fd = listen_fd,
            .inotify_fd = inotify_fd,
            .input_dir = input_dir,
            .allowed_exe = allowed_exe,
            .test_same_uid = test_same_uid,
            .clients = clients,
            .client_count = &client_count,
            .kbds = kbds,
            .kbd_count = &kbd_count,
        };
        keyd_poll_loop_t loop = {
            .test_fifo = (test_fifo != NULL),
            .rates = &rates,
            .clients = clients,
            .client_count = &client_count,
            .kbds = kbds,
            .kbd_count = &kbd_count,
            .on_accept = daemon_accept_clients,
            .on_rescan = daemon_rescan_keyboards,
            .cb_ctx = &cb_ctx,
        };
        keyd_process_polled(
            pfds, listen_idx, inotify_idx,
            clients_start, polled_clients,
            kbds_start, polled_kbds,
            &loop, monotonic_ms());
    }

    for (int i = 0; i < client_count; i++) close(clients[i].fd);
    for (int i = 0; i < kbd_count; i++) close(kbds[i].fd);
    if (inotify_fd >= 0) close(inotify_fd);
    close(listen_fd);
    unlink(sock_path);
    return 0;
}
#endif
