using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AudionSyncTools.Core;
using AudionSyncTools.Views;

namespace AudionSyncTools;

/// <summary>
/// The operations of the file panels: every one is rclone with the arguments the PowerShell
/// window gave it. On the other end there is someone else's machine, a server or a bucket: a
/// slip of a key is dear and cannot be undone, so each asks first and says everything that
/// decides the outcome - what is taken, from where, to where, and what it ends in for the source.
/// </summary>
public partial class MainWindow
{
    void WireActions()
    {
        RenameButton.Click += (_, _) => Rename();
        ShareLinkButton.Click += (_, _) => ShareLinks();
        CopyButton.Click += (_, _) => Copy(move: false);
        MoveButton.Click += (_, _) => Copy(move: true);
        MkdirButton.Click += (_, _) => Mkdir();
        DeleteButton.Click += (_, _) => Delete();
        SyncCopyButton.Click += (_, _) => Sync("copy");
        SyncMirrorButton.Click += (_, _) => Sync("mirror");
        SyncBiButton.Click += (_, _) => Sync("bisync");
    }

    static string Label(FilePanel panel) => Lang.T(Sources.Get(panel.SourceKey).Label);

    static string Where(FilePanel panel) => $"{Label(panel)} : {(panel.Path.Length > 0 ? panel.Path : "/")}";

    /// <summary>
    /// Where a panel stood when an action began. A question takes time, and a panel does not wait
    /// for the answer: the search window sends it to a found file, OPENVPN opens WORK in it. The
    /// action goes where its question said, not where the panel is by then - F8 asked about one
    /// folder and deleted the same name in another. So the address of an operation is asked of
    /// the place taken before the question, never of the panel after it.
    /// </summary>
    readonly record struct Place(string Key, string Path, Sources.Binding Binding, PathGuard.FolderId? Folder, Rclone.Drive? Drive)
    {
        public static Place Of(FilePanel panel) => new(panel.SourceKey, panel.Path, Sources.Capture(panel.SourceKey)!, panel.ListedFolder, panel.ListedDrive);

        /// <summary>The address of a child for rclone, by the route used for this listing.</summary>
        public string Target(string name) => Binding.Address(Sources.Child(Path, name));

        public bool Machine => Sources.Get(Key).Probe.Length > 0;

        // A recursive view is a snapshot of this folder on this route. Check
        // before and after the walk without consulting a mutable panel.
        public void ValidateRead(CancellationToken token, Rclone.Context context)
        {
            token.ThrowIfCancellationRequested();
            if (Drive != null && !Drive.Matches(token, context) ||
                !Binding.Source.IsRemote && (Folder == null || Folder != PathGuard.Identify(Path)))
                throw new InvalidDataException(Lang.F("Не удалось подтвердить диск и папку {0}. Откройте папку заново.", Path));
        }
    }

    // A queued operation owns its approved places. Navigating away does not
    // change them. Rebinding the connection or replacing a folder invalidates them.
    static Job GuardPlaces(Job job, params Place[] places)
    {
        var local = places.Where(p => !p.Binding.Source.IsRemote).ToArray();
        var drives = places.Select(p => p.Drive).OfType<Rclone.Drive>().Distinct().ToArray();
        var context = drives.Length == 0 ? null : new Rclone.Context(null);
        string? Changed()
        {
            foreach (var place in places)
            {
                if (place.Binding.Current) continue;
                return Lang.F("Подключение {0} или маршрут изменились. Проверьте путь и повторите операцию.", place.Key);
            }
            return null;
        }
        List<string> CheckFolders(CancellationToken cancel)
        {
            foreach (var place in local)
            {
                cancel.ThrowIfCancellationRequested();
                if (place.Folder == null || place.Folder != PathGuard.Identify(place.Path))
                    return new() { Lang.F("Не удалось подтвердить диск и папку {0}. Откройте папку заново.", place.Path) };
            }
            return new();
        }
        for (Job? step = job; step != null; step = step.Then)
        {
            step.TargetProblem = Changed;
            if (local.Length == 0 && drives.Length == 0) continue;
            var prior = step.Before;
            step.Before = cancel =>
            {
                var issues = CheckFolders(cancel);
                if (issues.Count > 0) return issues;
                if (prior != null && (issues = prior(cancel)).Count > 0) return issues;
                foreach (var drive in drives)
                    if (!drive.Matches(cancel, context!))
                        return new() { Lang.F("Не удалось подтвердить диск и папку {0}. Откройте папку заново.", drive.Address) };
                return CheckFolders(cancel);
            };
        }
        return job;
    }

