#include "pflow_ime_protocol.h"

#include <ctype.h>
#include <stdio.h>
#include <string.h>

static int hex_digit(char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return 10 + (c - 'a');
    if (c >= 'A' && c <= 'F') return 10 + (c - 'A');
    return -1;
}

static bool parse_hex4(const char *s, uint32_t *val)
{
    uint32_t acc = 0;
    for (int i = 0; i < 4; i++) {
        if (s[i] == '\0') return false;
        int d = hex_digit(s[i]);
        if (d < 0) return false;
        acc = (acc << 4) | (uint32_t)d;
    }
    *val = acc;
    return true;
}

static bool append_char(char *out, size_t cap, size_t *pos, char c)
{
    if (*pos + 1 >= cap) return false;
    out[(*pos)++] = c;
    return true;
}

static bool append_str(char *out, size_t cap, size_t *pos, const char *s)
{
    size_t len = strlen(s);
    if (*pos + len >= cap) return false;
    memcpy(out + *pos, s, len);
    *pos += len;
    return true;
}

static bool append_utf8(char *out, size_t cap, size_t *pos, uint32_t cp)
{
    if (cp <= 0x7Fu) {
        return append_char(out, cap, pos, (char)cp);
    }
    if (cp <= 0x7FFu) {
        return append_char(out, cap, pos, (char)(0xC0u | (cp >> 6))) &&
               append_char(out, cap, pos, (char)(0x80u | (cp & 0x3Fu)));
    }
    if (cp <= 0xFFFFu) {
        return append_char(out, cap, pos, (char)(0xE0u | (cp >> 12))) &&
               append_char(out, cap, pos, (char)(0x80u | ((cp >> 6) & 0x3Fu))) &&
               append_char(out, cap, pos, (char)(0x80u | (cp & 0x3Fu)));
    }
    if (cp <= 0x10FFFFu) {
        return append_char(out, cap, pos, (char)(0xF0u | (cp >> 18))) &&
               append_char(out, cap, pos, (char)(0x80u | ((cp >> 12) & 0x3Fu))) &&
               append_char(out, cap, pos, (char)(0x80u | ((cp >> 6) & 0x3Fu))) &&
               append_char(out, cap, pos, (char)(0x80u | (cp & 0x3Fu)));
    }
    return false;
}

size_t pflow_ime_json_escape(const char *input, char *out, size_t out_cap)
{
    if (!out || out_cap == 0) return 0;
    size_t pos = 0;
    if (!input) {
        out[0] = '\0';
        return 0;
    }
    static const char hex[] = "0123456789abcdef";
    for (const unsigned char *p = (const unsigned char *)input; *p != '\0'; p++) {
        unsigned char c = *p;
        bool ok = true;
        switch (c) {
            case '"': ok = append_str(out, out_cap, &pos, "\\\""); break;
            case '\\': ok = append_str(out, out_cap, &pos, "\\\\"); break;
            case '\b': ok = append_str(out, out_cap, &pos, "\\b"); break;
            case '\f': ok = append_str(out, out_cap, &pos, "\\f"); break;
            case '\n': ok = append_str(out, out_cap, &pos, "\\n"); break;
            case '\r': ok = append_str(out, out_cap, &pos, "\\r"); break;
            case '\t': ok = append_str(out, out_cap, &pos, "\\t"); break;
            default:
                if (c < 0x20u) {
                    char esc[7] = { '\\', 'u', '0', '0', hex[(c >> 4) & 0xFu], hex[c & 0xFu], '\0' };
                    ok = append_str(out, out_cap, &pos, esc);
                } else {
                    ok = append_char(out, out_cap, &pos, (char)c);
                }
                break;
        }
        if (!ok) break;
    }
    out[pos] = '\0';
    return pos;
}

