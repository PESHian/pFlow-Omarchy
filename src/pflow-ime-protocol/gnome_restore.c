#define _GNU_SOURCE
#include "gnome_restore.h"
#include "pflow_ime_protocol.h"

#include <ctype.h>
#include <errno.h>
#include <fcntl.h>
#include <gio/gio.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>

#define MAX_SRC 32
#define MAX_FLD 96

typedef struct { char type[MAX_FLD], id[MAX_FLD]; } src_item_t;
typedef struct { src_item_t v[MAX_SRC]; size_t n; } src_list_t;

static bool is_pf(const src_item_t *a) { return strcmp(a->type, "ibus") == 0 && strcmp(a->id, "pflow") == 0; }
static bool it_eq(const src_item_t *a, const src_item_t *b) { return strcmp(a->type, b->type) == 0 && strcmp(a->id, b->id) == 0; }

static bool list_eq(const src_list_t *a, const src_list_t *b)
{
    if (a->n != b->n) return false;
    for (size_t i = 0; i < a->n; i++) if (!it_eq(&a->v[i], &b->v[i])) return false;
    return true;
}

static bool list_has(const src_list_t *l, const src_item_t *it)
{
    for (size_t i = 0; i < l->n; i++) if (it_eq(&l->v[i], it)) return true;
    return false;
}

static void list_strip_pf(const src_list_t *in, src_list_t *out)
{
    out->n = 0;
    for (size_t i = 0; i < in->n && out->n < MAX_SRC; i++)
        if (!is_pf(&in->v[i])) out->v[out->n++] = in->v[i];
}

static void list_promote(src_list_t *l, const src_item_t *it)
{
    src_list_t t = { .n = 1, .v = { *it } };
    for (size_t i = 0; i < l->n && t.n < MAX_SRC; i++)
        if (!it_eq(&l->v[i], it)) t.v[t.n++] = l->v[i];
    *l = t;
}

static const char *skip_ws(const char *p) { while (*p && isspace((unsigned char)*p)) p++; return p; }

static const char *read_sq(const char *p, char *out, size_t cap)
{
    if (*p++ != '\'') return NULL;
    size_t n = 0;
    while (*p && *p != '\'') {
        char c = *p++;
        if (c == '\\' && *p) c = *p++;
        if (n + 1 >= cap) return NULL;
        out[n++] = c;
    }
    if (*p != '\'') return NULL;
    out[n] = '\0';
    return p + 1;
}

static bool parse_list(const char *raw, src_list_t *out)
{
    out->n = 0;
    if (!raw) return false;
    const char *p = skip_ws(raw);
    if (strncmp(p, "@a(ss)", 6) == 0) p = skip_ws(p + 6);
    if (*p != '[') return false;
    p = skip_ws(p + 1);
    if (*p == ']') return *skip_ws(p + 1) == '\0';
    while (*p) {
        if (out->n >= MAX_SRC || *p != '(') return false;
        p = read_sq(skip_ws(p + 1), out->v[out->n].type, MAX_FLD);
        if (!p || *(p = skip_ws(p)) != ',') return false;
        p = read_sq(skip_ws(p + 1), out->v[out->n].id, MAX_FLD);
        if (!p || *(p = skip_ws(p)) != ')') return false;
        out->n++;
        p = skip_ws(p + 1);
        if (*p == ',') { p = skip_ws(p + 1); continue; }
        return *p == ']' && *skip_ws(p + 1) == '\0';
    }
    return false;
}

static bool fmt_list(const src_list_t *l, char *out, size_t cap)
{
    if (!out || cap < 10) return false;
    if (l->n == 0) { snprintf(out, cap, "@a(ss) []"); return true; }
    size_t pos = 0;
    out[pos++] = '[';
    for (size_t i = 0; i < l->n; i++) {
        int n = snprintf(out + pos, cap - pos, "%s('%s', '%s')", i ? ", " : "", l->v[i].type, l->v[i].id);
        if (n < 0 || pos + (size_t)n + 2 >= cap) return false;
        pos += (size_t)n;
    }
    out[pos++] = ']';
    out[pos] = '\0';
    return true;
}

