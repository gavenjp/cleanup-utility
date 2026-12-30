using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using CleanupUtility.Core;

namespace CleanupUtility.App;

public partial class MainWindow : Window
{
    private const string AllItems = "All";
    private const int MaxFileRows = 2000;

    private CancellationTokenSource? _cts;
    private ScanResult? _scan;
    private UsageSignals _usage = UsageSignals.Load();
    private readonly KnownLocations _loc = new();
    private Settings _settings = Settings.Load();
    private List<JunkVm> _junk = new();
    private List<RecVm> _recs = new();
    private ICollectionView? _recView;
    private List<FileEntry> _filesBySize = new();
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public MainWindow(string? startPage = null)
    {
        InitializeComponent();
        VersionText.Text = "Version " + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);

        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            DriveBox.Items.Add(d.Name);
        if (DriveBox.Items.Count == 0) DriveBox.Items.Add(@"C:\");
        DriveBox.SelectedIndex = 0;
        DriveBox.SelectionChanged += (_, _) => ShowDrive();
        ShowDrive();

        bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        AdminText.Text = admin
            ? "Running as administrator: system folders included."
            : "Some system folders need administrator rights to read.";
        AdminButton.Visibility = admin ? Visibility.Collapsed : Visibility.Visible;

        SelectableRow.SelectionChanged += UpdateSelectionTotals;
        Map.Hovered += (path, size, folder) =>
            MapHoverText.Text = path == null ? MapRootText() : $"{Fmt.Size(size)}   {path}";
        Map.ZoomRequested += node => ShowInMap(node);
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplyFileSearch(); };

        JunkSubText.Text = "Caches and temp files across the whole PC that apps and Windows recreate on their own. " +
                           "Files changed recently are always left alone.";
        LoadSettingsIntoForm();
        RefreshAutoCard();
        RefreshSnapshots();

        if (startPage == "snapshots") NavSnapshots.IsChecked = true;

