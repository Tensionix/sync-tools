using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AudionSyncTools.Core;

/// <summary>One approved scope. No reads from controls while planning or waiting in the queue.</summary>
public sealed class TransferPlan
{
    sealed record Item(string Name, bool Directory);
    sealed record Entry(string Path, bool Directory, long Size, string Modified, string Id);
    sealed record Change(string Action, string Path, long Size);
    sealed record Snapshot(Entry[] Source, Entry[] Target, Change[] Changes, string Pair);

    readonly string _from;
    readonly string? _to;
    readonly Item[] _items;
    readonly string[] _operation;
    readonly Rclone.Context _context;
    Snapshot? _approved;
    readonly Dictionary<string, (Item Item, Snapshot Plan)> _parts = new(StringComparer.Ordinal);

    public TransferPlan(string from, string? to, IEnumerable<FileRow> selection,
        IEnumerable<string>? operation = null, IEnumerable<KeyValuePair<string, string>>? roads = null)
    {
        _from = from;
        _to = to;
        _items = selection.Select(r => new Item(r.Name.Replace('\\', '/'), r.IsDir)).ToArray();
        _operation = operation?.ToArray() ?? [];
        _context = new Rclone.Context(roads);
    }

    static readonly Regex FilterChars = new(@"([\\*?\[\]{}])", RegexOptions.Compiled);
    public static string Filter(string name, bool directory)
    {
        var pattern = FilterChars.Replace(name.Replace('\\', '/'), @"\$1");
        return directory ? $"/{pattern}/**" : $"/{pattern}";
    }

    // Folder selections are direct children. A search result can be a nested file.
    static string Top(string path)
    {
        int slash = path.IndexOf('/');
        return slash < 0 ? path : path[..slash];
    }

    static InvalidDataException Incomplete() => new(Lang.T("Не удалось проверить весь план. Запись отменена."));

