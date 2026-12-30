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
    /// <summary>Drives of the last scan: the Junk page and "Clean junk now" only cover these.</summary>
    private IReadOnlyList<string>? _junkDrives;
    private UsageSignals _usage = UsageSignals.Load();
    private KnownLocations _loc = new();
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

        RefreshDrives();
        DriveBox.SelectionChanged += (_, _) => ShowDrive();
        // Pick up USB drives plugged in or removed while the app is open.
        DriveBox.DropDownOpened += (_, _) => RefreshDrives();
        ShowDrive();

        SourceInitialized += (_, _) => { ThemeManager.ApplyTitleBar(this); UpdateCaption(); TaskbarIcon.Apply(this); };
        StateChanged += (_, _) => UpdateCaption();
        DpiChanged += (_, _) => UpdateCaption();
        ThemeManager.Changed += () => { Map.Show(Map.Root); UpdateThemeToggle(); };
        UpdateThemeToggle();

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

        JunkSubText.Text = JunkIntro("the drive you scan");
        LoadSettingsIntoForm();
        RefreshAutoCard();
        RefreshSnapshots();

        // Opened from the Auto Clean notification: go straight to the undo list.
        if (startPage == "snapshots")
        {
            NavSnapshots.IsChecked = true;
            Welcome.Visibility = Visibility.Collapsed;
        }
        else if (startPage == "tools")
        {
            NavTools.IsChecked = true;
            Welcome.Visibility = Visibility.Collapsed;
        }

        // Hands-free: the first read-only scan runs behind the welcome screen.
        Loaded += (_, _) => Scan_Click(this, new RoutedEventArgs());
        Loaded += (_, _) => _ = HousekeepingAsync();
        Loaded += (_, _) => { if (Welcome.Visibility == Visibility.Visible) LetsGoButton.Focus(); };
    }

    private DriveItem SelectedDrive => DriveBox.SelectedItem as DriveItem ?? DriveItem.Current()[0];

    private void RefreshDrives()
    {
        var previous = (DriveBox.SelectedItem as DriveItem)?.Label;
        var items = DriveItem.Current();
        DriveBox.ItemsSource = items;
        DriveBox.SelectedItem = items.FirstOrDefault(i => i.Label == previous) ?? items[0];
    }

    private void LetsGo_Click(object sender, RoutedEventArgs e)
    {
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) => Welcome.Visibility = Visibility.Collapsed;
        Welcome.BeginAnimation(OpacityProperty, fade);
    }

    private void SetTheme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SetTheme.SelectedIndex < 0) return;
        var choice = (AppTheme)SetTheme.SelectedIndex;
        if (choice == _settings.Theme) return;
        _settings.Theme = choice;
        _settings.Save();
        ThemeManager.Apply(choice);
    }

    /// <summary>One click flips between light and dark (the Settings page still offers "Match Windows").</summary>
    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.Theme = ThemeManager.IsDark ? AppTheme.Light : AppTheme.Dark;
        _settings.Save();
        ThemeManager.Apply(_settings.Theme);
        SetTheme.SelectedIndex = (int)_settings.Theme;
    }

    // ---- Caption buttons (the Windows title bar is hidden; see WindowChrome in MainWindow.xaml) ----

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void MaxRestore_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private void UpdateCaption()
    {
        bool max = WindowState == WindowState.Maximized;
        // Segoe Fluent Icons: E922 maximize, E923 restore.
        MaxButton.Content = max ? "\uE923" : "\uE922";
        var tip = max ? "Restore" : "Maximize";
        MaxButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(MaxButton, tip);

        // A maximized window without a title bar hangs past the screen edge by its resize frame;
        // pad by exactly that much so the caption buttons and sidebar stay fully on screen.
        Thickness pad = default;
        if (max)
        {
            double scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
            double px;
            try
            {
                uint dpi = (uint)Math.Round(96 * scale);
                px = GetSystemMetricsForDpi(32 /* SM_CXSIZEFRAME */, dpi) + GetSystemMetricsForDpi(92 /* SM_CXPADDEDBORDER */, dpi);
                px /= scale;
            }
            catch (EntryPointNotFoundException)
            {
                px = SystemParameters.WindowResizeBorderThickness.Left + 4;
            }
            pad = new Thickness(px);
        }
        RootGrid.Margin = pad;
    }

    private void UpdateThemeToggle()
    {
        // Segoe Fluent Icons: E706 is a sun, E708 a moon. The button shows where a click takes you.
        var glyph = ThemeManager.IsDark ? "\uE706" : "\uE708";
        var tip = ThemeManager.IsDark ? "Switch to light mode" : "Switch to dark mode";
        foreach (var b in new[] { ThemeToggle, WelcomeThemeToggle })
        {
            b.Content = glyph;
            b.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(b, tip);
        }
    }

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
        PageTools.Visibility = Vis(NavTools);
        PageSettings.Visibility = Vis(NavSettings);
        if (NavSnapshots.IsChecked == true) RefreshSnapshots();
        if (NavTools.IsChecked == true) ToolsShown();
    }

    private static string JunkIntro(string where) =>
        $"Caches and temp files on {where} that apps and Windows rebuild on their own, so there's nothing to review. " +
        "Clean junk now on the Overview clears all of it; here you can pick. Files changed recently are always left alone.";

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
        var drive = SelectedDrive;
        var progress = new ScanProgress();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            StatusText.Text = $"{progress.Phase}: {progress.Files:N0} files in {progress.Dirs:N0} folders, {Fmt.Size(progress.Bytes)}";
            WelcomeStatus.Text = $"Getting your drives ready in the background… {progress.Files:N0} files checked";
        };

        SetBusy(true);
        timer.Start();
        try
        {
            _usage = UsageSignals.Load();
            var usage = _usage;
            var (scan, junk, recs, tips, loc) = await Task.Run(() =>
            {
                var l = new KnownLocations(); // fresh, so newly plugged-in USB drives are known
                var s = DiskScanner.ScanMany(drive.Roots, 1 << 20, progress, ct);
                progress.Phase = "Checking caches and temp files";
                var j = JunkScanner.Evaluate(JunkCatalog.Rules, ct, drive.Roots);
                var r = new Recommender(l, usage).Build(s, status => progress.Phase = status, ct);
                return (s, j, r, Tips.Find(s, l), l);
            }, ct);

            _loc = loc;
            _junkDrives = drive.Roots;
            JunkSubText.Text = JunkIntro(drive.IsAll ? "all drives" : drive.Roots[0].TrimEnd('\\'));
            ShowResults(scan, junk, recs, tips);
            StatusText.Text = $"Scanned {(drive.IsAll ? "all drives" : drive.Roots[0])} in {scan.Elapsed.TotalSeconds:0.0} s.";
            WelcomeStatus.Text = $"Ready. {scan.Root.Files:N0} files checked on {(drive.IsAll ? $"{drive.Roots.Count} drives" : drive.Roots[0])}.";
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
        // The headline counts only what "Clean junk now" will actually clear.
        JunkTotalText.Text = Fmt.Size(_junk.Where(j => j.Finding.Rule.Kind != JunkKind.RecycleBin && !j.BlockedWithoutAdmin && !j.Finding.NeedsElevation).Sum(j => j.SizeBytes));
    }

    private void ShowRecs(List<Recommendation> recs)
    {
        _recs = recs.Select(r => new RecVm(r)).ToList();
        _recView = CollectionViewSource.GetDefaultView(_recs);
        _recView.Filter = RecFilter;
        RecGrid.ItemsSource = _recView;
        RecTotalText.Text = Fmt.Size(recs.Sum(r => r.Size));
        long lowRisk = recs.Where(r => r.Risk == Risk.Low).Sum(r => r.Size);
        RecSubText.Text = recs.Count == 0 ? "Nothing stands out. Your files look tidy."
            : $"{recs.Count:N0} {(recs.Count == 1 ? "item" : "items")} to look at" + (lowRisk > 0 ? $", {Fmt.Size(lowRisk)} of it low risk." : ".");

        RecCategoryBox.ItemsSource = new[] { AllItems }.Concat(recs.Select(r => r.Category).Distinct().OrderBy(c => c)).ToList();
        RecCategoryBox.SelectedIndex = 0;
        RecRiskBox.ItemsSource = new[] { AllItems, "Low", "Medium", "High" };
        RecRiskBox.SelectedIndex = 0;
    }

    private void ShowDrive()
    {
        try
        {
            var sel = SelectedDrive;
            long total = 0, free = 0;
            var each = new List<string>();
            foreach (var root in sel.Roots)
            {
                var d = new DriveInfo(root);
                if (!d.IsReady) continue;
                total += d.TotalSize;
                free += d.TotalFreeSpace;
                each.Add($"{root.TrimEnd('\\')} {Fmt.Size(d.TotalFreeSpace)} free");
            }
            long used = total - free;
            DriveCardTitle.Text = sel.IsAll ? $"All {sel.Roots.Count} drives" : "Drive " + sel.Roots[0].TrimEnd('\\');
            DriveFreeText.Text = $"{Fmt.Size(free)} free";
            DriveBar.Value = total > 0 ? 100.0 * used / total : 0;
            // Same units as File Explorer (1 GB = 1024³ bytes). A combined total also lists each drive,
            // since Explorer only ever shows one drive at a time.
            DriveUsedText.Text = $"{Fmt.Size(used)} used of {Fmt.Size(total)}" +
                                 (each.Count > 1 ? "\n" + string.Join("  ·  ", each) : "");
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
        if (Tree.SelectedItem is DirVm { Node: { IsVirtual: false } node })
            RemoveWithConfirm(new[] { new RemovalTarget(node.FullPath, true, node.Size, "Removed from Space Explorer") });
    }

    // A right-click acts on the folder under the mouse: select it first (a TreeView doesn't on its own),
    // so the menu can never remove a different folder than the one you clicked.
    private TreeViewItem? _treeRightClicked;

    private void Tree_PreviewRightDown(object sender, MouseButtonEventArgs e)
    {
        _treeRightClicked = e.OriginalSource is DependencyObject src ? FindParent<TreeViewItem>(src) : null;
        if (_treeRightClicked != null)
        {
            _treeRightClicked.IsSelected = true;
            _treeRightClicked.Focus();
        }
    }

    private void Tree_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        bool byMouse = e.CursorLeft >= 0;
        if ((byMouse && _treeRightClicked == null) || Tree.SelectedItem is not DirVm d)
        {
            e.Handled = true; // right-click on empty space: nothing to act on
            return;
        }
        _treeRightClicked = null;
        TreeRemoveItem.IsEnabled = d.Node is { IsVirtual: false };
    }

    private void Map_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (Map.ItemAt(e.GetPosition(Map)) is not { } item) return;
        var menu = new ContextMenu();
        var open = new MenuItem { Header = item.IsFolder ? "Open in File Explorer" : "Show in File Explorer" };
        open.Click += (_, _) => Reveal(item.Path, select: !item.IsFolder);
        menu.Items.Add(open);
        if (item.CanRemove)
        {
            var remove = new MenuItem { Header = "Remove to vault (undoable)" };
            remove.Click += (_, _) =>
                RemoveWithConfirm(new[] { new RemovalTarget(item.Path, item.IsFolder, item.Size, "Removed from the map") });
            menu.Items.Add(remove);
        }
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

    // ---- Shift + click / Shift + drag ticks rows (Recommendations and Junk) ----
    // Shift-click flips one row's tick. Holding Shift and dragging sets every row from the starting row to the
    // mouse the same way: the first row decides, so a drag that starts on an unticked row ticks, one that starts
    // on a ticked row unticks. Dragging back toward the start puts the rows left behind back the way they were
    // before the drag. Plain clicks still only highlight.
    private DataGrid? _paintGrid;
    private bool _paintTick;
    private int _paintAnchor = -1;
    private int _paintLast = -1;
    private readonly Dictionary<SelectableRow, bool> _paintBefore = new();

    private void TickGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 || sender is not DataGrid grid) return;
        if (e.OriginalSource is not DependencyObject d) return;
        var button = FindParent<System.Windows.Controls.Primitives.ButtonBase>(d);
        if (button != null && button is not CheckBox) return; // the folder button keeps its own job
        if (FindParent<DataGridRow>(d)?.Item is not SelectableRow row) return; // header, empty space
        _paintBefore.Clear();
        _paintBefore[row] = row.Selected;
        row.Selected = !row.Selected;
        _paintTick = row.Selected;
        _paintGrid = grid;
        _paintAnchor = _paintLast = grid.Items.IndexOf(row);
        grid.CaptureMouse();
        e.Handled = true; // no Shift range-highlight
    }

    private void TickGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_paintGrid is not { } grid || !ReferenceEquals(sender, grid)) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndPaint(); return; }
        var pos = e.GetPosition(grid);
        double top = FindChild<System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter>(grid)?.ActualHeight ?? 0;
        // Past the top or bottom edge: scroll so the drag can carry on.
        if (FindChild<ScrollViewer>(grid) is { } sv)
        {
            if (pos.Y < top) sv.LineUp();
            else if (pos.Y > grid.ActualHeight) sv.LineDown();
        }
        // Hit-test down the middle of the grid at the mouse's height, so drifting sideways still counts.
        var y = Math.Clamp(pos.Y, top + 1, Math.Max(top + 1, grid.ActualHeight - 2));
        if (grid.InputHitTest(new Point(grid.ActualWidth / 2, y)) is not DependencyObject hit
            || FindParent<DataGridRow>(hit)?.Item is not SelectableRow row) return;
        int i = grid.Items.IndexOf(row);
        if (i < 0 || i == _paintLast) return;
        // Rows from the start to the mouse take the drag's choice (including any a fast drag jumped over);
        // rows the drag has pulled back from go back to how they were before it began.
        int lo = Math.Min(_paintAnchor, i), hi = Math.Max(_paintAnchor, i);
        foreach (var (r, was) in _paintBefore.ToList())
        {
            int at = grid.Items.IndexOf(r);
            if (at < lo || at > hi) r.Selected = was;
        }
        for (int k = lo; k <= hi; k++)
            if (grid.Items[k] is SelectableRow r)
            {
                _paintBefore.TryAdd(r, r.Selected);
                r.Selected = _paintTick;
            }
        _paintLast = i;
    }

    private void TickGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_paintGrid == null) return;
        EndPaint();
        e.Handled = true;
    }

    private void TickGrid_LostMouseCapture(object sender, MouseEventArgs e) { _paintGrid = null; _paintBefore.Clear(); }

    private void EndPaint()
    {
        var g = _paintGrid;
        _paintGrid = null;
        _paintBefore.Clear();
        g?.ReleaseMouseCapture();
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } r) return r;
        }
        return null;
    }

    // Right-click on Recommendations or Junk: tick or untick every highlighted row at once.
    private void TickMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not DataGrid { ContextMenu: { } menu } grid) return;
        var rows = grid.SelectedItems.OfType<SelectableRow>().ToList();
        string count = rows.Count > 1 ? $" ({rows.Count})" : "";
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is "tick") { item.Header = "Tick selected" + count; item.IsEnabled = rows.Any(r => !r.Selected); }
            else if (item.Tag is "untick") { item.Header = "Untick selected" + count; item.IsEnabled = rows.Any(r => r.Selected); }
        }
    }

    private void TickSelected_Click(object sender, RoutedEventArgs e) => SetTicks(sender, true);
    private void UntickSelected_Click(object sender, RoutedEventArgs e) => SetTicks(sender, false);

    private static void SetTicks(object sender, bool tick)
    {
        if ((sender as MenuItem)?.Parent is not ContextMenu { PlacementTarget: DataGrid grid }) return;
        foreach (var r in grid.SelectedItems.OfType<SelectableRow>().ToList()) r.Selected = tick;
    }

    // The tick buttons act only on the rows the Type and Risk filters show, so nothing hidden gets ticked.
    private IEnumerable<RecVm> ShownRecs() => _recView?.Cast<RecVm>().ToList() ?? (IEnumerable<RecVm>)_recs;

    private void SelectLowRisk_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in ShownRecs().Where(r => r.Rec.Risk == Risk.Low)) r.Selected = true;
    }

    private void SelectHighRisk_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in ShownRecs().Where(r => r.Rec.Risk == Risk.High)) r.Selected = true;
    }

    private void SelectAllRecs_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in ShownRecs()) r.Selected = true;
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


    private void RecOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecVm r) Reveal(r.Path, select: true);
    }

    private void RecShow_Click(object sender, RoutedEventArgs e)
    {
        if (RecGrid.SelectedItem is RecVm r) Reveal(r.Path, select: true);
    }

    private void RecCopyPath_Click(object sender, RoutedEventArgs e)
    {
        var paths = RecGrid.SelectedItems.OfType<RecVm>().Select(r => r.Path).ToList();
        CopyPaths(paths);
    }

    private void FileOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileVm f) Reveal(f.Path, select: true);
    }

    private void FilesCopyPath_Click(object sender, RoutedEventArgs e) =>
        CopyPaths(FilesGrid.SelectedItems.OfType<FileVm>().Select(f => f.Path).ToList());

    private void JunkOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (JunkGrid.SelectedItem is not JunkVm j) return;
        var root = j.Finding.Roots.FirstOrDefault();
        if (root == null)
        {
            StatusText.Text = j.Finding.Rule.Kind == JunkKind.RecycleBin
                ? "The Recycle Bin is on your desktop." : $"Nothing to open: \"{j.Name}\" wasn't found on this PC.";
            return;
        }
        Reveal(root, select: false);
        if (j.Finding.Roots.Count > 1) StatusText.Text = $"Opened the first of {j.Finding.Roots.Count} folders for \"{j.Name}\".";
    }

    // ---- Shared --------------------------------------------------------------------

    private void CopyPaths(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, paths));
            StatusText.Text = paths.Count == 1 ? "Path copied." : $"{paths.Count} paths copied.";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            StatusText.Text = "Couldn't copy: another app is using the clipboard. Try again.";
        }
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        // Text runs are not visuals; walk them through the logical tree instead.
        for (var x = d; x != null;
             x = x is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                 ? System.Windows.Media.VisualTreeHelper.GetParent(x)
                 : LogicalTreeHelper.GetParent(x))
            if (x is T t) return t;
        return null;
    }

    /// <summary>
    /// Opens File Explorer at a file (selected) or folder. If it is gone (moved to the vault,
    /// deleted elsewhere), opens the nearest folder that still exists instead of letting
    /// Explorer silently fall back to Documents.
    /// </summary>
    private void Reveal(string path, bool select)
    {
        try
        {
            // "This PC" (the all-drives view) has no real path.
            string args;
            if (path == DiskScanner.AllDrivesName) args = "shell:MyComputerFolder";
            else if (File.Exists(path) || Directory.Exists(path)) args = select ? $"/select,\"{path}\"" : $"\"{path}\"";
            else
            {
                var dir = Path.GetDirectoryName(path);
                while (dir != null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                if (dir == null) { StatusText.Text = $"{path} is no longer there."; return; }
                args = $"\"{dir}\"";
                StatusText.Text = $"{Path.GetFileName(path)} is no longer there; opened {dir}.";
            }
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            Dialog.Show(this, ex.Message, "Could not open File Explorer", MessageBoxButton.OK, MessageBoxImage.Error);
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
