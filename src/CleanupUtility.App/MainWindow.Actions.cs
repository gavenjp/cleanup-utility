using System.Diagnostics;
using System.IO;
using System.Windows;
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
            MessageBox.Show(this, "Emptying the Recycle Bin is permanent and cannot be undone. Continue?",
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
            MessageBox.Show(this, "Tick the items you want to remove first, or use \"Tick all low-risk\".", "Nothing ticked");
            return;
        }
        RemoveWithConfirm(chosen.Select(r => new RemovalTarget(r.Path, r.Rec.IsFolder, r.SizeBytes, r.Why)).ToList());
    }

    private void RemoveWithConfirm(IReadOnlyList<RemovalTarget> targets)
    {
        if (_cts != null || targets.Count == 0) return;
        foreach (var t in targets)
        {
            var why = Safety.WhyNot(t.Path, t.IsFolder, _loc);
            if (why != null)
            {
                MessageBox.Show(this, $"{t.Path}\n\nThis can't be removed: it is {why}.", "Protected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        long total = targets.Sum(t => t.Size);
        int keep = Math.Max(1, _settings.RemovedKeepDays);
        var what = targets.Count == 1 ? Path.GetFileName(targets[0].Path) : $"{targets.Count} items";
        var msg = $"Move {what}{(total > 0 ? $" ({Fmt.Size(total)})" : "")} to the undo vault?\n\n" +
                  $"You can restore {(targets.Count == 1 ? "it" : "them")} from Snapshots for {keep} days. After that {(targets.Count == 1 ? "it is" : "they are")} deleted for good.";
        if (MessageBox.Show(this, msg, "Remove to vault", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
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
                MessageBox.Show(this, string.Join("\n", outcome.Problems.Take(15)), "Some items were skipped");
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
        var all = SnapshotStore.LoadAll();
        SnapshotsGrid.ItemsSource = all.Select(s => new SnapshotVm(s)).ToList();
        var live = all.Where(s => !s.Purged).ToList();
        long held = live.Sum(s => s.HeldInVault);
        VaultSizeText.Text = Fmt.Size(held);
        VaultDetailText.Text = live.Count == 0
            ? "Cleaned items wait here, compressed, until their keep period ends."
            : $"{live.Count} cleanups can be undone. The oldest expires {live.Min(s => s.PurgeAfterUtc).ToLocalTime():MMM d}.";
        SnapshotsSubText.Text = $"Every cleanup is recorded here. Restore puts items back exactly where they were. The vault holds {Fmt.Size(held)}.";
    }

    private async void RestoreSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (SnapshotsGrid.SelectedItem is not SnapshotVm vm) return;
        if (!vm.Snap.CanRestore)
        {
            MessageBox.Show(this, "This cleanup has nothing left to restore.", "Restore");
            return;
        }
        await RestoreAsync(vm.Snap);
    }

    private void SnapshotsGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SnapshotsGrid.SelectedItem is not SnapshotVm vm) return;
        var lines = vm.Snap.Items.Take(40).Select(i => $"{(i.Restored ? "[restored] " : "")}{Fmt.Size(i.Size),10}  {i.OriginalPath}");
        var more = vm.Snap.Items.Count > 40 ? $"\n…and {vm.Snap.Items.Count - 40:N0} more (see the activity log)." : "";
        MessageBox.Show(this, string.Join("\n", lines) + more, vm.Title);
    }

    private async Task RestoreAsync(Snapshot snap)
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            StatusText.Text = $"Restoring \"{snap.Title}\"";
            var r = await Task.Run(() => SnapshotStore.Restore(snap));
            StatusText.Text = $"Restored {r.Restored:N0} items" + (r.Skipped > 0 ? $"; {r.Skipped:N0} skipped (already rebuilt by their app, or missing)." : ".");
            if (r.Problems.Count > 0) MessageBox.Show(this, string.Join("\n", r.Problems.Take(15)), "Some items were not restored");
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
        if (MessageBox.Show(this, $"Delete \"{vm.Title}\" from the vault now? This frees {Fmt.Size(vm.Snap.HeldInVault)} but the cleanup can no longer be undone.",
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
            : "Cleans junk on a schedule and when space runs low. Everything stays undoable.";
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
            MessageBox.Show(this, "Windows Task Scheduler refused the change:\n" + error, "Auto Clean");
            _settings.AutoCleanEnabled = AutoCleanSchedule.IsRegistered();
        }
        _settings.Save();
        ActivityLog.Write(_settings.AutoCleanEnabled ? "Auto Clean turned on." : "Auto Clean turned off.");
        RefreshAutoCard();
        return ok;
    }

    private static string HourText(int h) => DateTime.Today.AddHours(h).ToString("h tt");

    private void LoadSettingsIntoForm()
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
        SetRules.ItemsSource = JunkCatalog.Rules.Select(r => new RuleToggleVm(r, !s.AutoSkipRules.Contains(r.Id))).ToList();
        SetJunkKeep.Text = s.JunkKeepDays.ToString();
        SetRemovedKeep.Text = s.RemovedKeepDays.ToString();
        SetEmergency.Text = s.EmergencyFreeGb.ToString();
        DataFolderText.Text = "Data folder: " + AppPaths.DataDir;
        RefreshAutoDrives();
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        static int Num(string text, int min, int max, int fallback) =>
            int.TryParse(text.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;

        var s = _settings;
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

        bool ok = ApplyAutoSchedule();
        LoadSettingsIntoForm();
        SettingsSavedText.Text = ok ? $"Saved {DateTime.Now:h:mm tt}." : "Saved, but Auto Clean could not be scheduled.";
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
        if (MessageBox.Show(this,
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
        MessageBox.Show(this, "Done. Nothing from this app remains except the app file itself.", "Removed");
    }
}
