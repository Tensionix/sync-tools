// Run-PlanLab.ps1 supplies a private root, a copy of the bundled rclone and empty DATA.
using AudionSyncTools.Core;

if (args.Length != 1 || !Path.GetFileName(args[0]).StartsWith("plan-") ||
    !string.Equals(Paths.Root, args[0], StringComparison.OrdinalIgnoreCase) ||
    !File.Exists(Path.Combine(Paths.Root, "lab.marker"))) return 2;
var root = Paths.Root;
string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
void Check(bool ok, string check)
{
    if (!ok) throw new InvalidOperationException(check);
    Console.WriteLine("OK " + check);
}
Check(DataRoot.Choose(Folder("Audion Backup Lab")) && DataRoot.Path_ == Path.Combine(root, "Audion Backup Lab"), "isolated DATA");
Lang.Set("en");
var a = Folder("from");
var b = Folder("to");
// Read directory metadata only. Never mount, eject or write to another drive.
var localId = PathGuard.Identify(a);
var tempId = PathGuard.Identify(Path.GetTempPath());
Check(localId.HasValue && localId == PathGuard.Identify(a) && localId != PathGuard.Identify(b),
    "directory identity is stable and distinguishes neighbours");
if (localId is { } here && tempId is { } there && here.Volume != there.Volume)
    Check(here != (here with { Volume = there.Volume }), "two real Windows volumes differ even with equal simulated file index");
else Console.WriteLine("SKIP no second volume available through TEMP");
string FileAt(string dir, string path, string value)
{
    string file = Path.Combine(dir, path);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, value);
    return file;
}
FileAt(a, "new.txt", "new");
FileAt(a, "shared/name.txt", "update");
string old = FileAt(b, "shared/name.txt", "old");
string extra = FileAt(b, "extra/remove.txt", "more");
var mirror = new TransferPlan(a, b, [], ["sync", a, b, "--max-delete", "200", "--metadata", "--create-empty-src-dirs"]);
await mirror.Prepare(default);
Console.WriteLine(mirror.Summary);
foreach (var line in mirror.Details) Console.WriteLine(line);
Check(mirror.Conflicts && mirror.Summary.Contains("2 files") &&
    mirror.Details.Any(l => l.Contains("extra/remove.txt")), "mirror predicts nested replacement and removal");
var guarded = mirror.Protect(new Job());
Check(guarded.Before!(default).Count == 0, "unchanged plan rechecks");
Check(File.ReadAllText(old) == "old" && File.ReadAllText(extra) == "more" &&
    !File.Exists(Path.Combine(b, "new.txt")), "preview and recheck left both trees alone");
var file = new FileRow { Name = "shared", IsDir = true };
var branch = new TransferPlan(a, b, [file], ["sync", a, b, "--max-delete", "200", "--include", TransferPlan.Filter("shared", true)]);
await branch.Prepare(default);
Check(branch.Conflicts && !branch.Details.Any(l => l.Contains("remove.txt")), "marked branch excludes neighbour");
var copy = new TransferPlan(a, b, [], ["copy", a, b, "--metadata", "--create-empty-src-dirs"]);
await copy.Prepare(default);
Check(copy.Conflicts && !copy.Details.Any(l => l.Contains("remove.txt")), "COPY keeps extras");
var one = new TransferPlan(a, b, [file]);
await one.Prepare(default);
var step = one.Protect(new Job(), "shared");
Check(one.Conflicts && step.Before!(default).Count == 0, "folder transfer checks descendants");
File.AppendAllText(old, " replacement");
Check(step.Before!(default).Count == 1 && guarded.Before!(default).Count == 1, "changed target invalidates both approvals");
var collision = Folder("collision");
Directory.CreateDirectory(Path.Combine(collision, "new.txt"));
var byName = new TransferPlan(a, collision, [new FileRow { Name = "new.txt" }]);
bool refused = false;
try { await byName.Prepare(default); }
catch (InvalidDataException ex) { refused = ex.Message.Contains("file and folder", StringComparison.OrdinalIgnoreCase); }
Check(refused, "a file cannot replace a namesake directory");
var dest = Folder("empty");
var add = new TransferPlan(a, dest, [], ["copy", a, dest]);
await add.Prepare(default);
Check(!add.Conflicts && add.Protect(new Job()).Before!(default).Count == 0, "fresh target approved");
var write = await Rclone.Run(["copy", a, dest], 30, default);
Check(write.Code == 0 && File.ReadAllText(Path.Combine(dest, "shared/name.txt")) == "update"
    && Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Length == 2, "real copy matches preview");
