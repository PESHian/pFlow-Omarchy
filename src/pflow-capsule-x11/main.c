#define _POSIX_C_SOURCE 200809L

#include "../no-core.h"
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <cairo/cairo-xlib.h>
#include <cairo/cairo.h>
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

#include "capsule_proto.h"

static volatile sig_atomic_t g_stop = 0;
static void on_sig(int sig) { (void)sig; g_stop = 1; }

static double now_sec(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (double)ts.tv_sec + (double)ts.tv_nsec * 1e-9;
}

static void rounded_rect(cairo_t *cr, double x, double y, double w, double h, double r)
{
    double rr = r;
    if (rr > w / 2.0) rr = w / 2.0;
    if (rr > h / 2.0) rr = h / 2.0;
    const double pi = 3.14159265358979323846;
    cairo_new_sub_path(cr);
    cairo_arc(cr, x + w - rr, y + rr, rr, -pi / 2.0, 0.0);
    cairo_arc(cr, x + w - rr, y + h - rr, rr, 0.0, pi / 2.0);
    cairo_arc(cr, x + rr, y + h - rr, rr, pi / 2.0, pi);
    cairo_arc(cr, x + rr, y + rr, rr, pi, 1.5 * pi);
    cairo_close_path(cr);
}

static cairo_pattern_t *make_gradient(double width, const capsule_state_t *st, double alpha)
{
    cairo_pattern_t *pat = cairo_pattern_create_linear(0.0, 0.0, width, 0.0);
    if (st->stop_count <= 1) {
        capsule_rgb_t c = st->stop_count == 1 ? st->stops[0] : (capsule_rgb_t){ 0.24, 1.0, 0.52 };
        cairo_pattern_add_color_stop_rgba(pat, 0.0, c.r, c.g, c.b, alpha);
        cairo_pattern_add_color_stop_rgba(pat, 1.0, c.r, c.g, c.b, alpha);
        return pat;
    }
    for (int i = 0; i < st->stop_count; i++) {
        double off = (double)i / (double)(st->stop_count - 1);
        cairo_pattern_add_color_stop_rgba(pat, off, st->stops[i].r, st->stops[i].g, st->stops[i].b, alpha);
    }
    return pat;
}

