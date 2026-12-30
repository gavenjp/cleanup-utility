using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using CleanupUtility.Core;

namespace CleanupUtility.App;

public abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A checkable row whose selection changes a running total.</summary>
public abstract class SelectableRow : Notify
{
    private bool _selected;
    public static event Action? SelectionChanged;

    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Raise(); SelectionChanged?.Invoke(); }
    }

    public abstract long SizeBytes { get; }
}

/// <summary>One folder in the Space Explorer tree. Child rows are built only when expanded.</summary>
public sealed class DirVm
{
    private const double BarMax = 70;
    private readonly DirNode? _node;
    private List<DirVm>? _children;

    public DirVm(DirNode node, long parentSize)
    {
        _node = node;
        FullPath = node.FullPath;
        Name = node.AccessDenied ? node.Name + "  (no access)" : node.Name;
        SizeBytes = node.Size;
        Init(parentSize, $"{node.Files:N0} files");
    }

    private DirVm(DirNode filesOf)
    {
        FullPath = filesOf.FullPath;
        Name = "[files in this folder]";
        SizeBytes = filesOf.OwnSize;
        Init(filesOf.Size, $"{filesOf.OwnFiles:N0} files");
    }

    private void Init(long parentSize, string files)
    {
        double share = parentSize > 0 ? (double)SizeBytes / parentSize : 1;
        SizeText = Fmt.Size(SizeBytes);
        PercentText = $"{share * 100:0.#}%";
        BarWidth = Math.Max(1, share * BarMax);
        FilesText = files;
    }

    public string Name { get; }
    public string FullPath { get; }
    /// <summary>The folder this row shows; null for the "[files in this folder]" row.</summary>
    public DirNode? Node => IsFilesRow ? null : _node;
    private bool IsFilesRow => Name == "[files in this folder]";
    public long SizeBytes { get; }
    public string SizeText { get; private set; } = "";
    public string PercentText { get; private set; } = "";
    public string FilesText { get; private set; } = "";
    public double BarWidth { get; private set; }
    public bool IsExpanded { get; set; }

    public IEnumerable<DirVm> Children => _children ??= BuildChildren();

    private List<DirVm> BuildChildren()
    {
        if (_node == null) return new List<DirVm>();
        var list = _node.Children.Select(c => new DirVm(c, _node.Size)).ToList();
        if (_node.OwnSize > 0 && _node.Children.Count > 0) list.Add(new DirVm(_node));
        list.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        return list;
    }
}

public sealed class JunkVm : SelectableRow
{
    public static readonly bool IsAdmin = new System.Security.Principal.WindowsPrincipal(
        System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    public JunkVm(JunkFinding f)
    {
        Finding = f;
        Selected = f.Bytes > 0 && !f.NeedsElevation && !BlockedWithoutAdmin;
    }

    /// <summary>Readable, but only an administrator can delete it.</summary>
    public bool BlockedWithoutAdmin => Finding.Rule.NeedsAdmin && !IsAdmin;

    public JunkFinding Finding { get; }
    public string Name => Finding.Rule.Name;
    public string Category => Finding.Rule.Category;
    public string Description => Finding.Rule.Description;
    public override long SizeBytes => Finding.Bytes;
    public string SizeText => Fmt.Size(Finding.Bytes);
    public string FilesText => $"{Finding.Files:N0}";

    public string Note
    {
        get
        {
            var parts = new List<string>();
            if (Finding.NeedsElevation) parts.Add("Needs administrator to read");
            else if (BlockedWithoutAdmin && Finding.Bytes > 0) parts.Add("Cleaning needs administrator (Restart as administrator)");
            if (Finding.SkippedRecentFiles > 0)
                parts.Add($"{Finding.SkippedRecentFiles:N0} recent files ({Fmt.Size(Finding.SkippedRecentBytes)}) left alone");
            return string.Join(" · ", parts);
        }
    }
}

public sealed class RecVm : SelectableRow
{
    public RecVm(Recommendation r) => Rec = r;

    public Recommendation Rec { get; }
    public int Score => Rec.Score;
    public string RiskText => Rec.Risk.ToString();
    public int RiskOrder => (int)Rec.Risk;
    public override long SizeBytes => Rec.Size;
    public string SizeText => Fmt.Size(Rec.Size);
    public string Category => Rec.Category;
    public string Path => Rec.Path;
    public string Name => System.IO.Path.GetFileName(Rec.Path);
    public string Folder => System.IO.Path.GetDirectoryName(Rec.Path) ?? "";
    public string LastUsedText => Fmt.Ago(Rec.LastUsedUtc);
    public DateTime LastUsedUtc => Rec.LastUsedUtc;
    public string Why => string.Join(" · ", Rec.Reasons);
}

public sealed class FileVm
{
    public FileVm(FileEntry f, UsageSignals usage)
    {
        Entry = f;
        Kind = FileKinds.Label(FileKinds.Of(f.Extension));
        LastUsedUtc = usage.LastUsed(f);
    }

