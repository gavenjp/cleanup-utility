using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CleanupUtility.Core;

namespace CleanupUtility.App;

public partial class MainWindow
{
    private List<Snapshot> _lastSnapshots = new();
    private List<DriveToggleVm> _autoDrives = new();

    // ---- Cleaning junk -------------------------------------------------------------

    private void CleanJunkNow_Click(object sender, RoutedEventArgs e)
    {
        // One click: everything except the Recycle Bin, which is permanent.
        var rules = _junk.Where(j => j.SizeBytes > 0 && !j.Finding.NeedsElevation && !j.BlockedWithoutAdmin && j.Finding.Rule.Kind != JunkKind.RecycleBin)
            .Select(j => j.Finding.Rule).ToList();
        _ = CleanJunkAsync(rules);
    }

    private void CleanJunk_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _junk.Where(j => j.Selected).Select(j => j.Finding.Rule).ToList();
        if (chosen.Count == 0) return;
        if (chosen.Any(r => r.Kind == JunkKind.RecycleBin) &&
            Dialog.Show(this, "Emptying the Recycle Bin is permanent and cannot be undone. Continue?",
                "Empty the Recycle Bin", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        _ = CleanJunkAsync(chosen);
    }

    private async Task CleanJunkAsync(List<JunkRule> rules)
    {
        if (rules.Count == 0 || _cts != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        int keep = _settings.JunkKeepDays;
        var drives = _junkDrives; // only the drives you scanned
        try
        {
            var outcome = await Task.Run(() => Cleaner.CleanJunk(rules, keep, SnapshotKind.Junk,
                s => Dispatcher.BeginInvoke(() => StatusText.Text = s), ct, drives));
            ShowBanner(outcome);
            var junk = await Task.Run(() => JunkScanner.Evaluate(JunkCatalog.Rules, CancellationToken.None, drives));
            ShowJunk(junk);
            StatusText.Text = "Junk cleaned.";
        }
        catch (OperationCanceledException) { StatusText.Text = "Cleaning stopped. Anything already moved is in Snapshots."; }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
            ShowDrive();
            RefreshSnapshots();
            UpdateSelectionTotals();
        }
    }

    // ---- Removing files and folders --------------------------------------------------

    private void RemoveRecs_Click(object sender, RoutedEventArgs e)
    {
        var chosen = _recs.Where(r => r.Selected).ToList();
        if (chosen.Count == 0)
        {
            Dialog.Show(this, "Tick the items you want to remove first, or use \"Tick all low-risk\".", "Nothing ticked");
            return;
        }
        int high = chosen.Count(r => r.Rec.Risk == Risk.High);
        string? warning = high == 0 ? null
            : $"{(high == chosen.Count ? (high == 1 ? "This is" : "All of these are") : $"{high:N0} of these {(high == 1 ? "is" : "are")}")} high risk: " +
              "videos, or files in a cloud-synced folder (removing those also removes the cloud copy). Make sure you don't need them.";
        RemoveWithConfirm(chosen.Select(r => new RemovalTarget(r.Path, r.Rec.IsFolder, r.SizeBytes, r.Why)).ToList(), warning);
    }

    private bool _checkingRemoval;

    private async void RemoveWithConfirm(IReadOnlyList<RemovalTarget> targets, string? warning = null)
    {
        if (_cts != null || _checkingRemoval || targets.Count == 0) return;
        // Off the UI thread: checking a leftover AppData folder looks through everything in it.
        _checkingRemoval = true;
        (RemovalTarget Target, string Why)? blocked;
        try
        {
            blocked = await Task.Run(() =>
            {
                foreach (var t in targets)
                    if (Safety.WhyNot(t.Path, t.IsFolder, _loc) is { } w) return ((RemovalTarget, string)?)(t, w);
                return null;
            });
        }
        finally { _checkingRemoval = false; }
        if (blocked is { } b)
        {
            Dialog.Show(this, $"{b.Target.Path}\n\nThis can't be removed: it is {b.Why}.", "Protected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_cts != null) return;
        long total = targets.Sum(t => t.Size);
        int keep = Math.Max(1, _settings.RemovedKeepDays);
        var what = targets.Count == 1 ? Path.GetFileName(targets[0].Path) : $"{targets.Count} items";
        var msg = $"Move {what}{(total > 0 ? $" ({Fmt.Size(total)})" : "")} to the undo vault?\n\n" +
                  $"You can restore {(targets.Count == 1 ? "it" : "them")} from Snapshots for {keep} days. After that {(targets.Count == 1 ? "it is" : "they are")} deleted for good."
                  + (warning == null ? "" : "\n\n" + warning);
        if (Dialog.Show(this, msg, "Remove to vault", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        _ = RemoveAsync(targets, keep);
    }

    private async Task RemoveAsync(IReadOnlyList<RemovalTarget> targets, int keep)
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        SetBusy(true);
        try
        {
            var title = targets.Count == 1 ? "Removed " + Path.GetFileName(targets[0].Path) : $"Removed {targets.Count} items";
            var outcome = await Task.Run(() => Cleaner.Remove(targets, keep, SnapshotKind.Removal, title, _loc,
                s => Dispatcher.BeginInvoke(() => StatusText.Text = s), ct));
            ShowBanner(outcome);

            var gone = new HashSet<string>(outcome.Snapshot.Items.Select(i => i.OriginalPath), StringComparer.OrdinalIgnoreCase);
            ShowRecs(_recs.Select(r => r.Rec).Where(r => !gone.Contains(r.Path)).ToList());
            _filesBySize.RemoveAll(f => gone.Contains(f.FullPath));
            ApplyFileSearch();
            StatusText.Text = "Done. Sizes in Space Explorer update on the next scan.";
            if (outcome.Problems.Count > 0)
                Dialog.Show(this, string.Join("\n", outcome.Problems.Take(15)), "Some items were skipped");
        }
        catch (OperationCanceledException) { StatusText.Text = "Stopped. Anything already moved is in Snapshots."; }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
            ShowDrive();
            RefreshSnapshots();
            UpdateSelectionTotals();
        }
    }

    // ---- Undo banner -------------------------------------------------------------------

    private void ShowBanner(CleanOutcome outcome) =>
        ShowBanner(outcome.Done == 0 ? "Nothing needed cleaning (files in use or changed recently were left alone)." : outcome.Summary(),
            outcome.Snapshot.Items.Count > 0 ? new[] { outcome.Snapshot } : Array.Empty<Snapshot>());

    /// <summary>One cleanup can make more than one snapshot (Auto Clean: junk, then leftovers); Undo restores them all.</summary>
    private void ShowBanner(string text, IReadOnlyList<Snapshot> snapshots)
    {
        _lastSnapshots = snapshots.ToList();
        BannerText.Text = text;
        UndoButton.Visibility = _lastSnapshots.Any(s => s.CanRestore) ? Visibility.Visible : Visibility.Collapsed;
        Banner.Visibility = Visibility.Visible;
    }

    private void BannerDismiss_Click(object sender, RoutedEventArgs e) => Banner.Visibility = Visibility.Collapsed;

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSnapshots.Count == 0) return;
        var saved = SnapshotStore.LoadAll();
        foreach (var last in _lastSnapshots)
        {
            var snap = saved.FirstOrDefault(s => s.Id == last.Id) ?? last;
            if (snap.CanRestore) await RestoreAsync(snap);
        }
        Banner.Visibility = Visibility.Collapsed;
    }

    // ---- Snapshots ------------------------------------------------------------------------

    private void RefreshSnapshots()
    {
        // Keep open drop-downs and the selected row open across a refresh (e.g. after restoring one item).
        var old = SnapshotsGrid.ItemsSource as List<SnapshotVm>;
        var open = old?.Where(v => v.IsExpanded).Select(v => v.Snap.Id).ToHashSet() ?? new HashSet<string>();
        var selectedId = (SnapshotsGrid.SelectedItem as SnapshotVm)?.Snap.Id;

        var all = SnapshotStore.LoadAll();
        var vms = all.Select(s => new SnapshotVm(s) { IsExpanded = open.Contains(s.Id) }).ToList();
        SnapshotsGrid.ItemsSource = vms;
        SnapshotsGrid.SelectedItem = vms.FirstOrDefault(v => v.Snap.Id == selectedId);
        var live = all.Where(s => !s.Purged).ToList();
        long held = live.Sum(s => s.HeldInVault);
        VaultSizeText.Text = Fmt.Size(held);
        VaultDetailText.Text = live.Count == 0
            ? "Cleaned items wait here, compressed, until their keep period ends."
            : $"{live.Count} cleanups can be undone. The oldest expires {live.Min(s => s.PurgeAfterUtc).ToLocalTime():MMM d}.";
        SnapshotsSubText.Text = "Every cleanup, yours and Auto Clean's. Open one (the arrow, or double-click) to see what it removed " +
                                $"and put back single files or folders where they were. The vault holds {Fmt.Size(held)}.";
    }

    private async void RestoreSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (SnapshotsGrid.SelectedItem is not SnapshotVm vm) return;
        if (!vm.Snap.CanRestore)
        {
            Dialog.Show(this, "This cleanup has nothing left to restore.", "Restore");
            return;
        }
        await RestoreAsync(vm.Snap);
    }