bool pflow_gnome_lists_equal(const char *a, const char *b)
{
    src_list_t la, lb;
    return parse_list(a, &la) && parse_list(b, &lb) && list_eq(&la, &lb);
}

bool pflow_gnome_compute_restore(
    const char *cur_s, const char *cur_m, const char *sav_s, const char *sav_m,
    const char *act_t, const char *act_id, bool added, bool force_strip,
    char *out_s, size_t cap_s, char *out_m, size_t cap_m)
{
    src_list_t cs, cm, ss, sm, cs_c, ss_c, rs, rm;
    if (!parse_list(cur_s, &cs) || !parse_list(cur_m, &cm) ||
        !parse_list(sav_s, &ss) || !parse_list(sav_m, &sm)) return false;

    bool strip = added || force_strip;
    bool pf_act = cm.n ? is_pf(&cm.v[0]) : (cs.n && is_pf(&cs.v[0]));
    list_strip_pf(&cs, &cs_c);
    list_strip_pf(&ss, &ss_c);

    if (list_eq(&cs_c, &ss_c)) {
        if (ss.n == 0 && (pf_act || force_strip)) {
            rs.n = rm.n = 0;
        } else if (pf_act) {
            if (force_strip) { list_strip_pf(&ss, &rs); list_strip_pf(&sm, &rm); }
            else { rs = ss; rm = sm; }
        } else {
            rs = strip ? cs_c : cs;
            if (strip) list_strip_pf(&cm, &rm); else rm = cm;
        }
    } else {
        rs = strip ? cs_c : cs;
        if (strip) list_strip_pf(&cm, &rm); else rm = cm;
        if (pf_act && act_t && act_t[0] && act_id && act_id[0]) {
            src_item_t act = {0};
            snprintf(act.type, sizeof(act.type), "%s", act_t);
            snprintf(act.id, sizeof(act.id), "%s", act_id);
            if (list_has(&rs, &act)) { list_promote(&rm, &act); list_promote(&rs, &act); }
        }
    }
    return fmt_list(&rs, out_s, cap_s) && fmt_list(&rm, out_m, cap_m);
}

static bool default_pid_alive(void *ctx, uint64_t pid, uint64_t start_time, const char *comm)
{
    (void)ctx;
    if (pid <= 1 || (kill((pid_t)pid, 0) != 0 && errno == ESRCH)) return false;
    char path[64], buf[1024];
    snprintf(path, sizeof(path), "/proc/%llu/comm", (unsigned long long)pid);
    FILE *f = fopen(path, "r");
    if (!f) return false;
    size_t n = fread(buf, 1, sizeof(buf) - 1, f);
    fclose(f);
    buf[n] = '\0';
    while (n > 0 && (buf[n - 1] == '\n' || buf[n - 1] == '\r')) buf[--n] = '\0';
    if (comm && comm[0] && strcmp(buf, comm) != 0) return false;

    snprintf(path, sizeof(path), "/proc/%llu/stat", (unsigned long long)pid);
    f = fopen(path, "r");
    if (!f) return false;
    n = fread(buf, 1, sizeof(buf) - 1, f);
    fclose(f);
    buf[n] = '\0';
    char *p = strrchr(buf, ')');
    if (!p || p[1] != ' ') return false;
    p += 2;
    for (int i = 3; i < 22; i++) { p = strchr(p, ' '); if (!p) return false; p++; }
    char *end = NULL;
    uint64_t cur_st = (uint64_t)strtoull(p, &end, 10);
    return end && end != p && (start_time == 0 || cur_st == start_time);
}

static bool def_read_gs(void *ctx, const char *key, char *out, size_t cap)
{
    g_autoptr(GVariant) value = g_settings_get_value(ctx, key);
    g_autofree char *raw = g_variant_print(value, TRUE);
    return g_strlcpy(out, raw, cap) < cap;
}

static bool def_write_gs(void *ctx, const char *key, const char *val)
{
    g_autoptr(GVariant) value = g_variant_parse(G_VARIANT_TYPE("a(ss)"), val, NULL, NULL, NULL);
    if (!value || !g_settings_set_value(ctx, key, value)) return false;
    // Both callers stage MRU first. Commit both keys together or neither.
    if (!strcmp(key, "sources")) {
        g_settings_apply(ctx);
        g_settings_sync();
    }
    return true;
}

