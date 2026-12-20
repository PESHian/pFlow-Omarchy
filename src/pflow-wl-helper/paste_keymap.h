#pragma once

/* Minimal valid XKB keymap covering Left Control (evdev 29 -> XKB 37) and V (evdev 47 -> XKB 55). */
static const char kMinimalKeymap[] =
    "xkb_keymap {\n"
    "  xkb_keycodes \"pflow\" {\n"
    "    minimum = 8;\n"
    "    maximum = 255;\n"
    "    <LCTL> = 37;\n"
    /* WebKitGTK misses Ctrl+V if V is the highest defined keycode. No extra key is sent. */
    "    <RCTL> = 105;\n"
    "    <AB04> = 55;\n"
    "  };\n"
    "  xkb_types \"pflow\" {\n"
    "    type \"ONE_LEVEL\" { modifiers = none; level_name[Level1] = \"Any\"; };\n"
    "  };\n"
    "  xkb_compatibility \"pflow\" {\n"
    "    interpret Any+AnyOf(all) { action = SetMods(modifiers=modMapMods,clearLocks); };\n"
    "  };\n"
    "  xkb_symbols \"pflow\" {\n"
    "    key <LCTL> { [ Control_L ] };\n"
    "    key <AB04> { [ v ] };\n"
    "    modifier_map Control { <LCTL> };\n"
    "  };\n"
    "};\n";
