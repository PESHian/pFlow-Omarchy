#include "pflow_ime_protocol.h"
#include "gnome_restore.h"
#include "commit.h"
#include "focus.h"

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

static void test_json_escape_and_parse(void)
{
    char esc[128];
    pflow_ime_json_escape("a\"b\\c\nd\x01", esc, sizeof(esc));
    check(strcmp(esc, "a\\\"b\\\\c\\nd\\u0001") == 0, "json escape");

    char val[128];
    check(pflow_ime_json_get_string("{\"type\":\"commit\",\"text\":\"Caf\\u00e9 \\uD83D\\uDE00\"}", "text", val, sizeof(val)),
          "json unicode parse");
    check(strcmp(val, "Caf\xC3\xA9 \xF0\x9F\x98\x80") == 0, "json unicode value");

    check(!pflow_ime_json_get_string("{\"type\":\"commit\"", "type", val, sizeof(val)), "truncated json rejected");
    check(!pflow_ime_json_get_string("not-json", "type", val, sizeof(val)), "non-json rejected");

    char hello[128];
    check(pflow_ime_make_hello("ibus", hello, sizeof(hello)) > 0, "make_hello succeeds");
    check(strcmp(hello, "{\"type\":\"hello\",\"engine\":\"ibus\",\"version\":1}\n") == 0, "ibus hello engine name");
}

static void test_nonce_validation(void)
{
    check(pflow_ime_is_valid_nonce("0123456789abcdef0123456789abcdef"), "valid 32-hex nonce");
    check(!pflow_ime_is_valid_nonce("short"), "short nonce rejected");
    check(!pflow_ime_is_valid_nonce("0123456789abcdef0123456789abcdez"), "non-hex nonce rejected");
    check(!pflow_ime_is_valid_nonce(""), "empty nonce rejected");
}

static void test_boundary_chars_utf8(void)
{
    char left[8], right[8];
    pflow_ime_extract_boundary_chars("Hallo Welt", 5, left, sizeof(left), right, sizeof(right));
    check(strcmp(left, "o") == 0, "ascii left boundary");
    check(strcmp(right, " ") == 0, "ascii right boundary");

    pflow_ime_extract_boundary_chars("\xC3\xA4\xC3\xB6\xE2\x82\xAC", 2, left, sizeof(left), right, sizeof(right));
    check(strcmp(left, "\xC3\xB6") == 0, "utf8 left boundary");
    check(strcmp(right, "\xE2\x82\xAC") == 0, "utf8 right boundary");

    pflow_ime_extract_boundary_chars("abc", 0, left, sizeof(left), right, sizeof(right));
    check(strcmp(left, "") == 0, "start left empty");
    check(strcmp(right, "a") == 0, "start right char");

    pflow_ime_extract_boundary_chars("abc", 3, left, sizeof(left), right, sizeof(right));
    check(strcmp(left, "c") == 0, "end left char");
    check(strcmp(right, "") == 0, "end right empty");
}

