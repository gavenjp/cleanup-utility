using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CleanupUtility.Core;

namespace CleanupUtility.App;

/// <summary>
/// The Tools page: move files to a new PC, format a drive, write an ISO to a USB stick.
/// Copying files runs in this process. Erasing a drive runs in a separate, elevated copy of
/// Reclaimer (Windows asks for approval), which re-checks the drive before touching it and
/// reports back through a status file that this window polls.
/// </summary>
public partial class MainWindow
{
    private ObservableCollection<TransferFolderVm>? _exportFolders;
    private CancellationTokenSource? _transferCts;
    private TransferResult? _lastTransfer;
    private string? _lastTransferOpen;      // folder "Open folder" shows
    private string? _lastProgramsList;      // checklist "Open the programs checklist" shows
    private FoundTransfer? _importChoice;
    private string? _isoPath;
    private IsoInfo? _iso;
    private string? _jobPath;
    private bool _toolsReady;

    private bool ToolsBusy => _transferCts != null || _jobPath != null;

    private void ToolsShown()
    {
        if (!_toolsReady)
        {
            _toolsReady = true;
            Closing += Tools_Closing;
        }
        _ = RefreshEraseDrivesAsync();
    }

    private void Tools_Closing(object? sender, CancelEventArgs e)
    {
        if (_transferCts != null)
        {
            if (Dialog.Show(this, "Files are still being copied. Closing stops the copy; what was already copied stays and can still be loaded.",
                    "Stop copying and close?", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            { e.Cancel = true; return; }
            _transferCts.Cancel();
        }
        else if (_jobPath != null)
        {
            if (Dialog.Show(this, "A drive is still being written. It keeps going in the background and finishes on its own; don't unplug the drive until its light stops blinking.",
                    "Close Reclaimer anyway?", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                e.Cancel = true;
        }
    }

    // ---- Move to a new PC: copy off this PC ------------------------------------------------

    private void ExportOpen_Click(object sender, RoutedEventArgs e)
    {
        bool open = ExportPanel.Visibility != Visibility.Visible;
        ExportPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ImportPanel.Visibility = Visibility.Collapsed;
        if (!open) return;
        TransferResultPanel.Visibility = Visibility.Collapsed;

        if (_exportFolders == null)
        {
            _exportFolders = new ObservableCollection<TransferFolderVm>();
            foreach (var f in Transfer.DefaultFolders()) AddExportFolder(f);
            ExportFolders.ItemsSource = _exportFolders;
        }
        RefreshExportDestinations();
    }

    private void AddExportFolder(SourceFolder f)
    {
        var vm = new TransferFolderVm(f);
        vm.Changed += UpdateExportCheck;
        _exportFolders!.Add(vm);
        _ = Task.Run(() => Transfer.Measure(f.Path, CancellationToken.None))
            .ContinueWith(t => { if (t.IsCompletedSuccessfully) vm.SetMeasure(t.Result); }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ExportAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder to copy to the new PC", Multiselect = true };
        if (dlg.ShowDialog(this) != true || _exportFolders is not { } list) return;
        foreach (var path in dlg.FolderNames)
        {
            if (list.Any(f => KnownLocations.IsUnder(path, f.Path)))
            {
                Dialog.Show(this, $"{path} is already being copied as part of another folder on the list.", "Already included",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }
            // A new folder that holds ones already listed replaces them.
            foreach (var inner in list.Where(f => KnownLocations.IsUnder(f.Path, path)).ToList()) list.Remove(inner);
            AddExportFolder(Transfer.Custom(path, list.Select(f => f.Source)));
        }
        UpdateExportCheck();
    }

    private void ExportRemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TransferFolderVm vm) _exportFolders?.Remove(vm);
        UpdateExportCheck();
    }

    private void RefreshExportDestinations()
    {
        var previous = (ExportDest.SelectedItem as TransferDestVm)?.Root;
        var windows = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        var items = new List<TransferDestVm>();
        foreach (var d in Drives.Usable())
        {
            var root = d.RootDirectory.FullName;
            if (string.Equals(root, windows, StringComparison.OrdinalIgnoreCase)) continue; // the copy has to leave this PC
            string label, fs;
            long free;
            try { label = d.VolumeLabel; fs = d.DriveFormat; free = d.AvailableFreeSpace; }
            catch (IOException) { continue; }
            var kind = d.DriveType == DriveType.Removable ? "USB" : "drive";
            items.Add(new TransferDestVm(root,
                $"{root.TrimEnd('\\')}  {(string.IsNullOrWhiteSpace(label) ? kind : label)}  ({Fmt.Size(free)} free, {fs})"));
        }
        if (ExportDest.ItemsSource is IEnumerable<TransferDestVm> old)
            items.AddRange(old.Where(o => o.Root.Length > 3 && Directory.Exists(o.Root))); // chosen folders stay
        ExportDest.ItemsSource = items;
        ExportDest.SelectedItem = items.FirstOrDefault(i => i.Root == previous) ?? items.FirstOrDefault();
        UpdateExportCheck();
    }

    private void ExportChoose_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where to put the copy" };
        if (dlg.ShowDialog(this) != true) return;
        var items = (ExportDest.ItemsSource as List<TransferDestVm>) ?? new List<TransferDestVm>();
        var vm = items.FirstOrDefault(i => string.Equals(i.Root, dlg.FolderName, StringComparison.OrdinalIgnoreCase))
                 ?? new TransferDestVm(dlg.FolderName, dlg.FolderName);
        if (!items.Contains(vm)) items.Add(vm);
        ExportDest.ItemsSource = null;
        ExportDest.ItemsSource = items;
        ExportDest.SelectedItem = vm;
    }

    private void ExportDest_Changed(object sender, SelectionChangedEventArgs e) => UpdateExportCheck();

    private void UpdateExportCheck()
    {
        if (_exportFolders == null) return;
        var chosen = _exportFolders.Where(f => f.Include).ToList();
        var dest = ExportDest.SelectedItem as TransferDestVm;
        string? why = chosen.Count == 0 ? "Tick at least one folder to copy."
            : dest == null ? "Plug in a USB stick or external drive, or choose a folder to copy to."
            : Transfer.WhyNotDestination(dest.Root, chosen.Select(c => c.Source));
        long total = chosen.Where(c => c.Bytes > 0).Sum(c => c.Bytes);
        bool measuring = chosen.Any(c => c.Bytes < 0);
        string note = "";
        if (why == null && dest != null)
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dest.Root))!);
                if (!measuring && drive.AvailableFreeSpace < total + (64L << 20))
                    why = $"Not enough room: {Fmt.Size(total)} to copy and {drive.Name.TrimEnd('\\')} has {Fmt.Size(drive.AvailableFreeSpace)} free.";
                else
                {
                    note = measuring ? "Still measuring the folders…" : $"{Fmt.Size(total)} to copy; {Fmt.Size(drive.AvailableFreeSpace)} free there.";
                    if (drive.DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
                        note += " This drive is FAT32, which can't hold single files over 4 GB; any such files are skipped and listed.";
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException) { why = "That drive isn't ready."; }
        }
        ExportCheckText.Text = why ?? note;
        ExportCheckText.SetResourceReference(TextBlock.ForegroundProperty, why != null ? "Warn" : "Sub");
        ExportStartButton.IsEnabled = why == null && !ToolsBusy;
    }

