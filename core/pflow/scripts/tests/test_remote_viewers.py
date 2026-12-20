import json
from pathlib import Path
import unittest

FIXTURE = Path(__file__).resolve().parents[2] / "fixtures/remote-viewers.json"
PLATFORMS = {"mac", "windows", "linux"}
PRODUCTS = set("""utm tart parallels vmware virtualbox hyperv qemu boxes virtManager virtViewer
vmrc tightVNC screens gnomeConnections vinagre gtkVNC rdesktop windowsApp screenSharing realVNC tigerVNC jumpDesktop royalTSX anyDesk teamViewer rustDesk
parsec chromeRemoteDesktop citrix remmina krdc freeRDP wlroots sway hyprland weston xephyr xnest kwin niri mutter horizon noMachine
splashtop virtualBuddy""".split())


MAC_PRODUCTS = set("""utm tart parallels vmware vmrc virtualbox windowsApp screenSharing realVNC tigerVNC
screens jumpDesktop royalTSX anyDesk teamViewer rustDesk parsec citrix horizon noMachine splashtop virtualBuddy""".split())


WINDOWS_PRODUCTS = set("""vmware vmrc virtualbox hyperv qemu virtViewer windowsApp realVNC tigerVNC
tightVNC jumpDesktop royalTSX anyDesk teamViewer rustDesk parsec citrix freeRDP horizon noMachine splashtop""".split())

MIN_PREFIX_LENGTH = 6
ORDINARY_APPS = (
    "chrome", "msedge", "firefox", "Code", "WINWORD", "soffice",
    "notepad", "WindowsTerminal", "explorer", "slack", "Teams", "Outlook",
)
MAC_ORDINARY_BUNDLES = (
    "com.google.Chrome", "com.microsoft.edgemac", "org.mozilla.firefox", "com.microsoft.VSCode",
    "com.microsoft.Word", "org.libreoffice.script", "com.apple.TextEdit", "com.apple.Terminal",
    "com.apple.finder", "com.tinyspeck.slackmacgap", "com.microsoft.teams2", "com.microsoft.Outlook",
)


def unique_keys(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError("Duplicate viewer list key")
    return obj


class RemoteViewers(unittest.TestCase):
    def test_products(self):
        rows = json.loads(FIXTURE.read_text(encoding="utf-8"), object_pairs_hook=unique_keys)
        self.assertTrue(PRODUCTS <= rows.keys(), PRODUCTS - rows.keys())
        for name, row in rows.items():
            with self.subTest(product=name):
                self.assertEqual(set(row), PLATFORMS)
                if name in MAC_PRODUCTS:
                    self.assertTrue(row["mac"]["bundleIds"])
                if name in WINDOWS_PRODUCTS:
                    self.assertTrue(row["windows"]["processes"] or row["windows"]["processPrefixes"])
                for platform, spec in row.items():
                    fields = {"mac": {"bundleIds"}, "windows": {"processes", "classes", "processPrefixes"},
                              "linux": {"appIds", "classes"}}[platform]
                    self.assertIsInstance(spec, dict)
                    self.assertEqual(set(spec) - {"reason"}, fields)
                    for field in fields:
                        self.assertIsInstance(spec[field], list)
                        for value in spec[field]:
                            self.assertIsInstance(value, str)
                            if field in ("processes", "processPrefixes"):
                                self.assertFalse(value.lower().endswith(".exe"))
                            if field == "processPrefixes":
                                self.assertGreaterEqual(len(value), MIN_PREFIX_LENGTH)
                            self.assertTrue(value.strip() and value == value.strip() and "*" not in value)
                    if any(spec[f] for f in fields):
                        self.assertNotIn("reason", spec)
                    else:
                        self.assertIsInstance(spec.get("reason"), str)
                        self.assertTrue(spec["reason"].strip())

    def test_versioned_viewer(self):
        rows = json.loads(FIXTURE.read_text(encoding="utf-8"))
        self.assertIn("qemu-system-", rows["qemu"]["windows"]["processPrefixes"])
        self.assertIn("VNC-Viewer-", rows["realVNC"]["windows"]["processPrefixes"])
        self.assertIn("rustdesk-", rows["rustDesk"]["windows"]["processPrefixes"])
        self.assertTrue({"vncviewer-", "vncviewer64-"} <= set(rows["tigerVNC"]["windows"]["processPrefixes"]))

    def test_ordinary_apps_never_match(self):
        rows = json.loads(FIXTURE.read_text(encoding="utf-8"))
        ordinary = [app.lower() for app in ORDINARY_APPS]
        mac_ordinary = {bundle.lower() for bundle in MAC_ORDINARY_BUNDLES} | set(ordinary)
        for name, row in rows.items():
            for bundle in row["mac"]["bundleIds"]:
                lower = bundle.lower()
                self.assertNotIn(lower, mac_ordinary, (name, "mac", bundle))
                self.assertNotIn(lower.rsplit(".", 1)[-1], ordinary, (name, "mac", bundle))
            windows = row["windows"]
            for field in ("processes", "classes"):
                for value in windows[field]:
                    self.assertNotIn(value.lower(), ordinary, (name, "windows", field, value))
            for prefix in windows["processPrefixes"]:
                lower = prefix.lower()
                for app in ordinary:
                    self.assertFalse(app.startswith(lower), (name, "windows", "processPrefixes", prefix, app))
            linux = row["linux"]
            for field in ("appIds", "classes"):
                for value in linux[field]:
                    lower = value.lower()
                    self.assertNotIn(lower, ordinary, (name, "linux", field, value))
                    self.assertNotIn(lower.rsplit(".", 1)[-1], ordinary, (name, "linux", field, value))

    def test_windows_hosts(self):
        rows = json.loads(FIXTURE.read_text(encoding="utf-8"))
        for name, required in {
            "windowsApp": {"mstsc", "msrdc", "Windows365"}, "citrix": {"wfica32", "CDViewer"},
            "vmware": {"vmware", "vmplayer", "vmware-vmx"}, "virtViewer": {"virt-viewer", "remote-viewer"},
            "horizon": {"vmware-view", "horizon-client"}, "freeRDP": {"wfreerdp", "sdl3-freerdp"},
        }.items():
            self.assertTrue(required <= set(rows[name]["windows"]["processes"]), name)
        self.assertIn("TscShellContainerClass", rows["windowsApp"]["windows"]["classes"])


if __name__ == "__main__":
    unittest.main()