static void test_guard_happy_path_and_replay_refusal(void)
{
    const char *nonce = "0123456789abcdef0123456789abcdef";
    pflow_ime_guard_t g;
    pflow_ime_actions_t act;
    pflow_ime_guard_init(&g);

    /* Unfocused begin_take refused. */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    check(strstr(act.reply, "\"ok\":false") != NULL, "unfocused ack ok:false");
    check(strstr(act.reply, "\"reason\":\"no_focus\"") != NULL, "unfocused reason no_focus");

    /* Focus normal field with preedit cap -> begin_take -> preedit -> clear -> commit on release. */
    check(!pflow_ime_guard_on_focus_changed(&g, true, false, false, false), "initial focus has no take to clear");
    g.preedit_cap = true;
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    check(strstr(act.reply, "\"ok\":true") != NULL, "begin_take ok");

    /* Wrong nonce on preedit refused (kills per-take token mutant). */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"preedit\",\"nonce\":\"ffffffffffffffffffffffffffffffff\",\"seq\":1,\"text\":\"evil\"}", &act);
    check(!act.update_preedit, "wrong nonce preedit refused");
    check(strstr(act.reply, "\"reason\":\"bad_nonce\"") != NULL, "wrong nonce preedit reason");

    /* Valid preedit updates composition and replies with counts only (zero words!). */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"preedit\",\"nonce\":\"0123456789abcdef0123456789abcdef\",\"seq\":1,\"text\":\"hello world\"}", &act);
    check(act.update_preedit, "preedit sets update_preedit");
    check(!act.commit_text, "preedit never commits");
    check(strcmp(act.text, "hello world") == 0, "preedit text decoded");
    check(strstr(act.reply, "\"ok\":true") != NULL, "preedit ack ok");
    check(strstr(act.reply, "\"chars\":11") != NULL, "preedit ack char count");
    check(strstr(act.reply, "hello") == NULL, "preedit ack contains zero words");

    /* Commit while preedit is still open is refused (enforces clear-before-deliver). */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"commit\",\"nonce\":\"0123456789abcdef0123456789abcdef\",\"text\":\"done\"}", &act);
    check(!act.commit_text, "commit refused while preedit open");
    check(strstr(act.reply, "\"reason\":\"preedit_open\"") != NULL, "preedit_open refusal");

    /* Clear clears preedit and enters Stopped state so late updates are dropped. */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"clear\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    check(act.clear_preedit, "clear sets clear_preedit");
    check(strstr(act.reply, "\"cleared\":true") != NULL, "clear ack cleared");
    check(strstr(act.reply, "\"leftover\":false") != NULL, "clear ack no leftover");

    pflow_ime_guard_handle_frame(&g, "{\"type\":\"preedit\",\"nonce\":\"0123456789abcdef0123456789abcdef\",\"seq\":2,\"text\":\"late\"}", &act);
    check(!act.update_preedit, "late preedit dropped after clear");
    check(strstr(act.reply, "\"reason\":\"stopped\"") != NULL, "stopped after clear");

    /* Wrong nonce refused on commit. */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"commit\",\"nonce\":\"ffffffffffffffffffffffffffffffff\",\"text\":\"evil\"}", &act);
    check(!act.commit_text, "wrong nonce refused");
    check(strstr(act.reply, "\"reason\":\"bad_nonce\"") != NULL, "wrong nonce reason");

    /* Commit succeeds and consumes single-use nonce. */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"commit\",\"nonce\":\"0123456789abcdef0123456789abcdef\",\"text\":\"done\"}", &act);
    check(act.commit_text, "commit commits text");
    check(strcmp(act.text, "done") == 0, "commit text matches");
    check(strstr(act.reply, "\"ok\":true") != NULL, "commit ack ok:true");

    /* Replaying the same nonce is refused with no_take. */
    char replay[256];
    snprintf(replay, sizeof(replay), "{\"type\":\"commit\",\"nonce\":\"%s\",\"text\":\"replay\"}", nonce);
    pflow_ime_guard_handle_frame(&g, replay, &act);
    check(!act.commit_text, "replay refused");
    check(strstr(act.reply, "\"reason\":\"no_take\"") != NULL, "replay reason no_take");

    /* App-ended composition reports leftover=true word-free and blocks further preedit. */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"11111111111111111111111111111111\"}", &act);
    check(strstr(act.reply, "\"ok\":true") != NULL, "second begin_take ok");
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"preedit\",\"nonce\":\"11111111111111111111111111111111\",\"seq\":1,\"text\":\"draft words\"}", &act);
    check(act.update_preedit, "second preedit open");
    char ended[256];
    pflow_ime_guard_t held = g;
    size_t len = pflow_ime_guard_on_composition_ended(&held, "editor_return", false, ended, sizeof(ended));
    check(len && !held.preedit_open && strstr(ended, "editor_return") && !strstr(ended, "draft"),
          "Enter ends the mark without sending draft text");
    pflow_ime_guard_handle_frame(&held, "{\"type\":\"preedit\",\"nonce\":\"11111111111111111111111111111111\",\"seq\":2,\"text\":\"late\"}", &act);
    check(!act.update_preedit && !act.commit_text && strstr(act.reply, "stopped"), "no stale mark or draft commit after Enter");
    size_t en = pflow_ime_guard_on_composition_ended(&g, "focus_out", true, ended, sizeof(ended));
    check(en > 0 && strstr(ended, "\"leftover\":true") != NULL, "ended reports leftover");
    check(strstr(ended, "draft") == NULL, "ended contains zero words");
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"clear\",\"nonce\":\"11111111111111111111111111111111\"}", &act);
    check(!act.clear_preedit, "clear after app-ended does not double clear");
    check(strstr(act.reply, "\"leftover\":true") != NULL, "clear confirms leftover=true");
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"cancel\",\"nonce\":\"11111111111111111111111111111111\"}", &act);
}

