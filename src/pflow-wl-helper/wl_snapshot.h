#ifndef PFLOW_WL_SNAPSHOT_H
#define PFLOW_WL_SNAPSHOT_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#define MAX_MIME_ITEMS  32
#define MAX_ITEM_BYTES  (16u * 1024u * 1024u)
#define MAX_TOTAL_BYTES (32u * 1024u * 1024u)

typedef struct {
    char *mime;
    uint8_t *data;
    size_t len;
} mime_item_t;

typedef bool (*wl_mime_read_fn)(void *ctx, const char *mime, uint8_t **out_data, size_t *out_len);

static inline void wl_free_items_array(mime_item_t *items, int count)
{
    if (!items) return;
    for (int i = 0; i < count; i++) {
        free(items[i].mime);
        free(items[i].data);
        items[i].mime = NULL;
        items[i].data = NULL;
        items[i].len = 0;
    }
}

/* Reads every offered MIME type into out_items. Fails closed and frees partial allocations
   if any type fails, exceeds item/total limits, or overflows MAX_MIME_ITEMS. */
static inline bool wl_snapshot_collect(
    char *const *mimes,
    int mime_count,
    bool overflowed,
    wl_mime_read_fn read_fn,
    void *ctx,
    mime_item_t *out_items,
    int *out_count)
{
    *out_count = 0;
    if (overflowed || mime_count < 0 || mime_count > MAX_MIME_ITEMS) {
        return false;
    }

    int count = 0;
    size_t total = 0;
    for (int i = 0; i < mime_count; i++) {
        if (!mimes[i]) {
            wl_free_items_array(out_items, count);
            return false;
        }
        uint8_t *data = NULL;
        size_t len = 0;
        if (!read_fn(ctx, mimes[i], &data, &len)) {
            free(data);
            wl_free_items_array(out_items, count);
            return false;
        }
        if (len > MAX_ITEM_BYTES || len > MAX_TOTAL_BYTES - total) {
            free(data);
            wl_free_items_array(out_items, count);
            return false;
        }
        char *dup = strdup(mimes[i]);
        if (!dup) {
            free(data);
            wl_free_items_array(out_items, count);
            return false;
        }
        out_items[count].mime = dup;
        out_items[count].data = data;
        out_items[count].len = len;
        count++;
        total += len;
    }

    *out_count = count;
    return true;
}

#endif
