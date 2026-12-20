#include "keyd_core.h"

#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static int g_pass = 0;

static void check(bool cond, const char *name)
{
    if (!cond) {
        fprintf(stderr, "FAIL: %s\n", name);
        exit(1);
    }
    g_pass++;
}

typedef struct {
    keyd_client_conn_t *clients;
    int *client_count;
    keyd_kbd_dev_t *kbds;
    int *kbd_count;
    int add_client_fd;
    int add_kbd_fd;
    const char *add_kbd_name;
} mock_poll_ctx_t;

static void mock_on_accept(void *vctx)
{
    mock_poll_ctx_t *ctx = (mock_poll_ctx_t *)vctx;
    if (ctx->add_client_fd < 0) return;
    memset(&ctx->clients[*ctx->client_count], 0, sizeof(ctx->clients[*ctx->client_count]));
    ctx->clients[*ctx->client_count].fd = ctx->add_client_fd;
    keyd_client_init(&ctx->clients[*ctx->client_count].state, 1000);
    (*ctx->client_count)++;
    ctx->add_client_fd = -1;
}

static void mock_on_rescan(void *vctx)
{
    mock_poll_ctx_t *ctx = (mock_poll_ctx_t *)vctx;
    if (ctx->add_kbd_fd < 0) return;
    ctx->kbds[*ctx->kbd_count].fd = ctx->add_kbd_fd;
    snprintf(ctx->kbds[*ctx->kbd_count].name, sizeof(ctx->kbds[*ctx->kbd_count].name), "%s", ctx->add_kbd_name);
    (*ctx->kbd_count)++;
    ctx->add_kbd_fd = -1;
}