static void test_guard_password_terminal_and_focus_switch_refusal(void)
{
    pflow_ime_guard_t g;
    pflow_ime_actions_t act;
    pflow_ime_guard_init(&g);

    /* Password field refuses begin_take. */
    pflow_ime_guard_on_focus_changed(&g, true, true, false, false);
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    check(strstr(act.reply, "\"reason\":\"password\"") != NULL, "password refused");

    /* Terminal field refuses begin_take. */
    pflow_ime_guard_on_focus_changed(&g, true, false, true, true);
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    check(strstr(act.reply, "\"reason\":\"terminal\"") != NULL, "terminal refused");

    /* Active take aborted when focus switches to a password field mid-take. */
    pflow_ime_guard_on_focus_changed(&g, true, false, false, true);
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &act);
    check(strstr(act.reply, "\"ok\":true") != NULL, "begin_take before password flip");

    check(pflow_ime_guard_on_focus_changed(&g, true, true, false, false), "password flip aborts active take");
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"commit\",\"nonce\":\"0123456789abcdef0123456789abcdef\",\"text\":\"secret\"}", &act);
    check(!act.commit_text, "commit after password flip refused");
    check(strstr(act.reply, "\"ok\":false") != NULL, "commit after password flip ack ok:false");

    /* A blur before any mark still invalidates live updates. Only the
     * generation explicitly approved by the coordinator may commit. */
    pflow_ime_guard_on_focus_changed(&g, true, false, false, false);
    uint64_t gen_before = g.focus_gen;
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"fedcba9876543210fedcba9876543210\"}", &act);
    pflow_ibus_blur(&g);
    check(g.active_take && g.focus_gen > gen_before, "blur tracks focus loss without consuming nonce");
    pflow_ime_guard_on_focus_changed(&g, true, false, false, false);
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"preedit\",\"nonce\":\"fedcba9876543210fedcba9876543210\",\"seq\":1,\"text\":\"test\"}", &act);
    check(!act.update_preedit && strstr(act.reply, "stopped"), "no first mark after refocus");
    char frame[128];
    snprintf(frame, sizeof(frame), "{\"focusGen\":%llu}", (unsigned long long)g.focus_gen);
    check(pflow_ibus_commit_matches(frame, g.focus_gen), "approved generation matches");
    pflow_ibus_blur(&g);
    pflow_ime_guard_on_focus_changed(&g, true, false, false, false);
    check(!pflow_ibus_commit_matches(frame, g.focus_gen), "second blur invalidates earlier approval");
    check(!pflow_ibus_commit_matches("{}", g.focus_gen), "missing approval rejected");
    char focus_buf[512];
    size_t fn = pflow_ime_make_focus_with_gen(true, false, false, true, false, false, "", "", "", g.focus_gen, focus_buf, sizeof(focus_buf));
    check(fn > 0 && strstr(focus_buf, "\"focusGen\":") != NULL, "focus frame carries focusGen");
    check(strstr(focus_buf, "\"preeditCap\":true") != NULL, "focus frame carries preeditCap");

    /* Commit while still unfocused is refused with no_focus. */
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}", &act);
    check(strstr(act.reply, "\"ok\":true") != NULL, "begin_take before staying unfocused");
    pflow_ime_guard_on_focus_changed(&g, false, false, false, false);
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"commit\",\"nonce\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"text\":\"lost\"}", &act);
    check(!act.commit_text, "unfocused commit refused");
    check(strstr(act.reply, "\"reason\":\"no_focus\"") != NULL, "unfocused commit reason no_focus");
    /* Foreign IM composing refuses begin_take immediately with other_composing. */
    pflow_ime_guard_on_focus_changed(&g, true, false, false, false);
    g.other_composing = true;
    pflow_ime_guard_handle_frame(&g, "{\"type\":\"begin_take\",\"nonce\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}", &act);
    check(strstr(act.reply, "\"ok\":false") != NULL && strstr(act.reply, "\"reason\":\"other_composing\"") != NULL,
          "begin_take refused when other_composing");
    check(!g.active_take, "other_composing does not activate take");
    g.other_composing = false;
}

typedef struct {
    char sources[1024];
    char mru[1024];
    bool fail_write;
    bool stale_readback;
    bool alive;
} fake_gs_t;

