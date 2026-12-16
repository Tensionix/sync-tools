using System;
using System.IO;
using System.Linq;

namespace AudionSyncTools.Core;

/// <summary>Paths are relative to the selected machine or bucket. A clipboard string
/// must never choose a new remote, change a route or step outside a named root.</summary>
public static class PanelPath
{
    static bool Drive(string s) => s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':';

    public static string Copy(Source source, string path)
    {
        if (!source.IsRemote) return path.Replace('/', '\\');
        if (source.Root == "/")
        {
            if (path.StartsWith('/') && Drive(path[1..]))
            {
                var win = path[1..].Replace('/', '\\');
                return win.Length == 2 ? win + "\\" : win;
            }
            return path;
        }
        return "/" + path.TrimStart('/');
    }

    public static string? Parse(Source source, string? text)
    {
        var line = text?.Trim() ?? "";
        if (line.Length > 1 && line[0] == '"' && line[^1] == '"') line = line[1..^1];
        if (line.Length == 0 || line.Any(char.IsControl) || line.Contains('"')) return null;
        line = line.Replace('\\', '/');
        if (line.StartsWith("//", StringComparison.Ordinal)) return null;
        if (line.StartsWith('/') && Drive(line[1..])) line = line[1..];
        bool windows = Drive(line);
        if (windows)
        {
            if (line.Length == 2) line += "/";
            if (line[2] != '/' || line[2..].Contains(':')) return null;
        }
        else if (!line.StartsWith('/')) return null;

        if (!source.IsRemote)
        {
            if (!windows || source.Key != "local" && source.Root.Length == 0) return null;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(line));
            if (source.Root.Length > 0)
            {
                var rel = Path.GetRelativePath(source.Root, full);
                if (Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith("..\\")) return null;
            }
            return full;
        }

        if (windows && source.Root != "/") return null;
        var parts = line.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or "..")) return null;
        var normalized = string.Join('/', parts);
        if (windows && parts.Length == 1) normalized += "/";
        return (source.Root == "/" ? "/" : "") + normalized;
    }
}