bool pflow_ime_json_get_string(const char *json, const char *key, char *out, size_t out_cap)
{
    if (!json || !key || !out || out_cap == 0) return false;
    const char *p = json;
    while (*p && isspace((unsigned char)*p)) p++;
    if (*p != '{') return false;
    p++;

    bool found = false;
    while (*p) {
        while (*p && (isspace((unsigned char)*p) || *p == ',')) p++;
        if (*p == '}') return found;
        if (*p != '"') return false;
        p++;

        char cur_key[64];
        size_t kpos = 0;
        while (*p && *p != '"') {
            if (*p == '\\' && p[1] != '\0') {
                if (kpos + 1 < sizeof(cur_key)) cur_key[kpos++] = p[1];
                p += 2;
            } else {
                if (kpos + 1 < sizeof(cur_key)) cur_key[kpos++] = *p;
                p++;
            }
        }
        if (*p != '"') return false;
        cur_key[kpos] = '\0';
        p++;

        while (*p && isspace((unsigned char)*p)) p++;
        if (*p != ':') return false;
        p++;
        while (*p && isspace((unsigned char)*p)) p++;
        if (*p == '\0') return false;

        if (*p == '"') {
            p++;
            bool match = !found && (strcmp(cur_key, key) == 0);
            size_t vpos = 0;
            while (*p && *p != '"') {
                if (*p == '\\') {
                    p++;
                    if (*p == '\0') return false;
                    char esc = *p++;
                    char decoded = 0;
                    switch (esc) {
                        case '"': decoded = '"'; break;
                        case '\\': decoded = '\\'; break;
                        case '/': decoded = '/'; break;
                        case 'b': decoded = '\b'; break;
                        case 'f': decoded = '\f'; break;
                        case 'n': decoded = '\n'; break;
                        case 'r': decoded = '\r'; break;
                        case 't': decoded = '\t'; break;
                        case 'u': {
                            uint32_t cp = 0;
                            if (!parse_hex4(p, &cp)) return false;
                            p += 4;
                            if (cp >= 0xD800u && cp <= 0xDBFFu && p[0] == '\\' && p[1] == 'u') {
                                uint32_t low = 0;
                                if (parse_hex4(p + 2, &low) && low >= 0xDC00u && low <= 0xDFFFu) {
                                    cp = 0x10000u + (((cp - 0xD800u) << 10) | (low - 0xDC00u));
                                    p += 6;
                                }
                            }
                            if (match && !append_utf8(out, out_cap, &vpos, cp)) return false;
                            continue;
                        }
                        default: return false;
                    }
                    if (match && !append_char(out, out_cap, &vpos, decoded)) return false;
                } else {
                    if (match && !append_char(out, out_cap, &vpos, *p)) return false;
                    p++;
                }
            }
            if (*p != '"') return false;
            p++;
            if (match) {
                out[vpos] = '\0';
                found = true;
            }
        } else {
            while (*p && *p != ',' && *p != '}') p++;
        }
    }
    return false;
}

bool pflow_ime_json_get_uint64(const char *json, const char *key, uint64_t *out)
{
    if (!json || !key || !out) return false;
    const char *p = json;
    while (*p && isspace((unsigned char)*p)) p++;
    if (*p != '{') return false;
    p++;

    while (*p) {
        while (*p && (isspace((unsigned char)*p) || *p == ',')) p++;
        if (*p == '}') return false;
        if (*p != '"') return false;
        p++;

        char cur_key[64];
        size_t kpos = 0;
        while (*p && *p != '"') {
            if (*p == '\\' && p[1] != '\0') {
                if (kpos + 1 < sizeof(cur_key)) cur_key[kpos++] = p[1];
                p += 2;
            } else {
                if (kpos + 1 < sizeof(cur_key)) cur_key[kpos++] = *p;
                p++;
            }
        }
        if (*p != '"') return false;
        cur_key[kpos] = '\0';
        p++;

        while (*p && isspace((unsigned char)*p)) p++;
        if (*p != ':') return false;
        p++;
        while (*p && isspace((unsigned char)*p)) p++;
        if (*p == '\0') return false;

        if (*p == '"') {
            p++;
            while (*p && *p != '"') {
                if (*p == '\\' && p[1] != '\0') p += 2;
                else p++;
            }
            if (*p != '"') return false;
            p++;
        } else if (isdigit((unsigned char)*p)) {
            uint64_t val = 0;
            while (isdigit((unsigned char)*p)) {
                val = val * 10u + (uint64_t)(*p - '0');
                p++;
            }
            if (strcmp(cur_key, key) == 0) {
                *out = val;
                return true;
            }
        } else {
            while (*p && *p != ',' && *p != '}') p++;
        }
    }
    return false;
}

bool pflow_ime_is_valid_nonce(const char *nonce)
{
    if (!nonce) return false;
    size_t len = strlen(nonce);
    if (len < 32 || len > 64) return false;
    for (size_t i = 0; i < len; i++) {
        if (hex_digit(nonce[i]) < 0) return false;
    }
    return true;
}