    async Task<Entry[]> Scan(string root, Item[] items, CancellationToken token)
    {
        var args = new List<string> { "lsjson", root, "--no-mimetype" };
        bool recursive = items.Length == 0 || items.Any(i => i.Directory || i.Name.Contains('/'));
        if (recursive) args.Add("-R");
        if (items.Length > 0 && (recursive || items.Length == 1))
        {
            args.Add("--ignore-case");
            foreach (var item in items)
            {
                args.Add("--include");
                args.Add(Filter(item.Name, false));
                // rclone treats file and directory patterns separately. Include a
                // namesake directory even when the approved selection is a file.
                args.Add("--include");
                args.Add(item.Directory ? Filter(item.Name, true) : Filter(item.Name, false) + "/");
            }
        }
        var result = await Rclone.Run(args, 120, token, _context);
        token.ThrowIfCancellationRequested();
        if (result.Code != 0) throw Incomplete();
        using var doc = JsonDocument.Parse(result.Output);
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var exact = items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dirs = items.Where(i => i.Directory).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = (row.TryGetProperty("Path", out var rel) ? rel : row.GetProperty("Name")).GetString() ?? "";
            if (path.Length == 0 || path.Contains('\n') || path.Contains('\r')) throw Incomplete();
            if (items.Length > 0 && !exact.Contains(path) && !dirs.Contains(Top(path))) continue;
            bool folder = row.GetProperty("IsDir").GetBoolean();
            long size = folder ? 0 : row.GetProperty("Size").GetInt64();
            // Some object stores synthesize directories with the current time on every list.
            string time = !folder && row.TryGetProperty("ModTime", out var date) ? date.GetString() ?? "" : "";
            string id = row.TryGetProperty("ID", out var key) ? key.GetString() ?? "" : "";
            if (size < 0 || !entries.TryAdd(path, new(path, folder, size, time, id))) throw Incomplete();
        }
        return entries.Values.OrderBy(e => e.Path, StringComparer.Ordinal).ToArray();
    }

    async Task<(Change[], string)> Preview(CancellationToken token)
    {
        if (_operation.Length == 0) return ([], "");
        var command = _operation.ToList();
        string? scratch = null;
        string pair = "";
        try
        {
            if (command[0] == "bisync")
            {
                // Even a dry bisync creates lock and listing files. Keep them out of DATA.
                int index = command.IndexOf("--workdir") + 1;
                if (index == 0) throw Incomplete();
                string live = command[index];
                scratch = Directory.CreateTempSubdirectory("audion-plan-").FullName;
                command[index] = scratch;
                if (Directory.Exists(live))
                {
                    foreach (var file in Directory.EnumerateFiles(live, "*.lst").Order(StringComparer.Ordinal))
                    {
                        token.ThrowIfCancellationRequested();
                        string name = Path.GetFileName(file);
                        if (!name.EndsWith(".path1.lst") && !name.EndsWith(".path2.lst")) continue;
                        string copy = Path.Combine(scratch, name);
                        File.Copy(file, copy);
                        using var stream = File.OpenRead(copy);
                        pair += name + Convert.ToHexString(SHA256.HashData(stream));
                    }
                }
            }
            command.AddRange(["--dry-run", "--use-json-log", "--verbose", "--stats", "0"]);
            var result = await Rclone.Run(command, 120, token, _context);
            token.ThrowIfCancellationRequested();
            if (result.Code != 0 || string.IsNullOrWhiteSpace(result.Errors)) throw Incomplete();
            var changes = new List<Change>();
            using var log = new StringReader(result.Errors);
            while (log.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (!row.TryGetProperty("level", out var level) || level.GetString() is "error" or "fatal") throw Incomplete();
                if (!row.TryGetProperty("skipped", out var action)) continue;
                string verb = action.GetString() ?? "";
                string name = row.GetProperty("object").GetString() ?? "";
                long size = row.TryGetProperty("size", out var length) ? length.GetInt64() : 0;
                if (verb.Length == 0 || name.Length == 0 || size < 0) throw Incomplete();
                changes.Add(new(verb, name, size));
            }
            return (changes.OrderBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Action, StringComparer.Ordinal)
                .ThenBy(c => c.Size).ToArray(), pair);
        }
        finally
        {
            if (scratch != null) Directory.Delete(scratch, true);
        }
    }

    async Task<Snapshot> Read(Item[] items, CancellationToken token)
    {
        // Finish the simulation before the last listings. Especially on slow links a
        // new conflict can appear while a dry run is traversing the other tree.
        var (changes, pair) = await Preview(token);
        var source = Scan(_from, items, token);
        var target = _to == null ? Task.FromResult(Array.Empty<Entry>()) : Scan(_to, items, token);
        await Task.WhenAll(source, target);
        var files = await source;
        var other = await target;
        var names = files.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
            if (!names.TryGetValue(item.Name, out var row) || row.Directory != item.Directory || item.Name != row.Path)
                throw new InvalidDataException(Lang.F("Состав изменился: {0}. Обновите папку.", item.Name));
        foreach (var entry in other)
            if (names.TryGetValue(entry.Path, out var existing) && existing.Directory != entry.Directory)
                throw new InvalidDataException(Lang.F("Файл и папка с одним именем: {0}. Запись отменена.", entry.Path));
        return new(files, other, changes, pair);
    }

    public bool Conflicts { get; private set; }
    public string Summary { get; private set; } = "";
    public List<string> Details { get; } = new();
    public List<string> Rows { get; } = new();

    public async Task Prepare(CancellationToken token)
    {
        var plan = _approved = await Read(_items, token);
        var source = plan.Source.Where(e => !e.Directory).ToArray();
        var target = plan.Target.Where(e => !e.Directory).ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var matching = source.Where(e => target.ContainsKey(e.Path)).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copies = plan.Changes.Where(c => c.Action == "copy").ToArray();
        var removed = plan.Changes.Where(c => c.Action is "delete" or "remove directory" or "purge").ToArray();
        bool sync = _operation.Length > 0;
        var conflicts = sync ? plan.Changes.Where(c => c.Action is "copy" or "move" or "rename")
            .Select(c => c.Path).Where(matching.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : matching.Order(StringComparer.Ordinal).ToArray();
        Conflicts = conflicts.Length > 0;
        Summary = sync
            ? Lang.F("К передаче: {0} файл. · {1}", copies.Length, Format.Size(copies.Sum(c => c.Size)))
            : Lang.F("В области: {0} файл. · {1} папок · {2}", source.Length, plan.Source.Length - source.Length, Format.Size(source.Sum(e => e.Size)));
        // Materialize the review once on the worker. Only visible rows become controls.
        if (!sync)
        {
            var direct = _items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string Owner(Entry row) => direct.Contains(row.Path) ? row.Path : Top(row.Path);
            var left = plan.Source.ToLookup(Owner, StringComparer.OrdinalIgnoreCase);
            var right = plan.Target.ToLookup(Owner, StringComparer.OrdinalIgnoreCase);
            foreach (var item in _items)
                _parts.Add(item.Name, (item, new(left[item.Name].ToArray(), right[item.Name].ToArray(), [], "")));
            foreach (var row in plan.Source)
            {
                var kind = _to == null ? Lang.T("Удаление") : matching.Contains(row.Path) ? Lang.T("Возможна замена") : Lang.T("Источник");
                Rows.Add($"{kind} · {row.Path}" + (row.Directory ? "/" : " · " + Format.Size(row.Size)));
            }
        }
        else
        {
            foreach (var c in plan.Changes)
            {
                string kind = c.Action switch
                {
                    "delete" or "purge" or "remove directory" => Lang.T("Удаление"),
                    "copy" => matching.Contains(c.Path) ? Lang.T("Замена") : Lang.T("Копирование"),
                    "make directory" => Lang.T("Создание папки"),
                    "set directory modification time" or "update directory metadata" => Lang.T("Свойства папки"),
                    _ => c.Action
                };
                Rows.Add($"{kind} · {c.Path}" + (c.Action is "copy" or "delete" ? " · " + Format.Size(c.Size) : ""));
            }
        }
        if (_to == null) return;
        void Examples(string caption, IEnumerable<string> names)
        {
            var list = names.ToArray();
            if (list.Length == 0) return;
            Details.Add(Lang.F(caption, list.Length, string.Join(", ", list.Take(5)) + (list.Length > 5 ? " …" : "")));
        }
        Examples("Совпадения имён, возможна замена ({0}): {1}", conflicts);
        Examples("Удаления ({0}): {1}", removed.Select(c => c.Path));
        Examples("Другие изменения ({0}): {1}", plan.Changes.Where(c => c.Action is not
            ("copy" or "delete" or "remove directory" or "purge" or "set directory modification time" or "make directory" or "update directory metadata"))
            .Select(c => c.Action + " " + c.Path));
        if (sync && removed.Length == 0) Details.Add(Lang.T("По плану удалений нет."));
    }

    // F5/F6 enqueue a job per object. A previous successful move must not invalidate
    // the remaining jobs, but changes inside the next selected folder must.
    public Job Protect(Job job, string? name = null)
    {
        var plan = _approved ?? throw new InvalidOperationException();
        var items = _items;
        var expected = plan;
        if (name != null)
        {
            var part = _parts[name.Replace('\\', '/')];
            items = [part.Item];
            expected = part.Plan;
        }
        job.Before = token =>
        {
            try
            {
                var current = Read(items, token).GetAwaiter().GetResult();
                if (expected.Source.SequenceEqual(current.Source) && expected.Target.SequenceEqual(current.Target)
                    && expected.Changes.SequenceEqual(current.Changes) && expected.Pair == current.Pair) return new();
                var changed = expected.Source.Except(current.Source).Concat(current.Source.Except(expected.Source))
                    .Concat(expected.Target.Except(current.Target)).Concat(current.Target.Except(expected.Target)).FirstOrDefault();
                var action = current.Changes.Except(expected.Changes).Concat(expected.Changes.Except(current.Changes)).FirstOrDefault();
                return new() { Lang.F("План устарел ({0}). Проверьте изменения и подтвердите заново.", changed?.Path ?? action?.Path ?? job.Title) };
            }
            catch (OperationCanceledException) { throw; }
            catch (InvalidDataException ex) { return new() { ex.Message }; }
            catch { return new() { Incomplete().Message }; }
        };
        return job;
    }
}
