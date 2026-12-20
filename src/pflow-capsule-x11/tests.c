#include <assert.h>
#include <stdio.h>
#include "capsule_proto.h"

int main(void)
{
    capsule_state_t st;
    capsule_state_init(&st);
    assert(!st.visible);
    assert(st.phase == CAPSULE_IDLE);
    assert(st.style == CAPSULE_STYLE_WAVE);
    assert(st.stop_count == 4);

    assert(capsule_apply_command(&st, "SHOW"));
    assert(st.visible);

    assert(capsule_apply_command(&st, "STATE recording"));
    assert(st.phase == CAPSULE_RECORDING);

    assert(capsule_apply_command(&st, "STYLE lines"));
    assert(st.style == CAPSULE_STYLE_LINES);

    assert(capsule_apply_command(&st, "LEVEL 0.75"));
    assert(st.levels[CAPSULE_SAMPLES - 1] > 0.74 && st.levels[CAPSULE_SAMPLES - 1] < 0.76);

    assert(capsule_apply_command(&st, "LEVEL 9.99"));
    assert(st.levels[CAPSULE_SAMPLES - 1] == 1.0);

    assert(capsule_apply_command(&st, "PALETTE 4EE5B3 65BFFF"));
    assert(st.stop_count == 2);

    assert(capsule_apply_command(&st, "STATE processing"));
    assert(st.phase == CAPSULE_PROCESSING);

    assert(capsule_apply_command(&st, "HIDE"));
    assert(!st.visible);

    assert(!capsule_apply_command(&st, "BOGUS"));
    assert(!capsule_apply_command(&st, "PALETTE nothex"));

    int x = 0, y = 0;
    capsule_compute_position(1920, 1080, &x, &y);
    assert(x == (1920 - CAPSULE_W) / 2);
    assert(y == 1080 - CAPSULE_H - 28);

    assert(capsule_apply_command(&st, "QUIT"));
    assert(st.quit);

    printf("pflow-capsule-x11-tests: 12/12 passed\n");
    return 0;
}