size_t pflow_ime_make_hello(const char *engine, char *out, size_t out_cap)
{
    char esc_engine[64];
    pflow_ime_json_escape(engine ? engine : "", esc_engine, sizeof(esc_engine));
    int n = snprintf(out, out_cap, "{\"type\":\"hello\",\"engine\":\"%s\",\"version\":1}\n", esc_engine);
    return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
}

size_t pflow_ime_make_ack(const char *nonce, bool ok, const char *reason, char *out, size_t out_cap)
{
    char esc_nonce[160];
    char esc_reason[128];
    pflow_ime_json_escape(nonce ? nonce : "", esc_nonce, sizeof(esc_nonce));
    int n;
    if (reason && reason[0] != '\0') {
        pflow_ime_json_escape(reason, esc_reason, sizeof(esc_reason));
        n = snprintf(out, out_cap, "{\"type\":\"ack\",\"nonce\":\"%s\",\"ok\":%s,\"reason\":\"%s\"}\n",
                     esc_nonce, ok ? "true" : "false", esc_reason);
    } else {
        n = snprintf(out, out_cap, "{\"type\":\"ack\",\"nonce\":\"%s\",\"ok\":%s}\n",
                     esc_nonce, ok ? "true" : "false");
    }
    return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
}

size_t pflow_ime_make_focus_with_gen(
    bool focused,
    bool is_password,
    bool is_terminal,
    bool preedit_cap,
    bool has_selection,
    bool other_composing,
    const char *program,
    const char *left_char,
    const char *right_char,
    uint64_t focus_gen,
    char *out,
    size_t out_cap)
{
    char esc_prog[256];
    char esc_left[32];
    char esc_right[32];
    pflow_ime_json_escape(program ? program : "", esc_prog, sizeof(esc_prog));
    pflow_ime_json_escape(left_char ? left_char : "", esc_left, sizeof(esc_left));
    pflow_ime_json_escape(right_char ? right_char : "", esc_right, sizeof(esc_right));
    int n = snprintf(
        out, out_cap,
        "{\"type\":\"focus\",\"focused\":%s,\"password\":%s,\"terminal\":%s,"
        "\"preeditCap\":%s,\"hasSelection\":%s,\"otherComposing\":%s,"
        "\"program\":\"%s\",\"left\":\"%s\",\"right\":\"%s\",\"focusGen\":%llu}\n",
        focused ? "true" : "false",
        is_password ? "true" : "false",
        is_terminal ? "true" : "false",
        preedit_cap ? "true" : "false",
        has_selection ? "true" : "false",
        other_composing ? "true" : "false",
        esc_prog, esc_left, esc_right,
        (unsigned long long)focus_gen);
    return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
}

static uint32_t utf8_codepoint_count(const char *s)
{
    if (!s) return 0;
    uint32_t count = 0;
    for (const unsigned char *p = (const unsigned char *)s; *p != '\0'; p++) {
        if ((*p & 0xC0u) != 0x80u) count++;
    }
    return count;
}

static size_t utf8_char_len(unsigned char lead)
{
    if ((lead & 0x80u) == 0) return 1;
    if ((lead & 0xE0u) == 0xC0u) return 2;
    if ((lead & 0xF0u) == 0xE0u) return 3;
    if ((lead & 0xF8u) == 0xF0u) return 4;
    return 0;
}

void pflow_ime_extract_boundary_chars(
    const char *utf8_text,
    uint32_t cursor_chars,
    char *left_out,
    size_t left_cap,
    char *right_out,
    size_t right_cap)
{
    if (left_out && left_cap > 0) left_out[0] = '\0';
    if (right_out && right_cap > 0) right_out[0] = '\0';
    if (!utf8_text) return;

    size_t len = strlen(utf8_text);
    size_t pos = 0;
    uint32_t idx = 0;
    const char *prev_ptr = NULL;
    size_t prev_len = 0;

    while (pos < len) {
        size_t clen = utf8_char_len((unsigned char)utf8_text[pos]);
        if (clen == 0 || pos + clen > len) return;
        for (size_t j = 1; j < clen; j++) {
            if (((unsigned char)utf8_text[pos + j] & 0xC0u) != 0x80u) return;
        }

        if (idx == cursor_chars) {
            if (prev_ptr && left_out && prev_len < left_cap) {
                memcpy(left_out, prev_ptr, prev_len);
                left_out[prev_len] = '\0';
            }
            if (right_out && clen < right_cap) {
                memcpy(right_out, utf8_text + pos, clen);
                right_out[clen] = '\0';
            }
            return;
        }

        prev_ptr = utf8_text + pos;
        prev_len = clen;
        pos += clen;
        idx++;
    }

    if (idx == cursor_chars && prev_ptr && left_out && prev_len < left_cap) {
        memcpy(left_out, prev_ptr, prev_len);
        left_out[prev_len] = '\0';
    }
}

