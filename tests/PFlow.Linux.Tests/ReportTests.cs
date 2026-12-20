using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Speech;
using PFlow.Linux.Insertion;
using PFlow.Linux.Input;
using PFlow.Linux.UI;
using PFlow.Windows;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
internal static class ReportTests
{
    [DllImport("libgobject-2.0.so.0")]
    static extern void g_signal_emit_by_name(IntPtr instance, string name);

    internal static void Editor(Action<string, bool, string?> check)
    {
        Gtk.Module.Initialize();
        DictationTemplate? saved = null;
        bool canceled = false;
        var editor = SettingsWindow.BuildReportEditor(null, t => { saved = t; return true; }, () => canceled = true);
        static IEnumerable<Gtk.Widget> Widgets(Gtk.Widget root)
        {
            for (var w = root.GetFirstChild(); w != null; w = w.GetNextSibling()) {
                yield return w;
                foreach (var descendant in Widgets(w)) yield return descendant;
            }
        }
        void Click(string label) => g_signal_emit_by_name(Widgets(editor).OfType<Gtk.Button>()
            .Single(b => b.GetLabel() == label).Handle.DangerousGetHandle(), "clicked");
        Click("Save");
        check("Empty report is not saved", saved == null, null);
        Widgets(editor).OfType<Gtk.Entry>().Single().SetText("Garden");
        Click("Add example");
        var scrolls = Widgets(editor).OfType<Gtk.ScrolledWindow>().ToList();
        var fields = Widgets(editor).OfType<Gtk.TextView>().ToList();
        string baseCss = LinuxTheme.LoadBaseCss();
        string darkCss = LinuxTheme.BuildCss(new Preferences { Theme = "dark" }, false, baseCss);
        string lightCss = LinuxTheme.BuildCss(new Preferences { Theme = "light" }, true, baseCss);
        check("Template editor multiline boxes share visible border framing with Name entry in both themes",
            scrolls.Count == fields.Count && scrolls.Count == 4
            && scrolls.All(s => s.HasCssClass("pflow-text-field"))
            && darkCss.Contains(".pflow-window scrolledwindow.pflow-text-field")
            && darkCss.Contains("border: 1px solid @pflow_border;")
            && lightCss.Contains(".pflow-window scrolledwindow.pflow-text-field")
            && lightCss.Contains("border: 1px solid @pflow_border;"), null);
        string[] values = ["Daily log\nPlant notes", "List the flowers.", "Violets.", "Roses."];
        for (int i = 0; i < fields.Count; i++) fields[i].GetBuffer().SetText(values[i], -1);
        Click("Save");
        check("New report retains examples and spoken names", saved is { Name: "Garden", Prompt: "List the flowers." }
            && saved.Examples.SequenceEqual(["Violets.", "Roses."]) && saved.VoiceTriggers!.SequenceEqual(["Daily log", "Plant notes"]), null);
        var original = saved!;
        editor = SettingsWindow.BuildReportEditor(original, t => { saved = t; return true; }, () => canceled = true);
        Widgets(editor).OfType<Gtk.Entry>().Single().SetText("Daily");
        Click("Cancel");
        check("Cancel leaves saved report unchanged", canceled && saved!.Name == "Garden", null);
        Click("Save");
        check("Editing preserves identity", saved!.Id == original.Id && saved.Name == "Daily", null);

        // GTK Templates page checks: (1) clear-to-Plain save failure rolls back so Plain is not shown while disk keeps report;
        // (2) download finishing while the Templates page is open hides the Settings link and enables choices without reopening;
        // (3) damaged model marks unavailable with the shared damaged wording.
        string root = Directory.CreateTempSubdirectory("pf28-ui-").FullName;
        byte[] bytes = [1, 2, 3];
        using var server = new HttpListener();
        int port = Random.Shared.Next(20000, 60000);
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        var serverStop = new CancellationTokenSource();
        var serving = Task.Run(async () => {
            while (!serverStop.IsCancellationRequested) {
                HttpListenerContext context;
                try { context = await server.GetContextAsync(); }
                catch { break; }
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        });
        try {
            string engineDir = Directory.CreateDirectory(Path.Combine(root, "text-engine")).FullName;
            File.WriteAllText(Path.Combine(engineDir, "llama-completion"), "#!/bin/sh\n");
            var modelFile = new TextModelFile("Test", "test.gguf", $"http://127.0.0.1:{port}/test.gguf", Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length);
            var engine = new LocalTextModel(root, root) { Model = modelFile, Source = modelFile.Url, Supported = true };
            var service = new LinuxReports(root, root, null, engine);
            var template = new DictationTemplate().WithReport("Garden", ["Flower log"], "Write one line.", ["Received 3 red roses."]);

            var rollbackPrefs = new Preferences { Templates = [template], ActiveTemplateId = template.Id, UseLocalAI = true };
            var (rollbackPage, _) = SettingsWindow.BuildTemplatesPage(rollbackPrefs, service, () => false, () => { }, () => { });
            var rollbackRadios = Widgets(rollbackPage).OfType<Gtk.CheckButton>().ToList();
            var rollbackLabels = Widgets(rollbackPage).OfType<Gtk.Label>().Select(l => l.GetLabel()).ToList();
            check("Failed clear-to-Plain save rolls back so Templates page keeps the saved report instead of showing Plain",
                rollbackPrefs.ActiveTemplateId == template.Id
                && !rollbackRadios[0].GetActive() && rollbackRadios[1].GetActive() && !rollbackRadios[1].GetSensitive()
                && rollbackLabels.Contains("In use: Garden"), null);

            var livePrefs = new Preferences { Templates = [template], ActiveTemplateId = null, UseLocalAI = true };
            var (livePage, refreshLivePage) = SettingsWindow.BuildTemplatesPage(livePrefs, service, () => true, () => { }, () => { });
            var getModelButton = Widgets(livePage).OfType<Gtk.Button>().Single(b => b.GetLabel() == "Get the text model in Settings");
            var beforeRadios = Widgets(livePage).OfType<Gtk.CheckButton>().ToList();
            bool disabledBeforeDownload = getModelButton.GetVisible() && !beforeRadios[1].GetSensitive();
            service.AvailabilityChanged += refreshLivePage;
            try {
                service.Download(new Progress<double>(), CancellationToken.None).GetAwaiter().GetResult();
            } finally {
                service.AvailabilityChanged -= refreshLivePage;
            }
            var afterRadios = Widgets(livePage).OfType<Gtk.CheckButton>().ToList();
            check("Download finishing while Templates page is open refreshes link and choices without reopening",
                disabledBeforeDownload && !service.Damaged && service.Availability(livePrefs).Ready
                && !getModelButton.GetVisible() && afterRadios[1].GetSensitive(), null);
        } finally {
            serverStop.Cancel();
            server.Stop();
            try { serving.Wait(2000); } catch { }
            Directory.Delete(root, true);
        }
    }

    internal static async Task Run(Action<string, bool, string?> check, string? real = null, string[]? audio = null)
    {
        string root = Directory.CreateTempSubdirectory("pf28-").FullName;
        try {
            var template = new DictationTemplate().WithReport("Garden", ["Flower log"], "Write one line about the delivery.", ["Received 3 red roses."]);
            var prefs = new Preferences { Templates = [template], ActiveTemplateId = template.Id, DictionaryTerms = ["Petunia"] };
            const string source = "Received 12 white roses.";
            var log = new List<string>();
            if (real != null) {
                var local = new LinuxReports(root, real, log.Add);
                if (audio is { Length: 3 }) {
                    using var listener = new LinuxSpeechManager(
                        async ct => await LinuxParakeetWorker.StartAsync(audio[0], audio[1], ct),
                        (_, _) => throw new InvalidOperationException("No fallback in this test"), "X64");
                    prefs.SpeechListener = SpeechListeners.Parakeet;
                    var speech = await listener.TranscribeAsync(WaveAudio.Read16kMono(audio[2]), prefs, default);
                    var spokenReport = await LinuxReports.ApplyAsync(speech.Text, prefs, local);
                    check("Fictional garden recording through Parakeet and local report", speech.UsedListener == SpeechListeners.Parakeet
                        && spokenReport.Outcome == TemplateTakeOutcome.Succeeded
                        && spokenReport.Text.Contains("roses", StringComparison.OrdinalIgnoreCase), string.Join(", ", log));
                    return;
                }
                var report = await LinuxReports.ApplyAsync(source, prefs, local);
                check("Pinned local model generated a grounded report", report.Outcome == TemplateTakeOutcome.Succeeded
                    && report.Text.Contains("12") && report.Text.Contains("roses", StringComparison.OrdinalIgnoreCase), string.Join(", ", log));
                var legacy = DictationTemplate.GeneralNotes();
                prefs.Templates = [legacy];
                prefs.ActiveTemplateId = legacy.Id;
                const string narrative = "Today I received 12 white roses. I placed them by the window.";
                var summary = await LinuxReports.ApplyAsync(narrative, prefs, local);
                check("Migrated summary keeps full narrative verbatim", summary.Outcome == TemplateTakeOutcome.Succeeded
                    && summary.Text.Contains(narrative) && summary.Text.Contains("Summary", StringComparison.OrdinalIgnoreCase),
                    string.Join(", ", log));
                return;
            }
            byte[] bytes = [1, 2, 3];
            using var server = new HttpListener();
            int port = Random.Shared.Next(20000, 60000);
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();
            var serverStop = new CancellationTokenSource();
            var serving = Task.Run(async () => {
                while (!serverStop.IsCancellationRequested) {
                    HttpListenerContext context;
                    try { context = await server.GetContextAsync(); }
                    catch { break; }
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
            try {
            var modelFile = new TextModelFile("Test", "test.gguf", $"http://127.0.0.1:{port}/test.gguf", Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length);
            var engine = new LocalTextModel(root, root) { Model = modelFile, Source = modelFile.Url, Supported = true };
            var service = new LinuxReports(root, root, log.Add, engine);
            var config = Directory.CreateDirectory(Path.Combine(root, "settings")).FullName;
            var store = new StateStore(config);
            store.Preferences.Templates = [template];
            store.Preferences.ActiveTemplateId = template.Id;
            LinuxSettingsStore.SavePreferences(store);
            var unavailable = LinuxSettingsStore.Open(config, false, service);
            check("Missing model persists plain dictation and keeps the report", unavailable.Preferences.ActiveTemplateId == null
                && new StateStore(config).Preferences.ActiveTemplateId == null && unavailable.Preferences.Templates.Any(t => t.Id == template.Id), null);
            check("Download status shows transferred and total sizes", LinuxReports.DownloadStatus(0.25) == "Downloading… 624 MB of 2.5 GB", null);
            var missing = await LinuxReports.ApplyAsync(source, prefs, service);
            check("Missing engine preserves the take", missing == (source, TemplateTakeOutcome.SavedUnavailable), null);
            string dir = Directory.CreateDirectory(Path.Combine(root, "text-engine")).FullName;
            var exe = Path.Combine(dir, "llama-completion");
            await File.WriteAllTextAsync(exe, """
                #!/bin/sh
                echo call >>calls
                if test -f stall; then exec sleep 30; fi
                cat output
                """);
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            string calls = Path.Combine(dir, "calls");
            string output = Path.Combine(dir, "output");

            // Same-size wrong-hash model: no hash before take; take failure marks damaged & unavailable across restart until repaired.
            await File.WriteAllBytesAsync(Path.Combine(root, "test.gguf"), [3, 2, 1]);
            check("Unverified same-size file does not hash on availability check",
                engine.Hashes == 0 && !service.Damaged && service.Availability(prefs).Ready
                && service.UnavailableStatus == TemplateAvailability.MissingModelReason, null);
            int availabilityEvents = 0;
            service.AvailabilityChanged += () => availabilityEvents++;
            check("Wrong model hash never launches and marks model unavailable",
                (await LinuxReports.ApplyAsync(source, prefs, service)).Text == source && !File.Exists(calls)
                && engine.Hashes == 1 && availabilityEvents == 1 && service.Damaged && !service.Availability(prefs).FilesPresent
                && service.UnavailableStatus == TemplateAvailability.DamagedModelReason, null);
            LinuxSettingsStore.SavePreferences(store);
            var restartedEngine = new LocalTextModel(root, root) { Model = modelFile, Source = modelFile.Url, Supported = true };
            var restartedService = new LinuxReports(root, root, log.Add, restartedEngine);
            var afterDamageOpen = LinuxSettingsStore.Open(config, false, restartedService);
            check("Damaged model stays unavailable across restart without re-hashing and clears saved report to Plain",
                restartedEngine.Hashes == 0 && restartedService.Damaged && !restartedService.Availability(prefs).FilesPresent
                && restartedService.UnavailableStatus == TemplateAvailability.DamagedModelReason
                && afterDamageOpen.Preferences.ActiveTemplateId == null
                && afterDamageOpen.Preferences.Templates.Any(t => t.Id == template.Id), null);

            // Rollback check on LinuxReports.ClearUnavailable when save fails, then repair via Download.
            var rollbackPrefs = new Preferences { Templates = [template], ActiveTemplateId = template.Id, UseLocalAI = true };
            check("Failed clear-to-Plain save rolls back active template in memory",
                !service.ClearUnavailable(rollbackPrefs, () => false) && rollbackPrefs.ActiveTemplateId == template.Id, null);

            // Symlinked .damaged stamp path never follows symlink or overwrites another file.
            string linkRoot = Directory.CreateDirectory(Path.Combine(root, "link-damage")).FullName;
            string victim = Path.Combine(root, "victim.txt");
            string danglingTarget = Path.Combine(root, "missing-target.txt");
            await File.WriteAllTextAsync(victim, "untouched");
            await File.WriteAllBytesAsync(Path.Combine(linkRoot, "test.gguf"), [3, 2, 1]);
            string linkStamp = Path.Combine(linkRoot, "test.gguf.damaged");
            File.CreateSymbolicLink(linkStamp, victim);
            var linkEngine = new LocalTextModel(linkRoot, root) { Model = modelFile, Source = modelFile.Url, Supported = true };
            var linkService = new LinuxReports(linkRoot, root, log.Add, linkEngine);
            var linkFailed = await LinuxReports.ApplyAsync(source, prefs, linkService);
            bool existingLinkSafe = linkFailed.Text == source && linkService.Damaged
                && await File.ReadAllTextAsync(victim) == "untouched" && new FileInfo(linkStamp).LinkTarget == null;
            File.Delete(linkStamp);
            File.CreateSymbolicLink(linkStamp, danglingTarget);
            var danglingEngine = new LocalTextModel(linkRoot, root) { Model = modelFile, Source = modelFile.Url, Supported = true };
            var danglingService = new LinuxReports(linkRoot, root, log.Add, danglingEngine);
            var danglingFailed = await LinuxReports.ApplyAsync(source, prefs, danglingService);
            check("Damaged stamp write never follows symlink or overwrites target file",
                existingLinkSafe && danglingFailed.Text == source && danglingService.Damaged
                && !File.Exists(danglingTarget) && new FileInfo(linkStamp).LinkTarget == null, null);

            await service.Download(new Progress<double>(), CancellationToken.None);
            check("Repair download clears damaged state and restores readiness",
                !service.Damaged && service.Availability(prefs).Ready && service.UnavailableStatus == TemplateAvailability.MissingModelReason, null);

            check("Engine path follows the configured app base", service.EngineInstalled && service.Availability(prefs).Ready, null);
            LinuxSettingsStore.SavePreferences(store);
            check("Ready model keeps the active report on restart", LinuxSettingsStore.Open(config, false, service).Preferences.ActiveTemplateId == template.Id, null);
            check("Failed switch save restores both preferences", !service.SetEnabled(prefs, false, () => false)
                && prefs.UseLocalAI && prefs.ActiveTemplateId == template.Id, null);
            check("Turning local AI off restores plain dictation and keeps the report",
                service.SetEnabled(store.Preferences, false, () => { LinuxSettingsStore.SavePreferences(store); return true; })
                && new StateStore(config).Preferences is { UseLocalAI: false, ActiveTemplateId: null }
                && store.Preferences.Templates.Any(t => t.Id == template.Id), null);
            await File.WriteAllTextAsync(output, """{"report":"Delivery: 12 roses."}""");
            prefs.UseLocalAI = false;
            check("Disabled engine does not run", (await LinuxReports.ApplyAsync(source, prefs, service)).Text == source && !File.Exists(calls), null);
            prefs.UseLocalAI = true;
            var saved = await LinuxReports.ApplyAsync(source, prefs, service);
            prefs.ActiveTemplateId = null;
            var spoken = await LinuxReports.ApplyAsync("Template Garden. " + source, prefs, service);
            check("One request each for saved and spoken report", saved == ("Delivery: 12 roses.", TemplateTakeOutcome.Succeeded)
                && saved == spoken && File.ReadAllLines(calls).Length == 2, null);
            log.Clear();
            await File.WriteAllTextAsync(output, """{"report":"Petunia 3"}""");
            var rejected = await LinuxReports.ApplyAsync("Template Garden. " + source, prefs, service);
            check("Rejected facts keep all words and log only check names", rejected == (source, TemplateTakeOutcome.SpokenDidNotRun)
                && log.SequenceEqual(["report refused: number", "report refused: dictionary"]), null);

            // New shared core guards + verbatim fallback after spoken command (punctuated and unpunctuated).
            var namedTemplate = new DictationTemplate().WithReport("Brief", ["brief"], "Summarize.", ["Officer Rowan arrived."]);
            var migratedTemplate = new DictationTemplate { Name = "Story", Sections = [new() { Title = "Summary", Summarize = true }, new() { Title = "Narrative", IncludeFullDictation = true }] };
            migratedTemplate.EnsurePrompt();
            var guardPrefs = new Preferences { Templates = [template, namedTemplate, migratedTemplate], ActiveTemplateId = null, UseLocalAI = true };
            await File.WriteAllTextAsync(output, """{"report":"Balance 14 dollars."}""");
            var minusRefused = await LinuxReports.ApplyAsync("Template Garden. Balance minus 14 dollars.", guardPrefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Dose 1/2 tablet."}""");
            var fractionRefused = await LinuxReports.ApplyAsync("Template Garden. 1 adult and 2 children.", guardPrefs, service);
            await File.WriteAllTextAsync(output, """{"report":"5{{full narrative}}"}""");
            var narrativeRefused = await LinuxReports.ApplyAsync("Template Story. 5", guardPrefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Officer Rowan arrived."}""");
            var exampleNameRefused = await LinuxReports.ApplyAsync("Template Brief. An officer arrived.", guardPrefs, service);
            await File.WriteAllTextAsync(output, """{"report":"14"}""");
            var verbatimPunctuated = await LinuxReports.ApplyAsync("Template Brief. pflow failed", guardPrefs, service);
            var verbatimUnpunctuated = await LinuxReports.ApplyAsync("Template Brief pflow failed", guardPrefs, service);
            guardPrefs.UseLocalAI = false;
            var verbatimUnavailable = await LinuxReports.ApplyAsync("Template Brief pflow failed", guardPrefs, service);
            check("Linux guards refuse minus loss, joined fractions, narrative expansion, example names and keep verbatim fallback",
                minusRefused == ("Balance minus 14 dollars.", TemplateTakeOutcome.SpokenDidNotRun)
                && fractionRefused == ("1 adult and 2 children.", TemplateTakeOutcome.SpokenDidNotRun)
                && narrativeRefused == ("5", TemplateTakeOutcome.SpokenDidNotRun)
                && exampleNameRefused == ("An officer arrived.", TemplateTakeOutcome.SpokenDidNotRun)
                && verbatimPunctuated == ("pflow failed", TemplateTakeOutcome.SpokenDidNotRun)
                && verbatimUnpunctuated == ("pflow failed", TemplateTakeOutcome.SpokenDidNotRun)
                && verbatimUnavailable == ("pflow failed", TemplateTakeOutcome.SpokenDidNotRun), null);

            // Round-2/3 shared guard checks: spaced ratios, separated/currency minus, bullets, and example-name rules.
            var timeFirstTemplate = new DictationTemplate().WithReport("FirstRowan", ["firstrowan"], "Summarize.", ["Rowan arrived 3:30."]);
            var timeNameTemplate = new DictationTemplate().WithReport("TimeNote", ["timenote"], "Summarize.", ["At 3:30 Rowan arrived."]);
            var spacedTimeTemplate = new DictationTemplate().WithReport("SpacedTime", ["spacedtime"], "Summarize.", ["Met Rowan 3 : 30."]);
            var observedTemplate = new DictationTemplate().WithReport("Damage", ["damage"], "Summarize.", ["Observed roof damage."]);
            var observedLowerTemplate = new DictationTemplate().WithReport("DamageLower", ["damagelower"], "Summarize.", ["Observed roof damage.\nNo leaks were observed."]);
            var observedPromptTemplate = new DictationTemplate().WithReport("DamagePrompt", ["damageprompt"], "Summarize what was observed.", ["Observed roof damage."]);
            var bulletTemplate = new DictationTemplate().WithReport("Boxes", ["boxes"], "List items.", ["- 14 boxes."]);
            var attendeesTemplate = new DictationTemplate().WithReport("Attendees", ["attendees"], "Summarize.", ["Attendees:\n- Rowan Smith"]);
            var bulletColonTemplate = new DictationTemplate().WithReport("BulletColon", ["bulletcolon"], "Summarize.", ["Notes:\n- Rowan Smith: arrived"]);
            var locationTemplate = new DictationTemplate().WithReport("Place", ["place"], "Summarize Location.", ["Location: Main Street"]);
            var round2Prefs = new Preferences { Templates = [template, namedTemplate, migratedTemplate, timeFirstTemplate, timeNameTemplate, spacedTimeTemplate, observedTemplate, observedLowerTemplate, observedPromptTemplate, bulletTemplate, attendeesTemplate, bulletColonTemplate, locationTemplate], ActiveTemplateId = null, UseLocalAI = true };
            await File.WriteAllTextAsync(output, """{"report":"Ratio 1 : 2."}""");
            var spacedRatioRefused = await LinuxReports.ApplyAsync("Template Garden. 1 adult and 2 children.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"1:2"}""");
            var ratioAccepted = await LinuxReports.ApplyAsync("Template Garden. mixed 1:2", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Balance 14 dollars."}""");
            var spacedMinusRefused = await LinuxReports.ApplyAsync("Template Garden. Balance - 14 dollars.", round2Prefs, service);
            var unicodeMinusRefused = await LinuxReports.ApplyAsync("Template Garden. Balance − 14 dollars.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Balance $14."}""");
            var spacedCurrencyMinusRefused = await LinuxReports.ApplyAsync("Template Garden. Balance - $14.", round2Prefs, service);
            var spacedDollarMinusRefused = await LinuxReports.ApplyAsync("Template Garden. Balance - $ 14.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"20 + 14 = 6"}""");
            var lineStartMinusRefused = await LinuxReports.ApplyAsync("Template Garden. 20\n- 14\n= 6", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"{{full narrative}}"}""");
            var narrativeLineStartMinusAccepted = await LinuxReports.ApplyAsync("Template Story. 20\n- 14", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"$14"}""");
            var unicodeCurrencyMinusRefused = await LinuxReports.ApplyAsync("Template Garden. −$14", round2Prefs, service);
            var spokenCurrencyMinusRefused = await LinuxReports.ApplyAsync("Template Garden. minus $14", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Balance -$14."}""");
            var spacedCurrencyMinusAccepted = await LinuxReports.ApplyAsync("Template Garden. Balance - $14.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Units 5 to 10"}""");
            var spacedRangeAccepted = await LinuxReports.ApplyAsync("Template Garden. Units 5 - 10", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Room A10"}""");
            var hyphenCodeAccepted = await LinuxReports.ApplyAsync("Template Garden. Room A-10", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"- 14 boxes."}""");
            var bulletAccepted = await LinuxReports.ApplyAsync("Template Boxes. 14 boxes.", round2Prefs, service);
            var bulletMinusRefused = await LinuxReports.ApplyAsync("Template Boxes. minus 14 boxes.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Rowan arrived 3:30."}""");
            var sentenceFirstNameRefused = await LinuxReports.ApplyAsync("Template FirstRowan. Arrived 3:30.", round2Prefs, service);
            var timeNameRefused = await LinuxReports.ApplyAsync("Template TimeNote. Arrived 3:30.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Officer arrived."}""");
            var officerAccepted = await LinuxReports.ApplyAsync("Template Brief. An officer arrived.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Met Rowan 3 : 30."}""");
            var spacedTimeNameRefused = await LinuxReports.ApplyAsync("Template SpacedTime. Met 3:30.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Observed damage."}""");
            var sentenceFirstObservedRefused = await LinuxReports.ApplyAsync("Template Damage. The roof was damaged.", round2Prefs, service);
            var sentenceFirstLowerRefused = await LinuxReports.ApplyAsync("Template DamageLower. The roof was damaged.", round2Prefs, service);
            var sentenceFirstPromptAccepted = await LinuxReports.ApplyAsync("Template DamagePrompt. The roof was damaged.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Location: Main Street"}""");
            var locationAccepted = await LinuxReports.ApplyAsync("Template Place. main street", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"20 +14 = 6"}""");
            var unicodeMinusPlusRefused = await LinuxReports.ApplyAsync("Template Garden. 20 −14 = 6", round2Prefs, service);
            var asciiMinusPlusRefused = await LinuxReports.ApplyAsync("Template Garden. 20 - 14 = 6", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"20 + 14 = 6"}""");
            var unicodeMinusSpacedPlusRefused = await LinuxReports.ApplyAsync("Template Garden. 20 −14 = 6", round2Prefs, service);
            var asciiMinusSpacedPlusRefused = await LinuxReports.ApplyAsync("Template Garden. 20 - 14 = 6", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"20 14 = 6"}""");
            var unicodeMinusUnsignRefused = await LinuxReports.ApplyAsync("Template Garden. 20 −14 = 6", round2Prefs, service);
            var asciiMinusUnsignRefused = await LinuxReports.ApplyAsync("Template Garden. 20 - 14 = 6", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"20 to 14 = 6"}""");
            var asciiMinusToRefused = await LinuxReports.ApplyAsync("Template Garden. 20 - 14 = 6", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"20 - 14 = 6"}""");
            var asciiMinusAccepted = await LinuxReports.ApplyAsync("Template Garden. 20 - 14 = 6", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"+3 degrees"}""");
            var plusAccepted = await LinuxReports.ApplyAsync("Template Garden. plus 3 degrees", round2Prefs, service);
            var plusAddedRefused = await LinuxReports.ApplyAsync("Template Garden. 3 degrees", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Balance fourteen dollars."}""");
            var newlineMinusWordRefused = await LinuxReports.ApplyAsync("Template Garden. Balance minus\nfourteen dollars.", round2Prefs, service);
            var newlineNegWordRefused = await LinuxReports.ApplyAsync("Template Garden. Balance negative\nfourteen dollars.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Balance 14 dollars."}""");
            var newlineMinusDigitRefused = await LinuxReports.ApplyAsync("Template Garden. Balance minus\n14 dollars.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Balance -14 dollars."}""");
            var newlineMinusDigitAccepted = await LinuxReports.ApplyAsync("Template Garden. Balance minus\n14 dollars.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Rowan Smith attended."}""");
            var bulletNameRefused = await LinuxReports.ApplyAsync("Template Attendees. An officer attended.", round2Prefs, service);
            var bulletColonNameRefused = await LinuxReports.ApplyAsync("Template BulletColon. An officer attended.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Dose 4mg."}""");
            var doseSplit4Refused = await LinuxReports.ApplyAsync("Template Garden. Dose 5 to 14mg.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Dose 1mg."}""");
            var doseSplit1Refused = await LinuxReports.ApplyAsync("Template Garden. Dose 5 to 14mg.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Dose 5 to 14mg."}""");
            var doseRangeSameAccepted = await LinuxReports.ApplyAsync("Template Garden. Dose 5 to 14mg.", round2Prefs, service);
            await File.WriteAllTextAsync(output, """{"report":"Dose 5-14mg"}""");
            var doseRangeHyphenAccepted = await LinuxReports.ApplyAsync("Template Garden. Dose 5 to 14mg.", round2Prefs, service);
            check("Linux round-2/3 guards enforce spaced ratios, currency minus, bullets, digit colons and sentence-first example names",
                spacedRatioRefused == ("1 adult and 2 children.", TemplateTakeOutcome.SpokenDidNotRun)
                && ratioAccepted == ("1:2", TemplateTakeOutcome.Succeeded)
                && spacedMinusRefused == ("Balance - 14 dollars.", TemplateTakeOutcome.SpokenDidNotRun)
                && unicodeMinusRefused == ("Balance − 14 dollars.", TemplateTakeOutcome.SpokenDidNotRun)
                && spacedCurrencyMinusRefused == ("Balance - $14.", TemplateTakeOutcome.SpokenDidNotRun)
                && spacedDollarMinusRefused == ("Balance - $ 14.", TemplateTakeOutcome.SpokenDidNotRun)
                && lineStartMinusRefused == ("20\n- 14\n= 6", TemplateTakeOutcome.SpokenDidNotRun)
                && narrativeLineStartMinusAccepted == ("20\n- 14", TemplateTakeOutcome.Succeeded)
                && unicodeCurrencyMinusRefused == ("−$14", TemplateTakeOutcome.SpokenDidNotRun)
                && spokenCurrencyMinusRefused == ("minus $14", TemplateTakeOutcome.SpokenDidNotRun)
                && spacedCurrencyMinusAccepted == ("Balance -$14.", TemplateTakeOutcome.Succeeded)
                && spacedRangeAccepted == ("Units 5 to 10", TemplateTakeOutcome.Succeeded)
                && hyphenCodeAccepted == ("Room A10", TemplateTakeOutcome.Succeeded)
                && bulletAccepted == ("- 14 boxes.", TemplateTakeOutcome.Succeeded)
                && bulletMinusRefused == ("minus 14 boxes.", TemplateTakeOutcome.SpokenDidNotRun)
                && sentenceFirstNameRefused == ("Arrived 3:30.", TemplateTakeOutcome.SpokenDidNotRun)
                && timeNameRefused == ("Arrived 3:30.", TemplateTakeOutcome.SpokenDidNotRun)
                && officerAccepted == ("Officer arrived.", TemplateTakeOutcome.Succeeded)
                && spacedTimeNameRefused == ("Met 3:30.", TemplateTakeOutcome.SpokenDidNotRun)
                && sentenceFirstObservedRefused == ("The roof was damaged.", TemplateTakeOutcome.SpokenDidNotRun)
                && sentenceFirstLowerRefused == ("The roof was damaged.", TemplateTakeOutcome.SpokenDidNotRun)
                && sentenceFirstPromptAccepted == ("Observed damage.", TemplateTakeOutcome.Succeeded)
                && locationAccepted == ("Location: Main Street", TemplateTakeOutcome.Succeeded)
                && unicodeMinusPlusRefused == ("20 −14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && asciiMinusPlusRefused == ("20 - 14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && unicodeMinusSpacedPlusRefused == ("20 −14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && asciiMinusSpacedPlusRefused == ("20 - 14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && unicodeMinusUnsignRefused == ("20 −14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && asciiMinusUnsignRefused == ("20 - 14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && asciiMinusToRefused == ("20 - 14 = 6", TemplateTakeOutcome.SpokenDidNotRun)
                && asciiMinusAccepted == ("20 - 14 = 6", TemplateTakeOutcome.Succeeded)
                && plusAccepted == ("+3 degrees", TemplateTakeOutcome.Succeeded)
                && plusAddedRefused == ("3 degrees", TemplateTakeOutcome.SpokenDidNotRun)
                && newlineMinusWordRefused == ("Balance minus\nfourteen dollars.", TemplateTakeOutcome.SpokenDidNotRun)
                && newlineNegWordRefused == ("Balance negative\nfourteen dollars.", TemplateTakeOutcome.SpokenDidNotRun)
                && newlineMinusDigitRefused == ("Balance minus\n14 dollars.", TemplateTakeOutcome.SpokenDidNotRun)
                && newlineMinusDigitAccepted == ("Balance -14 dollars.", TemplateTakeOutcome.Succeeded)
                && bulletNameRefused == ("An officer attended.", TemplateTakeOutcome.SpokenDidNotRun)
                && bulletColonNameRefused == ("An officer attended.", TemplateTakeOutcome.SpokenDidNotRun)
                && doseSplit4Refused == ("Dose 5 to 14mg.", TemplateTakeOutcome.SpokenDidNotRun)
                && doseSplit1Refused == ("Dose 5 to 14mg.", TemplateTakeOutcome.SpokenDidNotRun)
                && doseRangeSameAccepted == ("Dose 5 to 14mg.", TemplateTakeOutcome.Succeeded)
                && doseRangeHyphenAccepted == ("Dose 5-14mg", TemplateTakeOutcome.Succeeded), null);

            var sweepTemplate = new DictationTemplate().WithReport("Brief", ["brief"], "Summarize", ["Cost $123", "Date 9/9/1999"]);
            (string Source, string Report)[] acceptVectors = [
                ("411 of 1941. Cost $1,400.", "4/11/1941. Cost $1400."),
                ("Units 5-10", "Units 5 to 10"), ("Units 5 - 10", "Units 5 to 10"),
                ("Dose 5 to 14mg.", "Dose 5 to 14mg."), ("Dose 5 to 14mg.", "Dose 5-14mg"),
                ("Dose 5-14mg", "Dose 5 to 14mg."), ("Dose 5 to 14:30", "Dose 5 to 14:30"),
                ("Dose 5 to 14/2", "Dose 5 to 14/2"), ("Dose 5 to 14.5mg.", "Dose 5-14.5mg"),
                ("Dose 5 to 14e3 mg.", "Dose 5 to 14e3 mg."), ("Dose 14e3 mg.", "Dose 14E3 mg."),
                ("Version 5 to 10.12.2024.7", "Version 5 to 10.12.2024.7"),
                ("Seen 10.12.2024.", "Seen 10/12/2024."),
                ("20 - 14 = 6", "20 - 14 = 6"), ("20 −14 = 6", "20 −14 = 6"),
                ("plus 3 degrees", "+3 degrees"), ("plus\n3 degrees", "+3 degrees"),
                ("Balance minus\n14 dollars.", "Balance -14 dollars."),
                ("Room A-10", "Room A-10"), ("Room A-10", "Room A10"),
                ("100 of 2000 people", "100 of the 2000 people"),
                ("Twenty-one", "twenty one"), ("1231 of 2024", "12/31/2024"),
                ("Balance minus 14 dollars.", "Balance -14 dollars."),
                ("Balance negative 14 dollars.", "Balance -14 dollars."),
                ("Balance - 14 dollars.", "Balance -14 dollars."),
                ("Balance − 14 dollars.", "Balance -14 dollars."),
                ("Balance -14 dollars.", "Balance -14 dollars."),
                ("Balance - $14.", "Balance -$14."), ("Balance - $ 14.", "Balance -$14."),
                ("−$14", "-$14"), ("minus $14", "-$14"),
                ("14 boxes.", "- 14 boxes."), ("14 boxes.", "  - 14 boxes."),
                ("14 boxes.", "Items:\n- 14 boxes."), ("14 boxes.", "Items:\n  - 14 boxes."),
                ("minus 14 boxes.", "- -14 boxes."),
                ("Dose 1/2 tablet.", "Dose 1/2 tablet."), ("Dose 1/2 tablet.", "Dose 1 / 2 tablet."),
                ("Dose 1\u20442 tablet.", "Dose 1/2 tablet."),
                ("mixed 1:2", "1:2"), ("Ratio 1:2.", "Ratio 1 : 2."), ("Arrived 3:30.", "Arrived 3:30."),
                ("fictional creek", "Fictional Creek"), ("Test", "Fictional Creeks")
            ];
            var sweepFail = acceptVectors.FirstOrDefault(p =>
                ReportPrompt.Accept(p.Source, sweepTemplate, p.Report, ["Fictional Creek"], _ => { }) != p.Report.Trim()
                || ReportPrompt.Accept(p.Source, sweepTemplate, p.Source, ["Fictional Creek"], _ => { }) != p.Source.Trim());
            var splitRefuseFail = new[] {
                ("Dose 5 to 14mg.", "Dose 4mg."), ("Dose 5 to 14mg.", "Dose 1mg."),
                ("Dose 5 to 14:30", "Dose 4:30"), ("Dose 5 to 14/2", "Dose 4/2"),
                ("Dose 5 to 14.5mg.", "Dose 4.5mg."),
                ("Dose 5 to 14e3 mg.", "Dose 5-14 mg."), ("Dose 5 to 14e3 mg.", "Dose 14 mg."),
                ("Dose 5 to 14e3 mg.", "Dose 3 mg."), ("Dose 14e3 mg.", "Dose 14 mg."),
                ("Dose 14e-3 mg.", "Dose 14 mg."), ("Dose 14e-3 mg.", "Dose -3 mg."),
                ("Version 5 to 10.12.2024.7", "Version 7"), ("Version 5 to 10.12.2024.7", "Version 10/12/2024"),
                ("Version 10.12.2024.7", "Version 7"), ("Version 1.10.12.2024", "Version 10/12/2024")
            }.FirstOrDefault(p => ReportPrompt.Accept(p.Item1, sweepTemplate, p.Item2, ["Fictional Creek"], _ => { }) != null);
            check("Accept vector sweep and digit-boundary refusal vectors pass",
                sweepFail.Source == null && splitRefuseFail.Item1 == null,
                sweepFail.Source != null ? $"accept failed: {sweepFail.Source} -> {sweepFail.Report}"
                    : splitRefuseFail.Item1 != null ? $"refuse failed: {splitRefuseFail.Item1} -> {splitRefuseFail.Item2}" : null);

            const string take = "An officer attended.";
            static string? CheckGuard(string example, string report, string prompt = "Summarize", string src = take)
            {
                var tpl = new DictationTemplate().WithReport("Brief", [], prompt, [example]);
                return ReportPrompt.Accept(src, tpl, report, [], _ => { });
            }
            var twoExamples = new DictationTemplate().WithReport("Brief", [], "Summarize.", [
                "FINDINGS\nRowan Smith inspected the north roof.",
                "FINDINGS\nJordan Lee checked the east boiler."
            ]);
            var guardAcceptOk =
                CheckGuard("FINDINGS\nShingles missing.", "FINDINGS\nShingles missing on the north side.", "Use a Findings heading.", "The north side lost shingles.") == "FINDINGS\nShingles missing on the north side."
                && CheckGuard("FINDINGS\nShingles missing.", "FINDINGS\nShingles missing on the north side.", "Summarize.", "The north side lost shingles.") == null
                && CheckGuard("Site Overview", "Site Overview\n" + take, "Use a Site Overview heading.") == "Site Overview\n" + take
                && CheckGuard("Site Overview", "Site Overview\n" + take, "Summarize.") == null
                && CheckGuard("Rowan Smith", "Rowan Smith attended.", "Summarize.", "rowan smith attended.") == "Rowan Smith attended."
                && CheckGuard("Jose\u0301", "Jose\u0301 attended.", "Summarize", "Jos\u00e9 attended.") == "Jose\u0301 attended."
                && CheckGuard("Rowan", "Rowan attended.", "Summarize", "by\u200BRowan attended.") == "Rowan attended."
                && CheckGuard("Rowan", "Rowan attended.", "Summarize", "Ro\u200Bwan attended.") == "Rowan attended."
                && ReportPrompt.Accept(take, twoExamples, "FINDINGS\n" + take, [], _ => { }) == "FINDINGS\n" + take
                && ReportPrompt.Accept(take, twoExamples, "FINDINGS\nRowan Smith attended.", [], _ => { }) == null
                && ReportPrompt.Accept(take, twoExamples, "FINDINGS\nJordan Lee attended.", [], _ => { }) == null;
            var guardRefuseFail = new[] {
                ("Attendees\nRowan Smith", "Rowan Smith attended."),
                ("Attendees\nRowan Smith", "Attendees: Rowan Smith"),
                ("Attendees\nRowan Smith", "Attendees:\n- Rowan Smith"),
                ("Attendees\nRowan Smith", "Attendees:\nRowan Smith"),
                ("Attendees\nRowan Smith", "Attendees\nRowan Smith"),
                ("Attendees:\nRowan Smith", "Rowan Smith\n" + take),
                ("Attendees\nRowan Smith\nJordan Lee", "Jordan Lee\n" + take),
                ("ATTENDEES\nROWAN SMITH", "Rowan Smith attended."),
                ("Officer: Rowan Smith", "Officer: Rowan Smith"),
                ("Attendees:\n- Rowan Smith", "Rowan Smith\n" + take),
                ("Rowan attended.", "Rowan attended."),
                ("Site Overview", "Overview: " + take),
                ("Findings", "Findings:\nFindings were recorded."),
                ("They may attend.\n- May (witness)", "May attended."),
                ("They may attend.\n- May attended.", "May attended."),
                ("They may attend.\nMay (witness)", "May attended."),
                ("They may attend.\nWitness: May (officer)", "May attended."),
                ("They may attend.\nMay Jr.", "May attended."),
                ("_Rowan_", "Rowan attended."),
                ("Jose\u0301", "Jos\u00e9 attended."),
                ("Ro\u200Bwan", "Rowan attended."),
                ("Rowan", "Ro\u200Bwan attended."),
                ("by\u200BRowan", "Rowan attended."),
                ("by\u200BRowan", "by\u200BRowan attended."),
                ("Ｒｏｗａｎ", "Rowan attended."),
                ("Rowan", "Ｒｏｗａｎ attended."),
                ("ǅuro", "Džuro attended."),
                ("ᾈδης", "ᾈδης attended."),
                ("Rowan Smith\nAttended.", "Rowan Smith"),
                ("Rowan Smith\nAttended.", "Rowan Smith\n\n"),
                ("Rowan Smith\nAttended.", "Rowan Smith:")
            }.FirstOrDefault(p => CheckGuard(p.Item1, p.Item2) != null);
            var placeholderRefuseFail = new[] {
                ("DETAILS\n{{full narrative}}\n# Rowan Smith", "DETAILS\n{{full narrative}}\n# Rowan Smith\nAn officer attended."),
                ("DETAILS\n{{full narrative}}\n\nRowan Smith", "DETAILS\n{{full narrative}}\n\nRowan Smith\nAn officer attended."),
                ("DETAILS\n{{full narrative}}\nRowan Smith:", "DETAILS\n{{full narrative}}\nRowan Smith:\nAn officer attended."),
                ("DETAILS\n{{full narrative}}\nRowan Smith", "DETAILS\n{{full narrative}}\nRowan Smith\nAn officer attended."),
                ("DETAILS\n{{full narrative}}\nROWAN SMITH", "DETAILS\n{{full narrative}}\nROWAN SMITH\nAn officer attended."),
            }.FirstOrDefault(p => CheckGuard(p.Item1, p.Item2, "Write a short report with {{full narrative}}.") != null);
            var general = DictationTemplate.GeneralNotes();
            const string generalReport = "Notes\n\nSUMMARY\nAn officer attended.\n\nKEY POINTS\n- An officer attended.\n\nDETAILS\n{{full narrative}}\n\nNEXT STEPS\n- None mentioned.";
            var exampleHeadings = new DictationTemplate().WithReport("Brief", [], "Use SUMMARY, KEY POINTS, DETAILS, and NEXT STEPS headings.",
                ["SUMMARY\nRowan inspected.\n\nKEY POINTS\n- [detail]\n\nDETAILS\n{{full narrative}}\n\nNEXT STEPS\n- [detail]"]);
            const string customReport = "SUMMARY\nAn officer attended.\n\nKEY POINTS\n- An officer attended.\n\nDETAILS\n{{full narrative}}\n\nNEXT STEPS\n- None.";
            const string proseLeak = "SUMMARY\nRowan attended.\n\nKEY POINTS\n- An officer attended.\n\nDETAILS\n{{full narrative}}\n\nNEXT STEPS\n- None.";
            bool realHeadingsOk =
                ReportPrompt.Accept(take, general, generalReport, [], _ => { }) == generalReport.Replace(ReportPrompt.Narrative, take)
                && ReportPrompt.Accept(take, exampleHeadings, customReport, [], _ => { }) == customReport.Replace(ReportPrompt.Narrative, take)
                && ReportPrompt.Accept(take, exampleHeadings, proseLeak, [], _ => { }) == null;
            check("Final name guard (NFKC, format chars, titlecase, no layout exemptions) and real-heading vectors pass",
                guardAcceptOk && guardRefuseFail.Item1 == null && placeholderRefuseFail.Item1 == null && realHeadingsOk,
                guardRefuseFail.Item1 != null ? $"guard refuse accepted: {guardRefuseFail.Item1} -> {guardRefuseFail.Item2}"
                    : placeholderRefuseFail.Item1 != null ? $"placeholder refuse accepted: {placeholderRefuseFail.Item1}" : null);

            await File.WriteAllTextAsync(output, "invalid");
            check("Malformed result keeps words", (await LinuxReports.ApplyAsync("Template Garden. " + source, prefs, service)).Text == source, null);
            await File.WriteAllTextAsync(Path.Combine(dir, "stall"), "");
            var stalled = new LinuxReports(root, root, log.Add, engine) { Timeout = TimeSpan.FromMilliseconds(250) };
            var timeout = await LinuxReports.ApplyAsync("Template Garden. " + source, prefs, stalled);
            check("Stalled engine returns all words", timeout == (source, TemplateTakeOutcome.SpokenDidNotRun)
                && log.Last() == "report refused: local engine", null);
            check("No report text left behind", !Directory.EnumerateFiles(root, "*.prompt").Any(), null);
            } finally {
                serverStop.Cancel();
                server.Stop();
                try { serving.Wait(2000); } catch { }
            }
        } finally { Directory.Delete(root, true); }
    }
}
