#!/usr/bin/env python3
"""Linux-specific remote-viewers.json checks (shared product and schema checks live in core/pflow)."""

import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_FIXTURE = ROOT / "core/pflow/fixtures/remote-viewers.json"

LINUX_PRODUCTS = set("""vmware vmrc virtualbox qemu boxes virtManager virtViewer realVNC tigerVNC
anyDesk teamViewer rustDesk parsec citrix remmina krdc gnomeConnections freeRDP vinagre gtkVNC rdesktop
horizon noMachine splashtop wlroots sway hyprland weston xephyr xnest kwin niri mutter""".split())

REQUIRED_LINUX_ENTRIES = {
    "xephyr": ({"Xephyr"}, {"Xephyr"}),
    "xnest": ({"Xnest"}, {"Xnest"}),
    "kwin": ({"kwin_wayland"}, {"kwin_wayland"}),
    "niri": ({"niri"}, {"niri"}),
    "mutter": ({"mutter-devkit", "org.gnome.Mutter.Devkit"}, {"mutter-devkit", "org.gnome.Mutter.Devkit"}),
    "wlroots": ({"wlroots"}, {"wlroots"}),
    "sway": ({"sway"}, {"sway"}),
    "hyprland": ({"Hyprland", "org.hyprland.Hyprland"}, {"Hyprland", "org.hyprland.Hyprland"}),
    "weston": ({"weston", "org.freedesktop.weston"}, {"weston", "org.freedesktop.weston"}),
    "boxes": ({"org.gnome.Boxes", "gnome-boxes"}, set()),
    "virtManager": ({"virt-manager", "org.virt_manager.virt-manager"}, {"Virtual Machine Manager"}),
    "virtViewer": ({"virt-viewer", "remote-viewer", "org.virt_manager.virt-viewer"}, {"Virt-viewer", "Remote-viewer"}),
    "remmina": ({"org.remmina.Remmina", "remmina"}, {"Remmina"}),
    "krdc": ({"org.kde.krdc", "krdc"}, {"KRDC"}),
    "qemu": ({"qemu-system-x86_64", "qemu-system-aarch64", "QEMU", "qemu-kvm"}, {"Qemu"}),
    "freeRDP": ({"xfreerdp", "wlfreerdp"}, {"xfreerdp", "wlfreerdp"}),
    "anyDesk": ({"anydesk", "com.anydesk.Anydesk"}, set()),
    "teamViewer": ({"TeamViewer", "TeamViewerQS", "TeamViewerHost"}, set()),
    "rustDesk": ({"rustdesk", "com.rustdesk.RustDesk"}, set()),
    "noMachine": ({"nxplayer"}, {"Nxplayer"}),
}

MIN_PREFIX_LENGTH = 6
LINUX_PREFIXES = ("qemu-system-",)

LINUX_ORDINARY_APPS = (
    "firefox", "chromium", "code", "kitty", "alacritty", "foot",
    "gnome-text-editor", "libreoffice", "obsidian", "slack",
)
LINUX_ORDINARY_IDS = (
    "org.mozilla.firefox", "org.gnome.TextEditor", "com.slack.Slack",
    "soffice", "soffice.bin", "footclient", "ghostty", "com.mitchellh.ghostty",
    "swaync", "weston-terminal", "BoxesEditor", "chrome", "google-chrome",
)