    private async void ExportStart_Click(object sender, RoutedEventArgs e)
    {
        if (ToolsBusy || _exportFolders == null || ExportDest.SelectedItem is not TransferDestVm dest) return;
        var sources = _exportFolders.Where(f => f.Include).Select(f => f.Source).ToList();
        if (sources.Count == 0) return;

        var progress = new TransferProgress();
        var result = await RunTransferAsync("Copying", progress, ct => Transfer.Export(sources, dest.Root, progress, ct));
        if (result == null) return;
        _lastTransferOpen = result.Folder;
        _lastProgramsList = string.IsNullOrEmpty(result.Folder) ? null : Path.Combine(result.Folder, Transfer.ProgramsFileName);
        var text = string.IsNullOrEmpty(result.Folder)
            ? (result.Cancelled ? "Stopped before anything was copied." : result.Problems.FirstOrDefault() ?? "Nothing was copied.")
            : $"{(result.Cancelled ? "Stopped. Copied" : "Done. Copied")} {result.Copied:N0} files ({Fmt.Size(result.CopiedBytes)}) to {result.Folder}." +
              (result.Problems.Count > 0 ? $" {result.Problems.Count:N0} couldn't be copied." : "") +
              (result.CloudOnly > 0 ? $" {result.CloudOnly:N0} online-only OneDrive files were left out (they're in your OneDrive already)." : "") +
              "\n\nOn the new PC: plug the drive in, open Reclaimer, go to Tools and choose \"Load files onto this PC\". The programs checklist is in the same folder.";
        ShowTransferResult(text, result);
        RefreshExportDestinations();
    }