static void draw_capsule(cairo_t *cr, const capsule_state_t *st, bool has_alpha)
{
    cairo_save(cr);
    cairo_set_operator(cr, CAIRO_OPERATOR_SOURCE);
    if (has_alpha) cairo_set_source_rgba(cr, 0.0, 0.0, 0.0, 0.0);
    else cairo_set_source_rgb(cr, 0x0B / 255.0, 0x10 / 255.0, 0x14 / 255.0);
    cairo_paint(cr);
    cairo_set_operator(cr, CAIRO_OPERATOR_OVER);

    rounded_rect(cr, 0.5, 0.5, CAPSULE_W - 1.0, CAPSULE_H - 1.0, (CAPSULE_H - 1.0) / 2.0);
    cairo_set_source_rgba(cr, 0x0B / 255.0, 0x10 / 255.0, 0x14 / 255.0, 0.94);
    cairo_fill_preserve(cr);

    cairo_pattern_t *rim = make_gradient(CAPSULE_W, st, 0.65);
    cairo_set_source(cr, rim);
    cairo_set_line_width(cr, 1.0);
    cairo_stroke(cr);
    cairo_pattern_destroy(rim);

    double bx = (CAPSULE_W - CAPSULE_BOX_W) / 2.0;
    double by = (CAPSULE_H - CAPSULE_BOX_H) / 2.0;
    cairo_translate(cr, bx, by);

    cairo_pattern_t *ink = make_gradient(CAPSULE_BOX_W, st, 1.0);
    if (st->phase == CAPSULE_PROCESSING) {
        double seg = CAPSULE_BOX_W * 0.32;
        double start_x = (CAPSULE_BOX_W - seg) * (1.0 - cos(st->sweep_sec * 2.6)) / 2.0;
        rounded_rect(cr, start_x, CAPSULE_BOX_H / 2.0 - 1.0, seg, 2.0, 1.0);
        cairo_set_source(cr, ink);
        cairo_fill(cr);
    } else {
        static const double ease[3] = { 0.12, 0.45, 0.80 };
        double fitted[CAPSULE_SAMPLES];
        double peak = 0.25;
        for (int i = 0; i < CAPSULE_SAMPLES; i++) {
            int edge = i < (CAPSULE_SAMPLES - 1 - i) ? i : (CAPSULE_SAMPLES - 1 - i);
            double v = st->levels[i] * (edge < 3 ? ease[edge] : 1.0);
            fitted[i] = v;
            if (v > peak) peak = v;
        }
        for (int i = 0; i < CAPSULE_SAMPLES; i++) {
            double norm = fitted[i] / peak;
            if (norm > 1.0) norm = 1.0;
            fitted[i] = pow(norm, 1.6) * 0.9;
        }

        if (st->style == CAPSULE_STYLE_LINES) {
            double spacing = CAPSULE_BOX_W / CAPSULE_SAMPLES;
            double bar_w = spacing * 0.65;
            if (bar_w > 2.0) bar_w = 2.0;
            cairo_set_source(cr, ink);
            for (int i = 0; i < CAPSULE_SAMPLES; i++) {
                double tall = fitted[i] * CAPSULE_BOX_H * 0.92;
                if (tall < 1.2) tall = 1.2;
                double x = (i + 0.5) * spacing - bar_w / 2.0;
                double y = CAPSULE_BOX_H / 2.0 - tall / 2.0;
                rounded_rect(cr, x, y, bar_w, tall, bar_w / 2.0);
                cairo_fill(cr);
            }
        } else {
            double mid = CAPSULE_BOX_H / 2.0;
            cairo_new_path(cr);
            for (int i = 0; i < CAPSULE_SAMPLES; i++) {
                double x = i * CAPSULE_BOX_W / (CAPSULE_SAMPLES - 1);
                double amp = fitted[i] * CAPSULE_BOX_H * 0.46;
                if (amp < 0.6) amp = 0.6;
                if (i == 0) cairo_move_to(cr, x, mid - amp);
                else cairo_line_to(cr, x, mid - amp);
            }
            for (int i = CAPSULE_SAMPLES - 1; i >= 0; i--) {
                double x = i * CAPSULE_BOX_W / (CAPSULE_SAMPLES - 1);
                double amp = fitted[i] * CAPSULE_BOX_H * 0.46;
                if (amp < 0.6) amp = 0.6;
                cairo_line_to(cr, x, mid + amp);
            }
            cairo_close_path(cr);
            cairo_set_source(cr, ink);
            cairo_fill(cr);
        }
    }
    cairo_pattern_destroy(ink);
    cairo_restore(cr);
}

