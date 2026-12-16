using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BaseGate;

record Release(string Version, string Url, string Sha256);

static class Updates
{
    const string Index = "https://download.wireguard.com/windows-client/";
    const string Package = "wireguard-amd64-1.1.1.msi";
    const string Hash = "7BFED60AD61B785C914B38B61555A975488E1D3EC472DBFB2FCDF498FCA75242";
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
    public static Version Local => Assembly.GetExecutingAssembly().GetName().Version!;
    public static Version? WgLocal => Tunnel.Installed && Version.TryParse(FileVersionInfo.GetVersionInfo(Tunnel.WireGuard).FileVersion, out var v) ? v : null;
    public static Version? Latest;
    public static Release? Client;
    public static bool NewClient => Client != null && Version.Parse(Client.Version) > Local;
    public static bool NewWg => WgLocal != null && Latest > WgLocal;
    public static bool SafeUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        u.Scheme == "https" && u.UserInfo.Length == 0 && !u.IsLoopback && !url.Any(char.IsControl);

    static async Task<byte[]> Get(string url, int limit)
    {
        if (!SafeUrl(url)) throw new InvalidDataException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(limit, timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    internal static Version? ParseIndex(string index) => Regex.Matches(index, @"wireguard-amd64-(\d+\.\d+\.\d+)\.msi")
        .Select(m => Version.Parse(m.Groups[1].Value)).Max();

    public static async Task Check(string? feed)
    {
        if (Tunnel.Installed)
        {
            try { Latest = ParseIndex(System.Text.Encoding.UTF8.GetString(await Get(Index, 262144))); }
            catch { Latest = null; }
        }
        if (string.IsNullOrEmpty(feed)) return;
        try
        {
            var r = JsonSerializer.Deserialize<Release>(await Get(feed, 8192))!;
            if (!Version.TryParse(r.Version, out _) || !SafeUrl(r.Url) || !Regex.IsMatch(r.Sha256, @"\A[A-Fa-f0-9]{64}\z"))
                throw new InvalidDataException();
            Client = r;
        }
        catch { Client = null; }
    }

    public static async Task<int> Elevated(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi) ?? throw new IOException();
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    public static async Task Install()
    {
        if (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            throw new PlatformNotSupportedException();
        var bytes = await Get(Index + Package, 16 * 1024 * 1024);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Hash) throw new InvalidDataException();
        Directory.CreateDirectory(Tunnel.Home);
        string file = Path.Combine(Tunnel.Home, Guid.NewGuid() + ".msi");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await stream.WriteAsync(bytes);
        using var locked = File.OpenRead(file);
        if (Convert.ToHexString(SHA256.HashData(locked)) != Hash) throw new InvalidDataException();
        int code = await Elevated(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/i", file, "/passive", "/norestart", "DO_NOT_LAUNCH=1");
        if (code != 0 || !Tunnel.Installed) throw new IOException();
    }

    // Download only. Never run or elevate an executable obtained from the owner's feed.
    public static async Task Download(Release r, string file)
    {
        var bytes = await Get(r.Url, 150 * 1024 * 1024);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await stream.WriteAsync(bytes);
        File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
    }
}
