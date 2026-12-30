using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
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
    private CancellationTokenSource? _cts;
    private List<JunkVm> _junk = new();
    private List<RecVm> _recs = new();
    private ICollectionView? _recView;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "Preview " + typeof(MainWindow).Assembly.GetName().Version?.ToString(3) + " · read-only";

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
    }

    private string SelectedRoot => DriveBox.SelectedItem as string ?? @"C:\";

    // ---- Navigation --------------------------------------------------------------

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageOverview == null) return; // fires during InitializeComponent
        PageOverview.Visibility = Vis(NavOverview);
        PageExplorer.Visibility = Vis(NavExplorer);
        PageJunk.Visibility = Vis(NavJunk);
        PageRecs.Visibility = Vis(NavRecs);
        PageSnapshots.Visibility = Vis(NavSnapshots);
    }

    private static Visibility Vis(RadioButton r) => r.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    // ---- Scanning ----------------------------------------------------------------

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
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
            var (scan, junk, recs, tips) = await Task.Run(() =>
            {
                var s = new DiskScanner().Scan(root, 1 << 20, progress, ct);
                progress.Phase = "Checking caches and temp files";
                var j = JunkScanner.Evaluate(JunkCatalog.Rules, ct);
                var r = new Recommender(new KnownLocations(), UsageSignals.Load())
                    .Build(s, status => progress.Phase = status, ct);
                return (s, j, r, Tips.Find(s));
            }, ct);

            ShowResults(scan, junk, recs, tips);
            StatusText.Text = $"Scanned {root} in {scan.Elapsed.TotalSeconds:0.0} s. Nothing was changed.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Scan failed: " + ex.Message;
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
    }

    private void ShowResults(ScanResult scan, List<JunkFinding> junk, List<Recommendation> recs, List<Tip> tips)
    {
        ShowDrive();

        var rootVm = new DirVm(scan.Root, scan.Root.Size) { IsExpanded = true };
        Tree.ItemsSource = new[] { rootVm };

        _junk = junk.OrderByDescending(j => j.Bytes).Select(j => new JunkVm(j)).ToList();
        JunkGrid.ItemsSource = _junk;
        JunkTotalText.Text = Fmt.Size(junk.Sum(j => j.Bytes));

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

        TipsList.ItemsSource = tips.Select(t => new TipVm(t)).ToList();
        NoTipsText.Visibility = tips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        ScanSummaryText.Text =
            $"{scan.Root.FullPath}: {scan.Root.Files:N0} files, {Fmt.Size(scan.Root.Size)}, scanned in {scan.Elapsed.TotalSeconds:0.0} s." +
            (scan.DeniedDirs > 0 ? $" {scan.DeniedDirs:N0} folders could not be read without administrator rights." : "");

        UpdateSelectionTotals();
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

    // ---- Explorer tree -------------------------------------------------------------

    private void Tree_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Double-click on a row with children toggles it; only open leaf rows.
        if (Tree.SelectedItem is DirVm d && !d.Children.Any()) Reveal(d.FullPath, select: false);
    }

    private void TreeOpen_Click(object sender, RoutedEventArgs e)
    {
        if (Tree.SelectedItem is DirVm d) Reveal(d.FullPath, select: false);
    }

    private static void Reveal(string path, bool select)
    {
        try
        {
            var args = select ? $"/select,\"{path}\"" : $"\"{path}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            MessageBox.Show(ex.Message, "Could not open File Explorer");
        }
    }

    // ---- Elevation -----------------------------------------------------------------

    private void Admin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The user said no to the UAC prompt.
        }
    }
}
