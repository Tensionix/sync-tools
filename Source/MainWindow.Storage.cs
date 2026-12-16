using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AudionSyncTools.Core;
using AudionSyncTools.Views;

namespace AudionSyncTools;

public partial class MainWindow
{
    // A folder may be replaced at the same path while a dialog or the queue is open.
    sealed record StorageScope(Sources.Binding Data, Dictionary<string, PathGuard.FolderId> Folders)
    {
        public static StorageScope? Read(Sources.Binding data, IEnumerable<string> paths)
        {
            var folders = new Dictionary<string, PathGuard.FolderId>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths.Prepend(data.Data))
            {
                if (PathGuard.Identify(path) is not { } id) return null;
                folders[path] = id;
            }
            return new(data, folders);
        }

        public bool Matches() => Folders.All(pair => PathGuard.Identify(pair.Key) == pair.Value);
    }

    const string StorageChanged = "DATA, архивы или выбранные папки изменились. Проверьте выбор заново.";

    void QueueStorage(StorageScope scope, Job? job, Func<bool>? extra = null)
    {
        if (job == null) return;
        job.TargetProblem = () => scope.Data.Current ? null : Lang.T(StorageChanged);
        job.Before = cancel =>
        {
            cancel.ThrowIfCancellationRequested();
            return scope.Matches() && (extra == null || extra()) ? new() : new() { Lang.T(StorageChanged) };
        };
        _jobs.Enqueue(job);
    }

    async Task SyncLibrary(bool selected, bool preview)
    {
        using var pending = Pending();
        if (!NeedData() || Sources.Capture("data") is not { } data) return;
        var args = new List<string> { "-Root", data.Data, "-NoPause" };
        string[] names = [];
        PathGuard.FolderId? listed = null;
        if (selected)
        {
            if (!Ready(_active) || _active.ShowingFound || _active.SourceKey is not ("data" or "local")
                || !string.Equals(Path.TrimEndingDirectorySeparator(_active.Path),
                    Path.TrimEndingDirectorySeparator(data.Data), StringComparison.OrdinalIgnoreCase))
            {
                Say("Для SYNC SELECTED выберите папки в корне текущей DATA.");
                return;
            }
            listed = _active.ListedFolder;
            names = _active.Selection().Where(row => row.IsDir).Select(row => row.Name).ToArray();
            if (names.Length == 0) { Say("[окно] отметьте папки зеркала в панели"); return; }
            // -Only is a comma-delimited list. A single row must mean exactly one name.
            if (names.Any(n => n.Length == 0 || n != n.Trim() || n.StartsWith('-') || n.Contains(',')
                || n is "." or ".." || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || new[] { "config", "Tunnel", "Recovery", "._runtime" }.Contains(n, StringComparer.OrdinalIgnoreCase)))
            {
                Say("В выборе есть служебная папка или неоднозначное имя. Проверьте список.");
                return;
            }
            args.AddRange(["-Only", string.Join(",", names)]);
        }
        var scope = await Task.Run(() => StorageScope.Read(data, names.Select(n => Path.Combine(data.Data, n))));
        if (scope == null || !data.Current || selected && listed != scope.Folders[data.Data]) { Say(StorageChanged); return; }
        string title = selected ? "SYNC SELECTED" : "SYNC ALL";
        if (preview) args.Add("-WhatIf");
        else
        {
            var lines = new List<string> { "ОТКУДА: MAIN VPS", Lang.F("КУДА  : {0}", data.Data) };
            if (selected)
            {
                lines.Add(Lang.F("Папок выбрано: {0}", names.Length));
                lines.AddRange(names.Take(5).Select(n => "  " + n));
                if (names.Length > 5) lines.Add(Lang.F("… и ещё {0}", names.Length - 5));
                lines.Add("Общий снимок и отчёт обновятся. Для проверки выбора нажмите Ctrl + SYNC SELECTED.");
            }
            else lines.Add("Посмотреть, что изменится, не трогая файлы, — кнопка DRY RUN.");
            lines.Add("Режим MIR: локальные правки и лишние файлы в зеркалах удаляются. Ключи, подключения и recovery-снимки защищены.");
            var go = await Dialog.Ask(this, "Обновить библиотеку?", lines, title, Tone.Warn,
                cautious: true, planRows: selected ? names : null);
            if (go is null) { Journal.Add(Lang.T("[окно] отменено")); return; }
        }
        QueueStorage(scope, Scripts.Job(preview ? "DRY RUN: " + title : title, SetupScript("Sync-AudionBackup.ps1"), args, refresh: !preview));
    }

    async Task StackBackup(bool publish)
    {
        using var pending = Pending();
        if (!NeedData() || Sources.Capture("data") is not { } data) return;
        var target = Sources.PrivateTarget;
        var root = _settings.ArchiveRoot;
        if (target.Length == 0) { Journal.Add("PRIVATE BACKUP: DATA/config/agent.json → aliases.backup"); return; }
        if (!Path.IsPathFullyQualified(root)) { Say("[окно] корень RELEASE не выбран — нажмите RELEASE"); return; }
        string[] ArchiveFolders() => new[] { "_archives_private_full", "_archives_private_git" }
            .Select(name => Path.Combine(root, name)).Where(Directory.Exists).ToArray();
        var scope = await Task.Run(() =>
        {
            var folders = ArchiveFolders();
            return folders.Length == 0 ? null : StorageScope.Read(data, folders.Prepend(root));
        });
        if (scope == null || !data.Current || root != _settings.ArchiveRoot) { Say(StorageChanged); return; }
        var args = new List<string> { "-ArchiveRoot", root, "-Root", data.Data, "-Remote", target, "-NoPause" };
        if (publish)
        {
            SetStatus(Lang.T("Проверяю архивы и ротацию…"));
            var result = await Task.Run(() => Scripts.Capture(SetupScript("Backup-AudionArchives.ps1"),
                [.. args, "-Status", "-ShowPlanId"]));
            SetStatus("");
            var id = Regex.Match(result.Output, @"(?m)^Plan ID\s+:\s+([A-F0-9]{64})\r?$");
            var count = Regex.Match(result.Output, @"(?m)^Files\s+:\s+(\d+)");
            var remove = Regex.Match(result.Output, @"(?m)^May remove\s+:\s+([0-9, -]+)");
            if (!data.Current || root != _settings.ArchiveRoot) { Say(StorageChanged); return; }
            if (result.Code != 0 || !id.Success || !count.Success)
            {
                Say("Не удалось проверить PRIVATE BACKUP. Откройте DRY RUN для подробностей.");
                return;
            }
            args.AddRange(["-Publish", "-ExpectedPlan", id.Groups[1].Value]);
            var go = await Dialog.Ask(this, "Отправить снимок в R2 bucket?", new[]
            {
                Lang.F("ОТКУДА: {0}", root),
                Lang.F("КУДА  : {0}", target),
                Lang.F("Архивов: {0}", count.Groups[1].Value),
                remove.Success ? Lang.F("Возможное удаление после проверки: {0}", remove.Groups[1].Value.Trim())
                    : Lang.T("Старые снимки не выбраны для удаления."),
                "Содержимое сегодняшнего снимка в выбранных папках синхронизируется с локальными архивами.",
            }, "ОТПРАВИТЬ", Tone.Warn, cautious: true);
            if (go is null) { Journal.Add(Lang.T("[окно] отменено")); return; }
        }
        else args.Add("-Status");
        var job = Scripts.Job(publish ? "PRIVATE BACKUP" : "DRY RUN: PRIVATE BACKUP", SetupScript("Backup-AudionArchives.ps1"), args, refresh: publish);
        QueueStorage(scope, job, () => ArchiveFolders().All(scope.Folders.ContainsKey) && Sources.CurrentPrivateTarget() == target);
    }
}
