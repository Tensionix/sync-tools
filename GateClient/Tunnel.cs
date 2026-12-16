using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BaseGate;

record Request(int Version, Guid Id, string Name, string PublicKey);
record Reply(int Version, Guid Id, string PublicKey, string ServerKey, string Host, int Port,
             string Address, string Dns, string? Updates = null);
record Profile(Request Request, string PrivateKey, Reply? Reply, bool Kill = true);
record Sample(long Age, long Received, long Sent);

static class Tunnel
{
    internal static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Audion", "BaseGate");
    static readonly string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    static readonly string Folder = Path.Combine(Programs, "AudionBaseGate");
    static readonly string ProfileFile = Path.Combine(Home, "device.dpapi");
    static string Name => "AudionGate_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WindowsIdentity.GetCurrent().User!.Value)))[..12];
    static string Config => Path.Combine(Folder, Name + ".conf.dpapi");
    internal static readonly string WireGuard = Path.Combine(Programs, "WireGuard", "wireguard.exe");
    static readonly string Wg = Path.Combine(Programs, "WireGuard", "wg.exe");
    internal static bool Installed => File.Exists(Wg) && File.Exists(WireGuard);
    internal static bool Admin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    internal static bool Active
    {
        get
        {
            using var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WireGuardTunnel$" + Name);
            if (svc == null) return false;
            var path = (svc.GetValue("ImagePath") as string)?.Replace("\"", "");
            if (!string.Equals(path, WireGuard + " /tunnelservice " + Config, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException();
            return true;
        }
    }

    internal static async Task<string> Run(string file, string[] args, string? input = null)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException();
        var output = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEndAsync();
        if (input != null) await p.StandardInput.WriteAsync(input + "\n");
        p.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(file == Wg ? 5 : 30));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { if (!p.HasExited && file == Wg) p.Kill(); throw; }
        await err;
        if (p.ExitCode != 0) throw new IOException();
        return (await output).Trim();
    }

    internal static Profile? Load()
    {
        if (!File.Exists(ProfileFile)) return null;
        var data = ProtectedData.Unprotect(File.ReadAllBytes(ProfileFile), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Profile>(data) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static void Save(Profile p, bool create = false)
    {
        Directory.CreateDirectory(Home);
        var data = JsonSerializer.SerializeToUtf8Bytes(p);
        try
        {
            var temp = Path.Combine(Home, Guid.NewGuid() + ".tmp");
            File.WriteAllBytes(temp, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
            File.Move(temp, ProfileFile, !create);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static async Task<Profile> Create(string name, bool kill)
    {
        var secret = await Run(Wg, ["genkey"]);
        var key = await Run(Wg, ["pubkey"], secret);
        if (!ValidKey(key) || !ValidKey(secret)) throw new InvalidDataException();
        var profile = new Profile(new(1, Guid.NewGuid(), name, key), secret, null, kill);
        Save(profile, create: true);
        return profile;
    }

    static bool ValidKey(string key) => key is { Length: 44 } && Regex.IsMatch(key, @"\A[A-Za-z0-9+/]{43}=\z")
        && Convert.ToBase64String(Convert.FromBase64String(key)) == key && Convert.FromBase64String(key).Any(b => b != 0);

    static bool IPv4(string s) => IPAddress.TryParse(s, out var ip) && ip.GetAddressBytes().Length == 4 && ip.ToString() == s;
    internal static void Validate(Request local, Reply r)
    {
        if (r.Version != 1 || r.Id != local.Id || r.PublicKey != local.PublicKey || !ValidKey(r.PublicKey)
            || !ValidKey(r.ServerKey) || r.ServerKey == r.PublicKey || r.Port is < 1 or > 65535
            || !IPv4(r.Address) || !IPv4(r.Dns) || !Regex.IsMatch(r.Host, @"\A[A-Za-z0-9.-]{1,253}\z")
            || Uri.CheckHostName(r.Host) is not (UriHostNameType.Dns or UriHostNameType.IPv4)
            || (!string.IsNullOrEmpty(r.Updates) && !Updates.SafeUrl(r.Updates)))
            throw new InvalidDataException();
    }

    internal static string BuildConfig(Profile p)
    {
        var r = p.Reply ?? throw new InvalidDataException();
        Validate(p.Request, r);
        if (!ValidKey(p.PrivateKey)) throw new InvalidDataException();
        string routes = p.Kill ? "0.0.0.0/0, ::/0" : "0.0.0.0/1, 128.0.0.0/1, ::/1, 8000::/1";
        return $"[Interface]\nPrivateKey = {p.PrivateKey}\nAddress = {r.Address}/32\nDNS = {r.Dns}\nMTU = 1280\n\n" +
               $"[Peer]\nPublicKey = {r.ServerKey}\nEndpoint = {r.Host}:{r.Port}\nAllowedIPs = {routes}\nPersistentKeepalive = 25\n";
    }

    // SYSTEM needs the tunnel name as DPAPI description. Restrict the machine blob to SYSTEM and admins.
    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr p);

    internal static byte[] Seal(byte[] bytes, string name)
    {
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Length = bytes.Length, Data = pin.AddrOfPinnedObject() };
            if (!CryptProtectData(ref input, name, 0, 0, 0, 5, out var encrypted)) throw new CryptographicException();
            try
            {
                var result = new byte[encrypted.Length];
                Marshal.Copy(encrypted.Data, result, 0, result.Length);
                return result;
            }
            finally { LocalFree(encrypted.Data); }
        }
        finally { pin.Free(); CryptographicOperations.ZeroMemory(bytes); }
    }

    static void PrepareFolder()
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(Folder);
        if (!dir.Exists) dir.Create(acl);
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException();
        dir.SetAccessControl(acl);
    }

    internal static async Task Switch(bool on)
    {
        if (!Admin || !Installed || Active == on) throw new InvalidOperationException();
        if (!on)
        {
            await Run(WireGuard, ["/uninstalltunnelservice", Name]);
            return;
        }
        var p = Load() ?? throw new InvalidDataException();
        PrepareFolder();
        var temp = Path.Combine(Folder, Guid.NewGuid() + ".tmp");
        File.WriteAllBytes(temp, Seal(Encoding.UTF8.GetBytes(BuildConfig(p)), Name));
        File.Move(temp, Config, true);
        await Run(WireGuard, ["/installtunnelservice", Config]);
    }

    internal static async Task<Sample> Read(Reply r)
    {
        var fields = (await Run(Wg, ["show", Name, "latest-handshakes"])).Split('\t');
        if (fields.Length != 2 || fields[0] != r.ServerKey || !long.TryParse(fields[1], out var time)) throw new IOException();
        var v = (await Run(Wg, ["show", Name, "transfer"])).Split('\t');
        if (v.Length != 3 || v[0] != r.ServerKey) throw new IOException();
        return new(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time, long.Parse(v[1]), long.Parse(v[2]));
    }
}
