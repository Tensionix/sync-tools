// The window of Audion Sync Tools driven without a screen and without a mouse: Avalonia.Headless
// over the built App\AudionSyncTools.dll, with Worker.exe in place of the PowerShell of the
// program and of rclone. Tests\Stand\Run-Stand.ps1 builds the stand in a temporary folder and
// runs this.
//
// What it is for. A step of the Debug copy (Source\Tools\dev-run.ps1) answers a question of the
// window at once, so nothing that happens between an await and its answer can be tried there -
// and that is where the audits of the move to Avalonia (06.10.2026, AST-M01 ... AST-M07) found
// what the checks of Tests\Test-*.ps1 could not see. Here a question is left open, the data
// folder is changed or a panel is sent elsewhere, and only then the question is answered; what
// the stub of rclone was called with is the verdict.
//
// The way of probing and the first six probes are the auditor's. Nothing real is touched: the
// data folders, the pointer, the settings and the journal are the stand's own, no machine and no
// cloud is called, the probe of the network is switched off.
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AudionSyncTools;
using AudionSyncTools.Core;
using AudionSyncTools.Views;
using SyncApp = AudionSyncTools.App;

static class Stand
{
    static BindingFlags Private => BindingFlags.NonPublic | BindingFlags.Instance;
    static object? Field(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Private)!.Invoke(target, args);

