using System.Diagnostics;
using CleanupUtility.Core;

// Read-only report: scans, then prints what the app would show. Deletes nothing.
// Usage: reclaimer-cli <folder-or-drive> [--no-dupes] [--top N]

if (args.Length == 0)
{
    Console.WriteLine("Usage: reclaimer-cli <folder-or-drive> [--no-dupes] [--top N]");
    return 1;
}

if (args[0] == "--quiet-read-test" && args.Length > 1)
{
    // Checks QuietRead leaves last-access alone while a normal read updates it.
    var file = args[1];
    var old = DateTime.Now.AddDays(-3);
    File.SetLastAccessTime(file, old);
    using (var q = QuietRead.Open(file, 4096, FileOptions.None)) q.ReadByte();
    var afterQuiet = File.GetLastAccessTime(file);
    using (var n = File.OpenRead(file)) n.ReadByte();
    var afterNormal = File.GetLastAccessTime(file);
    Console.WriteLine($"set {old:g}  after quiet read {afterQuiet:g}  after normal read {afterNormal:g}");
    Console.WriteLine(afterQuiet == old ? "PASS quiet read kept access time" : "FAIL quiet read changed access time");
    return 0;
}

if (args[0] == "--self-test" && args.Length > 1) return SelfTest.Run(args[1]);
if (args[0] == "--ui-fixture" && args.Length > 1) return SelfTest.Fixture(args[1]);
if (args[0] == "--verify-offline" && args.Length > 1) return OfflineCheck.Run(args[1]);
if (args[0] == "--leftovers")
{
    // Read-only: every big top-level AppData folder and whether it looks left behind by an uninstall.
    var loc0 = new KnownLocations();
    var names = InstalledNames.Current();
    Console.WriteLine($"{names.Count:N0} installed names");
    foreach (var r0 in LeftoverFolders.Roots(loc0))
    {
        var s0 = new DiskScanner().Scan(r0, long.MaxValue, null, CancellationToken.None);
        foreach (var c in s0.Root.Children.Where(c => c.Size >= LeftoverFolders.MinSize))
        {
            var why0 = (DateTime.UtcNow - c.NewestWriteUtc).TotalDays < LeftoverFolders.MinIdleDays
                ? "changed recently; name " + (names.Matches(c.Name) ? "matches an installed program" : "matches nothing installed")
                : LeftoverFolders.WhyKeep(c.FullPath, names, loc0, DateTime.UtcNow);
            Console.WriteLine($"  {(why0 == null ? "LEFTOVER" : "keep    ")}  {Fmt.Size(c.Size),10}  {c.FullPath}{(why0 == null ? "" : "  (" + why0 + ")")}");
        }
    }
    return 0;
}
if (args[0] == "--schedule-test")
{
    // Registers the Auto Clean task, confirms Windows accepted it, then removes it again.
    bool reg = AutoCleanSchedule.Register(new Settings(), Environment.ProcessPath!, out var err);
    Console.WriteLine($"register: {reg} {err}");
    Console.WriteLine($"registered: {AutoCleanSchedule.IsRegistered()}");
    Console.WriteLine($"unregister: {AutoCleanSchedule.Unregister(out err)} {err}");
    Console.WriteLine($"still registered: {AutoCleanSchedule.IsRegistered()}");
    return reg ? 0 : 1;
}

var root = args[0];
if (root.StartsWith("--"))
{
    Console.WriteLine($"Unknown option {root}. Options: <folder-or-drive> [--no-dupes] [--top N], --self-test <folder>, --verify-offline <build-folder>, --leftovers");
    return 1;
}
bool dupes = !args.Contains("--no-dupes");
int top = 25;
int ti = Array.IndexOf(args, "--top");
if (ti >= 0 && ti + 1 < args.Length) top = int.Parse(args[ti + 1]);

var sw = Stopwatch.StartNew();
var roots = root.Equals("all", StringComparison.OrdinalIgnoreCase)
    ? Drives.Usable().Select(d => d.RootDirectory.FullName).ToList()
    : new List<string> { root };
var scan = DiskScanner.ScanMany(roots, 1 << 20, null, CancellationToken.None);
Console.WriteLine($"Scanned {root}: {scan.Root.Files:N0} files, {Fmt.Size(scan.Root.Size)}, " +
                  $"{scan.DeniedDirs:N0} folders denied, {scan.Files.Count:N0} files tracked, {scan.Elapsed.TotalSeconds:0.0}s");

Console.WriteLine("\nBiggest folders:");
foreach (var c in scan.Root.Children.Take(12))
    Console.WriteLine($"  {Fmt.Size(c.Size),10}  {c.Name}{(c.AccessDenied ? " (no access)" : "")}");

var t = Stopwatch.StartNew();
var junk = JunkScanner.Evaluate(JunkCatalog.Rules, CancellationToken.None);
Console.WriteLine($"\nJunk ({t.Elapsed.TotalSeconds:0.0}s), total {Fmt.Size(junk.Sum(j => j.Bytes))}:");
foreach (var j in junk.OrderByDescending(j => j.Bytes))
    Console.WriteLine($"  {Fmt.Size(j.Bytes),10}  {j.Rule.Name}  ({j.Files:N0} files" +
                      $"{(j.SkippedRecentFiles > 0 ? $", {j.SkippedRecentFiles:N0} recent skipped" : "")}" +
                      $"{(j.NeedsElevation ? ", needs admin" : "")})");

foreach (var tip in Tips.Find(scan))
    Console.WriteLine($"\nTip: {tip.Title} {Fmt.Size(tip.Bytes)} - {tip.Detail}");

t.Restart();
var usage = UsageSignals.Load();
Console.WriteLine($"\nAccess times reliable: {usage.AccessTimesReliable}; recent items: {usage.RecentItemCount}");
var recs = new Recommender(new KnownLocations(), usage, new RecommenderOptions { FindDuplicates = dupes })
    .Build(scan, s => Console.Error.WriteLine("  .. " + s), CancellationToken.None);
Console.WriteLine($"Recommendations ({t.Elapsed.TotalSeconds:0.0}s): {recs.Count}, total {Fmt.Size(recs.Sum(r => r.Size))}");
foreach (var g in recs.GroupBy(r => r.Category).OrderByDescending(g => g.Sum(r => r.Size)))
    Console.WriteLine($"  {Fmt.Size(g.Sum(r => r.Size)),10}  {g.Key} ({g.Count()})");
Console.WriteLine();
foreach (var r in recs.Take(top))
    Console.WriteLine($"  [{r.Score,3} {r.Risk,-6}] {Fmt.Size(r.Size),10}  {r.Path}\n{"",22}{string.Join("; ", r.Reasons)}");

Console.WriteLine($"\nTotal {sw.Elapsed.TotalSeconds:0.0}s, peak memory {Fmt.Size(Process.GetCurrentProcess().PeakWorkingSet64)}");
return 0;