static bool fake_read_gs(void *ctx, const char *key, char *out, size_t cap)
{
    fake_gs_t *st = (fake_gs_t *)ctx;
    if (st->stale_readback) {
        snprintf(out, cap, "[('ibus', 'pflow')]");
        return true;
    }
    snprintf(out, cap, "%s", strcmp(key, "sources") == 0 ? st->sources : st->mru);
    return true;
}

static bool fake_write_gs(void *ctx, const char *key, const char *val)
{
    fake_gs_t *st = (fake_gs_t *)ctx;
    if (st->fail_write) return false;
    if (strcmp(key, "sources") == 0) snprintf(st->sources, sizeof(st->sources), "%s", val);
    else snprintf(st->mru, sizeof(st->mru), "%s", val);
    return true;
}

static bool fake_pid_alive(void *ctx, uint64_t pid, uint64_t start_time, const char *comm)
{
    (void)pid; (void)start_time; (void)comm;
    return ((fake_gs_t *)ctx)->alive;
}

static void write_file_str(const char *path, const char *s)
{
    FILE *f = fopen(path, "w");
    if (f) { fputs(s, f); fclose(f); }
}

static void test_gnome_restore_single_rule(void)
{
    char tmp[] = "/tmp/pflow-restore-test-XXXXXX";
    int fd = mkstemp(tmp);
    check(fd >= 0, "mkstemp restore test");
    close(fd);

    /* 1. Empty GNOME default (@a(ss) []) killed mid-take -> restored to @a(ss) [] and file unlinked! */
    fake_gs_t gs = { "[('ibus', 'pflow')]", "[('ibus', 'pflow')]", false, false, false };
    pflow_gnome_io_t io = { &gs, fake_read_gs, fake_write_gs, fake_pid_alive };
    write_file_str(tmp, "{\"pid\":4242,\"startTime\":123,\"comm\":\"pflow\",\"sources\":\"@a(ss) []\",\"mruSources\":\"@a(ss) []\",\"savedActiveType\":\"\",\"savedActiveId\":\"\",\"addedToSources\":true}");
    check(pflow_gnome_restore_with_io(tmp, true, false, &io), "empty default restore succeeds");
    check(strcmp(gs.sources, "@a(ss) []") == 0 && strcmp(gs.mru, "@a(ss) []") == 0, "empty default @a(ss) [] put back verbatim");
    check(access(tmp, F_OK) != 0, "backup deleted only after read-back equals target");

    /* 2. Read-back mismatch keeps the backup file (never unlinks on failed verify)! */
    gs = (fake_gs_t){ "[('ibus', 'pflow')]", "[('ibus', 'pflow')]", false, true, false };
    write_file_str(tmp, "{\"pid\":4242,\"startTime\":123,\"comm\":\"pflow\",\"sources\":\"@a(ss) []\",\"mruSources\":\"@a(ss) []\",\"addedToSources\":true}");
    check(!pflow_gnome_restore_with_io(tmp, true, false, &io), "read-back mismatch returns false");
    check(access(tmp, F_OK) == 0, "backup file kept when read-back mismatches");

    /* 3. Alive PID skips recovery and keeps backup file. */
    gs = (fake_gs_t){ "[('ibus', 'pflow'), ('xkb', 'de')]", "[('ibus', 'pflow'), ('xkb', 'de')]", false, false, true };
    check(!pflow_gnome_restore_with_io(tmp, true, false, &io), "alive PID skips recovery");
    check(access(tmp, F_OK) == 0, "backup kept while owner alive");

    /* 4. Mid-take Super+Space layout switch to ('xkb','fr') is preserved while pflow is stripped! */
    gs = (fake_gs_t){ "[('ibus', 'pflow'), ('xkb', 'de'), ('xkb', 'fr')]", "[('xkb', 'fr'), ('ibus', 'pflow'), ('xkb', 'de')]", false, false, false };
    write_file_str(tmp, "{\"pid\":4242,\"startTime\":123,\"comm\":\"pflow\",\"sources\":\"[('xkb', 'de'), ('xkb', 'fr')]\",\"mruSources\":\"[('xkb', 'de'), ('xkb', 'fr')]\",\"savedActiveType\":\"xkb\",\"savedActiveId\":\"de\",\"addedToSources\":true}");
    check(pflow_gnome_restore_with_io(tmp, false, false, &io), "Super+Space restore succeeds");
    check(strcmp(gs.mru, "[('xkb', 'fr'), ('xkb', 'de')]") == 0 && strstr(gs.sources, "pflow") == NULL,
          "Super+Space user choice kept and pflow stripped");

    /* 5. Logout mid-take + user edits Settings to add ('xkb','es'): edit preserved, pflow stripped! */
    gs = (fake_gs_t){ "[('ibus', 'pflow'), ('xkb', 'de'), ('xkb', 'es')]", "[('ibus', 'pflow'), ('xkb', 'de')]", false, false, false };
    write_file_str(tmp, "{\"pid\":4242,\"startTime\":123,\"comm\":\"pflow\",\"sources\":\"[('xkb', 'de')]\",\"mruSources\":\"[('xkb', 'de')]\",\"savedActiveType\":\"xkb\",\"savedActiveId\":\"de\",\"addedToSources\":true}");
    check(pflow_gnome_restore_with_io(tmp, true, false, &io), "post-logout Settings edit restore succeeds");
    check(strstr(gs.sources, "('xkb', 'es')") != NULL && strstr(gs.sources, "pflow") == NULL &&
          strncmp(gs.mru, "[('xkb', 'de')", 14) == 0, "Settings edit preserved and saved active restored");

    /* 6. Uninstall without backup file still strips ('ibus','pflow') cleanly. */
    gs = (fake_gs_t){ "[('xkb', 'us'), ('ibus', 'pflow')]", "[('ibus', 'pflow'), ('xkb', 'us')]", false, false, false };
    check(pflow_gnome_restore_with_io(tmp, false, true, &io), "uninstall strip succeeds without backup");
    check(strcmp(gs.sources, "[('xkb', 'us')]") == 0 && strcmp(gs.mru, "[('xkb', 'us')]") == 0,
          "uninstall removes pflow from both sources and mru-sources");
    /* 7. begin_take reports sel:true when focused field has selection, and clears stale preedit. */
    pflow_ime_guard_t sg;
    pflow_ime_guard_init(&sg);
    sg.focused = true;
    sg.preedit_cap = true;
    sg.has_selection = true;
    sg.preedit_open = true;
    pflow_ime_actions_t sa;
    pflow_ime_guard_handle_frame(&sg, "{\"type\":\"begin_take\",\"nonce\":\"0123456789abcdef0123456789abcdef\"}", &sa);
    check(strstr(sa.reply, "\"ok\":true") != NULL && strstr(sa.reply, "\"sel\":true") != NULL, "begin_take ack carries sel:true when selected");
    check(sa.clear_preedit, "begin_take clears stale open preedit before starting new take");
    unlink(tmp);
}