static void reset_take_state(pflow_ime_guard_t *guard)
{
    guard->active_take = false;
    guard->active_nonce[0] = '\0';
    guard->preedit_open = false;
    guard->live_stopped = false;
    guard->ended_by_app = false;
    guard->preedit_seq = 0;
    guard->preedit_chars = 0;
}

void pflow_ime_guard_init(pflow_ime_guard_t *guard)
{
    memset(guard, 0, sizeof(*guard));
    guard->trigger_key = 97u;
}

bool pflow_ime_guard_on_focus_changed(
    pflow_ime_guard_t *guard,
    bool focused,
    bool is_password,
    bool is_terminal,
    bool target_switched)
{
    bool had_take = guard->active_take;
    guard->focused = focused;
    guard->is_password = is_password;
    guard->is_terminal = is_terminal;

    if (is_password || is_terminal || target_switched) {
        guard->focus_gen++;
    }
    if ((is_password || is_terminal) && guard->active_take) {
        reset_take_state(guard);
        return had_take;
    }
    return false;
}

size_t pflow_ime_guard_on_composition_ended(
    pflow_ime_guard_t *guard,
    const char *reason,
    bool mark_leftover,
    char *out_event,
    size_t out_cap)
{
    if (!guard || !guard->preedit_open) return 0;
    guard->preedit_open = false;
    guard->preedit_chars = 0;
    guard->live_stopped = true;
    if (mark_leftover) {
        guard->ended_by_app = true;
    }
    if (!out_event || out_cap == 0) return 0;
    char esc_nonce[160];
    char esc_reason[64];
    pflow_ime_json_escape(guard->active_nonce, esc_nonce, sizeof(esc_nonce));
    pflow_ime_json_escape(reason ? reason : "app", esc_reason, sizeof(esc_reason));
    int n = snprintf(
        out_event, out_cap,
        "{\"type\":\"ended\",\"nonce\":\"%s\",\"reason\":\"%s\",\"leftover\":%s}\n",
        esc_nonce, esc_reason, mark_leftover ? "true" : "false");
    return (n > 0 && (size_t)n < out_cap) ? (size_t)n : 0;
}

static const char *check_target_reason(const pflow_ime_guard_t *g)
{
    if (!g->focused) return "no_focus";
    if (g->is_password) return "password";
    if (g->is_terminal) return "terminal";
    return NULL;
}

static const char *check_active_nonce(const pflow_ime_guard_t *g, const char *nonce)
{
    if (!g->active_take) return "no_take";
    if (!pflow_ime_is_valid_nonce(nonce) || strcmp(nonce, g->active_nonce) != 0) return "bad_nonce";
    return NULL;
}