var special = Folder("special");
var specialTarget = Folder("special-target");
const string specialName = "Файл [1].txt";
FileAt(special, specialName, "one");
FileAt(special, "Файл 1.txt", "two");
var brackets = new TransferPlan(special, specialTarget, [new FileRow { Name = specialName }]);
await brackets.Prepare(default);
Check(brackets.Rows.Count == 1 && brackets.Rows.Single().Contains(specialName)
    && brackets.Protect(new Job(), specialName).Before!(default).Count == 0, "literal brackets in a Cyrillic file name");
FileAt(specialTarget, specialName, "arrived after confirmation");
Check(brackets.Protect(new Job(), specialName).Before!(default).Count == 1, "new conflict before transfer requires fresh approval");
var first = Folder("first");
var second = Folder("second");
FileAt(first, "one.txt", "first");
FileAt(second, "two.txt", "second");
var state = DataStore.PairState(first, second, create: false);
string[] pair = ["bisync", first, second, "--max-delete", "50", "--workdir", state, "--create-empty-src-dirs"];
var initial = new TransferPlan(first, second, [], [.. pair, "--resync"]);
await initial.Prepare(default);
Check(!Directory.Exists(state) && !File.Exists(Path.Combine(first, "two.txt"))
    && !File.Exists(Path.Combine(second, "one.txt")), "first BISYNC preview creates no live state");
Directory.CreateDirectory(state);
var synced = await Rclone.Run([.. pair, "--resync"], 45, default);
Check(synced.Code == 0 && DataStore.PairKnown(first, second), "disposable pair established");
string State() => string.Join(";", Directory.GetFiles(state).Order().Select(f => f + File.GetLastWriteTimeUtc(f).Ticks + File.ReadAllText(f)));
var saved = State();
FileAt(first, "three.txt", "third");
var known = new TransferPlan(first, second, [], pair);
await known.Prepare(default);
Check(known.Summary.Contains("1 files") && saved == State() && !File.Exists(Path.Combine(second, "three.txt")),
    "known BISYNC uses a private listing copy");
File.Move(Path.Combine(first, "one.txt"), Path.Combine(root, "parked.txt"));
var deletion = new TransferPlan(first, second, [], pair);
await deletion.Prepare(default);
foreach (var detail in deletion.Details) Console.WriteLine(detail);
Check(deletion.Details.Any(line => line.Contains("Deletions") && line.Contains("one.txt")) &&
    saved == State() && File.Exists(Path.Combine(second, "one.txt")), "BISYNC predicts deletion without applying it");
var leftTree = Folder("left tree");
var rightTree = Folder("right tree");
var fixedDate = new DateTime(2026, 1, 13, 4, 5, 6, DateTimeKind.Utc);
foreach (string side in new[] { leftTree, rightTree })
{
    File.SetLastWriteTimeUtc(FileAt(side, "nested/twin.bin", side == leftTree ? "AAAA" : "BBBB"), fixedDate);
    File.SetLastWriteTimeUtc(FileAt(side, "same/twin.bin", "AAAA"), fixedDate);
    FileAt(side, "size.txt", side == leftTree ? "AB" : "A");
    File.SetLastWriteTimeUtc(FileAt(side, "путь [1].txt", "ok"), side == leftTree ? fixedDate : fixedDate.AddMinutes(2));
    Directory.CreateDirectory(Path.Combine(side, "empty"));
}
FileAt(leftTree, "extra/left.txt", "only here");
FileAt(rightTree, "right.txt", "only there");
var diff = new PanelDiff(leftTree, rightTree, new Rclone.Context(null));
var quick = (await diff.Compare(false, default)).ToDictionary(row => row.Path);
Check(quick["nested/twin.bin"].Unchecked && quick["same/twin.bin"].Unchecked && quick["nested"].Unchecked,
    "matching dates and lengths are not byte proof");
Check(quick["extra/left.txt"].IsLeft && quick["right.txt"].IsRight && quick["extra"].IsLeft && quick["empty"].Equal,
    "symmetric extras and empty directories");
