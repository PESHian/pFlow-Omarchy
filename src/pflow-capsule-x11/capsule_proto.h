#ifndef PFLOW_CAPSULE_X11_PROTO_H
#define PFLOW_CAPSULE_X11_PROTO_H

#include <ctype.h>
#include <math.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#define CAPSULE_W 70
#define CAPSULE_H 22
#define CAPSULE_BOX_W 46.0
#define CAPSULE_BOX_H 14.0
#define CAPSULE_SAMPLES 12
#define CAPSULE_MAX_STOPS 6

typedef enum {
    CAPSULE_IDLE = 0,
    CAPSULE_RECORDING = 1,
    CAPSULE_PROCESSING = 2
} capsule_phase_t;

typedef enum {
    CAPSULE_STYLE_WAVE = 0,
    CAPSULE_STYLE_LINES = 1
} capsule_style_t;

typedef struct {
    double r;
    double g;
    double b;
} capsule_rgb_t;

typedef struct {
    bool visible;
    bool quit;
    capsule_phase_t phase;
    capsule_style_t style;
    double levels[CAPSULE_SAMPLES];
    double sweep_sec;
    capsule_rgb_t stops[CAPSULE_MAX_STOPS];
    int stop_count;
} capsule_state_t;

static inline void capsule_state_init(capsule_state_t *st)
{
    memset(st, 0, sizeof(*st));
    st->phase = CAPSULE_IDLE;
    st->style = CAPSULE_STYLE_WAVE;
    st->stop_count = 4;
    st->stops[0] = (capsule_rgb_t){ 0x52 / 255.0, 0xF0 / 255.0, 0xDD / 255.0 };
    st->stops[1] = (capsule_rgb_t){ 0x3D / 255.0, 0xFF / 255.0, 0x85 / 255.0 };
    st->stops[2] = (capsule_rgb_t){ 0x9D / 255.0, 0xFF / 255.0, 0x5C / 255.0 };
    st->stops[3] = (capsule_rgb_t){ 0x7C / 255.0, 0x4D / 255.0, 0xFF / 255.0 };
}

static inline bool capsule_parse_hex_rgb(const char *s, capsule_rgb_t *out)
{
    if (!s) return false;
    if (s[0] == '#') s++;
    for (int i = 0; i < 6; i++) {
        if (!isxdigit((unsigned char)s[i])) return false;
    }
    if (s[6] != '\0' && !isspace((unsigned char)s[6])) return false;
    char buf[7];
    memcpy(buf, s, 6);
    buf[6] = '\0';
    unsigned long v = strtoul(buf, NULL, 16);
    out->r = ((v >> 16) & 0xFF) / 255.0;
    out->g = ((v >> 8) & 0xFF) / 255.0;
    out->b = (v & 0xFF) / 255.0;
    return true;
}

static inline void capsule_push_level(capsule_state_t *st, double level)
{
    if (!isfinite(level)) level = 0.0;
    if (level < 0.0) level = 0.0;
    if (level > 1.0) level = 1.0;
    memmove(&st->levels[0], &st->levels[1], sizeof(double) * (CAPSULE_SAMPLES - 1));
    st->levels[CAPSULE_SAMPLES - 1] = level;
}

static inline bool capsule_apply_command(capsule_state_t *st, const char *line)
{
    if (!st || !line) return false;
    while (*line && isspace((unsigned char)*line)) line++;
    if (*line == '\0') return false;

    if (strncmp(line, "SHOW", 4) == 0 && (line[4] == '\0' || isspace((unsigned char)line[4]))) {
        st->visible = true;
        return true;
    }
    if (strncmp(line, "HIDE", 4) == 0 && (line[4] == '\0' || isspace((unsigned char)line[4]))) {
        st->visible = false;
        return true;
    }
    if (strncmp(line, "QUIT", 4) == 0 && (line[4] == '\0' || isspace((unsigned char)line[4]))) {
        st->quit = true;
        return true;
    }
    if (strncmp(line, "STATE ", 6) == 0) {
        const char *arg = line + 6;
        if (strncmp(arg, "recording", 9) == 0) {
            if (st->phase != CAPSULE_RECORDING) memset(st->levels, 0, sizeof(st->levels));
            st->phase = CAPSULE_RECORDING;
            st->visible = true;
            return true;
        }
        if (strncmp(arg, "processing", 10) == 0) {
            st->phase = CAPSULE_PROCESSING;
            st->sweep_sec = 0.0;
            st->visible = true;
            return true;
        }
        if (strncmp(arg, "idle", 4) == 0) {
            st->phase = CAPSULE_IDLE;
            memset(st->levels, 0, sizeof(st->levels));
            return true;
        }
        return false;
    }
    if (strncmp(line, "STYLE ", 6) == 0) {
        const char *arg = line + 6;
        if (strncmp(arg, "lines", 5) == 0) { st->style = CAPSULE_STYLE_LINES; return true; }
        if (strncmp(arg, "wave", 4) == 0) { st->style = CAPSULE_STYLE_WAVE; return true; }
        return false;
    }
    if (strncmp(line, "LEVEL ", 6) == 0) {
        char *end = NULL;
        double lv = strtod(line + 6, &end);
        if (end == line + 6) return false;
        capsule_push_level(st, lv);
        return true;
    }
    if (strncmp(line, "PALETTE ", 8) == 0) {
        const char *p = line + 8;
        capsule_rgb_t parsed[CAPSULE_MAX_STOPS];
        int count = 0;
        while (*p && count < CAPSULE_MAX_STOPS) {
            while (*p && isspace((unsigned char)*p)) p++;
            if (!*p) break;
            if (!capsule_parse_hex_rgb(p, &parsed[count])) break;
            count++;
            while (*p && !isspace((unsigned char)*p)) p++;
        }
        if (count > 0) {
            memcpy(st->stops, parsed, sizeof(capsule_rgb_t) * (size_t)count);
            st->stop_count = count;
            return true;
        }
        return false;
    }
    return false;
}

static inline void capsule_compute_position(int screen_w, int screen_h, int *out_x, int *out_y)
{
    int x = (screen_w - CAPSULE_W) / 2;
    int y = screen_h - CAPSULE_H - 28;
    if (x < 0) x = 0;
    if (y < 0) y = 0;
    *out_x = x;
    *out_y = y;
}

#endif
