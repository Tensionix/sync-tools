using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudionSyncTools.Core;

public enum DiffState { Left, Right, Different, Unchecked, Error, Equal }

public sealed record DiffItem(bool Folder, long Size, DateTimeOffset? Time, string? Id);

public sealed record DiffRow(string Path, DiffState State, DiffItem? Left, DiffItem? Right, string Reason)
{
    public bool IsLeft => State == DiffState.Left;
    public bool IsRight => State == DiffState.Right;
    public bool Differs => State == DiffState.Different;
    public bool Equal => State == DiffState.Equal;
    public bool Failed => State == DiffState.Error;
    public bool Unchecked => State == DiffState.Unchecked;
    public string Symbol => State switch
    {
        DiffState.Left => "←", DiffState.Right => "→", DiffState.Different => "≠",
        DiffState.Equal => "=", DiffState.Error => "!", _ => "?"
    };
    public string Status => Lang.T(State switch
    {
        DiffState.Left => "Только слева", DiffState.Right => "Только справа",
        DiffState.Different => "Различаются", DiffState.Equal => "Совпадают",
        DiffState.Error => "Ошибка", _ => "Не проверено"
    });
    public string Detail => Status + " · " + Lang.T(Reason);
    public string Times => string.Join("    ", new[] { Stamp("←", Left), Stamp("→", Right) }.Where(s => s.Length > 0));
    static string Stamp(string side, DiffItem? item) => item?.Time is { } time
        ? side + " " + time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "";
    public string LeftText => Describe(Left);
    public string RightText => Describe(Right);
    static string Describe(DiffItem? item) => item switch
    {
        null => "—", { Folder: true } => Lang.T("Папка"), { Size: < 0 } => "?",
        _ => Format.Size(item.Size)
    };
}

// A read-only recursive listing. Names are relative to each root, never leaves
// alone. A partial response cannot establish absence on the opposite side.
public sealed class PanelDiff(string left, string right, Rclone.Context context)
{
    sealed record Trees(Dictionary<string, DiffItem> A, Dictionary<string, DiffItem> B);
    Trees? _preview;
    static InvalidDataException Incomplete() => new(Lang.T("Не удалось прочитать обе папки полностью."));
    static InvalidDataException Changed() => new(Lang.T("Состав папок изменился. Повторите сравнение."));

    async Task<Dictionary<string, DiffItem>> Scan(string root, CancellationToken token)
    {
        var answer = await Rclone.Run(["lsjson", root, "-R", "--no-mimetype", "--retries", "1"], 180, token, context);
        token.ThrowIfCancellationRequested();
        if (answer.Code != 0 || answer.TimedOut) throw Incomplete();
        using var doc = JsonDocument.Parse(answer.Output);
        var entries = new Dictionary<string, DiffItem>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = item.GetProperty("Path").GetString() ?? "";
            if (path.IndexOfAny(['\r', '\n', '\0']) >= 0 || path.Split('/').Any(piece => piece is "" or "." or ".."))
                throw Incomplete();
            bool folder = item.GetProperty("IsDir").GetBoolean();
            long size = folder ? 0 : item.GetProperty("Size").GetInt64();
            DateTimeOffset? time = !folder && item.TryGetProperty("ModTime", out var stamp) &&
                DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : null;
            var id = item.TryGetProperty("ID", out var value) ? value.GetString() : null;
            if (!entries.TryAdd(path, new(folder, size, time, id))) throw Incomplete();
        }
        // Some object stores only list files. Infer their nonempty parent paths.
        foreach (var path in entries.Keys.ToArray())
        {
            token.ThrowIfCancellationRequested();
            for (int i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
            {
                string parent = path[..i];
                if (entries.TryAdd(parent, new(true, 0, null, null))) continue;
                if (!entries[parent].Folder) throw Incomplete();
                break;
            }
        }
        return entries;
    }

    async Task<Trees> Read(CancellationToken token)
    {
        var a = Scan(left, token);
        var b = Scan(right, token);
        await Task.WhenAll(a, b);
        return new(await a, await b);
    }

