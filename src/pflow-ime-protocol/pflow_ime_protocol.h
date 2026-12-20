#ifndef PFLOW_IME_PROTOCOL_H
#define PFLOW_IME_PROTOCOL_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define PFLOW_IME_MAX_NONCE 65
#define PFLOW_IME_MAX_TEXT 65536
#define PFLOW_IME_MAX_REPLY 512

typedef struct {
    bool focused;
    bool is_password;
    bool is_terminal;
    bool preedit_cap;
    bool has_selection;
    bool other_composing;
    bool active_take;
    char active_nonce[PFLOW_IME_MAX_NONCE];
    uint64_t focus_gen;
    bool preedit_open;
    bool live_stopped;
    bool ended_by_app;
    uint32_t preedit_seq;
    uint32_t preedit_chars;
    uint32_t trigger_key;
} pflow_ime_guard_t;

typedef struct {
    bool commit_text;
    bool update_preedit;
    bool clear_preedit;
    char text[PFLOW_IME_MAX_TEXT];
    char reply[PFLOW_IME_MAX_REPLY];
} pflow_ime_actions_t;

void pflow_ime_guard_init(pflow_ime_guard_t *guard);

/* Returns true if an active take was aborted by focus/target change. */
bool pflow_ime_guard_on_focus_changed(
    pflow_ime_guard_t *guard,
    bool focused,
    bool is_password,
    bool is_terminal,
    bool target_switched);

/* Marks active composition ended by user key or app reset/focus-out; writes word-free event JSON if open. */
size_t pflow_ime_guard_on_composition_ended(
    pflow_ime_guard_t *guard,
    const char *reason,
    bool mark_leftover,
    char *out_event,
    size_t out_cap);

void pflow_ime_guard_handle_frame(
    pflow_ime_guard_t *guard,
    const char *line,
    pflow_ime_actions_t *out);

bool pflow_ime_is_valid_nonce(const char *nonce);

bool pflow_ime_json_get_string(
    const char *json,
    const char *key,
    char *out,
    size_t out_cap);

bool pflow_ime_json_get_uint64(
    const char *json,
    const char *key,
    uint64_t *out);

size_t pflow_ime_json_escape(
    const char *input,
    char *out,
    size_t out_cap);

size_t pflow_ime_make_hello(const char *engine, char *out, size_t out_cap);

size_t pflow_ime_make_ack(
    const char *nonce,
    bool ok,
    const char *reason,
    char *out,
    size_t out_cap);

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
    size_t out_cap);

/* Extracts single UTF-8 codepoints immediately before and after cursor_chars. */
void pflow_ime_extract_boundary_chars(
    const char *utf8_text,
    uint32_t cursor_chars,
    char *left_out,
    size_t left_cap,
    char *right_out,
    size_t right_cap);

#ifdef __cplusplus
}
#endif

#endif
