using System.IO;
using System.Security.Cryptography;

namespace BaseGate;

static class Checks
{
    internal static void Run()
    {
        static void Assert(bool ok) { if (!ok) throw new InvalidDataException(); }
        string Dummy(byte value) => Convert.ToBase64String(Enumerable.Repeat(value, 32).ToArray());
        var req = new Request(1, Guid.NewGuid(), "LAB", Dummy(1));
        var reply = new Reply(1, req.Id, req.PublicKey, Dummy(2), "gate.example.org", 51820, "10.75.0.2", "1.1.1.1");
        var config = Tunnel.BuildConfig(new(req, Dummy(3), reply));
        Assert(config.Contains("AllowedIPs = 0.0.0.0/0, ::/0") && !config.Contains("PostUp"));
        Assert(!Tunnel.BuildConfig(new(req, Dummy(3), reply, false)).Contains("/0"));
        Assert(GateWindow.Speed(125000) == "1 Мбит/с");
        foreach (var bad in new[] { reply with { Id = Guid.NewGuid() }, reply with { PublicKey = Dummy(3) },
            reply with { Host = "evil\nPostUp=x" }, reply with { Dns = "1.1.1.1\r\n" },
            reply with { Updates = "file:///test" }, reply with { ServerKey = Dummy(0) }, reply with { Port = 0 } })
        {
            try { Tunnel.Validate(req, bad); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException();
        }
        byte[] test = [10, 20, 33];
        var encrypted = Tunnel.Seal(test, "Test");
        Assert(test.All(x => x == 0) && ProtectedData.Unprotect(encrypted, null, DataProtectionScope.LocalMachine).SequenceEqual(new byte[] {10, 20, 33}));
        Assert(Updates.ParseIndex("wireguard-amd64-1.0.2.msi wireguard-amd64-1.1.1.msi") == new Version(1, 1, 1));
    }
}