    // ---- Move to a new PC: load onto this PC ------------------------------------------------

    private void ImportOpen_Click(object sender, RoutedEventArgs e)
    {
        bool open = ImportPanel.Visibility != Visibility.Visible;
        ImportPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ExportPanel.Visibility = Visibility.Collapsed;
        if (!open) return;
        TransferResultPanel.Visibility = Visibility.Collapsed;
        _ = FindTransfersAsync(null);
    }

    private void ImportRefresh_Click(object sender, RoutedEventArgs e) => _ = FindTransfersAsync(null);

    private async Task FindTransfersAsync(FoundTransfer? select)
    {
        ImportNoneText.Text = "Looking on the drives…";
        ImportNoneText.Visibility = Visibility.Visible;
        List<FoundTransfer> found;
        try { found = await Task.Run(Transfer.FindOnDrives); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ImportNoneText.Text = "Couldn't look on the drives: " + ex.Message;
            return;
        }
        if (select != null && !found.Any(f => string.Equals(f.Folder, select.Folder, StringComparison.OrdinalIgnoreCase))) found.Insert(0, select);
        var items = found.Select(f => new ComboBoxItem { Content = f.Describe(), Tag = f }).ToList();
        ImportPick.ItemsSource = items;
        ImportPick.SelectedItem = items.FirstOrDefault(i => select != null && ((FoundTransfer)i.Tag).Folder == select.Folder) ?? items.FirstOrDefault();
        if (items.Count == 0)
        {
            ImportNoneText.Text = "No transfer found. Plug in the drive you copied to, or choose its folder.";
            ImportDetails.Visibility = Visibility.Collapsed;
        }
    }

