using PFlow.Linux.Input;
using System.Text.Json;
using System.Text.RegularExpressions;
using PFlow.Core;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;

namespace PFlow.Linux.Tests;

static partial class ConsistencyTests
{
    static async Task TestSharedSpeechAsync(Action<string, bool, string?> check)
    {
        static JsonElement Table(string name) => JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".json")));
        var cases = Table("listener-notes").GetProperty("cases");
        var tone = Enumerable.Range(0, 16000).Select(i => (short)(6000 * Math.Sin(i * Math.PI / 40))).ToArray();
        int index = 0;
        foreach (var row in cases.EnumerateArray()) {
            string raw = row.GetProperty("raw").GetString()!, expected = row.GetProperty("text").GetString()!;
            var prefs = new Preferences {
                SpeechListener = "whisper", Cleanup = false, Paragraphs = false,
                DictionaryTerms = row.TryGetProperty("dictionary", out var terms) ? terms.Deserialize<List<string>>()! : [],
                DictionaryReplacements = row.TryGetProperty("replacements", out var repl)
                    ? repl.Deserialize<List<DictionaryEntry>>(JsonSerializerOptions.Web)! : []
            };
            using var live = new LinuxLiveRecognizer(1, (_, _, _, _) => throw new Exception(), "en", _ => {}, preferences: prefs);
            live.Session.Append(tone);
            var request = live.Session.Next()!;
            var draft = live.Session.Complete(request, [new(0, 500, raw, 0)])!.Text;
            check($"Shared live note {++index}", draft == expected, null);
            string answer = raw;
            using var speech = new LinuxSpeechManager(_ => throw new Exception(),
                (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => answer)), "X64");
            var final = await speech.TranscribeAsync(new float[16000], prefs, default);
            // Run the clean reference through the same spelling and paragraph rules.
            answer = expected;
            var reference = await speech.TranscribeAsync(new float[16000], prefs, default);
            check($"Shared final note {index}", final.Text == reference.Text &&
                (final.Text.Length == 0) == (expected.Length == 0), null);
        }
        check("All shared note cases", index == 38, null);
        var table = Table("listeners");
        ListenerPack[] packs = [ListenerPack.Base, ListenerPack.Small, ListenerPack.Parakeet];
        var rows = table.GetProperty("rows");
        check("Listener count", rows.GetArrayLength() == packs.Length, null);
        foreach (var row in rows.EnumerateArray()) {
            var pack = packs.Single(p => p.Id == row.GetProperty("id").GetString());
            check("Listener " + pack.Id, pack.Name == row.GetProperty("name").GetString() &&
                pack.Bytes == row.GetProperty("bytes").GetInt64(), null);
        }
        var first = table.GetProperty("firstChoice");
        foreach (string kind in new[] { "new", "existingWithoutChoice" }) {
            var root = Directory.CreateTempSubdirectory();
            try {
                if (kind != "new") File.WriteAllText(Path.Combine(root.FullName, "settings.json"), "{}");
                check("Listener default " + kind, LinuxSettingsStore.Open(root.FullName).Preferences.SpeechListener ==
                    first.GetProperty(kind).GetString(), null);
            } finally { root.Delete(true); }
        }
        foreach (var item in table.GetProperty("startup").EnumerateArray().Concat(table.GetProperty("order").EnumerateArray())) {
            var root = Directory.CreateTempSubdirectory();
            try {
                var store = LinuxSettingsStore.Open(root.FullName);
                var files = new ListenerFiles(Path.Combine(root.FullName, "models"), root.FullName, Path.Combine(root.FullName, "shared"));
                using var manager = new LinuxSpeechManager(
                    _ => Task.FromResult<IParakeetEngine>(new Program.FakeParakeet(_ => "")),
                    (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")), "X64",
                    startBase: _ => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")));
                var session = new ListenerSession(store, files, manager, action => action(), () => throw new Exception(), default);
                bool supported = item.GetProperty("supported").GetBoolean();
                if (item.TryGetProperty("language", out var lang)) {
                    store.Preferences.Language = lang.GetString()!;
                    check("Listener display order " + lang, (session.Recommended == ListenerPack.Parakeet) == supported &&
                        session.DisplayOrder.Select(p => p.Id).SequenceEqual(item.GetProperty("rows").Deserialize<string[]>()!), null);
                    continue;
                }
                store.Preferences.Language = supported ? "en" : "zh";
                store.Preferences.SpeechListener = item.GetProperty("saved").GetString()!;
                foreach (var id in item.GetProperty("installed").Deserialize<string[]>()!) {
                    var pack = packs.Single(p => p.Id == id);
                    var dir = Directory.CreateDirectory(files.Account.Folder(pack));
                    foreach (var file in pack.Files) {
                        using var f = File.Create(Path.Combine(dir.FullName, file.FileName));
                        f.SetLength(file.Bytes);
                    }
                }
                await session.Scan();
                check("Shared startup " + store.Preferences.SpeechListener,
                    session.Active?.Id == item.GetProperty("active").GetString(), session.Active?.Id);
            } finally { root.Delete(true); }
        }
        foreach (var row in table.GetProperty("fallback").EnumerateArray()) {
            var calls = new List<string>();
            using var speech = new LinuxSpeechManager(_ => { calls.Add("parakeet"); throw new IOException(); },
                (_, _) => {
                    if (!row.GetProperty("smallReady").GetBoolean()) throw new FileNotFoundException();
                    calls.Add("whisper"); return Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => ""));
                }, "X64", startBase: _ => {
                    calls.Add("base"); return Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => ""));
                });
            await speech.TranscribeAsync(new float[16000], new Preferences { SpeechListener = row.GetProperty("selected").GetString()! }, default);
            check("Shared fallback " + row.GetProperty("selected"), calls.SequenceEqual(row.GetProperty("order").Deserialize<string[]>()!), null);
        }
        CheckListenerWords(table, check);
        CheckLinuxSettingsContract(Table("settings"), check);
    }

    static void CheckListenerWords(JsonElement table, Action<string, bool, string?> check,
        [System.Runtime.CompilerServices.CallerFilePath] string file = "")
    {
        string root = Path.Combine(Path.GetDirectoryName(file)!, "../../src/PFlow.Linux");
        string app = File.ReadAllText(Path.Combine(root, "UI/PFlowLinuxApp.cs"));
        check("Settings subscribes to listener damage", app.Contains("BindDamage(speechManager, listeners, PostUi)"), null);
        check("Desktop sends the empty-answer notice", app.Contains("BindSpeech(dictationLoop, PostUi") &&
            app.Contains("gtkApp?.SendNotification(\"pflow-no-speech\", Gio.Notification.New(message))"), null);
        string ui = File.ReadAllText(Path.Combine(root, "UI/SettingsWindow.cs"));
        string listenerUi = ui[ui.IndexOf("void ListenerList(", StringComparison.Ordinal)..ui.IndexOf("Gtk.Widget BuildGeneralSection(", StringComparison.Ordinal)];
        string source = listenerUi + File.ReadAllText(Path.Combine(root, "Speech/ListenerSession.cs"));
        static string Shape(string s) => Regex.Replace(s.Trim(), @"\{[^}]+\}", "{}");
        var lines = Regex.Matches(source, "\"([^\"\n]+)\"").Select(m => Shape(m.Groups[1].Value)).ToHashSet();
        lines.ExceptWith(["offer-listeners"]);
        lines.Add(ListenerStore.Stopped);
        string[] package = ["Reinstall pFlow to add Whisper Base.", "No listener is ready. Reinstall pFlow.",
            "Couldn’t keep {}. Download it again below."];
        lines.ExceptWith(package);
        var shared = table.GetProperty("labels").Deserialize<string[]>()!
            .Concat(table.GetProperty("accessibleNames").Deserialize<string[]>()!)
            .Concat(table.GetProperty("messages").Deserialize<string[]>()!)
            .Concat(table.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("description").GetString()!))
            .Select(Shape).ToHashSet();
        shared.ExceptWith(["Listeners work now. Free up space to keep them after updates.",
            "Try again: keep listeners after updates",
            "Not available on this PC.", "Not available on this PC. Download paused.",
            "Run pFlow Setup to add Whisper Base.", "No listener is ready. Run pFlow Setup again.",
            "pFlow is getting a listener ready. Try the update again when it is done."]);
        check("Linux listener words and accessible names match shared table in both directions", lines.SetEquals(shared),
            string.Join(" / ", lines.Except(shared).Concat(shared.Except(lines))));

        var actionPairs = Regex.Matches(listenerUi, "MakeListenerAction\\(\"([^\"]+)\",\\s*\\$\"([^\"]+)\"")
            .Concat(Regex.Matches(listenerUi, "\"([^\"]+)\"\\s*=>\\s*\\$\"([^\"]+)\""))
            .Select(m => (Visible: m.Groups[1].Value, Accessible: Shape(m.Groups[2].Value))).ToList();
        check("Every Linux listener button has an accessible name that starts with its text and names the listener",
            actionPairs.Count == 9 && actionPairs.Select(p => p.Visible).Distinct().Count() == 8 && actionPairs.All(p =>
                p.Accessible.StartsWith(p.Visible, StringComparison.Ordinal) &&
                p.Accessible.Contains("{}", StringComparison.Ordinal)),
            $"pairs={actionPairs.Count}");
    }

    static void CheckLinuxSettingsContract(JsonElement settings, Action<string, bool, string?> check,
        [System.Runtime.CompilerServices.CallerFilePath] string file = "")
    {
        var copy = SettingsCopy.Shared;
        static int Words(string s) => s.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;

        var sections = settings.GetProperty("sections");
        check("Linux SettingsCopy sections match shared/settings.json",
            copy.Sections.Appearance == sections.GetProperty("appearance").GetString() &&
            copy.Sections.Shortcut == sections.GetProperty("shortcut").GetString() &&
            copy.Sections.LiveText == sections.GetProperty("liveText").GetString() &&
            copy.Sections.Dictation == sections.GetProperty("dictation").GetString() &&
            copy.Sections.Speech == sections.GetProperty("speech").GetString() &&
            copy.Sections.General == sections.GetProperty("general").GetString() &&
            copy.Sections.Updates == sections.GetProperty("updates").GetString() &&
            copy.Sections.Troubleshooting == sections.GetProperty("troubleshooting").GetString() &&
            copy.Sections.Privacy == sections.GetProperty("privacy").GetString(), null);

        var switches = new[] {
            copy.Switches.Live, copy.Switches.Clipboard, copy.Switches.Sounds,
            copy.Switches.Paragraphs, copy.Switches.Cleanup, copy.Switches.Login, copy.Switches.Log
        };
        check("Every Linux switch line states On and Off",
            switches.All(s => s.Line.Contains("On:", StringComparison.Ordinal) && s.Line.Contains("Off:", StringComparison.Ordinal)), null);

        string root = Path.Combine(Path.GetDirectoryName(file)!, "../../src/PFlow.Linux");
        string ui = File.ReadAllText(Path.Combine(root, "UI/SettingsWindow.cs"));
        string appearance = ui[ui.IndexOf("BuildAppearanceSection(", StringComparison.Ordinal)..ui.IndexOf("BuildShortcutSection(", StringComparison.Ordinal)];
        check("Appearance card has no muted subtitle or help line",
            !appearance.Contains("MakeMutedLabel", StringComparison.Ordinal) &&
            !appearance.Contains("pflow-muted", StringComparison.Ordinal), null);

        var limits = copy.WordLimits;
        int pagesWords = Words(copy.Pages.Templates.Subtitle(null))
            + Words(copy.Pages.Statistics.Subtitle) + Words(copy.Pages.History.Subtitle) + Words(copy.Pages.Dictionary.Subtitle);
        int shortcutWords = Words(copy.Shortcut.Help.Replace("{key}", "Right Ctrl")) + Words(copy.Shortcut.UseAnotherKeyDetail);
        int liveWords = Words(copy.Switches.Live.Line);
        int dictationWords = Words(copy.Switches.Clipboard.Line) + Words(copy.Switches.Sounds.Line)
            + Words(copy.Switches.Paragraphs.Line) + Words(copy.Switches.Cleanup.Line);
        int generalWords = Words(copy.Switches.Login.Line);
        int troubleshootingWords = Words(copy.Switches.Log.Line);
        int saveDetailWords = Words(copy.Troubleshooting.SaveDetail);
        int privacyWords = Words(copy.Privacy.Offline);

        check("Linux per-card word counts stay within shared limits",
            pagesWords <= limits.PagesSubtitles &&
            shortcutWords <= limits.ShortcutHelp &&
            liveWords <= limits.LiveTextHelp &&
            dictationWords <= limits.DictationHelp &&
            generalWords <= limits.GeneralHelp &&
            troubleshootingWords <= limits.TroubleshootingHelp &&
            saveDetailWords <= 8 &&
            privacyWords <= limits.PrivacyHelp,
            $"pages={pagesWords}/{limits.PagesSubtitles} shortcut={shortcutWords}/{limits.ShortcutHelp} live={liveWords}/{limits.LiveTextHelp} dictation={dictationWords}/{limits.DictationHelp} general={generalWords}/{limits.GeneralHelp} log={troubleshootingWords}/{limits.TroubleshootingHelp} save={saveDetailWords}/8 privacy={privacyWords}/{limits.PrivacyHelp}");

        check("Linux Privacy card discloses failed-recording retention",
            copy.Privacy.Offline.StartsWith(
                "Recordings are deleted after processing. If pFlow can't turn one into words, it keeps it so you can try again, until you delete it or quit pFlow.",
                StringComparison.Ordinal), null);

        check("Removed wordy Linux Settings lines stay removed",
            !ui.Contains("Colors follow you", StringComparison.Ordinal) &&
            !ui.Contains("Processing time", StringComparison.Ordinal) &&
            !ui.Contains("system default input", StringComparison.Ordinal) &&
            !ui.Contains("Double-tap within 300", StringComparison.Ordinal) &&
            !ui.Contains("Open History to browse", StringComparison.Ordinal), null);
    }
}