    static bool Same(Dictionary<string, DiffItem> a, Dictionary<string, DiffItem> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var item) && item == pair.Value);

    void Validate(Trees current)
    {
        if (_preview == null || !Same(current.A, _preview.A) || !Same(current.B, _preview.B)) throw Changed();
    }

    async Task<Dictionary<string, char>> Check(CancellationToken token)
    {
        // --download compares bytes even when size and timestamps agree. A
        // difference yields exit 1. Never interpret silence as a match.
        var answer = await Rclone.Run(["check", left, right, "--download", "--combined", "-", "--checkers", "3",
            "--retries", "1", "--stats", "0"], 86400, token, context);
        token.ThrowIfCancellationRequested();
        if (answer.TimedOut || answer.Code is not (0 or 1)) throw Incomplete();
        var result = new Dictionary<string, char>(StringComparer.Ordinal);
        using var reader = new StringReader(answer.Output);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length < 3 || line[1] != ' ' || !"=*!+-".Contains(line[0])) throw Incomplete();
            if (!result.TryAdd(line[2..], line[0])) result[line[2..]] = '!';
        }
        if (answer.Code != 0 && result.Values.All(v => v == '=')) throw Incomplete();
        return result;
    }

    public async Task<DiffRow[]> Compare(bool contents, CancellationToken token)
    {
        var trees = await Read(token);
        Dictionary<string, char>? checks = null;
        if (contents)
        {
            Validate(trees);
            checks = await Check(token);
            Validate(await Read(token));
        }
        var rows = new Dictionary<string, DiffRow>(StringComparer.Ordinal);
        foreach (string path in trees.A.Keys.Union(trees.B.Keys, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var a = trees.A.GetValueOrDefault(path);
            var b = trees.B.GetValueOrDefault(path);
            DiffRow Row(DiffState state, string reason) => new(path, state, a, b, reason);
            rows[path] = (a, b) switch
            {
                (null, _) => Row(DiffState.Right, "Слева нет такого пути"),
                (_, null) => Row(DiffState.Left, "Справа нет такого пути"),
                _ when a.Folder != b.Folder => Row(DiffState.Different, "Файл и папка"),
                _ when a.Folder => Row(DiffState.Equal, "Структура папок совпадает"),
                _ when checks != null => checks.GetValueOrDefault(path) switch
                {
                    '=' when a.Size == b.Size || a.Size < 0 || b.Size < 0 => Row(DiffState.Equal, "Содержимое совпадает"),
                    '*' => Row(DiffState.Different, a.Size != b.Size ? "Разный размер" : "Разное содержимое"),
                    _ => Row(DiffState.Error, "Нет подтверждения проверки")
                },
                _ when a.Size < 0 || b.Size < 0 => Row(DiffState.Unchecked, "Размер неизвестен"),
                _ when a.Size != b.Size => Row(DiffState.Different, "Разный размер"),
                _ when a.Time == null || b.Time == null => Row(DiffState.Unchecked, "Дата неизвестна"),
                _ when a.Time != b.Time => Row(DiffState.Different, "Разная дата, содержимое не проверено"),
                _ => Row(DiffState.Unchecked, "Размер и дата совпали, содержимое не проверено")
            };
        }
        // Reduce descendants into badges for the actual folder rows. A failed
        // check outranks a difference, which in turn outranks unchecked bytes.
        foreach (var key in rows.Keys.OrderByDescending(k => k.Length).ToArray())
        {
            token.ThrowIfCancellationRequested();
            int slash = key.LastIndexOf('/');
            if (slash < 0) continue;
            var parent = rows[key[..slash]];
            if (parent.Left?.Folder != true || parent.Right?.Folder != true) continue;
            var state = rows[key].State switch { DiffState.Left or DiffState.Right => DiffState.Different, var s => s };
            if (Rank(state) > Rank(parent.State))
                rows[parent.Path] = parent with { State = state, Reason = "По вложенным путям" };
        }
        if (!contents) _preview = trees;
        // Put actionable rows above unchecked twins and proven matches.
        return rows.Values.OrderBy(r => r.State switch
        {
            DiffState.Error => 0, DiffState.Unchecked => 2, DiffState.Equal => 3, _ => 1
        }).ThenBy(r => r.Path, StringComparer.Ordinal).ToArray();
    }

    static int Rank(DiffState state) => state switch
    {
        DiffState.Error => 3, DiffState.Different => 2, DiffState.Unchecked => 1, _ => 0
    };
}
