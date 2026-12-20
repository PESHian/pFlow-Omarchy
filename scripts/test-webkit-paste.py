"""Run only inside a disposable Hyprland test VM with WebKitGTK 4.1 and PyGObject."""
import os
import subprocess
import sys

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("WebKit2", "4.1")
from gi.repository import GLib, Gtk, WebKit2

if os.environ.get("PFLOW_DISPOSABLE_DESKTOP") != "1":
    sys.exit("Requires an isolated desktop. This test replaces the clipboard.")

window = Gtk.Window()
manager = WebKit2.UserContentManager()
manager.register_script_message_handler("result")
view = WebKit2.WebView.new_with_user_content_manager(manager)
window.add(view)
window.show_all()
window.present()
view.grab_focus()
passed = False


def receive(_, result):
    global passed
    state = result.get_js_value().to_string()
    if state == "ready" and window.is_active() and view.has_focus():
        helper.stdin.write(b"PASTE\n")
        helper.stdin.flush()
    else:
        passed = state == "pass"
        Gtk.main_quit()


manager.connect("script-message-received::result", receive)
with subprocess.Popen([sys.argv[1]], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as helper:
    try:
        assert helper.stdout.readline() == b"READY\n"
        helper.stdin.write(b"SET_SECRET 0 4\ntest")
        helper.stdin.flush()
        assert helper.stdout.readline().startswith(b"OK")
        view.load_html("""
            <textarea autofocus></textarea><script>
            const field = document.querySelector('textarea');
            const send = s => window.webkit.messageHandlers.result.postMessage(s);
            let pastes = 0;
            field.onpaste = () => ++pastes;
            field.focus();
            setTimeout(() => send('ready'), 500);
            setTimeout(() => send(pastes === 1 && field.value === 'test' ? 'pass' : 'fail'), 2000);
            </script>""", None)
        GLib.timeout_add_seconds(10, Gtk.main_quit)
        Gtk.main()
    finally:
        helper.terminate()
if not passed:
    sys.exit("Expected one WebKitGTK paste and exact field contents")