    static void Pump(int ms)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < ms) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(15); }
    }

    static bool Until(Func<bool> done, int ms = 8000)
    {
        var timer = Stopwatch.StartNew();
        while (!done() && timer.ElapsedMilliseconds < ms) Pump(20);
        return done();
    }

    static int _failed;

    static void Verdict(string title, bool ok, object evidence)
    {
        Console.WriteLine($"{(ok ? "ок  " : "СБОЙ")}  {title}");
        if (!ok) { _failed++; Console.WriteLine("      " + JsonSerializer.Serialize(evidence)); }
    }

    /// <summary>A window as the program makes it, without its start: no probe of the network, no first-start question.</summary>
    static MainWindow Window(Settings? settings = null)
    {
        var window = new MainWindow(settings ?? new Settings { UiFont = "Inter", PanelFont = "Inter" });
        for (Type? type = window.GetType(); type != null; type = type.BaseType)
        {
            var opened = type.GetField("Opened", Private | BindingFlags.DeclaredOnly);
            if (opened == null) continue;
            opened.SetValue(window, null);
            break;
        }
        window.Show();
        window.GetType().GetField("_probing", Private)!.SetValue(window, true);
        Pump(60);
        return window;
    }

    static JobRunner Jobs(MainWindow window) => (JobRunner)Field(window, "_jobs")!;

    static bool Asked(MainWindow window) => window.OwnedWindows.OfType<Dialog>().Any();

    /// <summary>The question of the window is answered: null - cancel, "" - yes, a text - its field.</summary>
    static bool Answer(MainWindow window, string? value, int wait = 8000)
    {
        if (!Until(() => Asked(window), wait)) return false;
        var dialog = window.OwnedWindows.OfType<Dialog>().Single();
        dialog.GetType().GetField("_result", Private)!.SetValue(dialog, value);
        dialog.Close();
        Pump(120);
        return true;
    }

    static void Close(MainWindow window)
    {
        foreach (var owned in window.OwnedWindows.ToArray()) owned.Close();
        Until(() => !Jobs(window).Running, 5000);
        Call(window, "CloseClouds");
        window.Close();
        Pump(100);
    }

    static string _stand = "";
    static string InStand(params string[] parts) => Path.Combine(new[] { _stand }.Concat(parts).ToArray());

    /// <summary>
    /// The records of the calls are written by the stubs while a probe reads or empties them - a
    /// panel reads its folder in the background at any moment. A file held by the other side is
    /// tried again; once a probe fell on it before its verdict.
    /// </summary>
    static T Patient<T>(Func<T> work)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return work(); }
            catch (IOException) when (attempt < 60) { Thread.Sleep(15); }
        }
    }

    static void Empty(string file) => Patient(() => { File.WriteAllText(InStand(file), ""); return true; });

    static string[][] RcloneCalls() =>
        Patient(() => File.ReadAllLines(InStand("rclone-calls.txt"))).Where(line => line.Length > 0).Select(line => JsonSerializer.Deserialize<string[]>(line)!).ToArray();

    static string[] WorkerCalls() => Patient(() => File.ReadAllLines(InStand("worker-calls.txt")));

    static string FolderOf(string? file) => file is null ? "(none)" : Path.GetFileName(Path.GetDirectoryName(file) ?? "");

    static string ConfigOf(string[]? call) => call is null ? "(no call)" : FolderOf(call[Array.IndexOf(call, "--config") + 1]);

    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        _stand = Paths.Root;
        // The stubs find the stand by this; set before the first of them is started.
        Environment.SetEnvironmentVariable("AUDION_STAND", _stand);
        if (!File.Exists(InStand("stand.marker")))
        {
            Console.WriteLine("СБОЙ  это не стенд: рядом нет stand.marker - запускается Tests\\Stand\\Run-Stand.ps1");
            return 99;
        }

        AppBuilder.Configure<SyncApp>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).WithInterFont()
            .ConfigureFonts(fonts => fonts.AddFontCollection(new Avalonia.Media.Fonts.EmbeddedFontCollection(new Uri("fonts:JetBrainsMono"), new Uri("avares://AudionSyncTools/Assets/Fonts/JetBrainsMono"))))
            .SetupWithoutStarting();
        Lang.Set("en");
        string a = InStand("Audion Backup A"), b = InStand("Audion Backup B");

        void Home()
        {
            DataRoot.Choose(a);
            Sources.Rebuild();
            Rclone.SessionConfig = null;
            Rclone.SessionEnv.Clear();
            Sources.SetClouds(Array.Empty<Source>());
            Sources.LanUp.Clear(); Sources.Picked.Clear(); Sources.RouteFail.Clear();
            foreach (var file in new[] { "slow-plan", "plan-started", "slow-list-started", "marker-after-close.txt", "queued-marker.txt", "descendant-pid.txt", "lsjson-answer.json", "lsjson-fail", "moveto-fail", "moveto-fail-second", "moveto-real", "cat-self", "cat-silent", "say-ssh-over-host", "then-first.txt", "then-second.txt", "left-pid.txt", "after-leave.txt" }) File.Delete(InStand(file));
            Empty("rclone-calls.txt");
            Empty("worker-calls.txt");
        }

        void Clouds(string left, string right)
        {
            Sources.SetClouds(new[]
            {
                new Source { Key = "cloud-alpha", Label = "ALPHA", Remote = "alpha:", Cloud = true, CloudType = left },
                new Source { Key = "cloud-beta", Label = "BETA", Remote = "beta:", Cloud = true, CloudType = right },
            });
        }

        void SessionOfA()
        {
            Rclone.SessionConfig = Path.Combine(a, "session.conf");
            Rclone.SessionEnv["RCLONE_CONFIG_PASS"] = "fixture-password";
        }

        if (args.Contains("--gate-only") || args.Length == 0)
        {
            foreach (bool ru in new[] { false, true })
            {
                Home();
                var window = Window(new Settings { Width = 900, Height = 560, UiFont = "Inter", PanelFont = "Inter" });
                Lang.Set(ru ? "ru" : "en");
                Call(window, "SetSection", "tunnel", false);
                var buttons = (Dictionary<string, Button>)Field(window, "_barButtons")!;
                buttons["GateButton"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string[] Visible() => window.OwnedWindows.Single().GetVisualDescendants().OfType<TextBlock>()
                    .Select(x => x.Text ?? "").ToArray();
                bool Has(string part) => Visible().Any(text => text.Contains(part));
                bool shown = Until(() => window.OwnedWindows.Count == 1 && Has("LAB-PC"));
                bool local = WorkerCalls().Where(line => line.Contains("Base-Gate.ps1")).All(line => line.Contains("List"));
                Verdict("GATE-01 · локальный список без обращения к роутеру", shown && local &&
                    Has(ru ? "роутер не проверен" : "router not checked") && Has(ru ? "дата ручной проверки неизвестна" : "manual check date unknown"),
                    new { shown, local, ru });
                if (!shown) return _failed;
                var refresh = window.OwnedWindows.Single().GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Content as string == (ru ? "СВЕРИТЬ" : "REFRESH"));
                bool Refresh(string mode)
                {
                    File.WriteAllText(InStand("gate-mode"), mode);
                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return Until(() => refresh.IsEffectivelyEnabled && (mode == "offline" ? Has("ROUTER PASS") : Has("OLD-PC")));
                }
                string? Age() => Visible().FirstOrDefault(t => t.EndsWith(ru ? " с назад" : " s ago"));
                bool fresh = Refresh("fresh");
                var first = Age();
                Verdict("GATE-01 · ручная отметка, отзыв, Pending и неизвестный клиент", fresh && first != null &&
                    Has(ru ? "отметка владельца" : "marked by owner") && Has(ru ? "Отозвано" : "Revoked") &&
                    Has(ru ? "Запись осталась" : "Unexpected entry") && Has(ru ? "Не завершено" : "Incomplete") &&
                    Has(ru ? "расхождений 2 · неизвестных устройств 1" : "discrepancies 2 · unknown devices 1"), new { ru, text = Visible() });
                // RunJobs drains posted jobs but does not advance Avalonia's dispatcher timers.
                using (var wait = new CancellationTokenSource(1600))
                    Dispatcher.UIThread.MainLoop(wait.Token);
                Verdict("GATE-01 · возраст растёт без опроса", Age() != null && Age() != first &&
                    WorkerCalls().Count(line => line.Contains("Base-Gate.ps1") && line.Contains("Refresh")) == 1, new { ru, first, age = Age() });
                string stale = ru ? "Устарело" : "Stale";
                Verdict("GATE-01 · отказ связи сразу помечает прошлые сведения", Refresh("offline") && Has(stale) && Age() == null,
                    new { ru, text = Visible() });
                Verdict("GATE-01 · старый ответ и восстановление связи", Refresh("old") && Has(stale) && !Has("ROUTER PASS") &&
                    Age() == null && Refresh("fresh") && !Has(stale) && Age() != null, new { ru, text = Visible() });
                Close(window);
                Lang.Set("en");
            }
            if (args.Contains("--gate-only")) return _failed;
        }

        if (!args.Contains("--panel-restart") && !args.Contains("--panel-only") && !args.Contains("--diff-only"))
        {
            Home();
            var win = Window(new Settings { Width = 900, Height = 560, UiFont = "Inter", PanelFont = "Inter" });
            var left = win.FindControl<FilePanel>("LeftPanel")!;
            var right = win.FindControl<FilePanel>("RightPanel")!;
            var source = InStand("flat source");
            var target = InStand("flat destination");
            string[] twins = ["a/twin.txt", "Б [2]/nested/twin.txt"];
            foreach (var name in twins.Append("note.zip"))
            {
                string path = Path.Combine(source, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, name);
            }
            Directory.CreateDirectory(Path.Combine(target, "a"));
            File.WriteAllText(Path.Combine(target, twins[0]), "older");
            bool KeyPress(Key key, KeyModifiers modifiers = KeyModifiers.None)
            {
                var e = new KeyEventArgs { Source = left, RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
                left.RaiseEvent(e);
                return e.Handled;
            }
            bool Flat() => KeyPress(Key.B, KeyModifiers.Control);
            bool Finished() => Field(win, "_walk") == null;
            bool Back() => Until(() => left.CanUseListing && !left.ShowingFound && Finished());
            void Magnifier()
            {
                win.GetType().GetField("_mods", Private)!.SetValue(win, KeyModifiers.Control);
                win.FindControl<Button>("MidSearch")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                win.GetType().GetField("_mods", Private)!.SetValue(win, KeyModifiers.None);
            }
            string[][] Copies() => RcloneCalls().Where(call => call.Contains("copyto")).ToArray();
            left.Open("local", source);
            right.Open("local", target);
            Call(win, "SetActive", left);
            bool ready = Until(() => left.CanUseListing && right.CanUseListing);
            left.FindControl<DataGrid>("List")!.SelectedItem = left.Rows.Single(r => r.Name == "Б [2]");
            bool explicitOnly = !RcloneCalls().Any(c => c.Contains("--files-only"));
            bool shown = Flat() && Until(() => left.FlatView);
            Verdict("PANEL-02: Ctrl+B запускает один обход по запросу, архив остаётся файлом",
                ready && explicitOnly && shown && left.Rows.Count == 3 && left.Rows.All(r => !r.IsDir)
                && twins.All(name => left.Rows.Any(r => r.Name == name)) && left.StatusText.Contains("All files")
                && RcloneCalls().Count(c => c.Contains("--files-only") && c.Contains("-R")) == 1, new { ready, explicitOnly, shown });
            if (!shown) return _failed;
            Call(win, "Sync", "mirror");
            Pump(200);
            bool safe = !Asked(win) && !Jobs(win).Running && !RcloneCalls().Any(c => c.Contains("sync"));
            if (Asked(win)) Answer(win, null);
            Verdict("PANEL-02: плоский список без отметок не запускает зеркало всей папки", safe, new { safe });
            foreach (var row in left.Rows) row.Checked = twins.Contains(row.Name);
            bool asked = KeyPress(Key.F5) && Until(() => Asked(win));
            bool cancelled = asked && Answer(win, null) && Copies().Length == 0;
            Verdict("PANEL-02: отмена F5 до записи сохраняет обе отметки",
                cancelled && left.Selection().Count == 2, new { asked, cancelled });
            bool copied = KeyPress(Key.F5) && Answer(win, "") &&
                Until(() => Copies().Length == 2 && !Jobs(win).Running && Jobs(win).Waiting == 0 && right.CanUseListing);
            bool Names(string[] args, string name)
            {
                int i = Array.IndexOf(args, "copyto");
                return i >= 0 && args[i + 1] == Sources.Child(source, name) && args[i + 2] == Sources.Child(target, name);
            }
            Verdict("PANEL-02: F5 сохраняет обе ветви с одинаковым именем, сосед не копируется",
                copied && twins.All(n => Copies().Count(c => Names(c,n)) == 1), new { copied, count = Copies().Length });
            bool back = KeyPress(Key.Escape) && Back();
            Verdict("PANEL-02: Esc возвращает исходную папку и курсор",
                back && left.Path == source && left.CursorRow?.Name == "Б [2]", new { back, cursor = left.CursorRow?.Name });
            Lang.Set("ru");
            Magnifier();
            shown = Until(() => left.FlatView) && left.StatusText.Contains("Все файлы");
            back = Flat() && Back();
            Verdict("PANEL-02: Ctrl и лупа, русский язык и обратное переключение", shown && back, new { shown, back });
            Lang.Set("en");
            win.FindControl<Button>("MidSearch")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(100);
            var search = (SearchWindow)Field(win, "_search")!;
            search.SetKeys(".txt");
            search.Start();
            bool searched = Until(() => !search.Running);
            search.FeedPanel();
            Verdict("PANEL-02: обычная лупа, поиск по расширению и В ПАНЕЛЬ сохраняют обе ветви",
                searched && left.ShowingFound && !left.FlatView && left.Rows.Count == 2 &&
                twins.All(name => left.Rows.Any(r => r.Name == name)), new { searched, count = left.Rows.Count });
            search.Close();
            left.LeaveFound();
            Back();
            left.Open("base", "/S:/flat");
            ready = Until(() => left.CanUseListing);
            var canned = InStand("lsjson-answer.json");
            foreach (var invalid in new[] { """[{"Path":"part.txt"},""", """[{"Path":"../outside.txt"}]""" })
            {
                File.WriteAllText(canned, invalid);
                bool attempted = Flat() && Until(Finished);
                Verdict("PANEL-02: неполный или небезопасный ответ не подменяет панель",
                    ready && attempted && left.CanUseListing && !left.ShowingFound && left.Rows.Count == 0, new { ready, attempted });
            }
            // The limit is a visible truncated list, never an implicit whole-folder action.
            File.WriteAllText(canned, JsonSerializer.Serialize(Enumerable.Range(0, SearchRun.Limit + 1)
                .Select(i => new { Path = $"items/{i}.bin", Size = 0 })));
            bool limited = Flat() && Until(() => left.FlatView, 15000);
            Verdict("PANEL-02: лимит помечен, обход остановлен на 50 000 файлов",
                limited && left.Rows.Count == SearchRun.Limit && left.StatusText.Contains("First 50000"),
                new { limited, count = left.Rows.Count });
            File.Delete(canned);
            left.LeaveFound();
            Back();
            Empty("flat-wait");
            foreach (var action in new[] { "Esc", "tab" })
            {
                Empty("flat-pids");
                bool began = Flat() && Until(() => Patient(() => File.ReadAllText(InStand("flat-pids"))).Trim().Split(' ').Length == 2);
                if (!began) { Verdict("PANEL-02: процесс обхода запущен", false, new { action }); return _failed; }
                var ids = File.ReadAllText(InStand("flat-pids")).Trim().Split(' ').Select(int.Parse).ToArray();
                using var walk = Process.GetProcessById(ids[0]);
                using var child = Process.GetProcessById(ids[1]);
                if (action == "Esc") KeyPress(Key.Escape); else left.Open("local", source);
                bool stopped = Until(() => walk.HasExited && child.HasExited && Finished() && left.CanUseListing, 4000);
                Verdict("PANEL-02: " + action + " завершает обход и дочерний процесс без частичного списка",
                    stopped && !left.ShowingFound && left.Path == (action == "Esc" ? "/S:/flat" : source),
                    new { stopped, parent = walk.HasExited, child = child.HasExited });
            }
            File.Delete(InStand("flat-wait"));
            Close(win);
            Home();
            if (args.Contains("--flat-only")) return _failed;
        }

        if (!args.Contains("--panel-restart") && !args.Contains("--panel-only"))
        {
            Home();
            var win = Window(new Settings { Width = 900, Height = 560, UiFont = "Inter", PanelFont = "Inter" });
            var left = win.FindControl<FilePanel>("LeftPanel")!;
            var right = win.FindControl<FilePanel>("RightPanel")!;
            string first = InStand("diff a"), second = InStand("diff b");
            foreach (var dir in new[] { first, second })
            {
                Directory.CreateDirectory(Path.Combine(dir, "nested"));
                foreach (var item in new[] { "twin.bin", "nested/twin.bin", "error.txt", "missing.txt" })
                {
                    var path = Path.Combine(dir, item);
                    File.WriteAllText(path, dir == first || item == "twin.bin" ? "left" : "xxxx");
                    File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 13, 4, 5, 6, DateTimeKind.Utc));
                }
            }
            File.WriteAllText(Path.Combine(first, "one"), "a");
            File.WriteAllText(Path.Combine(second, "two"), "b");
            left.Open("local", first);
            right.Open("local", second);
            bool ready = Until(() => left.CanUseListing && right.CanUseListing);
            Call(win, "SetActive", left);
            var marked = left.Rows.Single(r => r.Name == "one");
            marked.Checked = true;
            void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DiffWindow? View() => win.OwnedWindows.OfType<DiffWindow>().FirstOrDefault();
            var shortcut = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Source = left, Key = Key.F2, KeyModifiers = KeyModifiers.Shift };
            left.RaiseEvent(shortcut);
            bool opened = Until(() => View()?.Report != null);
            var view = View()!;
            Verdict("DIFF-01: Shift+F2 открывает сравнение без переименования и чтения байтов",
                ready && shortcut.Handled && opened && !Asked(win) && !RcloneCalls().Any(c => c.Contains("--download"))
                && view.Report!.Single(r => r.Path == "nested/twin.bin").Unchecked
                && view.Report!.Single(r => r.Path == "two").IsRight, new { ready, opened, shortcut.Handled });
            if (!opened) return _failed;
            var grid = view.FindControl<DataGrid>("Results")!;
            Pump(120);
            Verdict("DIFF-01: таблица видна в 900×560, заголовок и строки на английском",
                grid.Bounds.Width > 480 && grid.Bounds.Height > 80 && view.Title == "Compare folders" &&
                grid.Columns[1].Header?.ToString() == "Relative path" && view.Report!.Single(r => r.Path == "one").Status == "Left only",
                new { grid.Bounds.Width, grid.Bounds.Height, view.Title });
            File.WriteAllText(InStand("diff-check.txt"), "= twin.bin\n* nested/twin.bin\n! error.txt\n+ one\n- two\n");
            Press(view.FindControl<Button>("Verify")!);
            bool done = Until(() => view.Report?.Any(r => r.Equal && r.Path == "twin.bin") == true);
            var report = view.Report ?? [];
            Verdict("DIFF-01: разные ветви и ошибки, отсутствие ответа не считается совпадением",
                done && report.Single(r => r.Path == "nested").Differs && report.Count(r => r.Failed) == 2
                && RcloneCalls().Count(c => c.Contains("check") && c.Contains("--download")) == 1, new { done });
            view.FindControl<CheckBox>("HideEqual")!.IsChecked = true;
            Pump(60);
            Verdict("DIFF-01: скрываются только подтверждённые совпадения",
                grid.ItemsSource.Cast<DiffRow>().Count() == report.Length - 1, new { report.Length });
            view.Close();
            bool visible = Until(() => marked.Comparison?.IsLeft == true);
            Verdict("DIFF-01: обе панели получают знаки, отметки для операций сохранены",
                visible && marked.Checked && left.Selection().Single() == marked && left.Rows.Single(r => r.Name == "nested").Comparison?.Differs == true
                && right.Rows.Single(r => r.Name == "two").Comparison?.IsRight == true && !right.Rows.Any(r => r.Checked), new { visible });
            right.Reload();
            Verdict("DIFF-01: перечитывание одной панели очищает обе стороны", Until(() => right.CanUseListing)
                && marked.Comparison == null && marked.Checked && right.Rows.All(r => r.Comparison == null), new { marked.Checked });
            Lang.Set("ru");
            Press(win.FindControl<Button>("MidCompare")!);
            bool mouse = Until(() => View()?.Report != null) && View()!.Title == "Сравнение папок";
            View()?.Close();
            Pump(110);
            var esc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = left };
            left.RaiseEvent(esc);
            Verdict("DIFF-01: кнопка между панелями, русский язык и Esc без снятия отметок",
                mouse && esc.Handled && marked.Comparison == null && marked.Checked, new { mouse, esc.Handled });
            Lang.Set("en");
            right.Open("base", "/S:/work");
            ready = Until(() => right.CanUseListing);
            File.WriteAllText(InStand("lsjson-fail"), "yes");
            Press(win.FindControl<Button>("MidCompare")!);
            bool refused = Until(() => View()?.FindControl<TextBlock>("Summary")?.Text == "Comparison failed");
            Verdict("DIFF-01: сбой чтения не превращается в уникальные строки", ready && refused && View()!.Report == null,
                new { ready, refused });
            View()?.Close();
            Pump(100);
            File.Delete(InStand("lsjson-fail"));
            right.Open("base", "/S:/stand-slow");
            ready = Until(() => right.CanUseListing);
            File.Delete(InStand("slow-list-started"));
            Press(win.FindControl<Button>("MidCompare")!);
            bool began = Until(() => File.Exists(InStand("slow-list-started")));
            var slowView = View();
            if (slowView != null) Press(slowView.FindControl<Button>("Done")!);
            Pump(760);
            Verdict("DIFF-01: отмена не оставляет частичный результат",
                ready && began && slowView != null && View() == null && slowView.Report == null && marked.Comparison == null,
                new { ready, began });
            File.Delete(InStand("slow-list-started"));
            Press(win.FindControl<Button>("MidCompare")!);
            began = Until(() => File.Exists(InStand("slow-list-started")));
            right.Open("local", second);
            Pump(800);
            Verdict("DIFF-01: позднее чтение прежней папки отменено без ложных пометок",
                ready && began && View() == null && right.CanUseListing && marked.Comparison == null && !Jobs(win).Running,
                new { ready, began });
            Close(win);
            Home();
            if (args.Contains("--diff-only")) return _failed;
        }

        // A separate process sees only what was durably saved, with no tab cache.
        if (args.Contains("--panel-restart"))
        {
            var stored = Settings.Load();
            bool settingsOk = stored is { ShowFullPath: false, RibbonPinned: true, Streams: 16, SearchBounds.Length: 4 }
                && stored.Routes.GetValueOrDefault("base") == "via";
            var reopened = Window(stored);
            var view = reopened.FindControl<FilePanel>("LeftPanel")!;
            view.Open("base");
            bool root = Until(() => view.CanUseListing) && view.Path == "/";
            view.GoBack();
            bool fresh = view.Path == "/" && view.FindControl<StackPanel>("FolderTabs")!.Children.Count == 1;
            Close(reopened);
            bool error = false;
            SafeFile.Problem += _ => error = true;
            Empty("panel-child-ready");
            if (!SpinWait.SpinUntil(() => File.Exists(InStand("panel-parent-ready")), 10000)) return 3;
            for (int i = 0; i < 32; i++)
            {
                stored.Streams = 20 + i;
                stored.Save();
            }
            return error ? 2 : settingsOk && root && fresh ? 0 : 1;
        }
        {
            Home();
            var seed = new Settings { Width = 1080, Height = 670, UiFont = "Inter", PanelFont = "Inter" };
            seed.Save();
            var older = Settings.Load();
            var newer = Settings.Load();
            var win = Window(older);
            var panel = win.FindControl<FilePanel>("LeftPanel")!;
            var list = panel.FindControl<DataGrid>("List")!;
            bool Arrived(string path) => Until(() => panel.CanUseListing && panel.Path == path);
            var local = Directory.CreateDirectory(InStand("history test")).FullName;
            File.WriteAllText(Path.Combine(local, "a.txt"), "a");
            File.WriteAllText(Path.Combine(local, "z.txt"), "z");
            Call(win, "SetActive", panel);
            Call(win, "ShowFound", "local", local, new Found("z.txt", 1, null));
            bool selected = Arrived(local) && panel.CursorRow?.Name == "z.txt";
            int marked = panel.ApplyMasks(["z.*"], AgeLimit.None, add: false);
            Verdict("PANEL-01: переход из поиска и маска отмечают нужный файл", selected && marked == 1
                && panel.CursorRow?.Checked == true, new { selected, marked });
            panel.Go("local", b, null);
            bool second = Arrived(b);
            panel.GoBack();
            bool back = Arrived(local) && list.SelectedItem is FileRow { Name: "z.txt", Checked: false };
            panel.GoForward();
            bool forward = Arrived(b);
            Verdict("PANEL-01: история возвращает курсор по имени без отметок", selected && second && back && forward,
                new { selected, second, back, forward });

            panel.Open("base", "/S:/start");
            bool start = Arrived("/S:/start");
            panel.Go("base", "/S:/stand-slow", null);
            bool slow = Until(() => File.Exists(InStand("slow-list-started")));
            panel.Go("base", "/S:/next", null);
            bool next = Arrived("/S:/next");
            panel.GoBack();
            bool skipped = Arrived("/S:/start");
            Verdict("PANEL-01: прерванный переход не попадает в историю", start && slow && next && skipped,
                new { start, slow, next, panel.Path });

            panel.Go("base", "/S:/stand-slow", null);
            bool cancelled = panel.CancelReading();
            panel.GoBack();
            bool restored = Arrived("/S:/start");
            panel.GoForward();
            bool retained = Arrived("/S:/next");
            Verdict("PANEL-01: Esc сохраняет прежнюю ветку вперёд", cancelled && restored && retained,
                new { cancelled, restored, retained, panel.Path });

            panel.Open("base", "/D:/stand-drive-missing");
            bool error = Until(() => panel.FindControl<StackPanel>("TabError")!.IsVisible);
            panel.FindControl<Button>("PathCopy")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(80);
            bool copied = Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(win.Clipboard!).GetAwaiter().GetResult()
                == @"D:\stand-drive-missing";
            panel.Open("local");
            bool localAgain = Arrived(b);
            panel.Open("base");
            bool stillMissing = Until(() => panel.FindControl<StackPanel>("TabError")!.IsVisible) && !panel.CanUseListing
                && panel.Path == "/D:/stand-drive-missing" && panel.Rows.Count == 0;
            Verdict("PANEL-01: исчезнувший диск сохраняет адрес при копировании и возврате", error && copied && localAgain && stillMissing,
                new { error, copied, localAgain, stillMissing });
            panel.Open("base", "/S:/session-only");
            bool ready = Arrived("/S:/session-only");
            panel.NewFolderTab();
            bool two = Arrived("/S:/session-only") && panel.FindControl<StackPanel>("FolderTabs")!.Children.Count == 2;
            newer.RibbonPinned = true;
            newer.ShowFullPath = false;
            newer.Routes["base"] = "via";
            newer.Save();
            older.Streams = 16;
            older.Save();
            Call(win, "OpenSearch");
            Pump(100);
            Close(win);
            var latest = Settings.Load();
            Verdict("PANEL-01: закрытие старого окна и поиска сохраняет новые настройки", latest is
                { ShowFullPath: false, RibbonPinned: true, Streams: 16, SearchBounds.Length: 4 }
                && latest.Routes.GetValueOrDefault("base") == "via", new { latest.RibbonPinned, latest.ShowFullPath, latest.Streams });
            var file = InStand("config", "gui-settings.json");
            var text = File.ReadAllText(file);
            var other = Settings.Load();
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--panel-restart")
                { UseShellExecute = false, CreateNoWindow = true })!;
            bool both = Until(() => child.HasExited || File.Exists(InStand("panel-child-ready")), 12000) && !child.HasExited;
            bool writeFailed = false;
            void Failed(string _) => writeFailed = true;
            SafeFile.Problem += Failed;
            try
            {
                Empty("panel-parent-ready");
                for (int i = 0; i < 32; i++)
                {
                    other.Width = 1100 + i;
                    other.Save();
                }
            }
            finally { SafeFile.Problem -= Failed; }
            if (!child.WaitForExit(20000)) { child.Kill(true); child.WaitForExit(); }
            Verdict("PANEL-01: новый процесс читает настройки и начинает с корня без прошлых путей",
                ready && two && !text.Contains("session-only") && !text.Contains("stand-drive-missing") && child.ExitCode == 0,
                new { ready, two, child.ExitCode });

            var migrated = Settings.Load();
            Verdict("PANEL-01: два процесса сохраняют 64 изменения в один файл", both && !writeFailed &&
                child.ExitCode == 0 && migrated is { Streams: 51, Width: 1131 } && !File.Exists(file + ".tmp"),
                new { both, writeFailed, child.ExitCode, migrated.Width, migrated.Streams });
            migrated.MaskSets = [new MaskSet { Name = "panel-check", Text = "*.txt" }];
            migrated.Save();
            var stale = Settings.Load();
            bool adopted = DataStore.Adopt(migrated);
            migrated.Save();
            stale.ExactBytes = true;
            stale.Save();
            Verdict("PANEL-01: сохранение старого окна не возвращает перенесённые маски в настройки",
                adopted && Settings.Load().MaskSets == null && DataStore.LoadMaskSets().Count(m => m.Name == "panel-check") == 1, new { adopted });
            var backup = File.ReadAllText(file + ".bak");
            var untouched = File.ReadAllText(file);
            migrated.Save();
            Verdict("PANEL-01: повтор без изменений сохраняет файл и резервную копию",
                File.ReadAllText(file) == untouched && File.ReadAllText(file + ".bak") == backup, new { });
            var retry = Settings.Load();
            retry.Streams = 12;
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) retry.Save();
            bool unchanged = File.ReadAllText(file) == untouched;
            retry.Save();
            Verdict("PANEL-01: занятый файл остаётся целым, следующий вызов повторяет сохранение",
                unchanged && Settings.Load().Streams == 12 && File.ReadAllText(file + ".bak") == untouched, new { unchanged });
            Home();
            if (args.Contains("--panel-only")) return _failed;
        }

        // The STORAGE buttons are driven through the same dispatcher as a mouse click.
        {
            string alias = Path.Combine(a, "config", "agent.json");
            void Bucket(string name) => File.WriteAllText(alias, JsonSerializer.Serialize(new { aliases = new { backup = name } }));
            Bucket("r2:fixture-one");
            Home();
            var release = InStand("release-test");
            Directory.CreateDirectory(Path.Combine(release, "_archives_private_full"));
            foreach (var name in new[] { "Scope One", "Scope Two", "bad,name" }) Directory.CreateDirectory(Path.Combine(a, name));
            var win = Window(new Settings { ArchiveRoot = release, UiFont = "Inter", PanelFont = "Inter" });
            var panel = win.FindControl<FilePanel>("LeftPanel")!;
            Call(win, "SetActive", panel);
            void Select(params string[] names)
            {
                foreach (var row in panel.Rows) row.Checked = names.Contains(row.Name);
            }
            void Press(string button, bool ctrl = false)
            {
                Empty("worker-calls.txt");
                win.GetType().GetField("_mods", Private)!.SetValue(win, ctrl ? KeyModifiers.Control : KeyModifiers.None);
                Call(win, "Act", button, button);
                win.GetType().GetField("_mods", Private)!.SetValue(win, KeyModifiers.None);
                Pump(130);
            }
            bool Idle() => Until(() => !Jobs(win).Running && Jobs(win).Waiting == 0);
            string[] Syncs() => WorkerCalls().Where(c => c.Contains("Sync-AudionBackup.ps1")).ToArray();
            string[] Backups() => WorkerCalls().Where(c => c.Contains("Backup-AudionArchives.ps1")).ToArray();
            panel.Open("local", b);
            bool ready = Until(() => panel.CanUseListing);
            Select("config");
            Press("SyncSelectedButton");
            bool wrong = ready && !Asked(win) && Syncs().Length == 0;
            if (Asked(win)) Answer(win, null);
            panel.Open("data", a);
            ready = Until(() => panel.CanUseListing && panel.Rows.Any(r => r.Name == "bad,name"));
            Select("bad,name");
            Press("SyncSelectedButton");
            Verdict("STORAGE: чужой корень и запятая не расширяют область SYNC SELECTED",
                wrong && ready && !Asked(win) && Syncs().Length == 0, new { wrong, ready });
            if (Asked(win)) Answer(win, null);
            Select("Scope One", "Scope Two");
            Press("SyncSelectedButton", true);
            bool preview = Until(() => Syncs().Length > 0) && Idle();
            Verdict("STORAGE: Ctrl + SYNC SELECTED передаёт только выбранные папки в DRY RUN",
                preview && Syncs().Length == 1 && Syncs()[0].Contains("-WhatIf") && Syncs()[0].Contains("-Only 'Scope One,Scope Two'")
                && Syncs()[0].Contains("-Root '" + a + "'"), new { preview, calls = Syncs().Length });
            Select("Scope One");
            Press("SyncSelectedButton");
            bool cancelled = Answer(win, null) && Idle() && Syncs().Length == 0;
            Press("SyncSelectedButton");
            bool asked = Until(() => Asked(win));
            Select("Scope Two");
            bool done = asked && Answer(win, "") && Until(() => Syncs().Length > 0) && Idle();
            Verdict("STORAGE: отмена и смена отметок после вопроса не меняют утверждённый выбор",
                cancelled && done && Syncs().Length == 1 && Syncs()[0].Contains("-Only 'Scope One'") && !Syncs()[0].Contains("-WhatIf"),
                new { cancelled, asked, done });
            ready = Until(() => panel.CanUseListing);
            Select("Scope One");
            Press("SyncSelectedButton");
            asked = Until(() => Asked(win));
            var folder = Path.Combine(a, "Scope One");
            Directory.Move(folder, Path.Combine(a, "original-scope"));
            Directory.CreateDirectory(folder);
            Verdict("STORAGE: подмена папки до ответа останавливает запуск",
                ready && asked && Answer(win, "") && Idle() && Syncs().Length == 0, new { ready, asked });
            Press("StackBackupButton");
            bool reviewed = Answer(win, null) && Idle() && Backups().Length == 1 && Backups()[0].Contains("-Status -ShowPlanId");
            Press("StackBackupButton");
            asked = Until(() => Asked(win));
            Bucket("r2:fixture-two");
            bool changed = asked && Answer(win, "") && Idle() && Backups().Length == 1 && !Backups()[0].Contains("-Publish");
            Verdict("STORAGE: при отмене или смене bucket отправки нет", reviewed && changed, new { reviewed, changed });
            Bucket("r2:fixture-one");
            Press("StackBackupButton");
            done = Answer(win, "") && Until(() => Backups().Length == 2) && Idle();
            Verdict("STORAGE: PRIVATE BACKUP связан с просмотренным планом, DATA и адресом",
                done && Backups()[1].Contains("-Publish -ExpectedPlan '" + new string('A', 64) + "'")
                && Backups().All(c => c.Contains("-ArchiveRoot '" + release + "'") && c.Contains("-Root '" + a + "'")
                    && c.Contains("-Remote 'r2:fixture-one/Projects'")), new { done, calls = Backups().Length });
            Close(win);
            File.WriteAllText(alias, """{"aliases":{}}""");
        }

        // Clipboard actions run against this stand's clipboard and folders only.
        {
            Home();
            var win = Window();
            var panel = win.FindControl<FilePanel>("LeftPanel")!;
            var list = panel.FindControl<DataGrid>("List")!;
            var paste = panel.FindControl<Button>("PathPaste")!;
            var copy = panel.FindControl<Button>("PathCopy")!;
            void Put(string text) => Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(win.Clipboard!, text).GetAwaiter().GetResult();
            void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var root = InStand("Folder with spaces");
            Directory.CreateDirectory(root);
            var file = Path.Combine(root, "Карты.txt");
            File.WriteAllText(file, "text");
            panel.Open("local", a);
            Pump(200);
            Verdict("PATH: строка по умолчанию видна, явный выбор сохраняется",
                JsonSerializer.Deserialize<Settings>("{}")!.ShowFullPath &&
                !JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings { ShowFullPath = false }))!.ShowFullPath &&
                panel.FindControl<ScrollViewer>("CrumbScroll")!.IsEffectivelyVisible, new { });
            var before = list.Bounds.Height;
            panel.ShowFullPath(false);
            Pump(100);
            Verdict("PATH: скрывается только путь, кнопки на месте", list.Bounds.Height > before && copy.IsEffectivelyVisible && paste.IsEffectivelyVisible,
                new { before, after = list.Bounds.Height });
            panel.OpenQuickFilter();
            Pump(80);
            Verdict("PATH: фильтр при скрытом пути", panel.FindControl<TextBox>("QuickBox")!.IsEffectivelyVisible, new { });
            panel.CloseQuickFilter();
            Put(file);
            Press(paste);
            Verdict("PATH: открыть папку и поставить курсор на файл", Until(() => panel.Path == root && (list.SelectedItem as FileRow)?.Name == "Карты.txt"), new { panel.Path });
            Press(copy);
            Pump(60);
            Verdict("PATH: копируется папка, даже если выделен файл",
                Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(win.Clipboard!).GetAwaiter().GetResult() == root, new { });
            Put(Path.Combine(root, "missing"));
            Press(paste);
            Pump(250);
            Verdict("PATH: недоступный путь не сбрасывает панель", panel.Path == root && (list.SelectedItem as FileRow)?.Name == "Карты.txt", new { panel.Path });
            var machine = Sources.Get("base");
            Verdict("PATH: адрес в пределах выбранного источника",
                PanelPath.Parse(machine, PanelPath.Copy(machine, "/S:/Карты")) == "/S:/Карты" &&
                PanelPath.Parse(machine, "server:/var") == null && PanelPath.Parse(machine, "/a/../b") == null &&
                PanelPath.Parse(new Source { Key = "data", Root = root }, a) == null, new { });
            panel.Open("base", "/");
            Pump(250);
            Put(@"S:\Обмен");
            Press(paste);
            Verdict("PATH: переход на выбранной машине", Until(() => panel.SourceKey == "base" && panel.Path == "/S:/Обмен"), new { panel.SourceKey, panel.Path });
            Put(@"S:\Другая");
            Press(paste);
            panel.Open("local", root);
            Pump(350);
            Verdict("PATH: смена панели отменяет вставку", panel.SourceKey == "local" && panel.Path == root, new { panel.Path });
            Close(win);
        }

        // Real controls and the stand's clipboard. No terminal is launched.
        {
            Home();
            var settings = new Settings();
            var win = Window(settings);
            var left = win.FindControl<FilePanel>("LeftPanel")!;
            var right = win.FindControl<FilePanel>("RightPanel")!;
            var list = left.FindControl<DataGrid>("List")!;
            var tabs = left.FindControl<StackPanel>("FolderTabs")!;
            var sources = left.FindControl<StackPanel>("SourceRow")!;
            var bar = win.FindControl<Border>("BarFrame")!;
            var row = win.FindControl<FlowRow>("ActionRow")!;
            var hint = ((StackPanel)win.FindControl<Button>("RenameButton")!.Content!).Children[1];
            var paste = left.FindControl<Button>("PathPaste")!;
            void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Ctrl(Control control, Key key) => control.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
                Source = control, Key = key, KeyModifiers = KeyModifiers.Control });
            void Section(string key) { Call(win, "SetSection", key, false); Pump(80); }
            void Resize(int width, int height) { win.Width = width; win.Height = height; Pump(100); }
            void PasteTab(string path)
            {
                Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(win.Clipboard!, path).GetAwaiter().GetResult();
                Ctrl(paste, Key.LeftCtrl);
                Press(paste);
            }
            var targets = Targets.File_;
            Directory.CreateDirectory(Path.GetDirectoryName(targets)!);
            var prior = File.Exists(targets) ? File.ReadAllText(targets) : null;
            File.WriteAllText(targets, JsonSerializer.Serialize(new[] { "base", "home", "second", "router-base" }
                .ToDictionary(k => k, k => new { desc = k })));
            var dir = InStand("Tabs");
            Directory.CreateDirectory(dir);
            foreach (var name in new[] { "a.txt", "b.txt" }) File.WriteAllText(Path.Combine(dir, name), "fixture");
            Section("transport");
            left.Open("local", dir);
            right.Open("local", b);
            bool loaded = Until(() => list.ItemsSource?.Cast<FileRow>().Count() == 2);
            Resize(900, 560);
            // Exercise the styles only. No button click or file operation is raised.
            bool accents = true;
            foreach (var (name, role) in new[] {
                ("CopyButton", "Copy"), ("SyncCopyButton", "Copy"), ("DeleteButton", "Danger"),
                ("MoveButton", "Caution"), ("SyncMirrorButton", "Caution"), ("SyncBiButton", "Caution") })
            {
                var button = win.FindControl<Button>(name)!;
                var face = button.GetVisualDescendants().OfType<ContentPresenter>().First(x => x.Name == "PART_ContentPresenter");
                var label = ((StackPanel)button.Content!).Children.OfType<TextBlock>().First();
                var ink = label.Foreground;
                var rest = face.Background;
                var states = (IPseudoClasses)button.Classes;
                accents &= face.BoxShadow.Count >= 3;
                foreach (var state in new[] { "Hover", "Pressed" })
                {
                    states.Add(state == "Hover" ? ":pointerover" : ":pressed");
                    Pump(20);
                    accents &= Application.Current!.TryGetResource("Action" + role + state, button.ActualThemeVariant, out var fill)
                        && Equals(face.Background, fill) && !Equals(face.Background, rest) && Equals(ink, label.Foreground);
                }
                states.Remove(":pressed");
                states.Remove(":pointerover");
                Pump(20);
                accents &= Equals(face.Background, rest);
            }
            Verdict("UI: нижние акценты, заливка и неизменный текст шести команд", accents, new { });
            var clearLog = win.FindControl<Button>("ClearLogButton")!;
            var copyLog = win.FindControl<Button>("CopyLogButton")!;
            Verdict("UI: кнопки журнала внутри рамки", copyLog.IsEffectivelyVisible && clearLog.IsEffectivelyVisible &&
                clearLog.TranslatePoint(new Point(clearLog.Bounds.Width, 0), win) is { } edge && edge.X < win.Bounds.Width - 10,
                new { clearLog.Bounds });
            var lines = row.Children.OfType<Button>().GroupBy(c => c.Bounds.Y).ToList();
            bool centred = lines.Count > 1 && lines.All(l => Math.Abs(l.First().Bounds.Left + l.Last().Bounds.Right - row.Bounds.Width) <= 2);
            Verdict("UI: центр каждой строки и АВТО на малом экране",
                !hint.IsVisible && centred && !bar.IsVisible && win.FindControl<Button>("RouteChoice")!.IsVisible,
                new { hint.IsVisible, row.Bounds.Width, lines = lines.Select(l => new { l.First().Bounds.Left, l.Last().Bounds.Right }) });
            Verdict("UI: активная машина в первой строке, остальные в меню",
                sources.Children.Count == 8 && sources.Children.OfType<ToggleButton>().Single(c => c.IsChecked == true).IsVisible
                && sources.Children.Any(c => !c.IsVisible) && left.FindControl<Button>("MoreSources")!.IsVisible, new { sources.Bounds });
            settings.AutoHints = false;
            Call(win, "ApplyButtonRow");
            bool forced = hint.IsVisible;
            settings.AutoHints = true;
            Resize(900, 700);
            bool wrapped = !hint.IsVisible;
            Resize(1600, 800);
            bool wide = hint.IsVisible;
            settings.HideHints = true;
            Call(win, "ApplyButtonRow");
            Verdict("UI: АВТО при расширении и оба ручных режима", forced && wrapped && wide && !hint.IsVisible, new { forced, wrapped, wide });
            list.SelectedIndex = 1;
            left.SetMarks(true);
            var selected = list.SelectedItem;
            left.FocusList();
            Ctrl(list, Key.F1);
            bool expanded = bar.IsVisible;
            Ctrl(list, Key.F1);
            Section("tunnel");
            Verdict("UI: лента и смена REMOTE → TUNNEL сохраняют курсор и отметки", loaded && expanded && !bar.IsVisible
                && list.SelectedItem == selected && selected is FileRow { Checked: true } && right.Path == b, new { loaded, expanded, left.Path });
            var pin = win.FindControl<ToggleButton>("RibbonPin")!;
            pin.IsChecked = true;
            Press(pin);
            Section("transport");
            bool pinned = bar.IsVisible && settings.RibbonPinned;
            Ctrl(list, Key.F1);
            Section("setup");
            Verdict("UI: закрепление ленты отдельно от SETUP", pinned && !settings.RibbonPinned && bar.IsVisible
                && !win.FindControl<StackPanel>("RibbonControls")!.IsVisible, new { pinned, bar.IsVisible });
            Section("transport");
            var beforeCalls = RcloneCalls().Length;
            var actions = (MenuFlyout)Call(left, "SourceActions", "base")!;
            var targetsShown = (Target[])typeof(MainWindow).GetMethod("TerminalTargets", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
            Verdict("UI: меню машины и терминалы роутеров без чтения другой папки", actions.Items.Count == 2 &&
                targetsShown.Select(t => t.Key).SequenceEqual(new[] { "base", "home", "second", "router-base" })
                && left.Path == dir && RcloneCalls().Length == beforeCalls, new { left.Path, actions.Items.Count });
            if (prior == null) File.Delete(targets);
            else File.WriteAllText(targets, prior);
            PasteTab(a);
            bool added = Until(() => tabs.Children.Count == 2 && left.Path == a);
            PasteTab(Path.Combine(dir, "absent"));
            Pump(200);
            Verdict("NAV: Ctrl+вставка добавляет лишь проверенную папку", added && tabs.Children.Count == 2 && left.Path == a && right.Path == b,
                new { added, left.Path, tabs.Children.Count });
            Ctrl(list, Key.Tab);
            bool cursor = Until(() => list.SelectedItem is FileRow { Name: "b.txt", Checked: false });
            Verdict("NAV: возврат к имени без старых отметок", cursor && left.Path == dir && tabs.Children.Count == 2, new { cursor, left.Path });
            Ctrl(list, Key.T);
            left.Go("local", a, null);
            left.GoBack();
            bool back = left.Path == dir;
            left.GoForward();
            bool forward = left.Path == a;
            Ctrl(list, Key.W);
            Verdict("NAV: Ctrl+T, своя история, Ctrl+W", back && forward && tabs.Children.Count == 2, new { back, forward, tabs.Children.Count });
            left.Open("base", "/S:/A");
            left.NewFolderTab();
            left.Open("base", "/S:/B");
            left.Open("home", "/E:/C");
            left.Open("base");
            Pump(350);
            Verdict("NAV: BASE → HOME → BASE и независимая правая панель", left.SourceKey == "base" && left.Path == "/S:/B"
                && tabs.Children.Count == 2 && right.Path == b, new { left.SourceKey, left.Path, rightPath = right.Path });
            left.SwapLocations(right);
            bool swap = left.Path == b && right.Path == "/S:/B" && right.FindControl<StackPanel>("FolderTabs")!.Children.Count == 2;
            left.SwapLocations(right);
            Verdict("NAV: обе группы переезжают при Ctrl+U", swap && tabs.Children.Count == 2 && left.Path == "/S:/B", new { swap });
            var error = left.FindControl<StackPanel>("TabError")!;
            Empty("lsjson-fail");
            left.ReloadNow();
            bool failed = Until(() => error.IsVisible) && left.Path == "/S:/B" && !list.ItemsSource!.Cast<FileRow>().Any();
            Home();
            Press(left.FindControl<Button>("RetryTab")!);
            bool retry = Until(() => tabs.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(s => (string?)s.Tag == "check"));
            Press(left.FindControl<Button>("RootTab")!);
            Verdict("NAV: ошибка, повтор и явный переход к дискам", failed && retry && !error.IsVisible && left.Path == "/", new { failed, retry, left.Path });
            left.ResetLocations();
            left.Open("base");
            Verdict("NAV: новая DATA начинает с корня без старых вкладок", tabs.Children.Count == 1 && left.Path == "/", new { left.Path, tabs.Children.Count });
            Close(win);
        }

        // NET: two independent panels, deterministic replies from the stand worker.
        {
            Home();
            var win = Window();
            var left = win.FindControl<FilePanel>("LeftPanel")!;
            var right = win.FindControl<FilePanel>("RightPanel")!;
            var error = left.FindControl<StackPanel>("TabError")!;
            var problem = left.FindControl<TextBlock>("TabProblem")!;
            var tabs = left.FindControl<StackPanel>("FolderTabs")!;
            var paste = left.FindControl<Button>("PathPaste")!;
            void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bool Ready(FilePanel panel) => Until(() => panel.CanUseListing);
            void Reply(string name) => File.WriteAllText(InStand("lsjson-answer.json"),
                JsonSerializer.Serialize(new[] { new { Name = name, Size = 1, IsDir = false, ModTime = DateTime.UtcNow } }));
            Call(win, "SetSection", "transport", false);
            left.Open("base", "/S:/empty");
            right.Open("base", "/D:/stand-drive-missing");
            bool empty = Ready(left) && left.Rows.Count == 0;
            var rightError = right.FindControl<StackPanel>("TabError")!;
            bool drive = Until(() => rightError.IsVisible) && right.FindControl<TextBlock>("TabProblem")!.Text!.Contains("Drive unavailable");
            Verdict("NET: пустая папка прочитана, пропавший диск той же машины показан отдельно",
                empty && drive && left.CanUseListing && !right.CanUseListing && right.Path == "/D:/stand-drive-missing",
                new { empty, drive, right.StatusText });
            left.Open("base", "/S:/stand-folder-missing");
            bool missing = Until(() => error.IsVisible) && !problem.Text!.Contains("Drive unavailable");
            Sources.LanUp["base"] = true;
            left.UpdateSourceCaptions();
            Verdict("NET: пропавшая папка и успешная TCP-проба не означают исчезновение диска или готовность",
                missing && !left.CanUseListing && error.IsVisible && left.Path == "/S:/stand-folder-missing",
                new { missing, problem.Text });
            right.Open("local", b);
            Reply("first.txt");
            left.Open("base", "/S:/active");
            bool first = Ready(left) && Ready(right);
            left.SetMarks(true);
            Call(win, "AfterRouteChange");
            bool kept = left.CanUseListing && left.Rows.Single().Checked;
            Reply("second.txt");
            Sources.Picked["base"] = "via";
            Call(win, "AfterRouteChange");
            bool cleared = !left.CanUseListing && left.Rows.Count == 0;
            bool routed = Ready(left) && left.CursorRow?.Name == "second.txt" && !left.CursorRow.Checked;
            Verdict("NET: неизменная проба сохраняет отметки, смена маршрута сразу убирает прежний список",
                first && kept && cleared && routed && RcloneCalls().Any(c => c.Contains("base-via:/S:/active"))
                && Sources.RouteInfo("base").Contains("manual"), new { first, kept, cleared, routed });
            left.Open("base", "/S:/stand-slow");
            bool started = Until(() => File.Exists(InStand("slow-list-started")));
            bool loading = tabs.GetVisualDescendants().OfType<Border>().Any(c => c.Classes.Contains("reading"));
            var esc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = left };
            Call(win, "SetActive", left);
            left.RaiseEvent(esc);
            bool cancelled = !left.CanUseListing && left.Rows.Count == 0 && !error.IsVisible && esc.Handled;
            Verdict("NET: Esc отменяет чтение и не даёт ложного успеха", started && loading && cancelled,
                new { started, loading, cancelled, left.StatusText });
            left.Open("home");
            left.Open("base");
            Verdict("NAV: после Esc возврат на машину открывает последнюю прочитанную папку",
                Ready(left) && left.Path == "/S:/active", new { left.Path });
            left.Go("base", "/S:/stand-slow", null);
            left.Open("home");
            left.Open("base");
            Verdict("NAV: возврат к последней прочитанной папке после прерванного перехода",
                Ready(left) && left.Path == "/S:/active", new { left.Path });
            // Wait for the worker to send the first A without pumping the UI dispatcher.
            // A second visit with the same key and path must not inherit that result.
            Reply("late.txt");
            left.Open("base", "/S:/A");
            bool sent = SpinWait.SpinUntil(() => File.Exists(InStand("first-a-sent")), 8000);
            left.Open("home", "/C:/B");
            Reply("current.txt");
            left.Open("base", "/S:/A");
            bool current = Ready(left);
            Verdict("NET: ответ первого A не подменяет второй A", sent && current && left.CursorRow?.Name == "current.txt" && left.Path == "/S:/A",
                new { sent, current, left.Path, left.CursorRow?.Name });
            Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(win.Clipboard!, @"S:\stand-slow").GetAwaiter().GetResult();
            Press(paste);
            bool pasting = Until(() => RcloneCalls().Any(c => c.Contains("--stat") && c.Contains("base-via:/S:/stand-slow")));
            Sources.Picked["base"] = "home";
            Call(win, "AfterRouteChange");
            Pump(850);
            Verdict("NET: вставка отменяется при смене маршрута", pasting && left.Path == "/S:/A" && left.CanUseListing, new { pasting, left.Path });
            Clouds("drive", "drive");
            left.Open("cloud-alpha", "old");
            bool old = Ready(left);
            var prior = Sources.Capture(left.SourceKey)!;
            Clouds("dropbox", "drive");
            left.CheckLocation();
            bool replaced = !prior.Current && !left.CanUseListing && error.IsVisible && left.Rows.Count == 0;
            left.Reload();
            bool held = error.IsVisible;
            Press(left.FindControl<Button>("RetryTab")!);
            Verdict("NET: новое подключение под тем же именем ждёт явного повтора",
                old && replaced && held && Ready(left), new { old, replaced, held });
            Sources.SetClouds(Array.Empty<Source>());
            left.CheckLocation();
            Call(win, "SetActive", left);
            Call(win, "Mkdir");
            Call(win, "Sync", "mirror");
            Pump(100);
            bool blocked = !Asked(win) && !Jobs(win).Running;
            if (Asked(win)) Answer(win, null);
            Verdict("NET: удалённое облако не становится LOCAL, F7 и F12 не запускаются",
                blocked && !left.CanUseListing && left.Path == "old" && left.SourceKey == "cloud-alpha" && error.IsVisible &&
                Sources.Get(left.SourceKey).Missing && Sources.LocalPath(left.SourceKey, left.Path) == null,
                new { blocked, left.Path, left.SourceKey });
            left.Open("base", "/S:/active");
            Ready(left);
            Call(win, "Mkdir");
            bool prompt = Until(() => Asked(win));
            Sources.Picked["base"] = "via";
            if (prompt) Answer(win, "not-created");
            Pump(250);
            Verdict("NET: смена маршрута пока открыт вопрос не перенаправляет запись",
                prompt && !RcloneCalls().Any(c => c.Contains("mkdir")), new { prompt });
            left.Open("base", "/S:/stand-slow");
            DataRoot.Choose(b);
            Sources.Rebuild();
            left.ResetLocations();
            left.Open("local", b);
            Pump(850);
            Verdict("NET: смена DATA во время чтения аннулирует старую папку",
                left.SourceKey == "local" && left.Path == b && left.CanUseListing && tabs.Children.Count == 1, new { left.SourceKey, left.Path });
            Close(win);
        }

        // A queue held by the stand, with no delay assumptions and no real writes by rclone.
        {
            Home();
            var win = Window();
            var left = win.FindControl<FilePanel>("LeftPanel")!;
            var right = win.FindControl<FilePanel>("RightPanel")!;
            var jobs = Jobs(win);
            var results = new List<(bool Ok, string Text)>();
            jobs.Finished += (job, ok, lines) =>
            {
                if (job.Title != "hold") results.Add((ok, string.Join(" ", lines)));
            };
            var source = InStand("queue-source");
            var target = InStand("queue-target");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "approved.txt"), "test");
            void Hold(ManualResetEventSlim gate) => jobs.Enqueue(new Job
            {
                Title = "hold", Work = (_, token) => { gate.Wait(12000, token); return new(); }
            });
            bool Finish(ManualResetEventSlim gate)
            {
                gate.Set();
                return Until(() => !jobs.Running && jobs.Waiting == 0);
            }
            bool MkdirQueued(ManualResetEventSlim gate)
            {
                results.Clear();
                Empty("rclone-calls.txt");
                Call(win, "SetActive", left);
                Call(win, "Mkdir");
                if (!Until(() => Asked(win))) return false;
                Hold(gate);
                return Answer(win, "guarded") && Until(() => jobs.Waiting == 1);
            }
            bool Refused(string verb) => results.Count == 1 && !results[0].Ok && results[0].Text.Length > 0
                && !RcloneCalls().Any(args => args.Contains(verb));
            left.Open("local", source);
            right.Open("local", target);
            Call(win, "SetActive", left);
            bool ready = Until(() => left.CanUseListing && right.CanUseListing && left.Rows.Count == 1);
            var initial = right.ListedFolder;
            Call(win, "Copy", false);
            bool asked = Until(() => Asked(win));
            using (var gate = new ManualResetEventSlim())
            {
                Hold(gate);
                bool queued = asked && Answer(win, "") && Until(() => jobs.Waiting == 1);
                Directory.Move(target, InStand("original-queue-target"));
                Directory.CreateDirectory(target);
                bool changed = initial != null && initial != PathGuard.Identify(target);
                bool done = Finish(gate);
                Verdict("SAFE: F5 не пишет в подменённую папку под тем же именем",
                    ready && queued && changed && done && Refused("copyto"),
                    new { ready, queued, changed, done, count = results.Count });
            }
            var marker = InStand("remote-volume");
            foreach (var replacement in new[] { "other", "", "offline", "same", "no-id" })
            {
                using var gate = new ManualResetEventSlim();
                File.WriteAllText(marker, replacement == "no-id" ? "" : "same");
                left.Open("base", "/S:/work-" + (replacement == "" ? "lost" : replacement));
                bool queued = Until(() => left.CanUseListing) && MkdirQueued(gate);
                if (replacement != "no-id") File.WriteAllText(marker, replacement);
                bool done = Finish(gate);
                bool expected = replacement is "same" or "no-id";
                bool ran = RcloneCalls().Any(args => args.Contains("mkdir"));
                Verdict("SAFE: удалённый корень F7, " + (replacement == "" ? "ID пропал" : replacement),
                    queued && done && (expected ? ran : Refused("mkdir")), new { queued, done, ran });
            }
            File.Delete(marker);
            left.Open("base", "/S:/work");
            Sources.Picked["base"] = "home";
            left.CheckLocation();
            using (var gate = new ManualResetEventSlim())
            {
                bool queued = Until(() => left.CanUseListing) && MkdirQueued(gate);
                Sources.Picked["base"] = "via";
                bool done = Finish(gate);
                Verdict("SAFE: смена маршрута в очереди отменяет F7", queued && done && Refused("mkdir"),
                    new { queued, done, count = results.Count });
            }
            Clouds("drive", "drive");
            left.Open("cloud-alpha", "from");
            using (var gate = new ManualResetEventSlim())
            {
                bool queued = Until(() => left.CanUseListing) && MkdirQueued(gate);
                Clouds("dropbox", "drive");
                bool done = Finish(gate);
                Verdict("SAFE: подмена облака с прежним именем останавливает запуск", queued && done && Refused("mkdir"),
                    new { queued, done, count = results.Count });
            }
            left.Open("local", source);
            using (var gate = new ManualResetEventSlim())
            {
                bool queued = Until(() => left.CanUseListing) && MkdirQueued(gate);
                DataRoot.Choose(b);
                bool done = Finish(gate);
                Verdict("SAFE: замена DATA в очереди останавливает запуск", queued && done && Refused("mkdir"),
                    new { queued, done, count = results.Count });
                DataRoot.Choose(a);
            }
            results.Clear();
            bool valid = true, started = false, remembered = false, next = false;
            using (var gate = new ManualResetEventSlim())
            {
                var guarded = new Job
                {
                    Title = "preflight",
                    TargetProblem = () => valid ? null : "changed",
                    Before = token => { gate.Wait(12000, token); return new(); },
                    Work = (_, _) => { started = true; return new(); },
                    OnSuccess = () => remembered = true,
                    Then = new Job { Work = (_, _) => { next = true; return new(); } }
                };
                jobs.Enqueue(guarded);
                valid = false;
                var done = Finish(gate);
                Verdict("SAFE: после фоновой проверки повторно сверяется цель, нет запуска, успеха и второго шага",
                    done && !started && !remembered && !next && results.Count == 1 && results[0].Text.Contains("changed"),
                    new { done, started, remembered, next });
            }
            Close(win);
        }

        // File plans: no real deletions or external processes except the stand worker.
        {
            Home();
            var win = Window();
            var left = win.FindControl<FilePanel>("LeftPanel")!;
            var right = win.FindControl<FilePanel>("RightPanel")!;
            var jobs = Jobs(win);
            var source = InStand("review-left");
            var target = InStand("review-right");
            foreach (var root in new[] { source, target }) Directory.CreateDirectory(Path.Combine(root, "docs"));
            string src = Path.Combine(source, "docs", "deep.txt"), dst = Path.Combine(target, "docs", "deep.txt");
            File.WriteAllText(src, "new content");
            File.WriteAllText(dst, "old");
            var log = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> heard = lines => log.AddRange(lines.Select(l => l.Text));
            Journal.Lines += heard;
            bool Idle() => Until(() => !jobs.Running && jobs.Waiting == 0);
            bool Ready()
            {
                left.Open("local", source);
                right.Open("local", target);
                Call(win, "SetActive", left);
                Empty("rclone-calls.txt");
                return Until(() => left.CanUseListing && right.CanUseListing);
            }
            bool Writes(string verb) => RcloneCalls().Any(c => c.Contains(verb) && !c.Contains("--dry-run"));
            bool Shows(params string[] parts)
            {
                if (!Until(() => Asked(win))) return false;
                var prompt = win.OwnedWindows.OfType<Dialog>().Single();
                var words = string.Join(" ", prompt.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
                return parts.All(part => words.Contains(part)) && !prompt.FindControl<Button>("OkButton")!.IsDefault;
            }
            var ready = Ready();
            Call(win, "Copy", false);
            var shown = Shows("deep.txt", "COPY AND REPLACE", "11 B");
            if (Asked(win))
            {
                var dialog = win.OwnedWindows.OfType<Dialog>().Single();
                var toggle = dialog.FindControl<Button>("PlanToggle")!;
                var list = dialog.FindControl<ListBox>("PlanRows")!;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump(50);
                shown &= list.IsVisible && list.Items.Cast<string>().Any(t => t.Contains("deep.txt")) && dialog.Bounds.Height < 560;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                shown &= !list.IsVisible && dialog.FindControl<ScrollViewer>("Overview")!.IsVisible;
            }
            Answer(win, null);
            Verdict("SAFE-02: F5 видит вложенную замену, отмена не запускает копирование", ready && shown && !Writes("copy"),
                new { ready, shown });
            ready = Ready();
            Call(win, "Copy", true);
            shown = Shows("deep.txt", "MOVE AND REPLACE");
            File.AppendAllText(dst, " modified after review");
            Answer(win, "");
            var stale = Idle() && log.Any(l => l.Contains("Plan changed") && l.Contains("deep.txt"));
            Verdict("SAFE-02: F6 отклоняет изменённое вложенное назначение", ready && shown && stale && !Writes("move"),
                new { ready, shown, stale });
            ready = Ready();
            Call(win, "Delete", true);
            shown = Shows("11 B");
            File.WriteAllText(Path.Combine(source, "docs", "late.txt"), "arrived");
            Answer(win, "");
            var noPurge = Idle() && !Writes("purge");
            Verdict("SAFE-02: новая запись внутри удаляемой папки останавливает F8", ready && shown && noPurge,
                new { ready, shown, noPurge });
            var fake = InStand("plan-log");
            File.WriteAllText(fake, JsonSerializer.Serialize(new { level = "notice", skipped = "copy", size = 11, @object = "docs/deep.txt" }));
            ready = Ready();
            Call(win, "Sync", "copy");
            shown = Shows("COPY AND REPLACE", "deep.txt", "11 B");
            Answer(win, "");
            bool copied = Idle() && Writes("copy") && RcloneCalls().Count(c => c.Contains("copy") && c.Contains("--dry-run")) == 2;
            Verdict("SAFE-02: F11 показывает конфликт и повторяет пробу до записи", ready && shown && copied, new { ready, shown, copied });
            File.WriteAllText(fake, JsonSerializer.Serialize(new { level = "notice", skipped = "delete", size = 7, @object = "old.txt" }));
            ready = Ready();
            Call(win, "Sync", "mirror");
            shown = Shows("Deletions (1)", "old.txt");
            File.WriteAllText(fake, JsonSerializer.Serialize(new { level = "notice", skipped = "delete", size = 7, @object = "other.txt" }));
            Answer(win, "");
            bool changed = Idle() && !Writes("sync");
            Verdict("SAFE-02: F12 сверяет имена удалений даже при равных числах и объёме", ready && shown && changed, new { ready, shown, changed });
            ready = Ready();
            File.WriteAllText(fake, "invalid-plan");
            Call(win, "Sync", "mirror");
            var refused = Until(() => log.Any(l => l.Contains("Could not verify the full plan")));
            Verdict("SAFE-02: неполный план не даёт разрешения на запись", ready && refused && !Asked(win) && !Writes("sync"), new { ready, refused });
            if (Asked(win)) Answer(win, null);
            File.Move(fake, fake + ".used");
            ready = Ready();
            File.WriteAllText(InStand("slow-plan"), "on");
            Call(win, "Sync", "copy");
            var began = Until(() => File.Exists(InStand("plan-started")));
            var esc = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = left };
            left.RaiseEvent(esc);
            bool cancelled = Until(() => log.Any(l => l.Contains("Check cancelled")));
            Verdict("SAFE-02: Esc во время подсчёта не открывает вопрос и не запускает передачу",
                ready && began && esc.Handled && cancelled && !Asked(win) && !Writes("copy"), new { ready, began, cancelled });
            File.Move(InStand("slow-plan"), InStand("slow-plan.used"));
            int ran = 0;
            Job Success() => new() { Work = (_, _) => { ran++; return new(); } };
            jobs.EnqueuePlan(Success(), new Job { Work = (_, _) => new() { "fixture failure" } }, Success());
            jobs.Enqueue(Success());
            var reported = Idle() && log.Any(l => l.Contains("completed 1") && l.Contains("skipped 1") && l.Contains("errors 1"));
            Verdict("SAFE-02: ошибка пропускает остаток своего плана, независимая очередь продолжает работу",
                reported && ran == 2, new { reported, ran });
            jobs.EnqueuePlan(new Job { Work = (_, token) => { token.WaitHandle.WaitOne(5000); token.ThrowIfCancellationRequested(); return new(); } }, Success());
            jobs.Stop();
            var stopped = Idle() && log.Any(l => l.Contains("interrupted 1") && l.Contains("skipped 1"));
            Verdict("SAFE-02: СТОП отличает прерванное от пропущенного", stopped && ran == 2, new { stopped, ran });
            Journal.Lines -= heard;
            Close(win);
        }

        // ------------------------------------------------------------ AST-M01
        // The config of a cloud session is encrypted: read as text it has no section. The routes
        // of the machines are read from the plain rclone.conf of the data folder all the same.
        {
            Home();
            Sources.LanUp["base"] = false; Sources.LanUp["direct"] = false; Sources.LanUp["cloud"] = false;
            var before = new { configured = Rclone.Configured("base-via:"), route = Sources.RouteName("base"), path = Sources.RemotePath("base", "/C:/probe") };
            Rclone.SessionConfig = InStand("encrypted-session.conf");
            Rclone.SessionEnv["RCLONE_CONFIG_PASS"] = "fixture-password";
            var after = new { configured = Rclone.Configured("base-via:"), route = Sources.RouteName("base"), path = Sources.RemotePath("base", "/C:/probe") };
            Verdict("маршруты машин читаются и при зашифрованной сессии облаков",
                before.configured && before.route == Sources.RouteVia && before.Equals(after), new { before, after });
        }

        // ------------------------------------------------------------ AST-M02
        // A job runs with a child of its own, another waits in the queue. The cross asks; "no"
        // keeps the window and the work; "yes" takes the job, its child and the queue.
        {
            Home();
            var window = Window();
            var jobs = Jobs(window);
            jobs.Enqueue(new Job { Title = "a job with a child", Exe = InStand("Worker", "Worker.exe"), Args = new() { "--parent" } });
            var child = Process.GetProcessById(((Process)Field(jobs, "_current")!).Id);
            jobs.Enqueue(new Job { Title = "must not start", Exe = InStand("Worker", "Worker.exe"), Args = new() { "--marker", "queued-marker.txt" } });
            // The stub is still writing the file when it first shows: read with patience, and only a whole number counts.
            int pid = 0;
            bool born = Until(() => File.Exists(InStand("descendant-pid.txt")) && int.TryParse(Patient(() => File.ReadAllText(InStand("descendant-pid.txt"))), out pid));
            var descendant = born ? Process.GetProcessById(pid) : null;

            Call(window, "ChooseDataFolder", b); Pump(120);
            bool folderKept = DataRoot.Path_ == a;

            window.Close(); Pump(60);
            bool asks = Asked(window);
            Answer(window, null);
            bool noKeeps = window.IsVisible && !child.HasExited && jobs.Waiting == 1;

            window.Close();
            Answer(window, ""); Pump(200);
            bool killed = child.HasExited && (descendant?.HasExited ?? false);
            Pump(2700);
            bool silent = !File.Exists(InStand("marker-after-close.txt")) && !File.Exists(InStand("queued-marker.txt"));
            Verdict("закрытие окна спрашивает и останавливает задание с очередью",
                born && folderKept && asks && noKeeps && killed && jobs.Waiting == 0 && silent,
                new { born, folderKept, asks, noKeeps, killed, waiting = jobs.Waiting, silent });
        }

        // ------------------------------------------------------------ the job that left a helper behind
        // A job ends and leaves a child that holds its output open for twelve seconds - a script
        // that started a helper and went. The job is over when its process is: the next of the
        // queue starts within a few seconds, and the helper is left alone - it may be a tunnel.
        // The runner used to wait for the end of the output with no limit: the job stayed
        // "running" for as long as the helper lived, and STOP found nothing to kill (10.10.2026).
        {
            Home();
            var window = Window();
            var jobs = Jobs(window);
            jobs.Enqueue(new Job { Title = "a job that leaves a helper", Exe = InStand("Worker", "Worker.exe"), Args = new() { "--leave" } });
            jobs.Enqueue(new Job { Title = "the next of the queue", Exe = InStand("Worker", "Worker.exe"), Args = new() { "--quick", "after-leave.txt" } });
            int pid = 0;
            bool left = Until(() => File.Exists(InStand("left-pid.txt")) && int.TryParse(Patient(() => File.ReadAllText(InStand("left-pid.txt"))), out pid));
            Process? helper = null;
            try { if (left) helper = Process.GetProcessById(pid); } catch { }
            var timer = Stopwatch.StartNew();
            bool went = Until(() => File.Exists(InStand("after-leave.txt")), 8000);
            long took = timer.ElapsedMilliseconds;
            bool idle = Until(() => !jobs.Running, 3000);
            bool spared = helper is { HasExited: false };
            Verdict("задание, оставившее помощника с открытым выводом, кончается само, и очередь идёт дальше",
                left && went && idle && spared, new { left, went, took, idle, spared });
            // The helper is the stand's own: ended by its handle, so nothing of the probe stays behind.
            try { if (helper is { HasExited: false }) helper.Kill(); } catch { }
            Until(() => !jobs.Running, 14000);
            Close(window);
        }

        // ------------------------------------------------------------ AST-M03
        // Two clouds of one kind copy between themselves on the side of the provider: the flag
        // goes to COPY (and to its count), MIRROR and BISYNC - and to none of them between kinds.
        {
            Home();
            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            var right = window.FindControl<FilePanel>("RightPanel")!;
            var rounds = new List<object>();
            bool all = true;
            foreach (var (mode, from, to, wanted) in new[] { ("copy", "drive", "drive", true), ("mirror", "drive", "drive", true), ("bisync", "drive", "drive", true), ("mirror", "drive", "dropbox", false) })
            {
                Clouds(from, to);
                left.Open("cloud-alpha", "from"); right.Open("cloud-beta", "to");
                all &= Until(() => left.CanUseListing && right.CanUseListing);
                Empty("rclone-calls.txt");
                Call(window, "Sync", mode);
                Answer(window, "");
                Until(() => !Jobs(window).Running, 6000); Pump(120);
                var calls = RcloneCalls().Where(call => call.Contains(mode == "mirror" ? "sync" : mode)).ToArray();
                bool ok = calls.Any(c => c.Contains("--dry-run")) && calls.Any(c => !c.Contains("--dry-run")) && calls.All(call => call.Contains("--server-side-across-configs") == wanted);
                all &= ok;
                rounds.Add(new { mode, from, to, wanted, calls = calls.Length, ok });
            }
            Verdict("копия между облаками одного вида идёт на их стороне", all, rounds);
            Close(window);
        }

        // ------------------------------------------------------------ AST-M04
        // The clouds of DATA A are still being asked for (a slow answer) when DATA B is chosen.
        // At once nothing of A is left in the window; its late answer does not come back; what
        // its session refreshed is saved into A; a panel that stood in A does not stay there.
        {
            Home();
            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            var right = window.FindControl<FilePanel>("RightPanel")!;
            Call(window, "SetSection", "mirror", true);
            left.Open("data", a); right.Open("data", a); Pump(120);
            SessionOfA();
            var clock = Stopwatch.StartNew();
            Call(window, "OpenClouds"); Thread.Sleep(120);
            var change = (Task)Call(window, "ChooseDataFolder", b)!;
            var atOnce = new
            {
                session = Rclone.SessionConfig is null, password = !Rclone.SessionEnv.ContainsKey("RCLONE_CONFIG_PASS"),
                clouds = !Sources.All.Values.Any(source => source.Cloud), panels = !left.Path.StartsWith(a) && !right.Path.StartsWith(a),
            };
            // The change is waited for by what it does, not by the clock: the script that makes the
            // new folder ready takes as long as a cold PowerShell does. Then the late answer of A
            // (2.6 s after it was asked) is given its time to arrive - and to be dropped.
            Until(() => change.IsCompleted, 40000);
            Until(() => Rclone.SessionConfig == Path.Combine(b, "session.conf"), 10000);
            Pump((int)Math.Max(300, 3600 - clock.ElapsedMilliseconds));
            var clouds = Sources.All.Values.Where(source => source.Cloud).Select(source => source.Key).ToArray();
            var saves = WorkerCalls().Where(line => line.Contains("Get-Clouds.ps1") && line.Contains("-Save")).ToArray();
            bool ok = atOnce.session && atOnce.password && atOnce.clouds && atOnce.panels
                && DataRoot.Path_ == b && Rclone.SessionConfig == Path.Combine(b, "session.conf")
                && clouds.SequenceEqual(new[] { "cloud-beta" }) && saves.Length == 1 && saves[0].Contains(a);
            Verdict("папка данных меняется вместе со своей сессией облаков и панелями", ok,
                new { atOnce, data = Path.GetFileName(DataRoot.Path_), session = FolderOf(Rclone.SessionConfig), clouds, savedIntoA = saves.Length == 1 && saves[0].Contains(a) });
            Close(window);
        }

        // ------------------------------------------------------------ AST-M05
        // A data folder with nothing in it gets the frame of its addresses from the real script;
        // a second run leaves the file byte for byte; with the file gone the ADDRESSES wizard
        // lays it out again and opens.
        {
            Home();
            var window = Window();
            var fresh = InStand("Audion Backup Fresh " + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(fresh);
            var choose = (Task)Call(window, "ChooseDataFolder", fresh)!;
            Until(() => choose.IsCompleted, 20000); Pump(400);
            var targets = Path.Combine(fresh, "Tunnel", "RemoteDesktop", "config", "targets.json");
            bool laidOut = File.Exists(targets);
            bool kept = false, back = false, wizard = false;
            if (laidOut)
            {
                var original = File.ReadAllBytes(targets);
                var again = (Task<bool>)Call(window, "PrepareData", "")!;
                Until(() => again.IsCompleted, 20000);
                kept = again.IsCompleted && !again.Result && original.SequenceEqual(File.ReadAllBytes(targets));
                File.Delete(targets);
                Call(window, "SetupTargets");
                back = Until(() => File.Exists(targets), 20000);
                wizard = Until(() => window.OwnedWindows.Any(), 8000);
            }
            Verdict("пустая папка данных получает каркас адресов, мастер АДРЕСА открывается", laidOut && kept && back && wizard, new { laidOut, kept, back, wizard });
            Close(window);
        }

        // ------------------------------------------------------------ AST-M07
        // COPY counts what will go before it asks, and the count is not a job of the queue. While
        // it runs the data folder is not changed: the question comes for the folder it began in,
        // and its transfer goes with the config of that folder.
        {
            Home();
            var window = Window();
            Clouds("drive", "drive");
            window.FindControl<FilePanel>("LeftPanel")!.Open("cloud-alpha", "from-A");
            window.FindControl<FilePanel>("RightPanel")!.Open("cloud-beta", "to-A");
            Until(() => window.FindControl<FilePanel>("LeftPanel")!.CanUseListing && window.FindControl<FilePanel>("RightPanel")!.CanUseListing);
            SessionOfA();
            File.WriteAllText(InStand("slow-plan"), "on");
            Call(window, "Sync", "copy");
            bool counting = Until(() => File.Exists(InStand("plan-started")));
            bool notQueued = !Jobs(window).Running;
            var change = (Task)Call(window, "ChooseDataFolder", b)!;
            Until(() => change.IsCompleted, 12000);
            bool refused = DataRoot.Path_ == a;
            // Changed after all - the session of B is let to open: the worst case.
            if (!refused) Until(() => Rclone.SessionConfig == Path.Combine(b, "session.conf"), 6000);
            bool asked = Answer(window, "", 12000);
            Until(() => !Jobs(window).Running, 6000); Pump(200);
            var transfer = RcloneCalls().FirstOrDefault(call => call.Contains("copy") && !call.Contains("--dry-run"));
            bool own = transfer is not null && ConfigOf(transfer) == "Audion Backup A" && transfer.Contains("alpha:/from-A") && transfer.Contains("beta:/to-A");
            Verdict("пока COPY считает, папка данных не меняется", counting && notQueued && refused && asked && own,
                new { counting, notQueued, refused, asked, config = ConfigOf(transfer), paths = transfer?.Where(arg => arg.Contains(":/")).ToArray() });
            File.Delete(InStand("slow-plan"));
            Close(window);
        }

        // The same with a question on the screen: MIRROR asks, the data folder is changed, the answer comes after.
        {
            Home();
            var window = Window();
            Clouds("drive", "drive");
            window.FindControl<FilePanel>("LeftPanel")!.Open("cloud-alpha", "from-A");
            window.FindControl<FilePanel>("RightPanel")!.Open("cloud-beta", "to-A");
            Until(() => window.FindControl<FilePanel>("LeftPanel")!.CanUseListing && window.FindControl<FilePanel>("RightPanel")!.CanUseListing);
            SessionOfA();
            Call(window, "Sync", "mirror");
            bool asking = Until(() => Asked(window));
            var change = (Task)Call(window, "ChooseDataFolder", b)!;
            Until(() => change.IsCompleted, 12000);
            bool refused = DataRoot.Path_ == a;
            if (!refused) Until(() => Rclone.SessionConfig == Path.Combine(b, "session.conf"), 6000);
            Answer(window, "");
            Until(() => !Jobs(window).Running, 6000); Pump(200);
            var transfer = RcloneCalls().FirstOrDefault(call => call.Contains("sync") && !call.Contains("--dry-run"));
            bool own = transfer is not null && ConfigOf(transfer) == "Audion Backup A";
            Verdict("пока вопрос MIRROR на экране, папка данных не меняется", asking && refused && own, new { asking, refused, config = ConfigOf(transfer) });
            Close(window);
        }

        // ------------------------------------------------------------ the panel went elsewhere
        // A question of the main window does not block the search window, and GO TO FILE sends
        // the active panel to another folder while the question waits. The operation goes where
        // the question said: F8, F5, F2, F7.
        {
            Home();
            string work = InStand("work"), one = Path.Combine(work, "one"), two = Path.Combine(work, "two"), to1 = Path.Combine(work, "to1"), to2 = Path.Combine(work, "to2");
            foreach (var dir in new[] { one, two, to1, to2 }) Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(one, "same.txt"), "one");
            File.WriteAllText(Path.Combine(two, "same.txt"), "two");

            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            var right = window.FindControl<FilePanel>("RightPanel")!;
            string Short(string arg) => arg.Replace('\\', '/').Replace(work.Replace('\\', '/') + "/", "");
            string[] Last(string verb)
            {
                // The call is waited for, not the clock: F2 reads the folder before it queues its job.
                Until(() => RcloneCalls().Any(one => one.Contains(verb)), 6000);
                Until(() => !Jobs(window).Running, 6000); Pump(200);
                var call = RcloneCalls().LastOrDefault(one => one.Contains(verb));
                return call is null ? Array.Empty<string>() : call.Where(arg => arg.Replace('\\', '/').Contains("/work/")).Select(Short).ToArray();
            }
            bool Ready()
            {
                left.Open("local", one); right.Open("local", to1);
                Call(window, "SetActive", left);
                Empty("rclone-calls.txt");
                return Until(() => left.CanUseListing && right.CanUseListing && left.Rows.Count == 1 && left.Path == one && right.Path == to1, 4000);
            }

            // F8 past the Recycle Bin (SHIFT+DEL): on a disk of this machine that is the road through rclone.
            bool ready = Ready();
            Call(window, "Delete", true);
            bool asked = Until(() => Asked(window));
            left.Go("local", two, null); Pump(250);
            Answer(window, "");
            var deleted = Last("deletefile");

            ready &= Ready();
            Call(window, "Copy", false);
            asked &= Until(() => Asked(window));
            right.Go("local", to2, null); left.Go("local", two, null); Pump(250);
            Answer(window, "");
            var copied = Last("copyto");

            ready &= Ready();
            Call(window, "Rename");
            asked &= Until(() => Asked(window));
            left.Go("local", two, null); Pump(250);
            Answer(window, "renamed.txt");
            var renamed = Last("moveto");

            ready &= Ready();
            Call(window, "Mkdir");
            asked &= Until(() => Asked(window));
            left.Go("local", two, null); Pump(250);
            Answer(window, "made");
            var made = Last("mkdir");

            bool Stays(string[] call) => call.Length > 0 && call.All(arg => arg.StartsWith("one/") || arg.StartsWith("to1/"));
            Verdict("F8, F5, F2 и F7 идут туда, что назвал вопрос, куда бы ни ушла панель",
                ready && asked && Stays(deleted) && Stays(copied) && Stays(renamed) && Stays(made), new { ready, asked, deleted, copied, renamed, made });
            Close(window);
        }

        // ------------------------------------------------------------ F2
        // rclone renames onto a taken name without a word - the file there is deleted - and over
        // ssh it deletes a file whose name changes by the case of a letter alone (the review of
        // 08.10.2026). The window reads the folder first: a taken name is refused, a free one goes
        // with the fuse, the case alone goes in two steps where one would lose the object - and
        // the second step never starts after a first one that failed.
        {
            Home();
            string dir = InStand("rename", "dir");
            if (Directory.Exists(InStand("rename"))) Directory.Delete(InStand("rename"), true);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            File.WriteAllText(Path.Combine(dir, "b.txt"), "b");
            var said = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (said) said.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            bool Said(string part) { lock (said) return said.Any(line => line.Contains(part)); }

            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            string[][] Moves() => RcloneCalls().Where(call => call.Contains("moveto")).ToArray();
            string[] Ends(string[] call) => call.SkipWhile(arg => arg != "moveto").Skip(1).Take(2).Select(arg => arg.Replace('\\', '/')).Select(arg => arg[(arg.LastIndexOf('/') + 1)..]).ToArray();
            bool Fused(string[] call, bool file) => call.Contains("--ignore-existing") && call.Contains("--error-on-no-transfer") == file;
            bool On(string key, string path, string name, int rows)
            {
                left.Go(key, path, name);
                Call(window, "SetActive", left);
                bool there = Until(() => left.CanUseListing && left.Rows.Count == rows && left.CursorRow?.Name == name, 5000);
                Empty("rclone-calls.txt");
                lock (said) said.Clear();
                return there;
            }
            bool Rename(string to)
            {
                Call(window, "Rename");
                return Answer(window, to);
            }

            bool ready = On("local", dir, "a.txt", 2) && Rename("b.txt");
            bool refused = Until(() => Said("is taken")) && Moves().Length == 0;

            ready &= On("local", dir, "a.txt", 2) && Rename("c.txt");
            bool free = Until(() => Moves().Length == 1) && Ends(Moves()[0]).SequenceEqual(new[] { "a.txt", "c.txt" }) && Fused(Moves()[0], file: true);
            Until(() => !Jobs(window).Running, 6000);

            ready &= On("local", dir, "a.txt", 2) && Rename("A.TXT");
            bool twoSteps = Until(() => Moves().Length == 2);
            Until(() => !Jobs(window).Running, 6000); Pump(150);
            var steps = Moves().Select(Ends).ToArray();
            twoSteps &= steps.Length == 2 && steps[0][0] == "a.txt" && steps[0][1].StartsWith("a.txt.~f2-") && steps[1][0] == steps[0][1] && steps[1][1] == "A.TXT";

            ready &= On("local", dir, "a.txt", 2);
            File.WriteAllText(InStand("moveto-fail"), "on");
            ready &= Rename("A.TXT");
            Until(() => Moves().Length >= 1); Until(() => !Jobs(window).Running, 6000); Pump(400);
            bool halted = Moves().Length == 1;
            File.Delete(InStand("moveto-fail"));

            ready &= On("local", dir, "a.txt", 2);
            File.WriteAllText(InStand("lsjson-fail"), "on");
            ready &= Rename("d.txt");
            bool unread = Until(() => Said("could not be read")) && Moves().Length == 0;
            File.Delete(InStand("lsjson-fail"));

            // A machine over ssh and a cloud: what they hold is what the stub is told to answer.
            File.WriteAllText(InStand("lsjson-answer.json"), "[{\"Name\":\"name.txt\",\"IsDir\":false,\"Size\":1,\"ModTime\":\"2026-10-08T00:00:00Z\"}]");
            ready &= On("base", "/C:/x", "name.txt", 1) && Rename("NAME.txt");
            bool machine = Until(() => Moves().Length == 2);
            Until(() => !Jobs(window).Running, 6000); Pump(150);
            var far = Moves().Select(call => call.SkipWhile(arg => arg != "moveto").Skip(1).Take(2).ToArray()).ToArray();
            machine &= far.Length == 2 && far[0][0] == "base:/C:/x/name.txt" && far[0][1].StartsWith("base:/C:/x/name.txt.~f2-") && far[1][0] == far[0][1] && far[1][1] == "base:/C:/x/NAME.txt";

            Clouds("drive", "drive");
            ready &= On("cloud-alpha", "x", "name.txt", 1) && Rename("NAME.txt");
            bool cloud = Until(() => Moves().Length == 1);
            Until(() => !Jobs(window).Running, 6000); Pump(400);
            cloud &= Moves().Length == 1 && Fused(Moves()[0], file: true);

            // The name was free at the press of F2 and is taken by the time the job has its turn: the queue
            // held it behind a transfer. The folder is read once more right before the start (the audit of
            // 08.10.2026), and the rename does not begin.
            ready &= On("local", dir, "a.txt", 2);
            Call(window, "Rename");
            ready &= Until(() => Asked(window));
            // The transfer ahead starts when the question is already on the screen: the answer, the reading of
            // the folder and the place in the queue all fit into its 2.3 seconds.
            Jobs(window).Enqueue(new Job { Title = "a transfer ahead", Exe = InStand("Worker", "Worker.exe"), Args = new() { "--marker", "queued-marker.txt" } });
            ready &= Answer(window, "late.txt") && Until(() => Jobs(window).Waiting == 1, 5000);
            File.WriteAllText(Path.Combine(dir, "late.txt"), "taken meanwhile");
            Until(() => !Jobs(window).Running && Jobs(window).Waiting == 0, 9000); Pump(300);
            bool takenLater = Said("is taken") && Moves().Length == 0;
            File.Delete(Path.Combine(dir, "late.txt"));

            // A folder whose new name is taken in the last moment is poured into the folder that took it, and
            // rclone calls that a success. The stub renames nothing, so the folder is found where it was: the
            // job is a failure and says what became of the two.
            Directory.CreateDirectory(Path.Combine(dir, "one"));
            ready &= On("local", dir, "one", 3) && Rename("two");
            bool stayed = Until(() => Said("stayed where it was"), 6000) && Moves().Length == 1 && Fused(Moves()[0], file: false);
            Until(() => !Jobs(window).Running, 6000); Pump(200);
            // A folder that did move is a success without a word more.
            File.WriteAllText(InStand("moveto-real"), "on");
            ready &= On("local", dir, "one", 3) && Rename("two");
            Until(() => Moves().Length == 1); Until(() => !Jobs(window).Running, 6000); Pump(300);
            bool movedDir = Directory.Exists(Path.Combine(dir, "two")) && !Directory.Exists(Path.Combine(dir, "one")) && !Said("stayed where it was") && Said(": ready");
            File.Delete(InStand("moveto-real"));

            // The second step of a rename by the case of a letter fails: the object lies under the temporary
            // name, and the journal says which - the title of the job names only the old one.
            ready &= On("local", dir, "a.txt", 3);
            File.WriteAllText(InStand("moveto-fail-second"), "on");
            ready &= Rename("A.TXT");
            Until(() => Moves().Length == 2); Until(() => !Jobs(window).Running, 6000); Pump(300);
            bool leftAs = Said("left under the temporary name") && Said("a.txt.~f2-");
            File.Delete(InStand("moveto-fail-second"));

            Journal.Lines -= listen;
            Verdict("F2 на занятое имя не переименовывает, а один регистр меняет в два шага",
                ready && refused && free && twoSteps && halted && unread && machine && cloud,
                new { ready, refused, free, twoSteps, steps, halted, unread, machine, far, cloud });
            Verdict("F2: имя, занятое пока задание ждало, папка, оставшаяся на месте, и временное имя названы",
                ready && takenLater && stayed && movedDir && leftAs, new { ready, takenLater, stayed, movedDir, leftAs });
            Close(window);
        }

        // ------------------------------------------------------------ F8 and the Recycle Bin
        // On a disk of this machine F8 goes into the Recycle Bin of Windows and not through rclone,
        // and the question says which of the two it is. The bin of the owner is not touched: the
        // object is taken away before the answer, so the bin has nothing to take - and the same
        // name in the folder the panel went to meanwhile stays, which it would not if the place
        // were read after the answer.
        {
            Home();
            string one = InStand("bin", "one"), two = InStand("bin", "two");
            if (Directory.Exists(InStand("bin"))) Directory.Delete(InStand("bin"), true);
            foreach (var dir in new[] { one, two }) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "same.txt"), "text"); }
            var said = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (said) said.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            bool Said(string part) { lock (said) return said.Any(line => line.Contains(part)); }

            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            string[] Words() => window.OwnedWindows.OfType<Dialog>().Single().GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToArray();
            string[][] Deletes() => RcloneCalls().Where(call => call.Contains("deletefile") || call.Contains("purge")).ToArray();
            bool On(string key, string path, string name)
            {
                left.Go(key, path, name);
                Call(window, "SetActive", left);
                bool there = Until(() => left.CanUseListing && left.CursorRow?.Name == name, 5000);
                Empty("rclone-calls.txt");
                return there;
            }

            bool ready = On("local", one, "same.txt");
            Call(window, "Delete", false);
            bool asked = Until(() => Asked(window));
            var words = asked ? Words() : Array.Empty<string>();
            bool saysBin = words.Any(word => word.Contains("Windows Recycle Bin")) && !words.Any(word => word.Contains("Remote sources"));
            File.Delete(Path.Combine(one, "same.txt"));
            left.Go("local", two, null); Pump(250);
            Answer(window, "");
            bool toBin = Until(() => Said("Contents changed: same.txt")) && Said(Path.Combine(one, "same.txt"));
            Until(() => !Jobs(window).Running, 6000); Pump(200);
            bool spared = File.Exists(Path.Combine(two, "same.txt")) && Deletes().Length == 0;

            // SHIFT+DEL on the same disk: the question says "for good", and rclone deletes.
            File.WriteAllText(Path.Combine(one, "same.txt"), "text");
            ready &= On("local", one, "same.txt");
            Call(window, "Delete", true);
            asked &= Until(() => Asked(window));
            words = Asked(window) ? Words() : Array.Empty<string>();
            bool saysForGood = words.Any(word => word.Contains("for good")) && words.Any(word => word.Contains("Past the Recycle Bin"));
            Answer(window, "");
            bool pastBin = Until(() => Deletes().Length == 1);
            Until(() => !Jobs(window).Running, 6000);

            // A machine over ssh has no bin: the question says so, and rclone deletes.
            File.WriteAllText(InStand("lsjson-answer.json"), "[{\"Name\":\"name.txt\",\"IsDir\":false,\"Size\":1,\"ModTime\":\"2026-10-08T00:00:00Z\"}]");
            ready &= On("base", "/C:/x", "name.txt");
            Call(window, "Delete", false);
            asked &= Until(() => Asked(window));
            words = Asked(window) ? Words() : Array.Empty<string>();
            bool saysNoBin = words.Any(word => word.Contains("Remote sources have no recycle bin"));
            Answer(window, "");
            bool farDeleted = Until(() => Deletes().Length == 1) && Deletes()[0].Contains("base:/C:/x/name.txt");
            Until(() => !Jobs(window).Running, 6000);

            Journal.Lines -= listen;
            Verdict("F8 на диске этой машины идёт в корзину Windows, SHIFT+DEL и машина - мимо, и вопрос это говорит",
                ready && asked && saysBin && toBin && spared && saysForGood && pastBin && saysNoBin && farDeleted,
                new { ready, asked, saysBin, toBin, spared, saysForGood, pastBin, saysNoBin, farDeleted });
            Close(window);
        }

        // ------------------------------------------------------------ one folder inside the other
        // rclone refuses a mirror of a folder into its own parent only when it sees that it is one:
        // not through a junction, and not when the same machine is named over ssh - there the
        // mirror deleted the neighbours and the source itself; and a copy of a folder into its own
        // subfolder it does not refuse at all (the review of 08.10.2026). The window refuses these
        // before its question, and does not refuse what only looks alike.
        {
            Home();
            string work = InStand("overlap"), data = Path.Combine(work, "Data"), proj = Path.Combine(data, "Proj"), sub = Path.Combine(proj, "sub"), link = Path.Combine(work, "Link");
            if (Directory.Exists(link)) Directory.Delete(link);
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(proj, "p.txt"), "project file");
            File.WriteAllText(Path.Combine(data, "keep.txt"), "beside");
            using (var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{proj}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!) made.WaitForExit();
            // The same folder as a machine over ssh names it: "/C:/..." for C:\...
            string Far(string path) => "/" + path[..2] + path[2..].Replace('\\', '/');
            var said = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (said) said.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            bool Said(string part) { lock (said) return said.Any(line => line.Contains(part)); }

            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            var right = window.FindControl<FilePanel>("RightPanel")!;
            bool Stand(string leftKey, string leftPath, string? cursor, string rightKey, string rightPath)
            {
                left.Go(leftKey, leftPath, cursor); right.Go(rightKey, rightPath, null);
                Call(window, "SetActive", left);
                bool there = Until(() => left.CanUseListing && right.CanUseListing && left.Path == leftPath && right.Path == rightPath && (cursor is null || left.CursorRow?.Name == cursor), 5000);
                Pump(150);
                Empty("rclone-calls.txt");
                lock (said) said.Clear();
                return there;
            }
            bool Refused(string why, params string[] verbs)
            {
                bool told = Until(() => Said(why), 3000);
                bool quiet = !Asked(window) && !RcloneCalls().Any(call => verbs.Any(call.Contains));
                // Asked after all - this build does not refuse. The question is closed, or the next step would open a second one.
                if (Asked(window)) Answer(window, null);
                return told && quiet;
            }

            bool ready = Directory.Exists(link) && Stand("local", link, null, "local", data);
            Call(window, "Sync", "mirror");
            bool junction = Refused("source inside target", "sync");

            ready &= Stand("local", data, "Proj", "local", sub);
            Call(window, "Copy", false);
            bool intoItself = Refused("target inside source", "copy");

            Clouds("drive", "drive");
            ready &= Stand("cloud-alpha", "a", null, "cloud-alpha", "a/b");
            Call(window, "Sync", "copy");
            bool oneStorage = Refused("target inside source", "copy");

            ready &= Stand("local", proj, null, "laptop", Far(data));
            Call(window, "Sync", "mirror");
            bool twoNames = Refused("source inside target", "sync");

            // A file into a subfolder of its own folder is an ordinary copy: the question comes, the copy goes.
            ready &= Stand("local", proj, "p.txt", "local", sub);
            Call(window, "Copy", false);
            bool lawful = Answer(window, "") && Until(() => RcloneCalls().Any(call => call.Contains("copyto")));
            Until(() => !Jobs(window).Running, 6000);

            // Another machine with the same path is another place: the mirror asks as it always did.
            ready &= Stand("local", proj, null, "base", Far(data));
            Call(window, "Sync", "mirror");
            bool otherMachine = Until(() => Asked(window), 4000);
            Answer(window, null);

            // The same machine by a far road. Its address says nothing there, and it was let through: a
            // button of the row ROUTE sends BASE to itself by a VPS, a laptop away from home reaches itself
            // through its own tunnel - and the mirror deleted (the audit of 08.10.2026). The machine is asked
            // which one it is: the mark of this computer is read through it.
            string[][] Marks() => RcloneCalls().Where(call => call.Contains("cat")).ToArray();
            Sources.Picked["base"] = "via";
            // No answer to that reading: the operation would get none either, and is not begun.
            File.WriteAllText(InStand("cat-silent"), "on");
            ready &= Stand("local", proj, null, "base", Far(data));
            Call(window, "Sync", "mirror");
            bool silent = Refused("did not answer", "sync");
            var asked = Marks();
            silent &= asked.Length == 1 && asked[0].Any(arg => arg.StartsWith("base-via:/") && arg.EndsWith("/._runtime/this-machine.id"));
            File.Delete(InStand("cat-silent"));
            // Another machine has no such file: the mirror asks as it always did.
            ready &= Stand("local", proj, null, "base", Far(data));
            Call(window, "Sync", "mirror");
            bool farOther = Until(() => Asked(window), 4000) && Marks().Length == 1;
            Answer(window, null);
            // This machine answers with its own mark: refused, and said why. What a machine answered is
            // remembered for five minutes; Rebuild forgets it, as a change of the data folder does.
            Sources.Rebuild();
            File.WriteAllText(InStand("cat-self"), "on");
            ready &= Stand("local", proj, null, "base", Far(data));
            Call(window, "Sync", "mirror");
            bool farSame = Refused("source inside target", "sync") && Said("is this very machine") && Marks().Length == 1;
            // The second mirror between the same two is refused by what is remembered: the machine is not asked again.
            Empty("rclone-calls.txt");
            lock (said) said.Clear();
            Call(window, "Sync", "mirror");
            bool remembered = Refused("source inside target", "sync") && Marks().Length == 0;
            // F5 of a folder into its own subfolder on "the other machine" is the same trap.
            ready &= Stand("local", data, "Proj", "base", Far(sub));
            Call(window, "Copy", false);
            bool farCopy = Refused("target inside source", "copy");
            // Paths that do not meet need no question to the machine at all.
            Sources.Rebuild();
            ready &= Stand("local", proj, null, "base", "/Z:/elsewhere");
            Call(window, "Sync", "mirror");
            bool unasked = Until(() => Asked(window), 4000) && Marks().Length == 0;
            Answer(window, null);
            File.Delete(InStand("cat-self"));
            Sources.Picked.Clear();

            Journal.Lines -= listen;
            Verdict("папка внутри другой: зеркало и копия отклоняются до вопроса, похожее - нет",
                ready && junction && intoItself && oneStorage && twoNames && lawful && otherMachine,
                new { ready, junction, intoItself, oneStorage, twoNames, lawful, otherMachine });
            Verdict("эта же машина дальним маршрутом: её спрашивают, и зеркало в саму себя отклоняется",
                ready && silent && farOther && farSame && remembered && farCopy && unasked,
                new { ready, silent, farOther, farSame, remembered, farCopy, unasked, asked = asked.Select(call => call.LastOrDefault(arg => arg.Contains(":/")) ?? "").ToArray() });
            Close(window);
            if (Directory.Exists(link)) Directory.Delete(link);
        }

        // ------------------------------------------------------------ Esc
        // Esc while a job runs is СТОП - from the panels. Typed into a text field it belongs to the
        // field: Esc in the quick filter used to stop the transfer and drop its queue, while the
        // cross of the window in the same state asks first.
        {
            Home();
            var window = Window();
            var jobs = Jobs(window);
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            left.Open("local", _stand); Pump(150);
            jobs.Enqueue(new Job { Title = "a job that runs", Exe = InStand("Worker", "Worker.exe"), Args = new() { "--parent" } });
            bool running = Until(() => jobs.Running);
            left.OpenQuickFilter(); Pump(100);
            var field = left.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(box => box.IsVisible);
            var typed = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = field };
            Call(window, "OnKey", window, typed);
            Pump(200);
            bool kept = field is not null && jobs.Running && !typed.Handled;
            var pressed = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = left };
            Call(window, "OnKey", window, pressed);
            bool stopped = Until(() => !jobs.Running, 5000) && pressed.Handled;
            Verdict("Esc из поля ввода передачу не останавливает, из панели - останавливает", running && kept && stopped, new { running, field = field is not null, kept, stopped });
            Close(window);
        }

        // ------------------------------------------------------------ THROUGH MAIN VPS
        // The transfer between two clouds by MAIN VPS started at one press, and СТОП of the window
        // cannot reach it once it runs there. It asks first, says that, and goes with the two
        // addresses its question named; a cloud into its own subfolder is refused.
        {
            Home();
            var said = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (said) said.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            var right = window.FindControl<FilePanel>("RightPanel")!;
            Clouds("drive", "dropbox");
            left.Open("cloud-alpha", "from"); right.Open("cloud-beta", "to"); Until(() => left.CanUseListing && right.CanUseListing);
            string[] Sent() => WorkerCalls().Where(line => line.Contains("Send-ViaServer.ps1")).ToArray();

            Empty("worker-calls.txt");
            Call(window, "CloudSend");
            bool asked = Until(() => Asked(window), 10000);
            var words = asked ? window.OwnedWindows.OfType<Dialog>().Single().GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToArray() : Array.Empty<string>();
            bool says = words.Any(word => word.Contains("STOP will not stop it")) && words.Any(word => word.Contains("alpha", StringComparison.OrdinalIgnoreCase)) && Sent().Length == 0;
            Answer(window, null); Pump(400);
            bool cancelled = Sent().Length == 0;

            Call(window, "CloudSend");
            left.Go("cloud-alpha", "elsewhere", null);
            bool sent = Answer(window, "", 10000) && Until(() => Sent().Length == 1) && Sent()[0].Contains("alpha:from") && Sent()[0].Contains("beta:to");
            Until(() => !Jobs(window).Running, 6000);

            left.Open("cloud-alpha", "from"); right.Open("cloud-alpha", "from/deeper"); Until(() => left.CanUseListing && right.CanUseListing);
            Empty("worker-calls.txt");
            Call(window, "CloudSend");
            bool refused = Until(() => { lock (said) return said.Any(line => line.Contains("target inside source")); }, 4000) && !Asked(window) && Sent().Length == 0;
            if (Asked(window)) Answer(window, null);

            Journal.Lines -= listen;
            Verdict("ЧЕРЕЗ MAIN VPS спрашивает, говорит про СТОП и идёт по названным адресам", asked && says && cancelled && sent && refused, new { asked, says, cancelled, sent, refused, calls = Sent() });
            Close(window);
        }

        // ------------------------------------------------------------ BISYNC and the road
        // BISYNC keeps what it knows of a pair under the names of its two ends, and the name of a
        // machine's remote changed with the road to it: a pair made at home was a new pair from
        // afar and went with --resync - what had changed in the target was overwritten (the review
        // of 08.10.2026). The machine is named by its plain remote by any road now; the road goes
        // to rclone in variables of the process.
        {
            Home();
            string local = InStand("pair");
            Directory.CreateDirectory(local);
            foreach (var kept in Directory.Exists(Path.Combine(a, "config", "bisync")) ? new[] { Path.Combine(a, "config", "bisync") } : Array.Empty<string>()) Directory.Delete(kept, true);
            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            var right = window.FindControl<FilePanel>("RightPanel")!;
            string[] Last() => RcloneCalls().LastOrDefault(call => call.Contains("bisync") && !call.Contains("--dry-run")) ?? Array.Empty<string>();
            string State(string[] call) => call.SkipWhile(arg => arg != "--workdir").Skip(1).FirstOrDefault() ?? "";
            string[] Road(string[] call) => call.Where(arg => arg.StartsWith("env:RCLONE_CONFIG_")).ToArray();
            bool Stand(string machine)
            {
                left.Open("local", local); right.Open(machine, "/C:/pair");
                Call(window, "SetActive", left);
                bool there = Until(() => left.CanUseListing && right.CanUseListing && left.Path == local && right.SourceKey == machine, 4000);
                Pump(150);
                Empty("rclone-calls.txt");
                return there;
            }

            // At home, the first run: the question, --resync, the plain name, no variables.
            bool ready = Stand("base");
            Call(window, "Sync", "bisync");
            bool asked = Answer(window, "") && Until(() => Last().Length > 0);
            Until(() => !Jobs(window).Running, 6000); Pump(150);
            var straight = Last();
            bool first = asked && straight.Contains("--resync") && straight.Contains("base:/C:/pair") && Road(straight).Length == 0;
            // The stub leaves no listings behind; rclone does, and by them the window knows the pair.
            if (State(straight).Length > 0) foreach (var side in new[] { "path1", "path2" }) File.WriteAllText(Path.Combine(State(straight), $"local..base_C_pair.{side}.lst"), "");

            // From afar: the straight road is silent, the pair is the same pair.
            Sources.LanUp["base"] = false; Sources.LanUp["direct"] = false; Sources.LanUp["cloud"] = false;
            Call(window, "AfterRouteChange");
            ready &= Until(() => left.CanUseListing && right.CanUseListing);
            Empty("rclone-calls.txt");
            Call(window, "Sync", "bisync");
            bool known = Until(() => Asked(window)) && Last().Length == 0 && Answer(window, "") && Until(() => Last().Length > 0);
            Until(() => !Jobs(window).Running, 6000); Pump(150);
            var far = Last();
            bool same = known && far.Contains("base:/C:/pair") && !far.Contains("--resync") && State(far) == State(straight)
                // The far remote names an ssh program and no host: the host of the straight one is taken away as well.
                && Road(far).SequenceEqual(new[] { "env:RCLONE_CONFIG_BASE_HOST=", "env:RCLONE_CONFIG_BASE_SSH=ssh base-far" });

            // A machine whose far road is an address and a port of its own, met from afar at once.
            Sources.LanUp["dad"] = false;
            ready &= Stand("dad");
            Call(window, "Sync", "bisync");
            bool other = Answer(window, "") && Until(() => Last().Length > 0);
            Until(() => !Jobs(window).Running, 6000); Pump(150);
            var dad = Last();
            other &= dad.Contains("dad:/C:/pair") && dad.Contains("--resync") && State(dad) != State(straight)
                && Road(dad).SequenceEqual(new[] { "env:RCLONE_CONFIG_DAD_HOST=192.0.2.40", "env:RCLONE_CONFIG_DAD_PORT=2222" });

            // A machine whose straight road is an ssh program of its own, and whose far road says "ssh ="
            // and names a host. What the far road leaves empty must not be inherited from the straight
            // one: rclone started the ssh program of the straight road for a pair meant to go by the
            // host of the far one (the audit after the review of 08.10.2026). An empty variable takes it away.
            Sources.LanUp["home"] = false;
            ready &= Stand("home");
            Call(window, "Sync", "bisync");
            bool emptied = Answer(window, "") && Until(() => Last().Length > 0);
            Until(() => !Jobs(window).Running, 6000); Pump(150);
            var home = Last();
            emptied &= home.Contains("home:/C:/pair") && Road(home).SequenceEqual(new[] { "env:RCLONE_CONFIG_HOME_HOST=192.0.2.60", "env:RCLONE_CONFIG_HOME_SSH=" });

            // rclone warns of an ssh program laid over a host on every call. In BISYNC from afar the window
            // lays it there itself, and the line stays out of the journal of that job - of that job alone:
            // in any other it tells of a mistake in the working config, and it was hidden there as well
            // (the audit of 08.10.2026).
            var heard = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (heard) heard.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            bool Heard(string part) { lock (heard) return heard.Any(line => line.Contains(part)); }
            File.WriteAllText(InStand("say-ssh-over-host"), "on");
            ready &= Stand("base");
            Call(window, "Sync", "bisync");
            if (Until(() => Asked(window), 1500)) Answer(window, "");
            Until(() => Last().Length > 0, 5000); Until(() => !Jobs(window).Running, 6000); Pump(300);
            bool hushed = Road(Last()).Any(arg => arg.StartsWith("env:RCLONE_CONFIG_BASE_SSH=ssh")) && Heard("BISYNC") && !Heard("--sftp-ssh is in use");
            Call(window, "Mkdir");
            bool spoken = Answer(window, "made") && Until(() => RcloneCalls().Any(call => call.Contains("mkdir")), 5000);
            Until(() => !Jobs(window).Running, 6000); Pump(300);
            spoken &= Heard("--sftp-ssh is in use");
            File.Delete(InStand("say-ssh-over-host"));
            Journal.Lines -= listen;

            Verdict("пара BISYNC остаётся той же парой при смене дороги", ready && first && same && other && emptied,
                new { ready, first, known, same, other, emptied, far = far.Where(arg => arg.Contains("pair") || arg.StartsWith("env:") || arg == "--resync").ToArray(), dad = Road(dad), home = Road(home) });
            Verdict("предупреждение rclone об ssh поверх адреса молчит только в BISYNC издалека", ready && hushed && spoken, new { ready, hushed, spoken });
            Close(window);
        }

        // ------------------------------------------------------------ СТОП between the two halves
        // A rename by way of a temporary name is two jobs, the second following the first (Job.Then).
        // The process of the first may have ended a moment before СТОП, its verdict still waiting for
        // the thread of the window: СТОП found nothing to kill and emptied the queue - and the second
        // half was put into it afterwards and ran (the audit after the review of 08.10.2026). Here the
        // window is not let to take the verdict until СТОП is pressed: nothing is pumped in between.
        {
            Home();
            var window = Window();
            var jobs = Jobs(window);
            Job Quick(string file) => new Job { Title = "a half: " + file, Exe = InStand("Worker", "Worker.exe"), Args = new() { "--quick", file } };

            var first = Quick("then-first.txt");
            first.Then = Quick("then-second.txt");
            jobs.Enqueue(first);
            bool follows = Until(() => File.Exists(InStand("then-second.txt")), 8000);
            Until(() => !jobs.Running, 5000); Pump(150);
            foreach (var file in new[] { "then-first.txt", "then-second.txt" }) File.Delete(InStand(file));

            var said = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (said) said.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            first = Quick("then-first.txt");
            var second = Quick("then-second.txt");
            // Where the half that did not run leaves the object: the journal names only the old name otherwise.
            // By its name, not by the member: the same probes are built against the window before the fix.
            typeof(Job).GetProperty("Undone")?.SetValue(second, "the object lies under a name of the stand");
            first.Then = second;
            jobs.Enqueue(first);
            var process = (Process?)Field(jobs, "_current");
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 8000 && !(File.Exists(InStand("then-first.txt")) && (process?.HasExited ?? true))) Thread.Sleep(20);
            // The reader threads have posted the verdict by now; the window has not taken it.
            Thread.Sleep(500);
            bool waiting = jobs.Running && File.Exists(InStand("then-first.txt"));
            jobs.Stop();
            Pump(1500);
            bool held = !File.Exists(InStand("then-second.txt")) && !jobs.Running && jobs.Waiting == 0;
            Journal.Lines -= listen;
            bool told;
            lock (said) told = said.Any(line => line.Contains("the object lies under a name of the stand"));
            Verdict("СТОП между двумя шагами одного действия: второй шаг не начинается", follows && waiting && held, new { follows, waiting, held });
            Verdict("и журнал говорит, под каким именем остался объект", told, new { told });

            // A job may ask a question right before it starts (F2 reads the folder once more). СТОП pressed
            // while that question is out must leave the job unstarted, whatever the answer turns out to be.
            foreach (var file in new[] { "then-first.txt", "then-second.txt" }) File.Delete(InStand(file));
            var guarded = Quick("then-first.txt");
            typeof(Job).GetProperty("Before")?.SetValue(guarded, (Func<CancellationToken, List<string>>)(_ => { Thread.Sleep(1200); return new List<string>(); }));
            jobs.Enqueue(guarded);
            Pump(300);
            bool asking = jobs.Running && !File.Exists(InStand("then-first.txt"));
            jobs.Stop();
            Pump(2200);
            bool unstarted = !File.Exists(InStand("then-first.txt")) && !jobs.Running && jobs.Waiting == 0;
            Verdict("СТОП, пока задание спрашивает перед запуском: оно не начинается", asking && unstarted, new { asking, unstarted });
            Close(window);
        }

        // ------------------------------------------------------------ the rows of the folder just left
        // A panel that goes to another folder shows the path of the new one at once, and the rows come
        // when the folder is read. Until then the rows of the folder left stood under the new path on
        // a disk of this machine - a machine over ssh and a bucket were cleared at once - and F2, F8
        // and F5 took a name from the old rows and the path of the new folder (the audit of 08.10.2026).
        {
            Home();
            string first = InStand("stale", "first"), second = InStand("stale", "second");
            if (Directory.Exists(InStand("stale"))) Directory.Delete(InStand("stale"), true);
            Directory.CreateDirectory(first); Directory.CreateDirectory(second);
            File.WriteAllText(Path.Combine(first, "only-in-first.txt"), "first");
            File.WriteAllText(Path.Combine(second, "only-in-second.txt"), "second");
            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            left.Go("local", first, "only-in-first.txt");
            Call(window, "SetActive", left);
            bool ready = Until(() => left.CursorRow?.Name == "only-in-first.txt", 5000);
            // Nothing is pumped between the step and the look: the reading of the new folder has not come back.
            left.Go("local", second, null);
            bool moved = left.Path == second;
            var stale = left.Rows.Select(row => row.Name).ToArray();
            int taken = left.Selection().Count;
            bool arrives = Until(() => left.Rows.Count == 1 && left.Rows[0].Name == "only-in-second.txt", 5000);
            Verdict("панель не держит строки прежней папки под путём новой", ready && moved && stale.Length == 0 && taken == 0 && arrives, new { ready, moved, stale, taken, arrives });
            Close(window);
        }

        // ------------------------------------------------------------ a reading of the old folder
        // The summary of the state was asked of DATA A and is slow; the folder changes to B
        // meanwhile. Only the summary of the folder the window works with reaches the journal.
        {
            Home();
            var said = new List<string>();
            Action<IReadOnlyList<(string Text, LogTone Tone)>> listen = lines => { lock (said) said.AddRange(lines.Select(line => line.Text)); };
            Journal.Lines += listen;
            var window = Window();
            Call(window, "ShowState");
            Pump(200);
            var change = (Task)Call(window, "ChooseDataFolder", b)!;
            Until(() => change.IsCompleted, 12000);
            Pump(3500);
            Journal.Lines -= listen;
            int old = said.Count(line => line.Contains("of-A")), own = said.Count(line => line.Contains("of-other"));
            Verdict("сводка, спрошенная у прежней папки данных, в журнал новой не ложится", DataRoot.Path_ == b && old == 0 && own == 1, new { data = Path.GetFileName(DataRoot.Path_), old, own });
            Close(window);
        }

        // ------------------------------------------------------------ the first start
        // The window of the first start chooses the data folder by itself: its own question,
        // answered, is not an action in the way of the change.
        {
            Home();
            var scratch = Directory.CreateDirectory(InStand(@"._runtime\Audion Backup Temp")).FullName;
            Home();
            var ptr = File.ReadAllText(Paths.ProfileFile);
            bool protectedPointer = !DataRoot.Choose(scratch) && !DataRoot.Choose(_stand)
                && File.ReadAllText(Paths.ProfileFile) == ptr && DataRoot.Path_ == a;
            File.WriteAllText(Paths.ProfileFile, System.Text.Json.JsonSerializer.Serialize(new { dataRoot = scratch }));
            DataRoot.Refresh();
            Verdict("стенд не может стать постоянной DATA", protectedPointer && !DataRoot.Chosen && !DataRoot.Pointed,
                new { protectedPointer, DataRoot.Chosen });
            var near = Path.Combine(Path.GetDirectoryName(_stand)!, "Audion Backup Near");
            File.Delete(Paths.ProfileFile);
            DataRoot.Refresh();
            Sources.Rebuild();
            var window = Window(new Settings { PinnedMode = "keys" });
            try
            {
                Call(window, "OpenInitialSection");
                var buttons = (Dictionary<string, Button>)Field(window, "_barButtons")!;
                var firstRow = window.FindControl<StackPanel>("SetupPrimaryBar")!.Children.OfType<StackPanel>().Single();
                var order = firstRow.Children.OfType<Button>().Select(button => button.Tag as string).ToArray();
                bool setup = window.FindControl<ToggleButton>("SetupButton")!.IsChecked == true;
                bool needsFolder = !buttons["SetupRestoreButton"].IsEnabled && !buttons["SetupRouteCheckButton"].IsEnabled
                    && buttons["SetupDataFolderButton"].IsEnabled;
                Verdict("первый запуск открывает SETUP и предлагает папку данных перед RESTORE",
                    setup && needsFolder && order.SequenceEqual(new[] { "SetupDataFolderButton", "SetupRestoreButton", "SetupRouteCheckButton" }),
                    new { setup, needsFolder, order });

                window.Width = window.MinWidth;
                Pump(350);
                var scroll = window.FindControl<ScrollViewer>("SetupToolsScroll")!;
                var details = window.FindControl<ToggleButton>("SetupDetails")!;
                bool collapsed = !scroll.IsVisible && details.IsChecked == false;
                details.IsChecked = true;
                Pump(250);
                Verdict("ручные инструменты SETUP открываются через подробности", collapsed && scroll.IsVisible, new { collapsed, scroll.IsVisible });
                var tools = window.FindControl<StackPanel>("SetupToolsBar")!;
                bool oneRow = tools.Children.Select(group => group.Bounds.Top).Distinct().Count() == 1;
                Verdict("при минимальной ширине основные кнопки видны, остальные прокручиваются в том же ряду",
                    oneRow && scroll.Extent.Width > scroll.Viewport.Width && firstRow.Bounds.Width > 0 && !window.FindControl<FlowRow>("Bar")!.IsVisible,
                    new { oneRow, scroll.Extent, scroll.Viewport, primary = firstRow.Bounds });

                static Color? Fill(Button button) => button.GetVisualDescendants().OfType<ContentPresenter>()
                    .FirstOrDefault(presenter => presenter.Name == "PART_ContentPresenter")?.Background is ISolidColorBrush brush ? brush.Color : null;
                var app = Application.Current!;
                var previousLook = app.RequestedThemeVariant;
                var unpainted = new List<string>();
                foreach (var look in new[] { "vault", "dark", "codedark", "light" })
                {
                    app.RequestedThemeVariant = SyncApp.Variant(look);
                    SyncApp.DimRims();
                    Pump(100);
                    var accent = Fill(buttons["SetupDataFolderButton"]);
                    var ordinary = Fill(buttons["SetupTargetsButton"]);
                    if (accent is null || ordinary is null || accent != Fill(buttons["SetupRestoreButton"])
                        || accent != Fill(buttons["SetupRouteCheckButton"]) || accent == ordinary)
                        unpainted.Add(look);
                }
                app.RequestedThemeVariant = previousLook;
                SyncApp.DimRims();
                Verdict("три первые кнопки залиты цветом во всех четырёх темах", unpainted.Count == 0, unpainted);

                var cancelled = (Task)Call(window, "AskFirstStart", true, new List<string>(), true)!;
                bool cancelShown = Until(() => window.OwnedWindows.Count == 1);
                if (cancelShown) window.OwnedWindows.Single().Close();
                bool stays = Until(() => cancelled.IsCompleted)
                    && window.FindControl<ToggleButton>("SetupButton")!.IsChecked == true && !DataRoot.Pointed;
                Verdict("отмена первого диалога оставляет SETUP открытой", cancelShown && stays, new { cancelShown, stays });

                Directory.CreateDirectory(near);
                var asking = (Task)Call(window, "AskFirstStart", true, new List<string>(), true)!;
                bool shown = Until(() => window.OwnedWindows.Count == 1);
                bool offered = false;
                if (shown)
                {
                    var ok = window.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().First(button => button.IsDefault);
                    offered = ok.IsEnabled;
                    ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                Until(() => asking.IsCompleted, 20000); Pump(400);
                bool canRestore = buttons["SetupRestoreButton"].IsEnabled && buttons["SetupRouteCheckButton"].IsEnabled;
                Verdict("выбор папки данных открывает RESTORE и проверку связи", shown && offered && DataRoot.Path_ == near && canRestore,
                    new { shown, offered, canRestore, chosen = Path.GetFileName(DataRoot.Path_) });

                var dataButton = buttons["SetupDataFolderButton"];
                Verdict("видно имя DATA и полный путь в подсказке", dataButton.GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.Text == Path.GetFileName(near)) && ToolTip.GetTip(dataButton) as string == near, new { DataRoot.Profile });
                Call(window, "OpenInitialSection");
                Verdict("после выбора папки стартовая вкладка берётся из закреплённой", (string?)Field(window, "_section") == "keys",
                    new { section = Field(window, "_section") });
            }
            finally
            {
                Close(window);
                Home();
                try { Directory.Delete(near, true); } catch { }
            }
        }

        // SETUP shows the worker's result while the console is waiting for Enter.
        {
            Home();
            var window = Window();
            Call(window, "SetSection", "setup", true);
            var buttons = (Dictionary<string, Button>)Field(window, "_barButtons")!;
            var panel = window.FindControl<Border>("RecoveryResult")!;
            var summary = window.FindControl<TextBlock>("RecoverySummaryText")!;
            const string local = "Local RESTORE steps completed.";

            buttons["SetupRestoreButton"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bool shown = Until(() => window.OwnedWindows.Count == 1);
            if (shown) window.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().First(button => button.IsDefault)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bool busy = Until(() => summary.Text == "RESTORE is running…", 3000);
            bool locked = busy && !buttons["SetupRouteCheckButton"].IsEnabled;
            Call(window, "SetSection", "keys", false);
            bool hidden = !panel.IsVisible;
            bool finished = Until(() => summary.Text == local + " · SSH/SFTP 0 of 1 · errors on stand-a");
            bool consoleOpen = !File.Exists(InStand("recovery-consoles-closed.txt"));
            Call(window, "SetSection", "setup", false);
            Verdict("SETUP получает локальный итог RESTORE и результат SSH/SFTP, пока терминал открыт",
                shown && locked && hidden && finished && consoleOpen && panel.IsVisible,
                new { shown, locked, hidden, finished, consoleOpen, summary.Text });

            int before = WorkerCalls().Count(line => line.Contains("-Operation Restore"));
            buttons["SetupRouteCheckButton"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bool repeated = Until(() => summary.Text == local + " · SSH/SFTP 1 of 1");
            var calls = WorkerCalls();
            int after = calls.Count(line => line.Contains("-Operation Restore"));
            int checks = calls.Count(line => line.Contains("-Operation Check"));
            Verdict("SSH/SFTP обновляет итог связи одним запуском и сохраняет локальный итог RESTORE",
                repeated && before == 1 && after == before && checks == 1,
                new { repeated, before, after, checks, summary.Text });

            buttons["SetupRestoreButton"].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            bool userDialog = Until(() => window.OwnedWindows.Count == 1);
            if (userDialog)
            {
                var controls = window.OwnedWindows.Single().GetVisualDescendants().ToList();
                controls.OfType<RadioButton>().Single(r => r.Tag as string == "user").IsChecked = true;
                controls.OfType<Button>().Single(button => button.IsDefault).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            bool userDone = Until(() => summary.Text?.StartsWith("Profile restored. SSHD unchanged.") == true);
            Verdict("обычный RESTORE по умолчанию, без UAC по выбору", userDialog && userDone
                && calls.Any(line => line.Contains("-Mode restore")) && WorkerCalls().Any(line => line.Contains("-Mode user")),
                new { userDialog, userDone, summary.Text });
            var change = (Task)Call(window, "ChooseDataFolder", b)!;
            Until(() => change.IsCompleted, 20000);
            Verdict("результат восстановления прежней DATA не виден под новой папкой", DataRoot.Path_ == b && !panel.IsVisible,
                new { data = Path.GetFileName(DataRoot.Path_), panel = panel.IsVisible });
            Close(window);
        }

        // ------------------------------------------------------------ АВТО picks the VPS by its time (2.2.0)
        // From afar АВТО takes the VPS that answers faster: MAIN VPS by name or SECOND VPS. Times within a tenth
        // (or 5 ms) are equal - MAIN VPS then; a silent VPS is passed by; cloudflared, with no time of MAIN VPS
        // itself, goes after a road with a time; at home the home network all the same. Sources.RoadMs came
        // with 2.2.0: reached by its name, so the probes still build against an older window.
        {
            Home();
            var conf = Rclone.TransportPath;
            var kept = File.ReadAllText(conf);
            var times = typeof(Sources).GetProperty("RoadMs")?.GetValue(null) as Dictionary<string, double>;
            var picked = new Dictionary<string, string>(Sources.Picked);
            try
            {
                File.AppendAllText(conf, "\n[base-direct]\ntype = sftp\nhost = 192.0.2.11\n\n[base-cf]\ntype = sftp\nhost = 192.0.2.12\n");
                Sources.Picked.Clear(); Sources.RouteFail.Clear(); Sources.LanUp.Clear();
                Sources.LanUp["base"] = false; Sources.LanUp["direct"] = true; Sources.LanUp["cloud"] = true; Sources.LanUp["second"] = true;
                string Road(double? main, double? second)
                {
                    times?.Clear();
                    if (main is { } m) times?.Add("direct", m);
                    if (second is { } s) times?.Add("second", s);
                    return Sources.RouteName("base");
                }
                var secondFaster = Road(80, 30);
                var mainFaster = Road(20, 30);
                var nearlyEqual = Road(50, 47);
                Sources.LanUp["second"] = false;
                var secondSilent = Road(80, null);
                Sources.LanUp["second"] = true; Sources.LanUp["direct"] = false;
                var overCloud = Road(null, 30);
                Sources.LanUp["direct"] = true; Sources.LanUp["base"] = true;
                var atHome = Road(80, 30);
                Verdict("АВТО: VPS по задержке, разница в десятую - MAIN VPS, дома - домашняя сеть",
                    times is not null && secondFaster == Sources.RouteVia && mainFaster == Sources.RouteMain && nearlyEqual == Sources.RouteMain
                        && secondSilent == Sources.RouteMain && overCloud == Sources.RouteVia && atHome == "",
                    new { known = times is not null, secondFaster, mainFaster, nearlyEqual, secondSilent, overCloud, atHome });
            }
            finally
            {
                File.WriteAllText(conf, kept);
                times?.Clear();
                Sources.LanUp.Clear(); Sources.RouteFail.Clear(); Sources.Picked.Clear();
                foreach (var (key, value) in picked) Sources.Picked[key] = value;
                Home();
            }
        }

        // ------------------------------------------------------------ the board of routes: MAKE DEFAULT, RESET (2.2.0)
        // The roads of the board become the defaults the window starts with; СБРОСИТЬ gives every machine
        // АВТО and wipes the defaults - a program as it comes. The buttons are pressed in the real dialog.
        {
            Home();
            var settings = new Settings { UiFont = "Inter", PanelFont = "Inter" };
            var window = Window(settings);
            Sources.Picked["base"] = "via";
            bool Press(params string[] captions)
            {
                Call(window, "ShowRouteBoard");
                if (!Until(() => window.OwnedWindows.Count == 1, 5000)) return false;
                var dialog = window.OwnedWindows[0];
                var button = dialog.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Content is string text && captions.Contains(text));
                if (button is null) { dialog.Close(); Pump(200); return false; }
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Until(() => window.OwnedWindows.Count == 0, 5000);
                Pump(300);
                return true;
            }
            bool made = Press("СДЕЛАТЬ ПО УМОЛЧАНИЮ", "MAKE DEFAULT");
            bool saved = made && settings.Routes.GetValueOrDefault("base") == "via" && Sources.Picked.GetValueOrDefault("base") == "via";
            bool reset = Press("СБРОСИТЬ", "RESET");
            bool wiped = reset && settings.Routes.Count == 0 && Sources.Picked.GetValueOrDefault("base", "") == "";
            Verdict("доска маршрутов: СДЕЛАТЬ ПО УМОЛЧАНИЮ сохраняет, СБРОСИТЬ - всем АВТО без умолчаний", saved && wiped,
                new { made, saved, reset, wiped, defaults = string.Join(",", settings.Routes.Select(pair => pair.Key + "=" + pair.Value)), now = Sources.Picked.GetValueOrDefault("base") });
            Close(window);
            Sources.Picked.Clear();
            Home();
        }

        // ------------------------------------------------------------ the roads of a session and the defaults (2.1.0)
        // The ROUTE row and its board change the roads of this session only: the window starts with the
        // defaults of SETTINGS, and the settings keep them. Before 2.1.0 the row wrote its road into them.
        {
            Home();
            var settings = new Settings { UiFont = "Inter", PanelFont = "Inter", Routes = new() { ["base"] = "via" } };
            var window = Window(settings);
            bool started = Sources.Picked.GetValueOrDefault("base") == "via";
            Call(window, "SetRoute", "direct");
            Pump(200);
            bool session = Sources.Picked.GetValueOrDefault("base") == "direct";
            bool kept = settings.Routes.GetValueOrDefault("base") == "via";
            Verdict("маршрут кнопкой ряда - на сеанс, умолчание остаётся", started && session && kept,
                new { started, session, kept, now = Sources.Picked.GetValueOrDefault("base"), defaults = settings.Routes.GetValueOrDefault("base") });
            Close(window);
            Sources.Picked.Clear();
            Home();
        }

        // ------------------------------------------------------------ AST-M06
        // -Root names the data folder of one run: the pointer of the program is left alone, a
        // folder that is not there is not replaced by a guess, and the sets of masks an older
        // settings file holds are not carried into a folder of one run.
        {
            Home();
            var pointer = File.ReadAllBytes(Paths.ProfileFile);
            DataRoot.Name(b); Sources.Rebuild();
            bool named = DataRoot.Path_ == b && DataRoot.Pointed && pointer.SequenceEqual(File.ReadAllBytes(Paths.ProfileFile));
            DataRoot.Name(InStand("does-not-exist"));
            bool noGuess = !DataRoot.Chosen && pointer.SequenceEqual(File.ReadAllBytes(Paths.ProfileFile));

            DataRoot.Name(b); Sources.Rebuild();
            File.Delete(DataStore.MaskSetsFile);
            var settings = new Settings { UiFont = "Inter", PanelFont = "Inter", MaskSets = new() { new MaskSet { Name = "of-this-machine", Text = "*.local" } } };
            var window = Window(settings);
            Call(window, "Start"); Pump(2500);
            bool setsWait = settings.MaskSets?.Count == 1 && !File.Exists(DataStore.MaskSetsFile);
            Verdict("-Root называет папку одного запуска и не уносит в неё наборы масок", named && noGuess && setsWait, new { named, noGuess, setsWait });
            Close(window);
        }

        // ------------------------------------------------------------ Space counts a folder
        // Space on a folder, as in Total Commander: the folder is marked and its size counted; the
        // number stands in the column РАЗМЕР and in ОТМЕЧЕНО. Insert only marks. A drive of the list
        // of drives is marked but not counted - that would be the whole disk.
        {
            Home();
            var root = InStand("space-size");
            Directory.CreateDirectory(Path.Combine(root, "inner", "deep"));
            Directory.CreateDirectory(Path.Combine(root, "other"));
            File.WriteAllBytes(Path.Combine(root, "inner", "a.bin"), new byte[3000]);
            File.WriteAllBytes(Path.Combine(root, "inner", "deep", "b.bin"), new byte[5000]);
            File.WriteAllBytes(Path.Combine(root, "other", "c.bin"), new byte[700]);
            File.WriteAllBytes(Path.Combine(root, "file.bin"), new byte[1000]);
            var window = Window();
            var left = window.FindControl<FilePanel>("LeftPanel")!;
            left.Open("local", root);
            bool read = Until(() => left.Rows.Count == 3);
            var list = left.FindControl<DataGrid>("List")!;
            void Press(Key key, string name)
            {
                list.SelectedItem = left.Rows.First(r => r.Name == name); Pump(30);
                list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = list });
                Pump(30);
            }
            Press(Key.Space, "inner");
            var inner = left.Rows.First(r => r.Name == "inner");
            bool counted = Until(() => inner.Counted == 8000);
            Pump(100);
            // The cell itself: the binding of the column follows the row.
            bool column = inner.Checked && inner.SizeText == Format.Size(8000) && list.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == Format.Size(8000));
            Press(Key.Space, "file.bin");
            Press(Key.Insert, "other");
            var other = left.Rows.First(r => r.Name == "other");
            Pump(300);
            bool insertOnly = other.Checked && other.Counted == -1 && other.SizeText == "";
            var status = left.StatusText;
            bool summed = status.Contains(Lang.F("ОТМЕЧЕНО: {0} · {1}", 3, Format.Size(9000)));
            // Space again takes the mark off; the number stays - it was counted.
            Press(Key.Space, "inner");
            bool unmarked = !inner.Checked && inner.SizeText == Format.Size(8000);
            left.Open("local", "");
            bool drives = Until(() => left.Rows.Count > 0);
            var drive = drives ? left.Rows[0] : null;
            if (drive != null) Press(Key.Space, drive.Name);
            Pump(300);
            bool driveLeft = drive != null && drive.Checked && !drive.Counting && drive.Counted == -1;
            Verdict("пробел на папке отмечает её и считает размер, Insert только отмечает, диск не считается",
                read && counted && column && insertOnly && summed && unmarked && driveLeft,
                new { read, counted, inner = inner.Counted, column = inner.SizeText, insertOnly, other = other.Counted, status, summed, unmarked, driveLeft, drive = drive?.Name, driveCounted = drive?.Counted });
            Close(window);
            Directory.Delete(root, true);
        }

        // ------------------------------------------------------------ the backdrop of a fresh copy
        // A fresh copy opens with ACRYLIC in the file panels; a choice saved in the settings stays.
        {
            var fresh = new Settings();
            var saved = JsonSerializer.Deserialize<Settings>("{\"Backdrop\": \"\", \"BackdropPanelsOnly\": false}")!;
            Verdict("свежие настройки: ACRYLIC только в файловых панелях, сохранённый выбор остаётся",
                fresh.Backdrop == "acrylic" && fresh.BackdropPanelsOnly && saved.Backdrop == "" && !saved.BackdropPanelsOnly,
                new { fresh = fresh.Backdrop, panels = fresh.BackdropPanelsOnly, saved = saved.Backdrop, savedPanels = saved.BackdropPanelsOnly });
        }

        // Both scratch folders may be removed after closing the program. User data must survive.
        {
            Home();
            var root = DataRoot.Path_;
            var first = InStand("durable-first");
            var second = InStand("durable-second");
            var state = DataStore.PairState(first, second);
            File.WriteAllText(Path.Combine(state, "fixture.path1.lst"), "first listing");
            File.WriteAllText(Path.Combine(state, "fixture.path2.lst"), "second listing");
            DataStore.RememberPair(first, second);
            var pairs = File.ReadAllText(DataStore.BisyncPairsFile);
            var session = Path.Combine(root, "config", "rclone", "session.conf");
            Directory.CreateDirectory(Path.GetDirectoryName(session)!);
            File.WriteAllText(session, "encrypted-session-fixture");
            foreach (var folder in new[] { Path.Combine(Paths.Root, "._runtime"), Path.Combine(root, "._runtime") })
            {
                if (!Path.GetFullPath(folder).Contains("abk-stand-")) throw new InvalidOperationException("Unsafe stand cleanup");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "disposable.txt"), "cache");
                Directory.Delete(folder, recursive: true);
            }
            DataRoot.Refresh();
            var window = Window();
            bool preserved = DataStore.PairKnown(first, second) && File.ReadAllText(DataStore.BisyncPairsFile) == pairs
                && File.ReadAllText(session) == "encrypted-session-fixture"
                && DataStore.PairState(first, second) == state;
            Verdict("удаление обоих ._runtime и новое окно сохраняют BISYNC и облачный конфиг в DATA", preserved, new { preserved });
            Close(window);
            DataRoot.Name(InStand("missing-data-folder"));
            bool refused = false;
            try { DataStore.PairState(first, second); } catch (InvalidOperationException) { refused = true; }
            Verdict("без DATA состояние BISYNC не создаётся в публичной папке программы", refused, new { refused });
        }

        // ------------------------------------------------------------ the probe and the way out
        // 27.10.2026: at the start the router of the network answered and both VPS did not yet - no second probe came,
        // and the roads to them stayed "нет" until an update of the tools asked for one. A probe that reached neither
        // VPS is tried again whoever else answered; a probe asked while one runs goes after it.
        {
            Home();
            var root = InStand("Audion Backup P");
            Directory.CreateDirectory(Path.Combine(root, "Tunnel", "RemoteDesktop", "config"));
            Directory.CreateDirectory(Path.Combine(root, "config", "rclone"));
            File.WriteAllText(Path.Combine(root, "config", "rclone", "rclone.conf"), "");
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port, knocks = 0;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try { while (true) { using var client = await listener.AcceptTcpClientAsync(); System.Threading.Interlocked.Increment(ref knocks); } }
                catch { }
            });
            // The network for documentation (192.0.2.0/24) never answers: both VPS are silent, the router answers.
            File.WriteAllText(Path.Combine(root, "Tunnel", "RemoteDesktop", "config", "targets.json"),
                "{ \"server\": { \"host\": \"192.0.2.1\" }, \"second\": { \"host\": \"192.0.2.2\", \"sshPort\": 22 }, " +
                $"\"router-work\": {{ \"lan\": \"127.0.0.1\", \"sshPort\": {port} }} }}");
            DataRoot.Choose(root);
            Sources.Rebuild();
            var window = Window();
            var again = (DispatcherTimer)Field(window, "_probeAgain")!;
            bool Probing() => (bool)Field(window, "_probing")!;
            window.GetType().GetField("_probing", Private)!.SetValue(window, false);
            Call(window, "StartProbe", true);
            Call(window, "StartProbe", true);
            bool asked = (bool)Field(window, "_probeAsked")!;
            bool both = Until(() => !Probing() && System.Threading.Volatile.Read(ref knocks) >= 2, 20000);
            Pump(300);
            bool retry = again.IsEnabled;
            int knocked = System.Threading.Volatile.Read(ref knocks);
            again.Stop();
            Verdict("проба: оба VPS молчат, а роутер своей сети отвечает - повтор назначен; проба, попрошенная во время пробы, идёт следом",
                asked && both && retry && knocked == 2, new { asked, both, retry, knocked });
            Until(() => !Probing(), 10000);
            window.GetType().GetField("_probing", Private)!.SetValue(window, true);
            Close(window);
            listener.Stop();
            Home();
            Directory.Delete(root, true);
        }

        Home();
        Rclone.StopAll();
        Pump(150);
        Console.WriteLine();
        Console.WriteLine(_failed == 0 ? "всё сходится" : $"провалено проб: {_failed}");
        return _failed;
    }
}