    private void ImportChoose_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the \"Reclaimer transfer\" folder" };
        if (dlg.ShowDialog(this) != true) return;
        var m = Transfer.ReadManifest(dlg.FolderName);
        if (m == null)
        {
            Dialog.Show(this, $"{dlg.FolderName} isn't a Reclaimer transfer. Pick the folder named \"Reclaimer transfer - …\" (it holds a file called {Transfer.ManifestName}).",
                "Not a transfer folder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _ = FindTransfersAsync(new FoundTransfer(dlg.FolderName, m));
    }

    private void ImportPick_Changed(object sender, SelectionChangedEventArgs e)
    {
        _importChoice = (ImportPick.SelectedItem as ComboBoxItem)?.Tag as FoundTransfer;
        if (_importChoice == null) { ImportDetails.Visibility = Visibility.Collapsed; return; }
        var m = _importChoice.Manifest;
        ImportMap.ItemsSource = m.Folders.Select(f => new ImportMapVm(f.Name, $"{f.Files:N0} files, {Fmt.Size(f.Bytes)}", "→ " + Transfer.DefaultTarget(f, m))).ToList();
        ImportDetails.Visibility = Visibility.Visible;
        ImportProgramsButton.IsEnabled = File.Exists(Path.Combine(_importChoice.Folder, Transfer.ProgramsFileName));

        // Room check, per drive the files land on.
        string? why = null;
        foreach (var g in m.Folders.Select((f, i) => (f, target: Transfer.DefaultTarget(f, m))).GroupBy(x => Path.GetPathRoot(x.target)))
        {
            try
            {
                var free = new DriveInfo(g.Key!).AvailableFreeSpace;
                long need = g.Sum(x => x.f.Bytes);
                if (free < need + (256L << 20)) why = $"Not enough room on {g.Key!.TrimEnd('\\')}: {Fmt.Size(need)} to load, {Fmt.Size(free)} free.";
            }
            catch (Exception ex) when (ex is IOException or ArgumentException) { }
        }
        ImportNoneText.Text = why ?? (m.Complete ? "" : "This copy was stopped before it finished; only what was copied will be loaded.");
        ImportNoneText.Visibility = string.IsNullOrEmpty(ImportNoneText.Text) ? Visibility.Collapsed : Visibility.Visible;
        ImportStartButton.IsEnabled = why == null && !ToolsBusy;
    }

    private void ImportPrograms_Click(object sender, RoutedEventArgs e)
    {
        if (_importChoice != null) OpenText(Path.Combine(_importChoice.Folder, Transfer.ProgramsFileName));
    }

    private async void ImportStart_Click(object sender, RoutedEventArgs e)
    {
        if (ToolsBusy || _importChoice is not { } choice) return;
        var progress = new TransferProgress();
        var m = choice.Manifest;
        var result = await RunTransferAsync("Loading", progress, ct => Transfer.Import(choice.Folder, m, f => Transfer.DefaultTarget(f, m), progress, ct));
        if (result == null) return;
        var first = m.Folders.Count > 0 ? Transfer.DefaultTarget(m.Folders[0], m) : null;
        _lastTransferOpen = m.Folders.Count == 1 ? first : new KnownLocations().Profile;
        _lastProgramsList = Path.Combine(choice.Folder, Transfer.ProgramsFileName);
        var text = $"{(result.Cancelled ? "Stopped. Loaded" : "Done. Loaded")} {result.Copied:N0} files ({Fmt.Size(result.CopiedBytes)}) from {m.Computer}." +
                   (result.AlreadyThere > 0 ? $" {result.AlreadyThere:N0} were already here." : "") +
                   (result.KeptBoth > 0 ? $" {result.KeptBoth:N0} had the same name as a different file here; both were kept (the new ones say \"from {m.Computer}\")." : "") +
                   (result.Problems.Count > 0 ? $" {result.Problems.Count:N0} couldn't be loaded." : "") +
                   "\n\nEvery file was checked against the copy made on the old PC. The transfer drive is left as it was, so you can delete it from there when you're happy.";
        ShowTransferResult(text, result);
    }

    // ---- Shared transfer progress -------------------------------------------------------------

    private async Task<TransferResult?> RunTransferAsync(string verb, TransferProgress progress, Func<CancellationToken, TransferResult> work)
    {
        _transferCts = new CancellationTokenSource();
        TransferResultPanel.Visibility = Visibility.Collapsed;
        TransferProgressPanel.Visibility = Visibility.Visible;
        TransferStopButton.IsEnabled = true;
        SetToolsEnabled();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            TransferBar.Value = progress.BytesTotal > 0 ? 100.0 * progress.BytesDone / progress.BytesTotal : 0;
            TransferStatus.Text = progress.FilesTotal == 0 ? "Getting ready…"
                : $"{verb} {progress.FilesDone:N0} of {progress.FilesTotal:N0} files ({Fmt.Size(progress.BytesDone)} of {Fmt.Size(progress.BytesTotal)})   {progress.Current}";
        };
        timer.Start();
        try
        {
            var ct = _transferCts.Token;
            return await Task.Run(() => work(ct));
        }
        catch (Exception ex)
        {
            Dialog.Show(this, ex.Message, "The transfer stopped", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
        finally
        {
            timer.Stop();
            _transferCts.Dispose();
            _transferCts = null;
            TransferProgressPanel.Visibility = Visibility.Collapsed;
            SetToolsEnabled();
        }
    }

    private void TransferStop_Click(object sender, RoutedEventArgs e)
    {
        _transferCts?.Cancel();
        TransferStopButton.IsEnabled = false;
        TransferStatus.Text = "Stopping…";
    }

    private void ShowTransferResult(string text, TransferResult result)
    {
        _lastTransfer = result;
        TransferResultText.Text = text;
        TransferResultPanel.Visibility = Visibility.Visible;
        TransferOpenButton.Visibility = _lastTransferOpen != null && Directory.Exists(_lastTransferOpen) ? Visibility.Visible : Visibility.Collapsed;
        TransferListButton.Visibility = _lastProgramsList != null && File.Exists(_lastProgramsList) ? Visibility.Visible : Visibility.Collapsed;
        TransferSkippedButton.Visibility = result.Problems.Count > 0 && !string.IsNullOrEmpty(result.Folder) ? Visibility.Visible : Visibility.Collapsed;
        TransferResultPanel.BringIntoView();
    }

    private void TransferOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_lastTransferOpen != null) Reveal(_lastTransferOpen, select: false);
    }

    private void TransferList_Click(object sender, RoutedEventArgs e)
    {
        if (_lastProgramsList != null) OpenText(_lastProgramsList);
    }

    private void TransferSkipped_Click(object sender, RoutedEventArgs e)
    {
        if (_lastTransfer == null) return;
        var lines = _lastTransfer.Problems.Take(60).ToList();
        var more = _lastTransfer.Problems.Count - lines.Count;
        Dialog.Show(this, string.Join("\n", lines) + (more > 0 ? $"\n\n…and {more:N0} more (all listed in the activity log)." : ""),
            "Files that weren't copied", MessageBoxButton.OK, MessageBoxImage.Information);
        if (more > 0) foreach (var p in _lastTransfer.Problems) ActivityLog.Write("Transfer skipped: " + p);
    }

    private void OpenText(string path)
    {
        if (!File.Exists(path)) { Dialog.Show(this, $"{path} isn't there any more.", "Not found", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void SetToolsEnabled()
    {
        bool busy = ToolsBusy;
        ExportOpenButton.IsEnabled = ImportOpenButton.IsEnabled = !busy;
        FormatButton.IsEnabled = !busy && (FormatDrive.SelectedItem as EraseVm)?.Allowed == true;
        UpdateIsoCheck();
        UpdateExportCheck();
        if (_importChoice != null) ImportStartButton.IsEnabled = !busy;
    }

    // ---- Format a drive / write an ISO -----------------------------------------------------------

    private void EraseRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshEraseDrivesAsync();

    private async Task RefreshEraseDrivesAsync()
    {
        List<EraseCandidate> list;
        try { list = await Task.Run(RemovableDisks.List); }
        catch (Exception ex)
        {
            FormatDrive.ItemsSource = IsoDrive.ItemsSource = null;
            FormatInfo.Text = IsoCheckText.Text = "Couldn't list the drives: " + ex.Message;
            FormatButton.IsEnabled = IsoButton.IsEnabled = false;
            return;
        }
        void Fill(ComboBox box)
        {
            var previous = (box.SelectedItem as EraseVm)?.Drive.Root;
            var items = list.Select(c => new EraseVm(c)).ToList();
            box.ItemsSource = items;
            box.SelectedItem = items.FirstOrDefault(i => i.Allowed && i.Drive.Root == previous) ?? items.FirstOrDefault(i => i.Allowed);
        }
        Fill(FormatDrive);
        Fill(IsoDrive);
        UpdateFormatInfo();
        UpdateIsoCheck();
    }

    private static string NoDrivesText(List<EraseVm>? items) =>
        items == null || items.Count == 0
            ? "No USB sticks, SD cards or external drives are plugged in. Plug one in and press the refresh button."
            : "None of the plugged-in drives can be erased here: " + string.Join("; ", items.Select(i => $"{i.Drive.Letter} {i.Drive.WhyNot}")) + ".";

    private void FormatDrive_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FormatDrive.SelectedItem is EraseVm vm)
        {
            var fss = DriveJobs.FileSystemsFor(vm.Drive.VolumeSize > 0 ? vm.Drive.VolumeSize : vm.Drive.DiskSize);
            FormatFs.ItemsSource = fss;
            FormatFs.SelectedItem = fss.FirstOrDefault(f => f.Equals(vm.Drive.FileSystem, StringComparison.OrdinalIgnoreCase)) ?? "exFAT";
            FormatLabel.Text = vm.Drive.Label;
        }
        UpdateFormatInfo();
    }

    private void FormatFs_Changed(object sender, SelectionChangedEventArgs e)
    {
        FormatFsNote.Text = (FormatFs.SelectedItem as string) switch
        {
            "exFAT" => "Works on Windows, Mac, TVs and cameras; no file size limit",
            "FAT32" => "Works on almost anything; single files up to 4 GB",
            "NTFS" => "Best for Windows-only drives; Mac can only read it",
            _ => "",
        };
    }

    private void UpdateFormatInfo()
    {
        var vm = FormatDrive.SelectedItem as EraseVm;
        if (vm == null)
            FormatInfo.Text = NoDrivesText(FormatDrive.ItemsSource as List<EraseVm>);
        else
            FormatInfo.Text = vm.Drive.VolumeSize > 0
                ? $"{vm.Drive.Letter} has {Fmt.Size(vm.Drive.UsedBytes)} on it, all of which will be erased."
                : $"{vm.Drive.Letter} isn't set up yet (Windows can't read it). Formatting makes it usable.";
        FormatButton.IsEnabled = vm?.Allowed == true && !ToolsBusy;
    }

    private void Format_Click(object sender, RoutedEventArgs e)
    {
        if (ToolsBusy || FormatDrive.SelectedItem is not EraseVm { Allowed: true } vm || FormatFs.SelectedItem is not string fs) return;
        var d = vm.Drive;
        var label = DriveJobs.CleanLabel(FormatLabel.Text, fs);
        var text = $"Everything on {d.Describe()} will be erased" +
                   (d.UsedBytes > 0 ? $", including {Fmt.Size(d.UsedBytes)} of files" : "") +
                   ". This can't be undone.\n\n" +
                   $"It will be set up as {fs}" + (label.Length > 0 ? $" and named \"{label}\"." : ".");
        if (!Dialog.ConfirmTyped(this, text, $"Format {d.Letter}?", d.Letter.TrimEnd(':'), "Format")) return;
        StartDriveJob(new DriveJob
        {
            Kind = DriveJobKind.Format, Root = d.Root, DiskNumber = d.DiskNumber, DiskSize = d.DiskSize, FileSystem = fs, Label = label,
        }, FormatJobPanel, FormatJobText, FormatJobBar, null, $"Formatted {d.Letter} as {fs}.");
    }

    private async void IsoChoose_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose an ISO disc image", Filter = "ISO disc images (*.iso)|*.iso|All files (*.*)|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        var path = dlg.FileName;
        IsoName.Text = "Reading…";
        try
        {
            var info = await Task.Run(() => IsoInfo.Inspect(path));
            _isoPath = path;
            _iso = info;
            IsoName.Text = $"{Path.GetFileName(path)}  ({Fmt.Size(info.Size)})";
            IsoName.ToolTip = path;
            IsoInfoText.Text = info.Explain();
            IsoInfoText.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _isoPath = null;
            _iso = null;
            IsoName.Text = "None chosen";
            Dialog.Show(this, ex.Message, "Couldn't read that file", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        UpdateIsoCheck();
    }

    private void IsoDrive_Changed(object sender, SelectionChangedEventArgs e) => UpdateIsoCheck();

    /// <summary>Why the ISO can't go on the chosen stick, or null.</summary>
    private string? IsoProblem(out EraseVm? vm)
    {
        vm = IsoDrive.SelectedItem as EraseVm;
        if (_iso == null || _isoPath == null) return "Choose an ISO file first.";
        if (!_iso.IsIso) return "That file isn't an ISO disc image.";
        if (vm == null) return NoDrivesText(IsoDrive.ItemsSource as List<EraseVm>);
        if (!vm.Allowed) return vm.Drive.WhyNot;
        if (_iso.Size > vm.Drive.DiskSize) return $"The ISO ({Fmt.Size(_iso.Size)}) is bigger than {vm.Drive.Letter} ({Fmt.Size(vm.Drive.DiskSize)}).";
        if (DriveJobs.WhyNotIso(_isoPath, vm.Drive.DiskNumber) is { } why) return char.ToUpper(why[0]) + why[1..] + ".";
        return null;
    }

    private void UpdateIsoCheck()
    {
        if (IsoButton == null) return;
        var why = IsoProblem(out var vm);
        if (why == null && vm != null)
        {
            var others = vm.Drive.SiblingLetters.Count > 0 ? $" (and {string.Join(", ", vm.Drive.SiblingLetters)}, which is on the same stick)" : "";
            IsoCheckText.Text = $"Everything on {vm.Drive.Letter}{others} will be erased.";
            IsoCheckText.SetResourceReference(TextBlock.ForegroundProperty, "Sub");
        }
        else
        {
            IsoCheckText.Text = why ?? "";
            IsoCheckText.SetResourceReference(TextBlock.ForegroundProperty, _iso == null ? "Sub" : "Warn");
        }
        IsoButton.IsEnabled = why == null && !ToolsBusy;
    }

    private void IsoWrite_Click(object sender, RoutedEventArgs e)
    {
        if (ToolsBusy || IsoProblem(out var vm) != null || vm == null || _iso == null || _isoPath == null) return;
        var d = vm.Drive;
        var others = d.SiblingLetters.Count > 0 ? $" This also erases {string.Join(", ", d.SiblingLetters)}, which is on the same stick." : "";
        var text = $"Everything on {d.Describe()} will be erased" +
                   (d.UsedBytes > 0 ? $", including {Fmt.Size(d.UsedBytes)} of files" : "") + $". This can't be undone.{others}\n\n" +
                   $"Then {Path.GetFileName(_isoPath)} is put on it. {(_iso.IsHybrid ? "It is written as is and read back to check it." : "Its files are copied to a FAT32 stick.")}" +
                   " This takes a few minutes; don't unplug the stick until it says it's done.";
        if (!Dialog.ConfirmTyped(this, text, $"Erase {d.Letter} and write the ISO?", d.Letter.TrimEnd(':'), "Erase and write")) return;
        var label = DriveJobs.CleanLabel(string.IsNullOrWhiteSpace(_iso.VolumeName) ? "BOOTUSB" : _iso.VolumeName, "FAT32");
        StartDriveJob(new DriveJob
        {
            Kind = _iso.Method, Root = d.Root, DiskNumber = d.DiskNumber, DiskSize = d.DiskSize, IsoPath = _isoPath, Label = label,
        }, IsoJobPanel, IsoJobText, IsoJobBar, IsoStopButton, $"{Path.GetFileName(_isoPath)} is on the stick. You can start a PC from it now.");
    }

    private void IsoStop_Click(object sender, RoutedEventArgs e)
    {
        if (_jobPath == null) return;
        if (Dialog.Show(this, "Stopping part way leaves the stick unusable until it is formatted again.", "Stop writing?",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { File.WriteAllText(DriveJobs.CancelPath(_jobPath), "stop"); } catch (IOException) { }
        IsoStopButton.IsEnabled = false;
        IsoJobText.Text = "Stopping…";
    }

    // ---- The elevated helper -------------------------------------------------------------------

    private void StartDriveJob(DriveJob job, FrameworkElement panel, TextBlock text, ProgressBar bar, Button? stop, string doneText)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Reclaimer-jobs");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        DriveJobs.Save(path, job);

        Process? helper;
        try
        {
            helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--drive-job \"{path}\"") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex)
        {
            CleanupJob(path);
            panel.Visibility = Visibility.Visible;
            bar.Visibility = Visibility.Collapsed;
            text.ClearValue(TextBlock.ForegroundProperty);
            text.Text = ex.NativeErrorCode == 1223 ? "Nothing was changed: administrator approval was declined." : "Nothing was changed: " + ex.Message;
            return;
        }

        _jobPath = path;
        panel.Visibility = Visibility.Visible;
        bar.Visibility = Visibility.Visible;
        bar.Value = 0;
        text.Text = "Waiting for Windows…";
        if (stop != null) { stop.Visibility = Visibility.Visible; stop.IsEnabled = true; }
        SetToolsEnabled();
        ActivityLog.Write($"Tools: started {job.Kind} on {job.Root.TrimEnd('\\')} (disk {job.DiskNumber}).");

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            DriveJobStatus? status = null;
            try { if (File.Exists(DriveJobs.StatusPath(path))) status = DriveJobs.Load<DriveJobStatus>(DriveJobs.StatusPath(path)); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            bool gone = helper == null || helper.HasExited;
            if (status is { Done: false })
            {
                bar.Value = status.Percent;
                if (!(stop is { IsEnabled: false })) text.Text = status.Message + "…";
            }
            if (status?.Done != true && !gone) return;

            timer.Stop();
            foreach (var line in status?.Log ?? new List<string>()) ActivityLog.Write("Tools: " + line);
            bar.Visibility = Visibility.Collapsed;
            if (stop != null) stop.Visibility = Visibility.Collapsed;
            if (status?.Done == true && status.Ok)
            {
                text.Text = doneText;
                text.SetResourceReference(TextBlock.ForegroundProperty, "Good");
            }
            else
            {
                text.Text = status?.Error ?? "The helper stopped before finishing. If the drive no longer works, format it.";
                text.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
                if (status?.Error == null) ActivityLog.Write($"Tools: the {job.Kind} helper on {job.Root.TrimEnd('\\')} stopped without reporting.");
            }
            helper?.Dispose();
            CleanupJob(path);
            _jobPath = null;
            SetToolsEnabled();
            RefreshDrives();
            _ = RefreshEraseDrivesAsync();
        };
        text.ClearValue(TextBlock.ForegroundProperty);
        timer.Start();
    }

    private static void CleanupJob(string path)
    {
        foreach (var f in new[] { path, DriveJobs.StatusPath(path), DriveJobs.CancelPath(path), DriveJobs.StatusPath(path) + ".tmp" })
            try { if (File.Exists(f)) File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