def validate(fixture_path: Path):
    if not fixture_path.is_file():
        raise AssertionError(f"Missing remote-viewers fixture: {fixture_path}")
    rows = json.loads(fixture_path.read_text(encoding="utf-8"))

    missing = LINUX_PRODUCTS - rows.keys()
    if missing:
        raise AssertionError(f"Missing Linux products: {sorted(missing)}")

    ordinary_names = {app.lower() for app in LINUX_ORDINARY_APPS}
    ordinary_all = ordinary_names | {app.lower() for app in LINUX_ORDINARY_IDS}

    for name in sorted(LINUX_PRODUCTS):
        linux = rows[name]["linux"]
        if not (linux["appIds"] or linux["classes"]):
            raise AssertionError(f"{name}: missing linux appIds or classes")

    for name, (req_app_ids, req_classes) in REQUIRED_LINUX_ENTRIES.items():
        linux = rows[name]["linux"]
        if not (req_app_ids <= set(linux["appIds"])):
            raise AssertionError(f"{name}.linux.appIds missing {sorted(req_app_ids - set(linux['appIds']))}")
        if not (req_classes <= set(linux["classes"])):
            raise AssertionError(f"{name}.linux.classes missing {sorted(req_classes - set(linux['classes']))}")

    for name, row in rows.items():
        for field in ("appIds", "classes"):
            for value in row["linux"][field]:
                lower = value.lower()
                if lower in ordinary_all or lower.rsplit(".", 1)[-1] in ordinary_names:
                    raise AssertionError(f"{name}.linux.{field}: collides with ordinary app {value!r}")
        for field in ("processes", "classes"):
            for value in row["windows"][field]:
                if value.lower() in ordinary_all:
                    raise AssertionError(f"{name}.windows.{field}: collides with ordinary app {value!r}")
        for prefix in row["windows"]["processPrefixes"]:
            lower = prefix.lower()
            for app in ordinary_all:
                if app.startswith(lower):
                    raise AssertionError(f"{name}.windows.processPrefixes: {prefix!r} matches ordinary app {app!r}")

    for prefix in LINUX_PREFIXES:
        if len(prefix) < MIN_PREFIX_LENGTH:
            raise AssertionError(f"Linux prefix too short: {prefix!r}")
        for app in ordinary_all:
            if app.startswith(prefix.lower()):
                raise AssertionError(f"Linux prefix {prefix!r} matches ordinary app {app!r}")


def find_dotnet():
    for candidate in (
        os.environ.get("DOTNET"),
        os.environ.get("DOTNET_HOST_PATH"),
        shutil.which("dotnet"),
        str(Path.home() / ".cache/pflow-windows-tools/dotnet/dotnet"),
    ):
        if candidate and Path(candidate).is_file():
            return candidate
    raise AssertionError("dotnet not found to test PFlow.Linux.csproj ValidateRemoteViewers")


class LinuxRemoteViewersShapeTest(unittest.TestCase):
    def test_shared_fixture(self):
        validate(DEFAULT_FIXTURE)

    def test_mstsc_removal_fails_linux_build(self):
        dotnet = find_dotnet()
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            for rel in (
                "src/PFlow.Linux/PFlow.Linux.csproj",
                "scripts/check-remote-viewers.py",
                "core/pflow/fixtures/remote-viewers.json",
                "core/pflow/scripts/tests/test_remote_viewers.py",
            ):
                dst = root / rel
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(ROOT / rel, dst)

            csproj = root / "src/PFlow.Linux/PFlow.Linux.csproj"
            ok = subprocess.run([dotnet, "msbuild", str(csproj), "-t:ValidateRemoteViewers", "-nologo"],
                                capture_output=True, text=True)
            self.assertEqual(ok.returncode, 0, ok.stdout + ok.stderr)

            fixture = root / "core/pflow/fixtures/remote-viewers.json"
            compact = json.dumps(json.loads(fixture.read_text(encoding="utf-8")), separators=(",", ":"))
            data = json.loads(compact)
            data["windowsApp"]["windows"]["processes"].remove("mstsc")
            fixture.write_text(json.dumps(data, separators=(",", ":")), encoding="utf-8")

            bad = subprocess.run([dotnet, "msbuild", str(csproj), "-t:ValidateRemoteViewers", "-nologo"],
                                 capture_output=True, text=True)
            output = bad.stdout + bad.stderr
            self.assertNotEqual(bad.returncode, 0, output)
            self.assertIn("windowsApp", output)

            # Compact valid JSON without removing mstsc still fails the pinned SHA-256 check.
            fixture.write_text(compact, encoding="utf-8")
            unpinned = subprocess.run([dotnet, "msbuild", str(csproj), "-t:ValidateRemoteViewers", "-nologo"],
                                      capture_output=True, text=True)
            self.assertNotEqual(unpinned.returncode, 0, unpinned.stdout + unpinned.stderr)
            self.assertIn("SHA-256 mismatch", unpinned.stdout + unpinned.stderr)


if __name__ == "__main__":
    if len(sys.argv) > 1 and not sys.argv[1].startswith("-"):
        validate(Path(sys.argv[1]))
    else:
        unittest.main()
