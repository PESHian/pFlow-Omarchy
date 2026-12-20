#define _GNU_SOURCE
#include "wl_snapshot.h"
#include "paste_keymap.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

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
    const char *fail_mime;
    const char *oversize_mime;
    size_t fixed_len;
} fake_reader_ctx_t;

static bool fake_read_mime(void *vctx, const char *mime, uint8_t **out_data, size_t *out_len)
{
    fake_reader_ctx_t *ctx = (fake_reader_ctx_t *)vctx;
    if (ctx->fail_mime && strcmp(mime, ctx->fail_mime) == 0) {
        return false;
    }
    if (ctx->oversize_mime && strcmp(mime, ctx->oversize_mime) == 0) {
        *out_len = MAX_ITEM_BYTES + 1;
        *out_data = malloc(1);
        return true;
    }
    if (ctx->fixed_len > 0) {
        *out_len = ctx->fixed_len;
        *out_data = malloc(1);
        return true;
    }
    size_t n = strlen(mime);
    uint8_t *buf = malloc(n);
    if (!buf) return false;
    memcpy(buf, mime, n);
    *out_data = buf;
    *out_len = n;
    return true;
}

#include <time.h>
#define WL_KEYBOARD_KEY_STATE_PRESSED 1
#define WL_KEYBOARD_KEY_STATE_RELEASED 0

typedef struct {
    uint32_t seat_name;
    bool keyboard, lost_keyboard;
    void *vk, *display;
} wl_state_t;

struct wl_seat;
#define WL_SEAT_CAPABILITY_KEYBOARD 2
static void capabilities(void *, struct wl_seat *, uint32_t);
static int trip, lose_at, made, destroyed, down, up;
static int wl_display_roundtrip(wl_state_t *st)
{
    if (++trip == lose_at) {
        capabilities(st, NULL, 1);
    }
    return 0;
}
static bool ensure_virtual_keyboard(wl_state_t *st)
{
    made++;
    st->vk = st;
    return wl_display_roundtrip(st) == 0;
}
static void zwp_virtual_keyboard_v1_destroy(void *vk) { if (vk) destroyed++; }
static void zwp_virtual_keyboard_v1_modifiers(void *vk, int mask, int a, int b, int c)
{
    (void)vk; (void)mask; (void)a; (void)b; (void)c;
}
static void zwp_virtual_keyboard_v1_key(void *vk, uint32_t t, unsigned key, int pressed)
{
    (void)vk; (void)t;
    if (key == 47) { if (pressed) down++; else up++; }
}
#include "paste_dispatch.h"

static void test_dispatch(void)
{
    wl_state_t st = { .seat_name = 42 };
    st.display = &st;
    for (lose_at = 0; lose_at <= 4; lose_at++) {
        trip = made = destroyed = down = up = 0;
        capabilities(&st, NULL, 3);
        const char *answer = send_paste(&st, true);
        bool sent = lose_at == 0 || lose_at >= 3;
        check(!strcmp(answer, !sent ? "NO_KEYBOARD\n" : lose_at ? "KEYBOARD_LOST\n" : "OK\n"),
              "seat changes during preflight, creation, chord and teardown");
        check(made == (lose_at != 1) && destroyed == made && !st.vk, "no cached keyboard after any paste");
        check(down == sent && up == sent, "one balanced chord or zero keys");
    }
    int before = made;
    check(!strcmp(send_paste(&st, false), "NO_KEYBOARD\n") && made == before,
          "next take cannot mask an absent keyboard");
    st.seat_name = 0;
    capabilities(&st, NULL, 2);
    check(!st.keyboard, "a removed seat cannot regain capability from stale events");
    st.seat_name = 42;
    capabilities(&st, NULL, 2);
    check(!strcmp(send_paste(&st, false), "OK\n") && down == 2 && up == 2,
          "reconnection allows only a new request");
}

int main(void)
{
    test_dispatch();
    int highest = 0, v = 0;
    for (const char *p = kMinimalKeymap; (p = strchr(p, '<')); p++) {
        int code;
        char name[16];
        if (sscanf(p, "<%15[^>]> = %d", name, &code) != 2) continue;
        if (strcmp(name, "AB04") == 0) v = code;
        if (code > highest) highest = code;
    }
    check(v == 47 + 8 && highest > v, "WebKitGTK requires a keycode above V");

    mime_item_t items[MAX_MIME_ITEMS];
    int count = 0;

    /* 1. Empty offer succeeds with 0 items. */
    fake_reader_ctx_t ok_ctx = {0};
    check(wl_snapshot_collect(NULL, 0, false, fake_read_mime, &ok_ctx, items, &count), "empty offer ok");
    check(count == 0, "empty offer count 0");

    /* 2. Multi-MIME offer preserves every offered type. */
    char *both[2] = { "text/plain;charset=utf-8", "image/png" };
    check(wl_snapshot_collect(both, 2, false, fake_read_mime, &ok_ctx, items, &count), "multi-mime ok");
    check(count == 2, "multi-mime count 2");
    check(strcmp(items[1].mime, "image/png") == 0, "image/png preserved");
    wl_free_items_array(items, count);

    /* 3. P2-R3: unreadable/slow offered type fails the entire snapshot instead of skipping it. */
    fake_reader_ctx_t fail_ctx = { .fail_mime = "image/bmp" };
    char *with_bmp[2] = { "text/plain;charset=utf-8", "image/bmp" };
    check(!wl_snapshot_collect(with_bmp, 2, false, fake_read_mime, &fail_ctx, items, &count), "failed mime fails snapshot");
    check(count == 0, "failed snapshot returns zero items");

    /* 4. P2-R3: item over 16 MB fails the entire snapshot. */
    fake_reader_ctx_t big_ctx = { .oversize_mime = "image/png" };
    check(!wl_snapshot_collect(both, 2, false, fake_read_mime, &big_ctx, items, &count), "oversize item fails snapshot");
    check(count == 0, "oversize snapshot returns zero items");

    /* 5. P2-R3: combined total over 32 MB fails the entire snapshot. */
    fake_reader_ctx_t total_ctx = { .fixed_len = 12u * 1024u * 1024u };
    char *three[3] = { "image/png", "image/bmp", "text/plain;charset=utf-8" };
    check(!wl_snapshot_collect(three, 3, false, fake_read_mime, &total_ctx, items, &count), "over 32MB total fails snapshot");
    check(count == 0, "over total returns zero items");

    /* 6. P2-R3: offer overflow (>32 MIME types) fails the entire snapshot. */
    check(!wl_snapshot_collect(both, 2, true, fake_read_mime, &ok_ctx, items, &count), "overflowed offer fails snapshot");
    check(count == 0, "overflowed snapshot returns zero items");

    printf("pflow-wl-helper-tests: %d passed, 0 failed\n", g_pass);
    return 0;
}