int main(void)
{
    /* 1. Allowlist checks: F1-F24 and right-side modifiers only. */
    check(keyd_is_allowed_key(97, false), "KEY_RIGHTCTRL allowed");
    check(keyd_is_allowed_key(126, false), "KEY_RIGHTMETA allowed");
    check(keyd_is_allowed_key(100, false), "KEY_RIGHTALT allowed without AltGr");
    check(!keyd_is_allowed_key(100, true), "KEY_RIGHTALT refused with AltGr");
    for (uint32_t c = 59; c <= 68; c++) check(keyd_is_allowed_key(c, false), "F1-F10 allowed");
    check(keyd_is_allowed_key(87, false), "F11 allowed");
    check(keyd_is_allowed_key(88, false), "F12 allowed");
    for (uint32_t c = 183; c <= 194; c++) check(keyd_is_allowed_key(c, false), "F13-F24 allowed");

    /* Typing keys, Shift, Esc, Left Meta, Print Screen must all be refused. */
    check(!keyd_is_allowed_key(30, false), "KEY_A refused");
    check(!keyd_is_allowed_key(46, false), "KEY_C refused");
    check(!keyd_is_allowed_key(57, false), "KEY_SPACE refused");
    check(!keyd_is_allowed_key(1, false), "KEY_ESC refused");
    check(!keyd_is_allowed_key(42, false), "KEY_LEFTSHIFT refused");
    check(!keyd_is_allowed_key(54, false), "KEY_RIGHTSHIFT refused");
    check(!keyd_is_allowed_key(125, false), "KEY_LEFTMETA refused");
    check(!keyd_is_allowed_key(99, false), "KEY_SYSRQ refused");
    check(!keyd_is_allowed_key(29, false), "KEY_LEFTCTRL refused");
    check(!keyd_is_allowed_key(56, false), "KEY_LEFTALT refused");

    /* 2. set_key refuses letter key and emits zero events for it. */
    keyd_rate_table_t rates;
    keyd_client_state_t client;
    keyd_rate_table_init(&rates);
    keyd_client_init(&client, 1000);
    char out[128];

    check(keyd_handle_command(&rates, &client, "set_key 30", 1000, out, sizeof(out)) > 0, "set_key KEY_A responded");
    check(strcmp(out, "error refused\n") == 0, "set_key KEY_A refused");
    check(client.watched_key == KEYD_DEFAULT_KEY, "watched_key unchanged after refusal");
    check(keyd_handle_evdev_key(&client, 30, 1, 1010, out, sizeof(out)) == 0, "KEY_A down emits zero events");
    check(keyd_handle_evdev_key(&client, 30, 0, 1020, out, sizeof(out)) == 0, "KEY_A up emits zero events");

    /* Right Alt refused when altgr=1. */
    check(keyd_handle_command(&rates, &client, "set_key 100 altgr=1", 1030, out, sizeof(out)) > 0, "set_key altgr responded");
    check(strcmp(out, "error refused\n") == 0, "set_key RightAlt refused with altgr=1");

    /* Valid F8 accepted. */
    check(keyd_handle_command(&rates, &client, "set_key 66", 1040, out, sizeof(out)) > 0, "set_key F8 responded");
    check(strcmp(out, "ok key 66\n") == 0, "set_key F8 ok");
    check(keyd_handle_command(&rates, &client, "set_key 97", 1050, out, sizeof(out)) > 0, "set_key RightCtrl restored");

    const unsigned codes[] = {28,96,42,54};
    const char *names[] = {"return","keypad","left","right"};
    for (int i = 0; i < 4; i++) {
        for (int elapsed = 299; elapsed <= 301; elapsed++) {
            keyd_client_state_t h = client;
            keyd_handle_command(&rates,&h,"set_key 97 altgr=0 held=300",1000,out,sizeof(out));
            keyd_handle_evdev_key(&h,97,1,1000,out,sizeof(out));
            if (elapsed == 301) h.l5_armed = true;
            char want[64];
            if (elapsed <= 300) snprintf(want,sizeof(want),"chord_aborted %d\n",1000+elapsed);
            else snprintf(want,sizeof(want),"editor_%s 1301\nl5_editor 1301\n",names[i]);
            check(keyd_handle_evdev_key(&h,codes[i],1,1000+elapsed,out,sizeof(out)) && !strcmp(out,want),"editor family and hold boundary");
            check(!keyd_handle_evdev_key(&h,codes[i],2,1500,out,sizeof(out)),"held repeat ignored");
            if (elapsed > 300) check(!h.chord_aborted,"editor key preserves recording");
        }
    }
    /* 3. Hold, repeat suppression, chord_aborted without leaking other key, and release. */
    check(keyd_handle_evdev_key(&client, 97, 1, 2000, out, sizeof(out)) > 0, "RightCtrl down emitted");
    check(strcmp(out, "down 2000\n") == 0, "down format");
    check(keyd_handle_evdev_key(&client, 97, 2, 2100, out, sizeof(out)) == 0, "repeat ignored");
    check(keyd_handle_evdev_key(&client, 46, 1, 2150, out, sizeof(out)) > 0, "RightCtrl+C emits chord_aborted");
    check(strcmp(out, "chord_aborted 2150\n") == 0, "chord_aborted leaks no keycode");
    check(keyd_handle_evdev_key(&client, 97, 0, 2200, out, sizeof(out)) > 0, "RightCtrl up emitted");
    check(strcmp(out, "up 2200\n") == 0, "up format");

    /* Escape while not holding activation key emits zero events (no Esc cancel). */
    check(keyd_handle_evdev_key(&client, 1, 1, 2300, out, sizeof(out)) == 0, "Esc down ignored");
    check(keyd_handle_evdev_key(&client, 1, 0, 2310, out, sizeof(out)) == 0, "Esc up ignored");

    /* 4. learn_one_key refuses typing keys without leaking keycode and enforces cooldown + 3/min cap per UID. */
    check(keyd_handle_command(&rates, &client, "learn_one_key", 10000, out, sizeof(out)) > 0, "learn 1 accepted");
    check(strcmp(out, "ok learning\n") == 0, "learn 1 ok");
    check(keyd_handle_evdev_key(&client, 30, 1, 10500, out, sizeof(out)) > 0, "KEY_A during learn emits refusal");
    check(strcmp(out, "learn_refused\n") == 0, "learn_refused leaks zero keycode");
    check(!client.learning, "learn ended on refusal");

    /* Immediate retry (even on a brand-new client connection with the same UID!) hits 15s cooldown. */
    keyd_client_state_t reconnect_client;
    keyd_client_init(&reconnect_client, 1000);
    check(keyd_handle_command(&rates, &reconnect_client, "learn_one_key", 12000, out, sizeof(out)) > 0, "reconnect learn responded");
    check(strncmp(out, "error rate_limited ", 19) == 0, "cooldown survives reconnect per UID");

    /* After 15s cooldown, learn 2 succeeds and returns allowed F12. */
    check(keyd_handle_command(&rates, &reconnect_client, "learn_one_key", 26000, out, sizeof(out)) > 0, "learn 2 ok");
    check(strcmp(out, "ok learning\n") == 0, "learn 2 accepted");
    check(keyd_handle_evdev_key(&reconnect_client, 88, 1, 26500, out, sizeof(out)) > 0, "F12 learned");
    check(strcmp(out, "learned 88\n") == 0, "learned 88 format");

    /* Learn 3 at 42s times out after 10s. */
    check(keyd_handle_command(&rates, &reconnect_client, "learn_one_key", 42000, out, sizeof(out)) > 0, "learn 3 ok");
    check(strcmp(out, "ok learning\n") == 0, "learn 3 accepted");
    check(keyd_tick_client(&reconnect_client, 51999, out, sizeof(out)) == 0, "not timed out at 9999ms");
    check(keyd_tick_client(&reconnect_client, 52000, out, sizeof(out)) > 0, "timed out at 10000ms");
    check(strcmp(out, "learn_timeout\n") == 0, "learn_timeout format");

    /* 4th attempt within 60s window (at 58s, >15s after 42s) hits 3/min cap! */
    check(keyd_handle_command(&rates, &reconnect_client, "learn_one_key", 58000, out, sizeof(out)) > 0, "learn 4 rate limited");
    check(strncmp(out, "error rate_limited ", 19) == 0, "3/min sliding window enforced");

    /* After first stamp ages past 60s (at 71s), learn succeeds again and respects altgr=1. */
    check(keyd_handle_command(&rates, &reconnect_client, "learn_one_key altgr=1", 71000, out, sizeof(out)) > 0, "learn 5 ok");
    check(strcmp(out, "ok learning\n") == 0, "learn 5 accepted");
    check(keyd_handle_evdev_key(&reconnect_client, 100, 1, 71500, out, sizeof(out)) > 0, "RightAlt refused under altgr=1");
    check(strcmp(out, "learn_refused\n") == 0, "RightAlt learn_refused under altgr=1");

    /* 5. Poll-pass regression (P2-R4): new keyboard or client added in the same pass
       must never read stale POLLHUP revents past the polled slice. */
    {
        int old_kbd_pipe[2], new_kbd_pipe[2], new_client_pipe[2];
        check(pipe(old_kbd_pipe) == 0, "old_kbd_pipe");
        check(pipe(new_kbd_pipe) == 0, "new_kbd_pipe");
        check(pipe(new_client_pipe) == 0, "new_client_pipe");

        keyd_client_conn_t clients[KEYD_MAX_CLIENTS];
        keyd_kbd_dev_t kbds[KEYD_MAX_KEYBOARDS];
        int client_count = 0;
        int kbd_count = 1;
        kbds[0].fd = old_kbd_pipe[0];
        snprintf(kbds[0].name, sizeof(kbds[0].name), "event3");

        struct pollfd pfds[2 + KEYD_MAX_CLIENTS + KEYD_MAX_KEYBOARDS];
        memset(pfds, 0, sizeof(pfds));
        pfds[0].revents = POLLIN; /* listen_idx */
        pfds[1].revents = POLLIN; /* inotify_idx */
        pfds[2].revents = POLLHUP; /* polled keyboard 0 dropped */
        pfds[3].revents = POLLHUP; /* stale slot past nfds */

        mock_poll_ctx_t mctx = {
            .clients = clients,
            .client_count = &client_count,
            .kbds = kbds,
            .kbd_count = &kbd_count,
            .add_client_fd = new_client_pipe[0],
            .add_kbd_fd = new_kbd_pipe[0],
            .add_kbd_name = "event3",
        };
        keyd_poll_loop_t loop = {
            .test_fifo = false,
            .rates = &rates,
            .clients = clients,
            .client_count = &client_count,
            .kbds = kbds,
            .kbd_count = &kbd_count,
            .on_accept = mock_on_accept,
            .on_rescan = mock_on_rescan,
            .cb_ctx = &mctx,
        };

        keyd_process_polled(pfds, 0, 1, 2, 0, 2, 1, &loop, 80000);

        check(kbd_count == 1, "reconnected keyboard kept despite stale POLLHUP");
        check(kbds[0].fd == new_kbd_pipe[0], "reconnected keyboard fd matches new device");
        check(fcntl(kbds[0].fd, F_GETFD) != -1, "reconnected keyboard fd still open");
        check(client_count == 1, "new client kept despite keyboard 0 POLLHUP");
        check(clients[0].fd == new_client_pipe[0], "new client fd matches accepted client");
        check(fcntl(clients[0].fd, F_GETFD) != -1, "new client fd still open");

        close(kbds[0].fd);
        close(clients[0].fd);
        close(old_kbd_pipe[1]);
        close(new_kbd_pipe[1]);
        close(new_client_pipe[1]);
    }

    /* 6. L5 read-only input watch: key, button, and motion threshold (never leaks keycode). */
    {
        keyd_client_state_t l5c;
        keyd_client_init(&l5c, 1000);
        check(keyd_handle_evdev_key(&l5c, 30, 1, 90000, out, sizeof(out)) == 0, "unarmed key emits nothing");
        check(keyd_handle_evdev_key(&l5c, 0x110, 1, 90010, out, sizeof(out)) == 0, "unarmed button emits nothing");
        check(keyd_handle_evdev_motion(&l5c, 50, 0, 90020, out, sizeof(out)) == 0, "unarmed motion emits nothing");

        check(keyd_handle_command(&rates, &l5c, "arm_l5 motion=999", 90030, out, sizeof(out)) > 0, "excessive motion rejected");
        check(strcmp(out, "error bad_command\n") == 0, "motion > 500 rejected");

        /* Armed with motion=0: key fires l5_key (no keycode), one-shot auto-disarms. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5", 90100, out, sizeof(out)) > 0, "arm_l5 ok");
        check(strcmp(out, "ok l5\n") == 0, "arm_l5 reply");
        check(keyd_handle_evdev_motion(&l5c, 100, 100, 90110, out, sizeof(out)) == 0, "motion=0 ignores pointer move");
        /* Trigger key itself must not fire l5_key. */
        check(keyd_handle_evdev_key(&l5c, 97, 1, 90120, out, sizeof(out)) > 0, "trigger down emits down");
        check(strcmp(out, "down 90120\n") == 0, "trigger down is not l5_key");
        check(l5c.l5_armed, "still armed after trigger key");
        /* Pointer button while trigger held fires l5_button without chord_aborted. */
        check(keyd_handle_evdev_key(&l5c, 0x110, 1, 90130, out, sizeof(out)) > 0, "button emits l5_button");
        check(strcmp(out, "l5_button 90130\n") == 0, "button leaks no button code and no chord_aborted");
        check(l5c.l5_armed, "l5 continues watching after button");
        check(!l5c.chord_aborted, "pointer button does not abort chord");
        check(keyd_handle_evdev_key(&l5c, 97, 0, 90140, out, sizeof(out)) > 0, "trigger up");

        /* Non-watched key when armed fires l5_key without keycode. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5", 90200, out, sizeof(out)) > 0, "re-arm l5");
        check(keyd_handle_evdev_key(&l5c, 30, 1, 90210, out, sizeof(out)) > 0, "typing key fires l5_key");
        check(strcmp(out, "l5_key 90210\n") == 0, "l5_key leaks zero keycode");
        check(!l5c.l5_armed, "l5 auto-disarmed after key");
        check(keyd_handle_evdev_key(&l5c, 31, 1, 90220, out, sizeof(out)) == 0, "second key emits nothing after disarm");

        /* Motion threshold: noise below 16px stays silent, crossing 16px fires l5_motion once. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5 motion=16", 90300, out, sizeof(out)) > 0, "arm_l5 motion=16");
        check(strcmp(out, "ok l5\n") == 0, "arm_l5 motion reply");
        check(keyd_handle_evdev_motion(&l5c, 5, 5, 90310, out, sizeof(out)) == 0, "sub-threshold motion ignored");
        check(keyd_handle_evdev_motion(&l5c, 12, 0, 90320, out, sizeof(out)) > 0, "crossing 16px fires l5_motion");
        check(strcmp(out, "l5_motion 90320\n") == 0, "l5_motion format");
        check(!l5c.l5_armed, "l5 auto-disarmed after motion");
        check(keyd_handle_command(&rates, &l5c, "disarm_l5", 90330, out, sizeof(out)) > 0, "disarm_l5 ok");
        check(strcmp(out, "ok l5\n") == 0, "disarm_l5 reply");

        /* 7. Touchpad & direct-touch rules (Round 2 Item 5): touch=1 clears at BTN_TOUCH down; touch=0 ignores resting/tapping finger; direct touchscreens/pens always clear at touch-down. */
        keyd_kbd_dev_t tp;
        memset(&tp, 0, sizeof(tp));
        /* Tap-to-click ON (default / touch=1): BTN_TOUCH down clears immediately; BTN_TOOL_FINGER ignored. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5 touch=1", 91000, out, sizeof(out)) > 0, "arm_l5 touch=1");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x145 /* BTN_TOOL_FINGER */, 1, 91010, out, sizeof(out)) == 0, "BTN_TOOL_FINGER ignored");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a /* BTN_TOUCH */, 1, 91012, out, sizeof(out)) > 0, "BTN_TOUCH down clears immediately when touch=1");
        check(strcmp(out, "l5_button 91012\n") == 0, "touch-down emits l5_button");
        check(l5c.l5_armed, "l5 continues watching after touch-down");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a /* BTN_TOUCH */, 0, 91060, out, sizeof(out)) == 0, "BTN_TOUCH up emits nothing");

        /* Tap-to-click OFF (touch=0): resting finger / touch down & up on touchpad -> 0 clears, 0 chord_aborted. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5 touch=0", 91200, out, sizeof(out)) > 0, "arm_l5 touch=0");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a, 1, 91210, out, sizeof(out)) == 0, "touch=0 BTN_TOUCH down emits nothing");
        check(keyd_handle_dev_event(&tp, &l5c, 3, 0, 500, 91212, out, sizeof(out)) == 0, "touch=0 ABS_X");
        check(keyd_handle_dev_event(&tp, &l5c, 3, 1, 500, 91212, out, sizeof(out)) == 0, "touch=0 ABS_Y");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a, 0, 91550, out, sizeof(out)) == 0, "touch=0 resting finger up emits nothing");
        check(l5c.l5_armed, "still armed after resting finger with touch=0");

        /* Tap-to-click OFF + focus-follows-pointer (motion=16 touch=0): new touch far away does NOT jump; real slide >=16 fires l5_motion. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5 motion=16 touch=0", 91600, out, sizeof(out)) > 0, "arm_l5 motion=16 touch=0");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a, 1, 91610, out, sizeof(out)) == 0, "new touch down resets ABS");
        check(keyd_handle_dev_event(&tp, &l5c, 3, 0, 900, 91612, out, sizeof(out)) == 0, "far ABS_X does not jump");
        check(keyd_handle_dev_event(&tp, &l5c, 3, 1, 900, 91612, out, sizeof(out)) == 0, "far ABS_Y does not jump");
        check(l5c.l5_armed, "still armed after new touch far from prior touch");
        check(keyd_handle_dev_event(&tp, &l5c, 3, 0, 920, 91640, out, sizeof(out)) > 0, "real finger move >=16 fires l5_motion");
        check(strcmp(out, "l5_motion 91640\n") == 0, "finger move emits l5_motion");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a, 0, 91660, out, sizeof(out)) == 0, "lift after motion emits nothing");

        /* Physical clickpad button still fires immediately even when touch=0. */
        check(keyd_handle_command(&rates, &l5c, "arm_l5 touch=0", 91700, out, sizeof(out)) > 0, "arm_l5 clickpad touch=0");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x14a, 1, 91710, out, sizeof(out)) == 0, "clickpad touch down silent with touch=0");
        check(keyd_handle_dev_event(&tp, &l5c, 1, 0x110, 1, 91720, out, sizeof(out)) > 0, "clickpad BTN_LEFT fires immediately");
        check(strcmp(out, "l5_button 91720\n") == 0, "clickpad BTN_LEFT format");

        /* Direct-touch devices (touchscreens and pens): touch-down ALWAYS clears even when touch=0! */
        keyd_kbd_dev_t direct;
        memset(&direct, 0, sizeof(direct));
        direct.is_direct = true;
        check(keyd_handle_command(&rates, &l5c, "arm_l5 touch=0", 91800, out, sizeof(out)) > 0, "arm_l5 direct touch=0");
        check(keyd_handle_dev_event(&direct, &l5c, 1, 0x14a, 1, 91810, out, sizeof(out)) > 0, "direct touchscreen/pen clears at touch-down even when touch=0");
        check(strcmp(out, "l5_button 91810\n") == 0, "direct touch-down emits l5_button");
        check(l5c.l5_armed, "l5 continues watching after direct touch-down");
    }

    printf("pflow-keyd-tests: %d passed, 0 failed\n", g_pass);
    return 0;
}