static GSettings *input_settings(void)
{
    GSettings *gs = g_settings_new("org.gnome.desktop.input-sources");
    g_settings_delay(gs);
    return gs;
}

bool pflow_gnome_switch(const char *sources, const char *mru)
{
    g_autoptr(GSettings) gs = input_settings();
    char s[1024], m[1024];
    return def_write_gs(gs, "mru-sources", mru) && def_write_gs(gs, "sources", sources)
        && def_read_gs(gs, "sources", s, sizeof(s)) && def_read_gs(gs, "mru-sources", m, sizeof(m))
        && pflow_gnome_lists_equal(s, sources) && pflow_gnome_lists_equal(m, mru);
}

bool pflow_gnome_restore_with_io(const char *path, bool check_pid, bool uninstall, const pflow_gnome_io_t *io)
{
    char cur_s[1024] = {0}, cur_m[1024] = {0}, dst_s[1024], dst_m[1024], rb_s[1024] = {0}, rb_m[1024] = {0};
    bool has_file = path && path[0] == '/' && access(path, F_OK) == 0;
    char sav_s[1024] = {0}, sav_m[1024] = {0}, act_t[MAX_FLD] = {0}, act_id[MAX_FLD] = {0};
    bool added = true;

    if (has_file) {
        FILE *f = fopen(path, "r");
        if (!f) return false;
        char buf[4096];
        size_t n = fread(buf, 1, sizeof(buf) - 1, f);
        fclose(f);
        buf[n] = '\0';

        uint64_t pid = 0, st = 0;
        char comm[64] = {0};
        pflow_ime_json_get_uint64(buf, "pid", &pid);
        pflow_ime_json_get_uint64(buf, "startTime", &st);
        pflow_ime_json_get_string(buf, "comm", comm, sizeof(comm));
        if (check_pid && pid > 1 && io->pid_alive(io->ctx, pid, st, comm)) return false;

        if (!pflow_ime_json_get_string(buf, "sources", sav_s, sizeof(sav_s)) ||
            !pflow_ime_json_get_string(buf, "mruSources", sav_m, sizeof(sav_m))) return false;
        pflow_ime_json_get_string(buf, "savedActiveType", act_t, sizeof(act_t));
        pflow_ime_json_get_string(buf, "savedActiveId", act_id, sizeof(act_id));
        added = strstr(buf, "\"addedToSources\":false") == NULL;
    } else if (!uninstall) {
        return true;
    }

    if (!io->read_gs(io->ctx, "sources", cur_s, sizeof(cur_s)) ||
        !io->read_gs(io->ctx, "mru-sources", cur_m, sizeof(cur_m))) return false;
    if (!has_file) {
        if (!strstr(cur_s, "pflow") && !strstr(cur_m, "pflow")) return true;
        snprintf(sav_s, sizeof(sav_s), "%s", cur_s);
        snprintf(sav_m, sizeof(sav_m), "%s", cur_m);
    }
    if (!pflow_gnome_compute_restore(cur_s, cur_m, sav_s, sav_m, act_t, act_id, added, uninstall,
                                     dst_s, sizeof(dst_s), dst_m, sizeof(dst_m))) return false;
    if (!io->write_gs(io->ctx, "mru-sources", dst_m) || !io->write_gs(io->ctx, "sources", dst_s)) return false;
    if (!io->read_gs(io->ctx, "mru-sources", rb_m, sizeof(rb_m)) ||
        !io->read_gs(io->ctx, "sources", rb_s, sizeof(rb_s))) return false;
    if (!pflow_gnome_lists_equal(rb_m, dst_m) || !pflow_gnome_lists_equal(rb_s, dst_s)) return false;
    if (has_file) unlink(path);
    return true;
}

bool pflow_gnome_restore_file(const char *path, bool check_pid, bool uninstall)
{
    g_autoptr(GSettings) gs = input_settings();
    pflow_gnome_io_t io = { gs, def_read_gs, def_write_gs, default_pid_alive };
    return pflow_gnome_restore_with_io(path, check_pid, uninstall, &io);
}