void pflow_ime_guard_handle_frame(
    pflow_ime_guard_t *guard,
    const char *line,
    pflow_ime_actions_t *out)
{
    memset(out, 0, sizeof(*out));
    char type[32];
    char nonce[PFLOW_IME_MAX_NONCE];
    nonce[0] = '\0';

    if (!pflow_ime_json_get_string(line, "type", type, sizeof(type))) {
        pflow_ime_make_ack("", false, "bad_frame", out->reply, sizeof(out->reply));
        return;
    }
    pflow_ime_json_get_string(line, "nonce", nonce, sizeof(nonce));
    const char *err = NULL;

    if (strcmp(type, "begin_take") == 0) {
        if (!pflow_ime_is_valid_nonce(nonce)) err = "bad_nonce";
        else if ((err = check_target_reason(guard)) == NULL && guard->other_composing) err = "other_composing";
        if (err) { pflow_ime_make_ack(nonce, false, err, out->reply, sizeof(out->reply)); return; }

        bool had_preedit = guard->preedit_open;
        reset_take_state(guard);
        out->clear_preedit = had_preedit;
        guard->active_take = true;
        strncpy(guard->active_nonce, nonce, sizeof(guard->active_nonce) - 1);
        guard->active_nonce[sizeof(guard->active_nonce) - 1] = '\0';
        uint64_t tkey = 97u;
        guard->trigger_key = (pflow_ime_json_get_uint64(line, "triggerKey", &tkey) && tkey > 0 && tkey < 768) ? (uint32_t)tkey : 97u;
        if (guard->has_selection) {
            char esc_n[160];
            pflow_ime_json_escape(nonce, esc_n, sizeof(esc_n));
            snprintf(out->reply, sizeof(out->reply), "{\"type\":\"ack\",\"nonce\":\"%s\",\"ok\":true,\"sel\":true}\n", esc_n);
        } else {
            pflow_ime_make_ack(nonce, true, NULL, out->reply, sizeof(out->reply));
        }
        return;
    }

    if (strcmp(type, "preedit") == 0) {
        if ((err = check_active_nonce(guard, nonce)) == NULL) {
            if (guard->live_stopped) err = "stopped";
            else if ((err = check_target_reason(guard)) == NULL) {
                if (!guard->preedit_cap) err = "no_preedit";
                else if (guard->other_composing) err = "other_composing";
            }
        }
        if (err) { pflow_ime_make_ack(nonce, false, err, out->reply, sizeof(out->reply)); return; }
        uint64_t seq = 0;
        if (!pflow_ime_json_get_uint64(line, "seq", &seq) || seq == 0 || seq <= guard->preedit_seq) {
            pflow_ime_make_ack(nonce, false, "stale_seq", out->reply, sizeof(out->reply));
            return;
        }
        if (!pflow_ime_json_get_string(line, "text", out->text, sizeof(out->text))) {
            pflow_ime_make_ack(nonce, false, "bad_frame", out->reply, sizeof(out->reply));
            return;
        }
        uint32_t chars = utf8_codepoint_count(out->text);
        guard->preedit_seq = (uint32_t)seq;
        guard->preedit_chars = chars;
        guard->preedit_open = (chars > 0);
        out->update_preedit = true;
        char esc_nonce[160];
        pflow_ime_json_escape(nonce, esc_nonce, sizeof(esc_nonce));
        snprintf(out->reply, sizeof(out->reply),
                 "{\"type\":\"ack\",\"nonce\":\"%s\",\"ok\":true,\"seq\":%u,\"chars\":%u}\n",
                 esc_nonce, (unsigned)guard->preedit_seq, (unsigned)chars);
        return;
    }

    if (strcmp(type, "clear") == 0) {
        if ((err = check_active_nonce(guard, nonce)) != NULL) {
            pflow_ime_make_ack(nonce, false, err, out->reply, sizeof(out->reply));
            return;
        }
        bool was_open = guard->preedit_open;
        bool had_leftover = guard->ended_by_app;
        guard->live_stopped = true;
        guard->preedit_open = false;
        guard->preedit_chars = 0;
        if (was_open) out->clear_preedit = true;
        char esc_nonce[160];
        pflow_ime_json_escape(nonce, esc_nonce, sizeof(esc_nonce));
        snprintf(out->reply, sizeof(out->reply),
                 "{\"type\":\"ack\",\"nonce\":\"%s\",\"ok\":true,\"cleared\":true,\"leftover\":%s}\n",
                 esc_nonce, had_leftover ? "true" : "false");
        return;
    }

    if (strcmp(type, "cancel") == 0) {
        if (guard->active_take && (nonce[0] == '\0' || strcmp(nonce, guard->active_nonce) == 0)) {
            if (guard->preedit_open) out->clear_preedit = true;
            reset_take_state(guard);
        }
        pflow_ime_make_ack(nonce, true, NULL, out->reply, sizeof(out->reply));
        return;
    }

    if (strcmp(type, "commit") == 0) {
        if ((err = check_active_nonce(guard, nonce)) != NULL || (guard->preedit_open && (err = "preedit_open") != NULL)) {
            pflow_ime_make_ack(nonce, false, err, out->reply, sizeof(out->reply));
            return;
        }
        if ((err = check_target_reason(guard)) != NULL) {
            reset_take_state(guard);
            pflow_ime_make_ack(nonce, false, err, out->reply, sizeof(out->reply));
            return;
        }
        if (!pflow_ime_json_get_string(line, "text", out->text, sizeof(out->text))) {
            pflow_ime_make_ack(nonce, false, "bad_frame", out->reply, sizeof(out->reply));
            return;
        }
        /* Single-use nonce consumed on commit so it cannot be replayed. */
        reset_take_state(guard);
        out->commit_text = true;
        pflow_ime_make_ack(nonce, true, NULL, out->reply, sizeof(out->reply));
        return;
    }

    pflow_ime_make_ack(nonce, false, "unknown_type", out->reply, sizeof(out->reply));
}