int main(void)
{
    pflow_disable_dumps();
    signal(SIGTERM, on_sig);
    signal(SIGINT, on_sig);

    Display *dpy = XOpenDisplay(NULL);
    if (!dpy) {
        fprintf(stderr, "pflow-capsule-x11: cannot open DISPLAY\n");
        return 1;
    }

    int screen = DefaultScreen(dpy);
    Window root = RootWindow(dpy, screen);
    int screen_w = DisplayWidth(dpy, screen);
    int screen_h = DisplayHeight(dpy, screen);
    int pos_x = 0, pos_y = 0;
    capsule_compute_position(screen_w, screen_h, &pos_x, &pos_y);

    XVisualInfo vinfo;
    bool has_alpha = XMatchVisualInfo(dpy, screen, 32, TrueColor, &vinfo) != 0;
    Visual *visual = has_alpha ? vinfo.visual : DefaultVisual(dpy, screen);
    int depth = has_alpha ? 32 : DefaultDepth(dpy, screen);
    Colormap cmap = has_alpha ? XCreateColormap(dpy, root, visual, AllocNone) : DefaultColormap(dpy, screen);

    XSetWindowAttributes attrs;
    memset(&attrs, 0, sizeof(attrs));
    attrs.override_redirect = True;
    attrs.colormap = cmap;
    attrs.background_pixel = 0;
    attrs.border_pixel = 0;
    attrs.event_mask = ExposureMask | ButtonPressMask | ButtonReleaseMask | Button1MotionMask;
    int grab_x = 0, grab_y = 0;
    bool dragged = false;

    Window win = XCreateWindow(
        dpy, root, pos_x, pos_y, CAPSULE_W, CAPSULE_H, 0, depth, InputOutput, visual,
        CWOverrideRedirect | CWColormap | CWBackPixel | CWBorderPixel | CWEventMask, &attrs);

    XWMHints *hints = XAllocWMHints();
    if (hints) {
        hints->flags = InputHint;
        hints->input = False;
        XSetWMHints(dpy, win, hints);
        XFree(hints);
    }

    cairo_surface_t *surface = cairo_xlib_surface_create(dpy, win, visual, CAPSULE_W, CAPSULE_H);
    cairo_t *cr = cairo_create(surface);

    capsule_state_t state;
    capsule_state_init(&state);
    bool mapped = false;

    int flags = fcntl(STDIN_FILENO, F_GETFL, 0);
    if (flags >= 0) fcntl(STDIN_FILENO, F_SETFL, flags | O_NONBLOCK);

    printf("READY\n");
    fflush(stdout);

    char inbuf[1024];
    size_t inlen = 0;
    double last_time = now_sec();
    int xfd = ConnectionNumber(dpy);

    while (!g_stop && !state.quit) {
        struct pollfd pfds[2] = {
            { .fd = STDIN_FILENO, .events = POLLIN },
            { .fd = xfd, .events = POLLIN }
        };
        int timeout_ms = (mapped && state.phase != CAPSULE_IDLE) ? 33 : 200;
        int rc = poll(pfds, 2, timeout_ms);
        if (rc < 0 && errno != EINTR) break;

        if (pfds[0].revents & (POLLIN | POLLHUP)) {
            ssize_t n = read(STDIN_FILENO, inbuf + inlen, sizeof(inbuf) - 1 - inlen);
            if (n == 0) break;
            if (n > 0) {
                inlen += (size_t)n;
                inbuf[inlen] = '\0';
                char *nl;
                while ((nl = strchr(inbuf, '\n')) != NULL) {
                    *nl = '\0';
                    int x, y;
                    if (sscanf(inbuf, "MOVE %d %d", &x, &y) == 2) {
                        if (x < 0 || y < 0) capsule_compute_position(screen_w, screen_h, &x, &y);
                        pos_x = fmin(x, screen_w - CAPSULE_W);
                        pos_y = fmin(y, screen_h - CAPSULE_H);
                        XMoveWindow(dpy, win, pos_x, pos_y);
                        XFlush(dpy);
                    } else capsule_apply_command(&state, inbuf);
                    size_t remain = inlen - (size_t)(nl - inbuf + 1);
                    memmove(inbuf, nl + 1, remain);
                    inlen = remain;
                    inbuf[inlen] = '\0';
                }
                if (inlen >= sizeof(inbuf) - 1) inlen = 0;
            }
        }

        if (state.visible && !mapped) {
            XMapRaised(dpy, win);
            mapped = true;
            draw_capsule(cr, &state, has_alpha);
            XFlush(dpy);
        } else if (!state.visible && mapped) {
            XUnmapWindow(dpy, win);
            mapped = false;
            XFlush(dpy);
        }

        while (XPending(dpy) > 0) {
            XEvent ev;
            XNextEvent(dpy, &ev);
            if (ev.type == Expose && mapped) {
                draw_capsule(cr, &state, has_alpha);
            } else if (ev.type == ButtonPress && ev.xbutton.button == Button1) {
                grab_x = ev.xbutton.x;
                grab_y = ev.xbutton.y;
                dragged = false;
            } else if (ev.type == MotionNotify && mapped) {
                int x = ev.xmotion.x_root - grab_x, y = ev.xmotion.y_root - grab_y;
                if (!dragged && abs(x - pos_x) < 4 && abs(y - pos_y) < 4) continue;
                dragged = true;
                pos_x = fmax(0, fmin(x, screen_w - CAPSULE_W));
                pos_y = fmax(0, fmin(y, screen_h - CAPSULE_H));
                XMoveWindow(dpy, win, pos_x, pos_y);
                XFlush(dpy);
            } else if (ev.type == ButtonRelease && ev.xbutton.button == Button1 && dragged) {
                printf("MOVED %d %d\n", pos_x, pos_y);
                fflush(stdout);
                dragged = false;
            }
        }

        double cur = now_sec();
        double dt = cur - last_time;
        last_time = cur;
        if (mapped && state.phase != CAPSULE_IDLE) {
            if (dt > 0.25) dt = 0.25;
            state.sweep_sec += dt;
            draw_capsule(cr, &state, has_alpha);
            XFlush(dpy);
        }
    }

    cairo_destroy(cr);
    cairo_surface_destroy(surface);
    XDestroyWindow(dpy, win);
    if (has_alpha) XFreeColormap(dpy, cmap);
    XCloseDisplay(dpy);
    return 0;
}