    CancellationTokenSource? _planning;

    async Task<bool> Review(TransferPlan plan, params Place[] places)
    {
        using var pending = Pending();
        if (_planning != null) { Say("Проверяю план… Esc — отменить"); return false; }
        if (!StillCurrent(places)) return false;
        using var cancel = _planning = new CancellationTokenSource();
        SetStatus(Lang.T("Проверяю план… Esc — отменить"));
        try
        {
            await Task.Run(() => plan.Prepare(cancel.Token), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            SetStatus("");
            return StillCurrent(places);
        }
        catch (OperationCanceledException) { Say("Проверка отменена. Запись не начата."); }
        catch (InvalidDataException ex) { Say(ex.Message); }
        catch { Say("Не удалось проверить весь план. Запись отменена."); }
        finally { _planning = null; }
        return false;
    }

    bool Ready(params FilePanel[] panels)
    {
        foreach (var panel in panels)
        {
            if (panel.CanUseListing) continue;
            panel.CheckLocation();
            Say("Сначала перечитайте папку (Ctrl+R).");
            return false;
        }
        return true;
    }

    bool StillCurrent(params Place[] places)
    {
        if (places.All(p => p.Binding.Current)) return true;
        Say("Источник или маршрут изменился. Повторите операцию.");
        return false;
    }

    /// <summary>The top of LOCAL is the list of disks: nothing is created, copied to or deleted there.</summary>
    static bool AtDisks(FilePanel panel) => !Sources.Get(panel.SourceKey).IsRemote && panel.Path.Length == 0;

    /// <summary>
    /// What stops an operation between two places, or null: a target inside its own source, and
    /// for a mirror a source inside its target as well (Core\PathGuard). Two folders of this
    /// machine are compared by where they really are, through junctions; this machine over ssh
    /// counts as its own disk; two addresses of one storage are compared as texts. Two different
    /// storages are never in each other's way. Asked before the question: there is no use in
    /// asking about what will not be done.
    ///
    /// The disk is asked off the window's thread: a mapped drive that fell silent held the window
    /// for as long as the network took to give up.
    ///
    /// A machine over ssh by a far road is not known by its address (Sources.IsThisMachine), so
    /// it is taken at its word: were it this computer, would the two paths be in each other's
    /// way? Only then is the machine asked which one it is - one reading of a small file, and
    /// only for paths that match disk for disk. A machine that gives no answer to that reading
    /// would give none to the operation either, and the operation is not begun.
    /// </summary>
    async Task<string?> Overlap(Place from, Place to, IReadOnlyList<(string Name, bool IsDir)> scope, bool mirror)
    {
        string? here = Sources.LocalPath(from.Key, from.Path), there = Sources.LocalPath(to.Key, to.Path);
        if (here is not null && there is not null) return await Task.Run(() => PathGuard.Problem(here, there, scope, mirror));
        if (here is null && there is null)
            return PathGuard.RemoteProblem(Sources.RemotePath(from.Key, from.Path), Sources.RemotePath(to.Key, to.Path), scope, mirror);

        var far = here is null ? from : to;
        if (!far.Machine || Sources.AsLocal(far.Path) is not { } guess) return null;
        string source = here ?? guess, target = there ?? guess;
        if (await Task.Run(() => PathGuard.Problem(source, target, scope, mirror)) is not { } problem) return null;

        var label = Lang.T(Sources.Get(far.Key).Label);
        SetStatus(Lang.F("спрашиваю {0}, не эта ли это машина…", label));
        var same = await Sources.SameMachine(far.Key, CancellationToken.None);
        SetStatus("");
        if (same == Sources.Same.Silent)
            return Lang.F("{0} не ответила, и не узнать, не эта ли машина под её именем: пути на обоих концах совпадают. Операция не начата", label);
        if (same != Sources.Same.Yes) return null;
        Journal.Add(Lang.F("[окно] {0} этим маршрутом — эта же машина: её диски и диски LOCAL — одни и те же", label));
        return problem;
    }

    /// <summary>
    /// F5 / F6: the marked rows go into the queue, not into one run - mark things in one folder,
    /// walk to another, add more, and all of it goes to one target. The target is remembered at
    /// the moment of adding: by the time the queue reaches a job the panel may show another place.
    /// </summary>
    async void Copy(bool move)
    {
        using var pending = Pending();
        FilePanel from = _active, to = Other;
        if (!Ready(from, to)) return;
        var selected = from.Selection();
        if (selected.Count == 0) { Journal.Add(Lang.T("[окно] в активной панели ничего не отмечено")); return; }
        if (AtDisks(from) || AtDisks(to)) { Journal.Add(Lang.T("[окно] обе панели должны стоять в папке, а не на списке дисков")); return; }
        // Both places as they are now: what the question names is what goes into the queue. All
        // that is asked of the panels is asked here, before the first wait: the check of the two
        // places may take a moment, and a panel does not stand still for it.
        Place source = Place.Of(from), target = Place.Of(to);
        string fromLine = Lang.F("ОТКУДА: {0} : {1}", Label(from), from.Path.Length > 0 ? from.Path : "/");
        string toLine = Lang.F("КУДА  : {0} : {1}", Label(to), to.Path.Length > 0 ? to.Path : "/");
        // A folder into its own subfolder: rclone does not refuse such a copy and does not stop either.
        if (await Overlap(source, target, selected.Select(r => (r.Name, r.IsDir)).ToList(), mirror: false) is { } problem) { Say(problem); return; }

        var plan = new TransferPlan(source.Binding.Address(source.Path), target.Binding.Address(target.Path), selected);
        if (!await Review(plan, source, target)) return;
        var names = selected.Take(6).Select(r => r.IsDir ? $"[{r.Name}]" : r.Name).ToList();
        if (selected.Count > names.Count) names.Add(Lang.F("… и ещё {0}", selected.Count - names.Count));

        var lines = new List<string>
        {
            fromLine,
            toLine,
            "",
            Lang.F("ОБЪЕКТОВ: {0}", selected.Count),
            "  " + string.Join(", ", names),
        };
        if (move)
        {
            lines.Add("");
            lines.Add(Lang.T("После переноса в источнике этих объектов не останется."));
        }
        lines.AddRange(plan.Details);
        var ok = plan.Conflicts ? (move ? "ПЕРЕНЕСТИ С ЗАМЕНОЙ" : "КОПИРОВАТЬ С ЗАМЕНОЙ")
            : move ? "ПЕРЕНЕСТИ" : "КОПИРОВАТЬ";
        var go = await Dialog.Ask(this, move ? "Перенести?" : "Скопировать?", lines, ok,
            move || plan.Conflicts ? Tone.Warn : Tone.Run, badge: plan.Summary, cautious: move || plan.Conflicts, planRows: plan.Rows);
        if (go is null) { Journal.Add(Lang.T("[окно] отменено")); return; }

        if (!StillCurrent(source, target)) return;
        // A machine over ssh does not let the time of a folder be set - see Sync.
        var dirTime = source.Machine || target.Machine ? new[] { "--no-update-dir-modtime" } : Array.Empty<string>();
        var verb = move ? "move" : "copy";
        var title = move ? "ПЕРЕНОС" : "КОПИРОВАНИЕ";
        var jobs = new List<Job>();
        foreach (var item in selected)
        {
            string src = source.Target(item.Name), dst = target.Target(item.Name);
            // A folder is copied whole, a single file with its name: copy of rclone works by
            // folders, copyto by objects. An empty folder does not exist for rclone at all, so it
            // is asked to create those too; --metadata carries the times of creation, change and access.
            var operation = item.IsDir
                ? new List<string> { verb, src, dst, "--create-empty-src-dirs", "--metadata" }.Concat(dirTime)
                : new List<string> { verb + "to", src, dst, "--metadata" };
            jobs.Add(GuardPlaces(plan.Protect(RcloneJob($"{Lang.T(title)}: {item.Name}", operation, transfer: true), item.Name), source, target));
        }
        Journal.Add(Lang.F("в очередь добавлено: {0}", selected.Count));
        _jobs.EnqueuePlan(jobs.ToArray());
    }

    /// <summary>A path inside a source with one kind of slash and none at the end: two paths are compared as such.</summary>
    static string Flat(string path) => path.Replace('\\', '/').TrimEnd('/');

    /// <summary>The last name of a path inside a source.</summary>
    static string Leaf(string path)
    {
        var flat = Flat(path);
        return flat[(flat.LastIndexOf('/') + 1)..];
    }

    /// <summary>
    /// F2. rclone renames onto a taken name without a word: a file that lies there is deleted, a
    /// folder is merged into (the review of 08.10.2026). So the folder the new name goes into is
    /// read first, and a taken name is refused - at the press of the key, and once more when the
    /// turn of the job comes (Job.Before): the queue may hold it behind a long transfer. The
    /// flags are the fuse for the moment that is left. For a file --ignore-existing leaves both
    /// objects where they are, and --error-on-no-transfer makes that an error instead of a silent
    /// "done". A folder has no such fuse: no file of either folder is overwritten, but what only
    /// the old folder held is moved into the one that took the name, and rclone ends with success
    /// (a renamed folder is no transfer to it, so the second flag cries wolf there). A renamed
    /// folder is therefore looked at afterwards (Job.After), and one that stayed where it was is
    /// an error said in words (the audit of 08.10.2026).
    ///
    /// The case of a letter alone is a trap of its own. Over ssh a machine with Windows finds the
    /// old name when asked for the new one; rclone takes the source for a needless second copy
    /// and deletes it - a file is gone, a folder is left empty, and the job ends with "done". On
    /// a disk of this machine a folder is refused as overlapping. In both places the rename goes
    /// in two steps, by way of a name nobody has.
    /// </summary>
    async void Rename()
    {
        using var pending = Pending();
        var panel = _active;
        if (!Ready(panel)) return;
        var item = panel.Selection().FirstOrDefault();
        if (item is null || AtDisks(panel)) { Journal.Add(Lang.T("[окно] нечего переименовывать")); return; }
        var place = Place.Of(panel);
        var name = await Dialog.Ask(this, "Новое имя", new[] { Lang.T("ЧТО: ") + item.Name }, "ПЕРЕИМЕНОВАТЬ", value: item.Name);
        if (string.IsNullOrEmpty(name) || name == item.Name) return;
        if (name.Split('/', '\\').Any(part => part.Length == 0 || part is "." or "..")) { Say("такое имя не годится: {0}", name); return; }

        string from = Sources.Child(place.Path, item.Name), to = Sources.Child(place.Path, name);
        string oldLeaf = Leaf(from), newLeaf = Leaf(to);
        bool caseOnly = string.Equals(Flat(from), Flat(to), StringComparison.OrdinalIgnoreCase);
        var folder = Sources.Parent(place.Key, to) ?? place.Path;

        // The folder the new name goes into, and the one the object lies in now: a name with a folder in it moves the object.
        if (!StillCurrent(place)) return;
        string into = place.Binding.Address(folder), home = place.Binding.Address(place.Path);
        // What stands in the way of the new name in a folder just read, or null.
        string? Refusal(List<Rclone.Listed>? listed, Rclone.Answer read)
        {
            // Code 3 of rclone - no such folder yet: the name leads into a new one, and nothing is taken there.
            if (listed is null && read.Code != 3) return Lang.T("папка не прочиталась, имя не проверено: переименование не начато");
            // Another object under the new name, whatever the case of its letters. The object itself under its old name is not one.
            var holder = listed?.FirstOrDefault(row => string.Equals(row.Name, newLeaf, StringComparison.OrdinalIgnoreCase)
                && !(caseOnly && string.Equals(row.Name, oldLeaf, StringComparison.Ordinal)));
            return holder is null ? null : Lang.F("имя занято: здесь уже есть «{0}». F2 на занятое имя не переименовывает", holder.Name);
        }

        // The panel reads the same folder with the same patience: a folder it could show must not be one F2 refuses in.
        SetStatus(Lang.T("проверяю, свободно ли имя…"));
        var (rows, answer) = await Rclone.List(into, CancellationToken.None);
        SetStatus("");
        if (!StillCurrent(place)) return;
        if (Refusal(rows, answer) is { } refusal) { Say(refusal); return; }

        // Asked once more when the turn of the job comes: the queue may have held it behind a long
        // transfer, and the name free at the press of F2 may be taken by then.
        List<string> StillFree(CancellationToken cancel)
        {
            var (now, said) = Rclone.List(into, cancel).GetAwaiter().GetResult();
            return Refusal(now, said) is { } taken ? new List<string> { taken } : new List<string>();
        }
        // And looked at afterwards, for a folder: the fuse keeps every file whole, but a folder whose
        // new name was taken in the last moment is poured into the one that took it - what only the
        // old folder held moves, what both hold stays, and rclone calls that a success.
        List<string> Stayed(string was, string became, CancellationToken cancel)
        {
            var (now, _) = Rclone.List(home, cancel).GetAwaiter().GetResult();
            return now is not null && now.Any(row => row.IsDir && string.Equals(row.Name, was, StringComparison.Ordinal))
                ? new List<string> { Lang.F("папка «{0}» осталась на месте: имя «{1}» заняли, пока переименование ждало своей очереди. Что было только в «{0}», теперь в «{1}»; одноимённое осталось в «{0}»", was, became) }
                : new List<string>();
        }

        var fuse = item.IsDir ? new[] { "--ignore-existing" } : new[] { "--ignore-existing", "--error-on-no-transfer" };
        Job Move(string source, string target) =>
            RcloneJob(Lang.F("ПЕРЕИМЕНОВАНИЕ: {0}", item.Name), new[] { "moveto", place.Target(source), place.Target(target) }.Concat(fuse), transfer: false);

        if (caseOnly && (place.Machine || !Sources.Get(place.Key).IsRemote))
        {
            var there = new HashSet<string>(rows?.Select(row => row.Name) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            string between;
            do between = $"{item.Name}.~f2-{Guid.NewGuid().ToString("N")[..6]}"; while (there.Contains(Leaf(between)));
            Journal.Add(Lang.F("[окно] регистр букв здесь меняется в два шага, через имя «{0}»", Leaf(between)));
            Job first = Move(item.Name, between), second = Move(between, name);
            first.Before = StillFree;
            // The title of the second step names the old name, and the object is under neither the old nor the new.
            second.Undone = Lang.F("объект остался под временным именем «{0}»: имя ему возвращает F2", Leaf(between));
            if (item.IsDir) second.After = cancel => Stayed(Leaf(between), newLeaf, cancel);
            first.Then = second;
            _jobs.Enqueue(GuardPlaces(first, place));
            return;
        }
        var job = Move(item.Name, name);
        job.Before = StillFree;
        if (item.IsDir) job.After = cancel => Stayed(oldLeaf, newLeaf, cancel);
        _jobs.Enqueue(GuardPlaces(job, place));
    }

    async void Mkdir()
    {
        using var pending = Pending();
        var panel = _active;
        if (!Ready(panel)) return;
        if (AtDisks(panel)) { Journal.Add(Lang.T("[окно] обе панели должны стоять в папке, а не на списке дисков")); return; }
        var place = Place.Of(panel);
        var where = Where(panel);
        var name = await Dialog.Ask(this, "Имя новой папки", new[] { Lang.T("ГДЕ: ") + where }, "СОЗДАТЬ", value: Lang.T("Новая папка"));
        if (string.IsNullOrEmpty(name)) return;
        if (!StillCurrent(place)) return;
        _jobs.Enqueue(GuardPlaces(RcloneJob(Lang.F("ПАПКА: {0}", name), new[] { "mkdir", place.Target(name) }, transfer: false), place));
    }

    /// <summary>
    /// F8 and DEL. On a disk of this machine the object goes into the Recycle Bin of Windows, by
    /// the guarded shell operation the archiver already used: a slip can be undone, and what the
    /// bin will not take stays where it is. SHIFT+DEL and SHIFT+F8 go past the bin, as in
    /// Explorer and Total Commander. A machine over ssh, a server and a bucket have no bin, and
    /// the question says so. Until the review of 08.10.2026 a disk of this machine was deleted
    /// from by rclone like the rest, for good, under a question that spoke of "remote sources".
    /// </summary>
    async void Delete(bool permanent = false)
    {
        using var pending = Pending();
        var panel = _active;
        if (!Ready(panel)) return;
        // One object at a time, as the PowerShell window did: the first of the marked, or the row under the cursor.
        var item = panel.Selection().FirstOrDefault();
        if (item is null || AtDisks(panel)) { Journal.Add(Lang.T("[окно] нечего удалять")); return; }
        // The place the question names: what is deleted is asked of it, not of the panel after the answer.
        var place = Place.Of(panel);
        var where = Where(panel);
        bool local = !Sources.Get(place.Key).IsRemote, bin = local && !permanent;

        var plan = new TransferPlan(place.Binding.Address(place.Path), null, new[] { item });
        if (!await Review(plan, place)) return;
        var go = await Dialog.Ask(this, Lang.F(local && permanent ? "Удалить насовсем «{0}»?" : "Удалить «{0}»?", item.Name), new[]
        {
            Lang.T("ГДЕ: ") + where,
            "",
            bin ? "Уйдёт в корзину Windows — оттуда можно вернуть."
                : local ? "Мимо корзины — вернуть будет нельзя."
                : "Корзины у удалённых источников нет — восстановить будет нечем.",
        }, local && permanent ? "УДАЛИТЬ НАСОВСЕМ" : "УДАЛИТЬ", Tone.Danger, badge: (local && permanent ? Lang.T("МИМО КОРЗИНЫ") + " · " : "") + plan.Summary, cautious: true, planRows: plan.Rows);
        if (go is null) return;

        if (!StillCurrent(place)) return;
        if (bin)
        {
            var full = Path.GetFullPath(Sources.Child(place.Path, item.Name));
            Journal.Add(Lang.F("[удаление] в корзину Windows: {0}", full));
            _jobs.EnqueuePlan(GuardPlaces(plan.Protect(BinJob(Lang.F("УДАЛЕНИЕ: {0}", item.Name), full)), place));
            return;
        }

        var target = place.Target(item.Name);
        var verb = item.IsDir ? "purge" : "deletefile";
        // A freshly copied folder is not given up by Windows at once: its files are marked for
        // deletion but still held open, the folder does not count as empty and rmdir refuses.
        // Only time helps, so machines over ssh get more tries - with the pause up to half a minute.
        var retries = place.Machine ? new[] { "--retries", "6" } : Array.Empty<string>();
        Journal.Add($"[удаление] {verb} {target}");
        _jobs.EnqueuePlan(GuardPlaces(plan.Protect(RcloneJob(Lang.F("УДАЛЕНИЕ: {0}", item.Name), new[] { verb, target }.Concat(retries), transfer: false)), place));
    }

    /// <summary>
    /// One object into the Recycle Bin as a job of the queue: СТОП, the bar and the journal are
    /// the same as for any other job. What the bin cannot take - a drive without a bin, an object
    /// too big for it - is left in place and said so; nothing is deleted for good from here.
    /// </summary>
    static Job BinJob(string title, string path) => new()
    {
        Title = title,
        Refresh = true,
        Work = (progress, cancel) =>
        {
            var result = RecycleBin.SendMany(new[] { path }, IntPtr.Zero, (name, percent) => progress(name, percent, -1), cancel);
            if (result.Cancelled) throw new OperationCanceledException(cancel);
            var bad = new List<string>();
            if (result.NoRoom.Count > 0) bad.Add(Lang.T("корзина Windows его не примет — оставлен на месте") + ". " + Lang.T("Насовсем удаляет SHIFT+DEL."));
            if (result.PastBin.Count > 0) bad.Add(Lang.T("удалён мимо корзины"));
            bad.AddRange(result.Failed);
            return bad;
        },
    };


    /// <summary>
    /// The synchronisation of the two open folders: the active panel is the source, the other one
    /// the target. The scope is set by the marks alone: none - the whole folder, some - those
    /// branches only. The highlighted row, unlike with F5, does not count: a mirror deletes, and
    /// its scope must be chosen on purpose, not by a stray click.
    /// </summary>
    async void Sync(string mode)
    {
        using var pending = Pending();
        if (mode == "bisync" && !NeedData()) return;
        FilePanel from = _active, to = Other;
        if (!Ready(from, to)) return;
        if (AtDisks(from) || AtDisks(to)) { Journal.Add(Lang.T("[окно] обе панели должны стоять в папке, а не на списке дисков")); return; }
        string src = Sources.RemotePath(from.SourceKey, from.Path), dst = Sources.RemotePath(to.SourceKey, to.Path);
        if (src == dst) { Journal.Add(Lang.T("[окно] источник и приёмник совпадают")); return; }
        // BISYNC alone: the two ends named so that the pair is the same pair by any road (Sources.SteadyPath).
        var (pairSrc, srcRoad) = Sources.SteadyPath(from.SourceKey, from.Path);
        var (pairDst, dstRoad) = Sources.SteadyPath(to.SourceKey, to.Path);

        string srcLabel = $"{Label(from)} : {from.Path}", dstLabel = $"{Label(to)} : {to.Path}";
        var marked = from.Rows.Where(r => r.Checked).ToList();
        // A flat view contains files only and can be truncated. Never infer
        // permission to sync the entire tree from the absence of marks there.
        if ((from.FlatView || to.FlatView) && (marked.Count == 0 || mode == "bisync"))
        {
            Say("Отметьте файлы в источнике или выйдите из плоского списка для синхронизации папок.");
            return;
        }
        if (mode == "bisync" && marked.Count > 0) { Journal.Add(Lang.T("[окно] BISYNC работает по папке целиком: снимите отметки или войдите в нужную папку")); return; }
        // The last of what is asked of the panels: after the first wait they may stand elsewhere.
        Place source = Place.Of(from), target = Place.Of(to);
        var (fromSource, toSource) = (Sources.Get(source.Key), Sources.Get(target.Key));
        // One folder inside the other: the plain case rclone refuses itself, a junction and one
        // place under two names it does not see - and then a mirror deletes its own source.
        if (await Overlap(source, target, marked.Select(r => (r.Name, r.IsDir)).ToList(), mirror: mode != "copy") is { } problem) { Say(problem); return; }

        // The marks become filters: rclone applies them to both sides, so a mirror levels these
        // branches alone and the neighbouring folders of the target stay untouched.
        var filters = new List<string>();
        foreach (var row in marked)
        {
            filters.Add("--include");
            filters.Add(TransferPlan.Filter(row.Name, row.IsDir));
        }
        var scope = marked.Count > 0 ? Lang.F(" · отмечено: {0}", marked.Count) : "";

        // --create-empty-src-dirs: only files exist for rclone, and a folder without a single one
        // is not created unless asked. --metadata: a copy must remember when a file was created,
        // changed and opened; how much of that arrives is decided by the target.
        var carry = new List<string> { "--create-empty-src-dirs", "--metadata" };
        // The time of a folder cannot be set on a machine over ssh: rclone does it while files
        // are still written into the folder, and OpenSSH under Windows answers SSH_FX_FAILURE.
        // That is an I/O error to rclone, after which it refuses to delete the extra - the mirror
        // stays unfinished. The times of the files travel as usual.
        if (source.Machine || target.Machine) carry.Add("--no-update-dir-modtime");
        // A copy inside one provider. When both ends are the same kind of cloud - two accounts
        // of Google Drive, two of Dropbox - the provider moves a file on its own side and the
        // bytes never leave it: a terabyte travels in minutes and takes nothing of this
        // machine's channel. Between different clouds there is no such thing, whatever flag is
        // given, so the flag goes only where the kinds match: a command must say what will happen.
        if (fromSource.Cloud && toSource.Cloud && fromSource.CloudType.Length > 0
            && fromSource.CloudType == toSource.CloudType && fromSource.Key != toSource.Key)
            carry.Add("--server-side-across-configs");

        string What()
        {
            if (marked.Count == 0) return Lang.T("ВСЁ содержимое папки");
            var tail = marked.Count > 8 ? Lang.F(" и ещё {0}", marked.Count - 8) : "";
            return Lang.F("ТОЛЬКО ОТМЕЧЕННОЕ ({0}): {1}{2}", marked.Count, string.Join(", ", marked.Take(8).Select(r => r.Name)), tail);
        }

        if (mode is not ("copy" or "mirror" or "bisync")) return;
        bool bi = mode == "bisync", mirror = mode == "mirror";
        bool first = bi && !DataStore.PairKnown(pairSrc, pairDst);
        var operation = bi
            ? new List<string> { "bisync", pairSrc, pairDst, "--max-delete", "50", "--workdir", DataStore.PairState(pairSrc, pairDst, create: false) }
            : new List<string> { mirror ? "sync" : "copy", src, dst };
        if (mirror) operation.AddRange(["--max-delete", "200"]);
        if (first) operation.Add("--resync");
        operation.AddRange(filters);
        operation.AddRange(carry);
        var roads = bi ? srcRoad.Concat(dstRoad).ToArray() : [];
        var plan = new TransferPlan(bi ? pairSrc : src, bi ? pairDst : dst, marked, operation, roads);
        if (!await Review(plan, source, target)) return;
        var lines = new List<string>
        {
            Lang.T("ИСТОЧНИК: ") + srcLabel,
            Lang.T("ПРИЁМНИК: ") + dstLabel,
            Lang.T("Область: ") + What(),
        };
        lines.AddRange(plan.Details);
        if (bi)
        {
            lines.Add(first ? "Первый запуск объединяет обе папки. При конфликте приоритет у первой."
                : "Изменения и удаления передаются в обе стороны. Проверяется вся пара.");
        }
        else if (mirror)
            lines.Add(marked.Count > 0
                ? "Внутри этих веток из приёмника удалится всё, чего нет в источнике. Остальное в приёмнике не тронется."
                : "Всё, чего нет в источнике, из приёмника будет удалено.");
        else lines.Add("Лишние файлы сохраняются. Отличающиеся файлы могут быть заменены, даже если они новее.");
        var head = bi ? (first ? "Эта пара папок синхронизируется впервые" : "Синхронизировать в обе стороны?")
            : mirror ? "Сделать приёмник точной копией источника?" : "Обновить файлы в приёмнике?";
        var ok = bi ? "BISYNC" : mirror ? "SYNC" : plan.Conflicts ? "COPY С ЗАМЕНОЙ" : "COPY";
        bool cautious = bi || mirror || plan.Conflicts;
        var go = await Dialog.Ask(this, head, lines, ok, cautious ? Tone.Warn : Tone.Run,
            badge: plan.Summary, cautious: cautious, planRows: plan.Rows);
        if (go is null || !StillCurrent(source, target)) return;

        if (bi)
        {
            if (DataStore.PairKnown(pairSrc, pairDst) == first)
            {
                Say(Lang.F("План устарел ({0}). Проверьте изменения и подтвердите заново.", "BISYNC"));
                return;
            }
            try { DataStore.PairState(pairSrc, pairDst); }
            catch { Say("Не удалось проверить весь план. Запись отменена."); return; }
        }
        var title = bi ? Lang.F("BISYNC: {0} <-> {1}", srcLabel, dstLabel)
            : Lang.F(mirror ? "SYNC: {0} -> {1}{2}" : "ОБНОВЛЕНИЕ: {0} -> {1}{2}", srcLabel, dstLabel, scope);
        var job = RcloneJob(title, operation, transfer: true,
            onSuccess: first ? () => DataStore.RememberPair(pairSrc, pairDst) : null);
        foreach (var (name, value) in roads) job.Env[name] = value;
        if (roads.Any(road => road.Key.EndsWith("_SSH", StringComparison.Ordinal) && road.Value.Length > 0))
            job.Hush = new[] { Journal.SshOverHost };
        _jobs.EnqueuePlan(GuardPlaces(plan.Protect(job), source, target));
    }
}