    public FileEntry Entry { get; }
    public string Name => Entry.Name;
    public string Folder => System.IO.Path.GetDirectoryName(Entry.FullPath) ?? "";
    public string Path => Entry.FullPath;
    public long SizeBytes => Entry.Size;
    public string SizeText => Fmt.Size(Entry.Size);
    public string Kind { get; }
    public DateTime ModifiedUtc => Entry.WrittenUtc;
    public string ModifiedText => Entry.WrittenUtc.ToLocalTime().ToString("yyyy-MM-dd");
    public DateTime LastUsedUtc { get; }
    public string LastUsedText => Fmt.Ago(LastUsedUtc);
}

public sealed class ExtVm
{
    public ExtVm(ExtensionStat e, long total)
    {
        Extension = e.Extension.Length == 0 ? "(no extension)" : e.Extension;
        var kind = FileKinds.Of(e.Extension);
        Kind = FileKinds.Label(kind);
        var c = FileKinds.Color(kind);
        Swatch = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c));
        Swatch.Freeze();
        SizeBytes = e.Bytes;
        Count = e.Count;
        Percent = total > 0 ? 100.0 * e.Bytes / total : 0;
    }

    public string Extension { get; }
    public string Kind { get; }
    public System.Windows.Media.SolidColorBrush Swatch { get; }
    public long SizeBytes { get; }
    public string SizeText => Fmt.Size(SizeBytes);
    public long Count { get; }
    public string CountText => Count.ToString("N0");
    public double Percent { get; }
    public string PercentText => $"{Percent:0.0}%";
}

public sealed class SnapshotVm : Notify
{
    private bool _expanded;
    private List<SnapshotItemVm>? _items;

    public SnapshotVm(Snapshot s) => Snap = s;

    public Snapshot Snap { get; }

    /// <summary>The drop-down under the row: everything this cleanup removed, restorable one by one.</summary>
    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            Raise();
            Raise(nameof(DetailsVisibility));
            Raise(nameof(Arrow));
            Raise(nameof(ArrowTip));
        }
    }
    public System.Windows.Visibility DetailsVisibility => _expanded ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string Arrow => _expanded ? "\uE70D" : "\uE76C"; // Segoe Fluent Icons: chevron down / right
    public string ArrowTip => _expanded ? "Hide what was removed" : "Show what was removed";

    /// <summary>Built only when the drop-down first opens (junk cleanups can hold thousands of files).</summary>
    public List<SnapshotItemVm> Items => _items ??= Snap.Items
        .OrderBy(i => i.VaultPath == null || i.Restored) // what can still come back first
        .ThenByDescending(i => i.Size)
        .Select(i => new SnapshotItemVm(Snap, i)).ToList();

    public bool AnyRestorable => Snap.Items.Any(SnapshotItemVm.Restorable(Snap));

    public string DetailsSummary
    {
        get
        {
            int held = Snap.Items.Count(SnapshotItemVm.Restorable(Snap));
            int restored = Snap.Items.Count(i => i.Restored);
            int gone = Snap.Items.Count - held - restored;
            var parts = new List<string>();
            if (held > 0) parts.Add($"{held:N0} held in the vault until {Snap.PurgeAfterUtc.ToLocalTime():MMM d}");
            if (restored > 0) parts.Add($"{restored:N0} restored");
            if (gone > 0) parts.Add($"{gone:N0} deleted for good");
            return (parts.Count == 0 ? "Nothing recorded." : string.Join(" · ", parts) + ".") +
                   (held > 0 ? " Tick items or use Restore on a row to put just those back." : "");
        }
    }
    public DateTime CreatedUtc => Snap.CreatedUtc;
    public string When => Snap.CreatedUtc.ToLocalTime().ToString("MMM d, h:mm tt");
    public string Title => Snap.Title;
    public string ItemsText => $"{Snap.Items.Count:N0}";
    public string SizeText => Fmt.Size(Snap.TotalSize);
    public string FreedText => Fmt.Size(Snap.FreedNow);
    public string HeldText => Snap.Purged ? "–" : Fmt.Size(Snap.HeldInVault);

    public string Status
    {
        get
        {
            if (Snap.Items.Count > 0 && Snap.Items.All(i => i.Restored)) return "Restored";
            if (Snap.Purged) return "Permanent (vault emptied)";
            if (!Snap.CanRestore) return "Deleted (nothing to restore)";
            return $"Restorable until {Snap.PurgeAfterUtc.ToLocalTime():MMM d}";
        }
    }
}