        // Hands-free: start a read-only scan of the first drive right away.
        Loaded += (_, _) => Scan_Click(this, new RoutedEventArgs());
        Loaded += (_, _) => _ = HousekeepingAsync();
    }

    private string SelectedRoot => DriveBox.SelectedItem as string ?? @"C:\";

    /// <summary>Empty expired vault items and keep the scheduled task pointing at this exe, quietly.</summary>
    private async Task HousekeepingAsync()
    {
        long purged = await Task.Run(SnapshotStore.PurgeExpired);
        if (_settings.AutoCleanEnabled && Environment.ProcessPath is { } exe)
            await Task.Run(() => AutoCleanSchedule.Register(_settings, exe, out _));
        if (purged > 0) RefreshSnapshots();
    }

    // ---- Navigation --------------------------------------------------------------

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageOverview == null) return; // fires during InitializeComponent
        PageOverview.Visibility = Vis(NavOverview);
        PageExplorer.Visibility = Vis(NavExplorer);
        PageFiles.Visibility = Vis(NavFiles);
        PageTypes.Visibility = Vis(NavTypes);
        PageJunk.Visibility = Vis(NavJunk);
        PageRecs.Visibility = Vis(NavRecs);
        PageSnapshots.Visibility = Vis(NavSnapshots);
        PageSettings.Visibility = Vis(NavSettings);
        if (NavSnapshots.IsChecked == true) RefreshSnapshots();
    }

    private static Visibility Vis(RadioButton r) => r.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    private void GoRecs_Click(object sender, RoutedEventArgs e) => NavRecs.IsChecked = true;
    private void GoSnapshots_Click(object sender, RoutedEventArgs e) => NavSnapshots.IsChecked = true;

    private void PrivacyBadge_Click(object sender, MouseButtonEventArgs e)
    {
        NavSettings.IsChecked = true;
        PrivacyCard.BringIntoView();
    }

    // ---- Scanning ----------------------------------------------------------------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var root = SelectedRoot;
        var progress = new ScanProgress();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => StatusText.Text =
            $"{progress.Phase}: {progress.Files:N0} files in {progress.Dirs:N0} folders, {Fmt.Size(progress.Bytes)}";

        SetBusy(true);
        timer.Start();
        try
        {
            _usage = UsageSignals.Load();
            var usage = _usage;
            var (scan, junk, recs, tips) = await Task.Run(() =>
            {
                var s = new DiskScanner().Scan(root, 1 << 20, progress, ct);
                progress.Phase = "Checking caches and temp files";
                var j = JunkScanner.Evaluate(JunkCatalog.Rules, ct);
                var r = new Recommender(_loc, usage).Build(s, status => progress.Phase = status, ct);
                return (s, j, r, Tips.Find(s));
            }, ct);

            ShowResults(scan, junk, recs, tips);
            StatusText.Text = $"Scanned {root} in {scan.Elapsed.TotalSeconds:0.0} s.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Scan failed: " + ex.Message;
            ActivityLog.Write("Scan failed: " + ex);
        }
        finally
        {
            timer.Stop();
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetBusy(bool busy)
    {
        ScanButton.IsEnabled = !busy;
        DriveBox.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CleanJunkButton.IsEnabled = !busy && _junk.Count > 0;
        CleanJunkNowButton.IsEnabled = !busy && _junk.Any(j => j.SizeBytes > 0);
        RemoveRecsButton.IsEnabled = !busy && _recs.Count > 0;
    }

    private void ShowResults(ScanResult scan, List<JunkFinding> junk, List<Recommendation> recs, List<Tip> tips)
    {
        _scan = scan;
        ShowDrive();

        var rootVm = new DirVm(scan.Root, scan.Root.Size) { IsExpanded = true };
        Tree.ItemsSource = new[] { rootVm };
        ShowInMap(scan.Root);

        // Largest files and file types
        _filesBySize = scan.Files.OrderByDescending(f => f.Size).ToList();
        FilesSubText.Text = $"{_filesBySize.Count:N0} files of 1 MB or more on {scan.Root.FullPath}. Showing the {Math.Min(MaxFileRows, _filesBySize.Count):N0} largest that match.";
        ApplyFileSearch();
        long total = scan.Extensions.Sum(x => x.Bytes);
        TypesGrid.ItemsSource = scan.Extensions.Select(x => new ExtVm(x, total)).ToList();

        ShowJunk(junk);
        ShowRecs(recs);

        TipsList.ItemsSource = tips.Select(t => new TipVm(t)).ToList();
        NoTipsText.Visibility = tips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        ScanSummaryText.Text =
            $"{scan.Root.FullPath}: {scan.Root.Files:N0} files in {scan.Extensions.Count:N0} types, {Fmt.Size(scan.Root.Size)}, scanned in {scan.Elapsed.TotalSeconds:0.0} s." +
            (scan.DeniedDirs > 0 ? $" {scan.DeniedDirs:N0} folders could not be read without administrator rights." : "");
        UpdateSelectionTotals();
    }

    private void ShowJunk(List<JunkFinding> junk)
    {
        _junk = junk.OrderByDescending(j => j.Bytes).Select(j => new JunkVm(j)).ToList();
        // The Recycle Bin is permanent; never pre-tick it.
        foreach (var j in _junk.Where(j => j.Finding.Rule.Kind == JunkKind.RecycleBin)) j.Selected = false;
        JunkGrid.ItemsSource = _junk;
        JunkTotalText.Text = Fmt.Size(junk.Where(j => j.Rule.Kind != JunkKind.RecycleBin).Sum(j => j.Bytes));
    }

    private void ShowRecs(List<Recommendation> recs)
    {
        _recs = recs.Select(r => new RecVm(r)).ToList();
        _recView = CollectionViewSource.GetDefaultView(_recs);
        _recView.Filter = RecFilter;
        RecGrid.ItemsSource = _recView;
        RecTotalText.Text = Fmt.Size(recs.Sum(r => r.Size));
        long lowRisk = recs.Where(r => r.Risk == Risk.Low).Sum(r => r.Size);
        RecSubText.Text = $"{recs.Count} items · {Fmt.Size(lowRisk)} of it low risk.";

        RecCategoryBox.ItemsSource = new[] { AllItems }.Concat(recs.Select(r => r.Category).Distinct().OrderBy(c => c)).ToList();
        RecCategoryBox.SelectedIndex = 0;
        RecRiskBox.ItemsSource = new[] { AllItems, "Low", "Medium", "High" };
        RecRiskBox.SelectedIndex = 0;
    }

    private void ShowDrive()
    {
        try
        {
            var d = new DriveInfo(SelectedRoot);
            long used = d.TotalSize - d.TotalFreeSpace;
            DriveFreeText.Text = $"{Fmt.Size(d.TotalFreeSpace)} free";
            DriveBar.Value = d.TotalSize > 0 ? 100.0 * used / d.TotalSize : 0;
            DriveUsedText.Text = $"{Fmt.Size(used)} used of {Fmt.Size(d.TotalSize)}";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            DriveFreeText.Text = "–";
        }
    }

    // ---- Space Explorer ----------------------------------------------------------

    private void ShowInMap(DirNode node)
    {
        Map.Show(node);
        MapUpButton.IsEnabled = node.Parent != null;
        MapHoverText.Text = MapRootText();
    }

    private string MapRootText() =>
        Map.Root == null ? "" : $"Showing {Map.Root.FullPath} ({Fmt.Size(Map.Root.Size)}). Hover a block for details.";

    private void MapUp_Click(object sender, RoutedEventArgs e)
    {
        if (Map.Root?.Parent is { } p) ShowInMap(p);
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is DirVm { Node: { } node }) ShowInMap(node);
    }

    private void TreeOpen_Click(object sender, RoutedEventArgs e)
    {
        if (Tree.SelectedItem is DirVm d) Reveal(d.FullPath, select: false);
    }

    private void TreeRemove_Click(object sender, RoutedEventArgs e)
    {
        if (Tree.SelectedItem is DirVm { Node: { } node })
            RemoveWithConfirm(new[] { new RemovalTarget(node.FullPath, true, node.Size, "Removed from Space Explorer") });
    }

    private void Map_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (Map.ItemAt(e.GetPosition(Map)) is not { } item) return;
        var menu = new ContextMenu();
        var open = new MenuItem { Header = item.IsFolder ? "Open in File Explorer" : "Show in File Explorer" };
        open.Click += (_, _) => Reveal(item.Path, select: !item.IsFolder);
        var remove = new MenuItem { Header = "Remove to vault (undoable)" };
        remove.Click += (_, _) =>
        {
            long size = item.IsFolder ? 0 : new FileInfo(item.Path).Length;
            RemoveWithConfirm(new[] { new RemovalTarget(item.Path, item.IsFolder, size, "Removed from the map") });
        };
        menu.Items.Add(open);
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    private void ExportCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_scan == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"disk-usage-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV file (*.csv)|*.csv",
        };
        if (dlg.ShowDialog(this) != true) return;

        using var w = new StreamWriter(dlg.FileName, false, new UTF8Encoding(true));
        w.WriteLine("Type,Path,Size bytes,Files,Last changed");
        var stack = new Stack<DirNode>();
        stack.Push(_scan.Root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            w.WriteLine($"Folder,{Csv(d.FullPath)},{d.Size},{d.Files},{d.NewestWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
            foreach (var c in d.Children) stack.Push(c);
        }
        foreach (var f in _filesBySize)
            w.WriteLine($"File,{Csv(f.FullPath)},{f.Size},1,{f.WrittenUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        StatusText.Text = "Exported to " + dlg.FileName;
    }

    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    // ---- Largest files -------------------------------------------------------------

    private void FileSearch_Changed(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ApplyFileSearch()
    {
        var q = FileSearch.Text.Trim();
        IEnumerable<FileEntry> files = _filesBySize;
        if (q.Length > 0) files = files.Where(f => f.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase));
        var usage = _usage;
        FilesGrid.ItemsSource = files.Take(MaxFileRows).Select(f => new FileVm(f, usage)).ToList();
    }

    private void FilesGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FilesGrid.SelectedItem is FileVm f) Reveal(f.Path, select: true);
    }

    private void FilesShow_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is FileVm f) Reveal(f.Path, select: true);
    }

    private void FilesRemove_Click(object sender, RoutedEventArgs e)
    {
        var chosen = FilesGrid.SelectedItems.OfType<FileVm>().ToList();
        if (chosen.Count > 0)
            RemoveWithConfirm(chosen.Select(f => new RemovalTarget(f.Path, false, f.SizeBytes, "Removed from Largest Files")).ToList());
    }

    // ---- Recommendations -----------------------------------------------------------

    private bool RecFilter(object o)
    {
        var r = (RecVm)o;
        var cat = RecCategoryBox.SelectedItem as string;
        var risk = RecRiskBox.SelectedItem as string;
        return (cat == null || cat == AllItems || r.Category == cat)
            && (risk == null || risk == AllItems || r.RiskText == risk);
    }

    private void RecFilter_Changed(object sender, SelectionChangedEventArgs e) => _recView?.Refresh();

    private void SelectLowRisk_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _recs.Where(r => r.Rec.Risk == Risk.Low)) r.Selected = true;
    }

    private void ClearRecs_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _recs) r.Selected = false;
    }

    private void UpdateSelectionTotals()
    {
        var junk = _junk.Where(j => j.Selected).ToList();
        JunkSelectedText.Text = $"{junk.Count} selected · {Fmt.Size(junk.Sum(j => j.SizeBytes))}";
        var recs = _recs.Where(r => r.Selected).ToList();
        RecSelectedText.Text = $"{recs.Count} ticked · {Fmt.Size(recs.Sum(r => r.SizeBytes))}";
    }

    private void RecGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecGrid.SelectedItem is RecVm r) Reveal(r.Path, select: true);
    }

    // ---- Shared --------------------------------------------------------------------

    private static void Reveal(string path, bool select)
    {
        try
        {
            var args = select ? $"/select,\"{path}\"" : $"\"{path}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            MessageBox.Show(ex.Message, "Could not open File Explorer");
        }
    }

    private void Admin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (Win32Exception)
        {
            // The user said no to the UAC prompt.
        }
    }
}