    /// <summary>Double-click a cleanup to open or close its drop-down (clicks inside the drop-down don't count).</summary>
    private void SnapshotsGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject src) return;
        if (FindParent<System.Windows.Controls.Primitives.DataGridDetailsPresenter>(src) != null ||
            FindParent<System.Windows.Controls.Primitives.ButtonBase>(src) != null) return;
        if (FindParent<DataGridRow>(src)?.Item is SnapshotVm vm) vm.IsExpanded = !vm.IsExpanded;
    }

    private void SnapExpand_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SnapshotVm vm) return;
        SnapshotsGrid.SelectedItem = vm;
        vm.IsExpanded = !vm.IsExpanded;
    }

    private void SnapTickAll_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SnapshotVm vm) return;
        var restorable = vm.Items.Where(i => i.CanRestore).ToList();
        bool tick = restorable.Any(i => !i.Selected); // a second click clears the ticks
        foreach (var i in restorable) i.Selected = tick;
    }

    private async void SnapRestoreTicked_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SnapshotVm vm) return;
        var ticked = vm.Items.Where(i => i.Selected && i.CanRestore).Select(i => i.Item).ToList();
        if (ticked.Count == 0)
        {
            Dialog.Show(this, "Tick the files and folders you want back first, or use Restore on a single row.", "Nothing ticked");
            return;
        }
        await RestoreAsync(vm.Snap, ticked);
    }

    private async void SnapItemRestore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SnapshotItemVm { CanRestore: true } i)
            await RestoreAsync(i.Snap, new[] { i.Item });
    }

    private void SnapItemOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SnapshotItemVm i) Reveal(i.Item.OriginalPath, select: true);
    }

    /// <summary>The rows picked in the drop-down whose right-click menu was used.</summary>
    private static List<SnapshotItemVm> MenuItems(object sender) =>
        ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget is DataGrid g
            ? g.SelectedItems.OfType<SnapshotItemVm>().ToList()
            : new List<SnapshotItemVm>();

    private async void SnapItemMenuRestore_Click(object sender, RoutedEventArgs e)
    {
        var picked = MenuItems(sender).Where(i => i.CanRestore).ToList();
        if (picked.Count == 0)
        {
            Dialog.Show(this, "None of the selected items can be restored: they were already restored or deleted for good.", "Restore");
            return;
        }
        await RestoreAsync(picked[0].Snap, picked.Select(i => i.Item).ToList());
    }

    private void SnapItemMenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (MenuItems(sender).FirstOrDefault() is { } i) Reveal(i.Item.OriginalPath, select: true);
    }

    private void SnapItemMenuCopy_Click(object sender, RoutedEventArgs e) =>
        CopyPaths(MenuItems(sender).Select(i => i.Item.OriginalPath).ToList());

    private async Task RestoreAsync(Snapshot snap, IReadOnlyList<SnapshotItem>? only = null)
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            StatusText.Text = only == null ? $"Restoring \"{snap.Title}\""
                : only.Count == 1 ? $"Restoring {Path.GetFileName(only[0].OriginalPath.TrimEnd('\\'))}"
                : $"Restoring {only.Count:N0} items from \"{snap.Title}\"";
            var r = await Task.Run(() => SnapshotStore.Restore(snap, only));
            StatusText.Text = (r.Restored == 1 && only?.Count == 1 ? $"Restored {only[0].OriginalPath}" : $"Restored {r.Restored:N0} items") +
                              (r.Skipped > 0 ? $"; {r.Skipped:N0} skipped (already rebuilt by their app, or missing)." : ".");
            if (r.Problems.Count > 0) Dialog.Show(this, string.Join("\n", r.Problems.Take(15)), "Some items were not restored");
        }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
            ShowDrive();
            RefreshSnapshots();
        }
    }

    private async void PurgeSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (SnapshotsGrid.SelectedItem is not SnapshotVm vm || vm.Snap.Purged) return;
        if (Dialog.Show(this, $"Delete \"{vm.Title}\" from the vault now? This frees {Fmt.Size(vm.Snap.HeldInVault)} but the cleanup can no longer be undone.",
                "Empty from vault", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await Task.Run(() => SnapshotStore.Purge(vm.Snap, "emptied by you"));
        ShowDrive();
        RefreshSnapshots();
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(AppPaths.LogFile)) ActivityLog.Write("Activity log started.");
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppPaths.LogFile}\"") { UseShellExecute = true });
    }

    // ---- Auto Clean and settings ---------------------------------------------------------

    private void RefreshAutoCard()
    {
        AutoStateText.Text = _settings.AutoCleanEnabled ? "On" : "Off";
        AutoStateText.SetResourceReference(ForegroundProperty, _settings.AutoCleanEnabled ? "Good" : "Text");
        AutoToggleButton.Content = _settings.AutoCleanEnabled ? "Turn off" : "Turn on Auto Clean";
        var when = _settings.Schedule == AutoSchedule.Daily ? "Every day" : "Every Sunday";
        AutoDetailText.Text = _settings.AutoCleanEnabled
            ? $"{when} at {HourText(_settings.ScheduleHour)}" +
              (_settings.LowSpaceGb > 0 ? $", and whenever free space drops below {_settings.LowSpaceGb} GB." : ".") +
              (_settings.LastAutoCleanUtc is { } t ? $" Last run {Fmt.Ago(t)}: {_settings.LastAutoCleanSummary}" : " Hasn't run yet.")
            : "Cleans junk for you on a schedule and when space runs low.";
    }

    // ---- Auto Clean: which drives it may clean --------------------------------------------

    /// <summary>
    /// One list shared by the Overview popup and the Settings card, so ticking a drive in
    /// either place shows in both. Rebuilt when drives may have changed.
    /// </summary>
    private void RefreshAutoDrives()
    {
        _autoDrives = Drives.Usable()
            .Select(d => new DriveToggleVm(d, _settings.AutoCleanAllows(d), AutoDriveChanged))
            .ToList();
        SetAutoDrives.ItemsSource = _autoDrives;
        OverviewAutoDrives.ItemsSource = _autoDrives;
        UpdateAutoDrivesText();
    }

    private void AutoDriveChanged(DriveToggleVm vm)
    {
        _settings.SetAutoCleanDrive(vm.Drive, vm.Allowed);
        _settings.Save();
        ActivityLog.Write($"Auto Clean {(vm.Allowed ? "may now clean" : "will no longer touch")} {vm.Label}.");
        UpdateAutoDrivesText();
    }

    private void UpdateAutoDrivesText()
    {
        var on = _autoDrives.Where(d => d.Allowed).Select(d => d.Letter).ToList();
        var text = on.Count == 0 ? "No drives chosen" : string.Join(", ", on);
        AutoDrivesButton.Content = $"Drives: {text}  \u25BE";
        SetAutoDrivesSummary.Text = on.Count == 0
            ? "No drives are ticked, so Auto Clean won't clean anything."
            : $"Auto Clean cleans {text}. Drives that aren't ticked are never touched.";
    }

    private void AutoDrivesButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshAutoDrives(); // pick up a USB stick plugged in since the last look
        AutoDrivesPopup.IsOpen = true;
    }


    private void AutoToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoCleanEnabled = !_settings.AutoCleanEnabled;
        ApplyAutoSchedule();
        LoadSettingsIntoForm();
    }

    private bool ApplyAutoSchedule()
    {
        string error;
        bool ok = _settings.AutoCleanEnabled
            ? AutoCleanSchedule.Register(_settings, Environment.ProcessPath!, out error)
            : AutoCleanSchedule.Unregister(out error) || !AutoCleanSchedule.IsRegistered();
        if (!ok)
        {
            Dialog.Show(this, "Windows Task Scheduler refused the change:\n" + error, "Auto Clean");
            _settings.AutoCleanEnabled = AutoCleanSchedule.IsRegistered();
        }
        _settings.Save();
        ActivityLog.Write(_settings.AutoCleanEnabled ? "Auto Clean turned on." : "Auto Clean turned off.");
        RefreshAutoCard();
        return ok;
    }

    private static string HourText(int h) => DateTime.Today.AddHours(h).ToString("h tt");

    /// <summary>True while the form is being filled in, so filling it doesn't count as the user changing it.</summary>
    private bool _loadingForm;

    private void LoadSettingsIntoForm()
    {
        _loadingForm = true;
        try { FillSettingsForm(); }
        finally { _loadingForm = false; }
    }

    private void FillSettingsForm()
    {
        var s = _settings;
        if (SetTheme.ItemsSource == null) SetTheme.ItemsSource = new[] { "Match Windows", "Light", "Dark" };
        SetTheme.SelectedIndex = (int)s.Theme;
        SetAutoEnabled.IsChecked = s.AutoCleanEnabled;
        SetSchedule.ItemsSource = new[] { "Every day", "Every week" };
        SetSchedule.SelectedIndex = s.Schedule == AutoSchedule.Daily ? 0 : 1;
        SetHour.ItemsSource = Enumerable.Range(0, 24).Select(HourText).ToList();
        SetHour.SelectedIndex = Math.Clamp(s.ScheduleHour, 0, 23);
        SetLowSpace.Text = s.LowSpaceGb.ToString();
        SetNotify.IsChecked = s.NotifyAfterAutoClean;
        SetAutoRecs.IsChecked = s.AutoRemoveRecommendations;
        SetAutoRecScore.Text = s.AutoRecommendationMinScore.ToString();
        var rules = JunkCatalog.Rules.Select(r => new RuleToggleVm(r, !s.AutoSkipRules.Contains(r.Id))).ToList();
        foreach (var r in rules) r.PropertyChanged += (_, _) => SaveSettingsFromForm();
        SetRules.ItemsSource = rules;
        SetJunkKeep.Text = s.JunkKeepDays.ToString();
        SetRemovedKeep.Text = s.RemovedKeepDays.ToString();
        SetEmergency.Text = s.EmergencyFreeGb.ToString();
        DataFolderText.Text = "Data folder: " + AppPaths.DataDir;
        RefreshAutoDrives();
    }

    // Every setting saves as soon as it changes; there is no Save button.
    private void Setting_Changed(object sender, RoutedEventArgs e) => SaveSettingsFromForm();

    /// <summary>Shows the number that was actually kept (e.g. 0 days for removed files becomes 1).</summary>
    private void SettingText_LostFocus(object sender, RoutedEventArgs e) => LoadSettingsIntoForm();

    private void SaveSettingsFromForm()
    {
        if (_loadingForm || SetSchedule is null or { SelectedIndex: < 0 }) return; // also fires while the window is being built
        static int Num(string text, int min, int max, int fallback) =>
            int.TryParse(text.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;

        var s = _settings;
        var scheduleBefore = (s.AutoCleanEnabled, s.Schedule, s.ScheduleHour);
        s.Schedule = SetSchedule.SelectedIndex == 1 ? AutoSchedule.Weekly : AutoSchedule.Daily;
        s.ScheduleHour = Math.Max(0, SetHour.SelectedIndex);
        s.LowSpaceGb = Num(SetLowSpace.Text, 0, 10_000, s.LowSpaceGb);
        s.NotifyAfterAutoClean = SetNotify.IsChecked == true;
        s.AutoRemoveRecommendations = SetAutoRecs.IsChecked == true;
        s.AutoRecommendationMinScore = Num(SetAutoRecScore.Text, 50, 100, s.AutoRecommendationMinScore);
        s.AutoSkipRules = SetRules.Items.OfType<RuleToggleVm>().Where(r => !r.Included).Select(r => r.Rule.Id).ToList();
        s.JunkKeepDays = Num(SetJunkKeep.Text, 0, 90, s.JunkKeepDays);
        s.RemovedKeepDays = Num(SetRemovedKeep.Text, 1, 365, s.RemovedKeepDays);
        s.EmergencyFreeGb = Num(SetEmergency.Text, 0, 1000, s.EmergencyFreeGb);
        s.AutoCleanEnabled = SetAutoEnabled.IsChecked == true;

        // Only touch Windows Task Scheduler when something it uses changed.
        if ((s.AutoCleanEnabled, s.Schedule, s.ScheduleHour) != scheduleBefore)
        {
            if (!ApplyAutoSchedule()) LoadSettingsIntoForm(); // shows Auto Clean as off again if Windows refused
        }
        else
        {
            s.Save();
            RefreshAutoCard();
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        Reveal(AppPaths.DataDir, select: false);
    }

    private void RemoveAllData_Click(object sender, RoutedEventArgs e)
    {
        var live = SnapshotStore.LoadAll().Where(s => s.CanRestore).ToList();
        var warn = live.Count > 0
            ? $"\n\nThe vault still holds {live.Count} cleanups that can be undone. Removing everything deletes them for good. To get them back first, restore them in Snapshots."
            : "";
        if (Dialog.Show(this,
                "This turns off Auto Clean, removes its scheduled task, and deletes the app's settings, snapshot lists, activity log and vault." + warn +
                "\n\nThe app itself is a single file; delete it whenever you like. Continue?",
                "Remove everything this app stored", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        AutoCleanSchedule.Unregister(out _);
        foreach (var v in AppPaths.AllVaultRoots().ToList()) SafeDelete.Tree(v);
        SafeDelete.Tree(AppPaths.DataDir);
        if (Directory.Exists(AppPaths.LegacyDataDir)) SafeDelete.Tree(AppPaths.LegacyDataDir);
        _settings = new Settings();
        LoadSettingsIntoForm();
        RefreshAutoCard();
        RefreshSnapshots();
        Dialog.Show(this, "Done. Nothing from this app remains except the app file itself.", "Removed");
    }
}