static void test_commit_cut(void)
{
    char input[20001], joined[20001];
    memset(input, 'a', sizeof(input));
    input[sizeof(input)-1] = 0;
    check(pflow_commit_cut(input, 3000) == 3000, "exact packet");
    input[2800] = ' ';
    check(pflow_commit_cut(input, 3001) == 2801, "first space in window");
    input[2999] = ' ';
    check(pflow_commit_cut(input, 3001) == 3000, "last space preferred");
    input[2999] = input[2800] = 'a';
    input[2799] = ' ';
    check(pflow_commit_cut(input, 3001) == 3000, "space outside window");
    for (int i = 1; i <= 6; ++i)
        memcpy(input + 3000 * i - i, "\xf0\x9f\x8c\x99", 4);
    size_t at = 0;
    while (at < 20000) {
        size_t n = pflow_commit_cut(input + at, 20000 - at);
        check(n > 0 && n <= 3000 && n <= 20000 - at, "bounded progress");
        check(((unsigned char)input[at+n] & 0xc0) != 0x80, "whole character");
        memcpy(joined + at, input + at, n);
        at += n;
    }
    check(memcmp(input, joined, 20000) == 0, "exact rejoin");
}

int main(void)
{
    test_commit_cut();
    test_json_escape_and_parse();
    test_nonce_validation();
    test_boundary_chars_utf8();
    test_guard_happy_path_and_replay_refusal();
    test_guard_password_terminal_and_focus_switch_refusal();
    test_gnome_restore_single_rule();
    printf("ibus-pflow-tests: %d passed, 0 failed\n", g_pass);
    return 0;
}