/// <summary>One file or folder inside a cleanup, shown in that snapshot's drop-down.</summary>
public sealed class SnapshotItemVm : Notify
{
    private bool _selected;

    public SnapshotItemVm(Snapshot snap, SnapshotItem item) { Snap = snap; Item = item; }

    public Snapshot Snap { get; }
    public SnapshotItem Item { get; }

    public static Func<SnapshotItem, bool> Restorable(Snapshot s) => i => !s.Purged && i.VaultPath != null && !i.Restored;
    public bool CanRestore => Restorable(Snap)(Item);
    public System.Windows.Visibility RestoreVisibility => CanRestore ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public bool Selected
    {
        get => _selected;
        set { value &= CanRestore; if (_selected == value) return; _selected = value; Raise(); }
    }

    public string Name
    {
        get
        {
            var n = Path.GetFileName(Item.OriginalPath.TrimEnd('\\'));
            return string.IsNullOrEmpty(n) ? Item.OriginalPath : n;
        }
    }
    public string Folder => Path.GetDirectoryName(Item.OriginalPath.TrimEnd('\\')) ?? "";
    public string Kind => Item.IsFolder ? "Folder" : "File";
    public long SizeBytes => Item.Size;
    public string SizeText => Fmt.Size(Item.Size);

    public string Status
    {
        get
        {
            if (Item.Restored) return "Restored";
            if (Item.VaultPath == null) return "Deleted right away";
            if (Snap.Purged) return "Deleted (vault emptied)";
            var drive = Path.GetPathRoot(Item.VaultPath);
            if (drive != null && !Directory.Exists(drive)) return $"In vault on {drive.TrimEnd('\\')} (plug it in)";
            return $"In vault until {Snap.PurgeAfterUtc.ToLocalTime():MMM d}";
        }
    }

    public string StatusTip => Item.VaultPath == null && !Item.Restored
        ? "Caches and the Recycle Bin are deleted outright: apps rebuild caches on their own."
        : Item.OriginalPath;
}

public sealed class RuleToggleVm : Notify
{
    private bool _included;
    public RuleToggleVm(JunkRule r, bool included) { Rule = r; _included = included; }
    public JunkRule Rule { get; }
    public string Name => Rule.Name;
    public string Note => Rule.Kind == JunkKind.RecycleBin ? "Emptying is permanent, so it is off by default" : Rule.Description;
    public bool Included { get => _included; set { _included = value; Raise(); } }
}

/// <summary>A drive Auto Clean may or may not clean. Ticking it saves right away.</summary>
public sealed class DriveToggleVm : Notify
{
    private bool _allowed;
    private readonly Action<DriveToggleVm> _changed;

    public DriveToggleVm(DriveInfo drive, bool allowed, Action<DriveToggleVm> changed)
    {
        Drive = drive;
        _allowed = allowed;
        _changed = changed;
        Label = Drives.Describe(drive);
    }

    public DriveInfo Drive { get; }
    public string Label { get; }
    public string Letter => Drive.Name.TrimEnd('\\');

    public bool Allowed
    {
        get => _allowed;
        set
        {
            if (_allowed == value) return;
            _allowed = value;
            Raise();
            _changed(this);
        }
    }
}

/// <summary>An entry in the drive picker: one drive, or "All drives".</summary>
public sealed class DriveItem
{
    public DriveItem(string label, IReadOnlyList<string> roots) { Label = label; Roots = roots; }
    public string Label { get; }
    public IReadOnlyList<string> Roots { get; }
    public bool IsAll => Roots.Count > 1;
    public override string ToString() => Label;

    public static List<DriveItem> Current()
    {
        var drives = Drives.Usable().ToList();
        var list = new List<DriveItem>();
        if (drives.Count > 1)
            list.Add(new DriveItem($"All drives ({string.Join(", ", drives.Select(d => d.Name.TrimEnd('\\')))})",
                drives.Select(d => d.RootDirectory.FullName).ToList()));
        list.AddRange(drives.Select(d => new DriveItem(Drives.Describe(d), new[] { d.RootDirectory.FullName })));
        if (list.Count == 0) list.Add(new DriveItem(@"C:\", new[] { @"C:\" }));
        return list;
    }
}

public sealed class TipVm
{
    public TipVm(Tip t) { Title = t.Title; Detail = t.Detail; SizeText = Fmt.Size(t.Bytes); }
    public string Title { get; }
    public string Detail { get; }
    public string SizeText { get; }
}
