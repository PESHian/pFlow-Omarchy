static void capabilities(void *data, struct wl_seat *seat, uint32_t caps)
{
    (void)seat;
    wl_state_t *st = data;
    st->keyboard = st->seat_name && (caps & WL_SEAT_CAPABILITY_KEYBOARD);
    if (!st->keyboard) st->lost_keyboard = true;
}

// The virtual keyboard itself adds the keyboard capability on Hyprland and Sway.
// Check before creating it and sample again after its destruction, even on errors.
static const char *send_paste(wl_state_t *st, bool terminal)
{
    const char *failure = "ERR no_virtual_keyboard\n";
    if (wl_display_roundtrip(st->display) < 0) return failure;
    if (!st->keyboard) return "NO_KEYBOARD\n";
    st->lost_keyboard = false;
    bool ready = ensure_virtual_keyboard(st);
    bool dispatched = ready && !st->lost_keyboard;
    bool ok = false;
    if (dispatched) {
        struct timespec ts;
        clock_gettime(CLOCK_MONOTONIC, &ts);
        uint32_t t = (uint32_t)((uint64_t)ts.tv_sec * 1000u + (uint64_t)ts.tv_nsec / 1000000u);
        zwp_virtual_keyboard_v1_modifiers(st->vk, terminal ? 0x5u : 0x4u, 0, 0, 0);
        zwp_virtual_keyboard_v1_key(st->vk, t, 47u, WL_KEYBOARD_KEY_STATE_PRESSED);
        ok = wl_display_roundtrip(st->display) >= 0;
        zwp_virtual_keyboard_v1_key(st->vk, t + 10u, 47u, WL_KEYBOARD_KEY_STATE_RELEASED);
        zwp_virtual_keyboard_v1_modifiers(st->vk, 0, 0, 0, 0);
    }
    if (st->vk) {
        zwp_virtual_keyboard_v1_destroy(st->vk);
        st->vk = NULL;
        if (wl_display_roundtrip(st->display) < 0) ok = false;
    }
    if (st->lost_keyboard) return dispatched ? "KEYBOARD_LOST\n" : "NO_KEYBOARD\n";
    return ok ? "OK\n" : failure;
}