Check(quick["size.txt"].Differs && quick["путь [1].txt"].Differs, "size and timestamp differences visible");
var verified = (await diff.Compare(true, default)).ToDictionary(row => row.Path);
Check(verified["nested/twin.bin"].Differs && verified["same/twin.bin"].Equal
    && verified["nested"].Differs && verified["same"].Equal, "equal-size equal-time twins separated by relative path and bytes");
Check(verified["путь [1].txt"].Equal && verified["size.txt"].Differs && !verified.Values.Any(r => r.Failed),
    "real rclone byte check handles different dates, sizes and literal brackets");
Check(!Directory.Exists(Path.Combine(rightTree, "extra")) && !File.Exists(Path.Combine(leftTree, "right.txt")) &&
    File.ReadAllText(Path.Combine(rightTree, "nested/twin.bin")) == "BBBB", "comparison performs no synchronization");
FileAt(leftTree, "added.txt", "late");
bool stale = false;
try { await diff.Compare(true, default); } catch (InvalidDataException) { stale = true; }
Check(stale, "changed inventory invalidates content request");
Directory.CreateDirectory(Path.Combine(rightTree, "added.txt"));
Check((await diff.Compare(false, default)).Single(r => r.Path == "added.txt").Differs, "file versus directory");
bool failed = false;
try { await new PanelDiff(leftTree, Path.Combine(root, "unavailable"), new Rclone.Context(null)).Compare(false, default); }
catch (InvalidDataException) { failed = true; }
Check(failed, "an unreadable side does not declare the entire other tree unique");
// Exercise the real search stream, F5 plan, per-item approval and bundled
// copyto with two identical leaves. Never address a real panel or network.
var flatFrom = Folder("flat source");
var flatTo = Folder("flat destination");
FileAt(flatFrom, "A/twin.txt", "first");
FileAt(flatFrom, "Б [2]/nested/twin.txt", "second");
FileAt(flatFrom, "extra.bin", "unselected");
FileAt(flatTo, "Б [2]/nested/twin.txt", "old");
FileAt(flatTo, "twin.txt", "keep this");
var found = new List<Found>();
SearchProgress final = null;
await SearchRun.Run(flatFrom, new SearchQuery(), found.AddRange, p => final = p, default);
Check(final is { Done: true, Found: 3, Cut: false, Trouble: "" } && found.Count == 3 &&
    found.All(f => !f.Rel.Contains('\\')), "flat search returns files with relative paths");
var hits = new List<Found>();
await SearchRun.Run(flatFrom, new SearchQuery { Text = ".txt" }, hits.AddRange, p => final = p, default);
Check(final is { Found: 2, Trouble: "" } && hits.All(f => f.Name == "twin.txt") &&
    hits.Select(f => f.Folder).Distinct().Count() == 2, "filtered search keeps both branches");
var picked = hits.Select(f => new FileRow { Name = f.Rel, Size = f.Size, Modified = f.Modified }).ToArray();
var flatPlan = new TransferPlan(flatFrom, flatTo, picked);
await flatPlan.Prepare(default);
Check(flatPlan.Conflicts && flatPlan.Rows.Count == 2 && picked.All(f => flatPlan.Rows.Any(s => s.Contains(f.Name))) &&
    flatPlan.Details.Any(s => s.Contains("Б [2]/nested/twin.txt")), "F5 identifies the one nested conflict");
foreach (var row in picked)
{
    var part = flatPlan.Protect(new Job(), row.Name);
    Check(part.Before!(default).Count == 0, "F5 rechecks " + row.Name);
    var copied = await Rclone.Run(["copyto", Sources.Child(flatFrom, row.Name), Sources.Child(flatTo, row.Name), "--metadata"], 45, default);
    Check(copied.Code == 0, "F5 copies " + row.Name);
}
Check(File.ReadAllText(Path.Combine(flatTo, "A/twin.txt")) == "first" &&
    File.ReadAllText(Path.Combine(flatTo, "Б [2]/nested/twin.txt")) == "second" &&
    File.ReadAllText(Path.Combine(flatTo, "twin.txt")) == "keep this" && !File.Exists(Path.Combine(flatTo, "extra.bin")) &&
    File.ReadAllText(Path.Combine(flatFrom, "A/twin.txt")) == "first", "F5 preserves both paths, source and unselected files");
return 0;
