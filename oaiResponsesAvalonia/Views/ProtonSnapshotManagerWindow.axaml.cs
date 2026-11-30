using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using oaiResponsesAvalonia.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views;

public partial class ProtonSnapshotManagerWindow : Window
{
    private static readonly Regex SnapshotFileName = new(@"^db-(\d+)-(.+)\.db$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex BackupTimestamp = new(@"^localhistory-(\d{8}-\d{9})-", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private readonly AppSettings _settings;
    private readonly string _localBackupFolder;
    private readonly string _userBackupFolder;
    private readonly string _remoteDatabaseFolder;
    private readonly List<(CheckBox CheckBox, RemoteFileEntry Entry, int Number, string Device)> _remoteRows = [];
    private readonly List<(CheckBox CheckBox, FileInfo File)> _localRows = [];
    private readonly List<(CheckBox CheckBox, FileInfo File)> _userRows = [];
    private bool _loadingRemote;

    public ProtonSnapshotManagerWindow() : this(AppSettings.LoadSettings())
    {
    }

    public ProtonSnapshotManagerWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _localBackupFolder = Path.Combine(Path.GetFullPath(settings.AppRoot), "backups", "proton-sync", "database");
        _userBackupFolder = Path.Combine(Path.GetFullPath(settings.AppRoot), "backups", "proton-sync", "user");
        _remoteDatabaseFolder = settings.ProtonDriveRemoteRoot.TrimEnd('/') + "/db";
        RemoteFolderText.Text = $"Remote folder: {_remoteDatabaseFolder}";
        LocalFolderText.Text = $"Local folder: {_localBackupFolder}";
        UserFolderText.Text = $"Backup folder: {_userBackupFolder}";
        Opened += async (_, _) =>
        {
            RefreshLocalBackups();
            RefreshUserBackups();
            await RefreshRemoteSnapshotsAsync();
        };
    }

    private async void RefreshRemoteButton_Click(object? sender, RoutedEventArgs e) => await RefreshRemoteSnapshotsAsync();

    private async Task RefreshRemoteSnapshotsAsync()
    {
        if (_loadingRemote)
            return;

        _loadingRemote = true;
        RemoteSnapshotsPanel.Children.Clear();
        _remoteRows.Clear();
        StatusText.Text = "Loading remote database snapshots…";
        try
        {
            var store = new ProtonDriveRemoteStore(_settings.ProtonDriveCliPath);
            IReadOnlyList<RemoteFileEntry> entries = await store.ListTreeAsync(_remoteDatabaseFolder, _ => { });
            var snapshots = entries
                .Where(entry => !entry.IsDirectory)
                .Select(entry =>
                {
                    Match match = SnapshotFileName.Match(Path.GetFileName(entry.RelativePath));
                    int number = 0;
                    bool validNumber = match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
                    return (Entry: entry, Match: match, Valid: validNumber, Number: validNumber ? number : 0,
                        Device: validNumber ? match.Groups[2].Value : string.Empty);
                })
                .Where(item => item.Valid)
                .ToArray();

            var latestByDevice = snapshots
                .GroupBy(item => item.Device, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Max(item => item.Number), StringComparer.OrdinalIgnoreCase);

            foreach (var item in snapshots.OrderByDescending(item => item.Number).ThenBy(item => item.Device, StringComparer.OrdinalIgnoreCase))
            {
                bool isLatestForDevice = latestByDevice[item.Device] == item.Number;
                AddRemoteRow(item.Entry, item.Number, item.Device, isLatestForDevice);
            }

            if (snapshots.Length == 0)
                RemoteSnapshotsPanel.Children.Add(CreateEmptyMessage("No database snapshots were found in this remote folder."));

            StatusText.Text = $"Found {snapshots.Length} remote database snapshot(s). Latest markers are determined independently for each device.";
        }
        catch (Exception ex)
        {
            RemoteSnapshotsPanel.Children.Add(CreateEmptyMessage($"Could not load remote snapshots: {ex.Message}"));
            StatusText.Text = "Remote snapshot listing failed. Check the CLI, connection, and sign-in status.";
        }
        finally
        {
            _loadingRemote = false;
        }
    }

    private void AddRemoteRow(RemoteFileEntry entry, int number, string device, bool isLatestForDevice)
    {
        var checkBox = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        var grid = CreateRowGrid();
        grid.Children.Add(checkBox);

        var namePanel = new StackPanel { Spacing = 2 };
        namePanel.Children.Add(new TextBlock { Text = Path.GetFileName(entry.RelativePath), TextWrapping = TextWrapping.Wrap });
        var detail = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        detail.Children.Add(new TextBlock { Text = device, FontSize = 12, Opacity = 0.75 });
        if (isLatestForDevice)
            detail.Children.Add(new TextBlock { Text = "⚠ Latest for this host", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brushes.DarkOrange });
        namePanel.Children.Add(detail);
        Grid.SetColumn(namePanel, 1);
        grid.Children.Add(namePanel);

        var modified = new TextBlock
        {
            Text = entry.ModifiedUtc?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "Unknown",
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(modified, 2);
        grid.Children.Add(modified);

        var size = new TextBlock { Text = FormatSize(entry.Size), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 3);
        grid.Children.Add(size);

        RemoteSnapshotsPanel.Children.Add(grid);
        _remoteRows.Add((checkBox, entry, number, device));
    }

    private void RefreshLocalButton_Click(object? sender, RoutedEventArgs e) => RefreshLocalBackups();

    private void RefreshLocalBackups()
    {
        LocalBackupsPanel.Children.Clear();
        _localRows.Clear();
        try
        {
            Directory.CreateDirectory(_localBackupFolder);
            FileInfo[] files = new DirectoryInfo(_localBackupFolder).GetFiles("*.db", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => GetLocalBackupTime(file))
                .ToArray();

            foreach (FileInfo file in files)
                AddLocalRow(file);

            if (files.Length == 0)
                LocalBackupsPanel.Children.Add(CreateEmptyMessage("No local Proton Sync database backups were found."));
            StatusText.Text = $"Found {files.Length} local Proton Sync database backup(s).";
        }
        catch (Exception ex)
        {
            LocalBackupsPanel.Children.Add(CreateEmptyMessage($"Could not read the local backup folder: {ex.Message}"));
            StatusText.Text = "Local backup listing failed.";
        }
    }

    private void AddLocalRow(FileInfo file)
    {
        var checkBox = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        var grid = CreateRowGrid();
        grid.Children.Add(checkBox);

        var name = new TextBlock { Text = file.Name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var created = new TextBlock
        {
            Text = GetLocalBackupTime(file).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(created, 2);
        grid.Children.Add(created);

        var size = new TextBlock { Text = FormatSize(file.Length), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 3);
        grid.Children.Add(size);

        LocalBackupsPanel.Children.Add(grid);
        _localRows.Add((checkBox, file));
    }

    private void RefreshUserButton_Click(object? sender, RoutedEventArgs e) => RefreshUserBackups();

    private void RefreshUserBackups()
    {
        UserBackupsPanel.Children.Clear();
        _userRows.Clear();
        try
        {
            if (!Directory.Exists(_userBackupFolder))
            {
                UserBackupsPanel.Children.Add(CreateEmptyMessage("No preserved user files were found in this backup folder."));
                StatusText.Text = "No preserved user files were found.";
                return;
            }

            FileInfo[] files = new DirectoryInfo(_userBackupFolder)
                .GetFiles("*", SearchOption.AllDirectories)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (FileInfo file in files)
                AddUserBackupRow(file);

            if (files.Length == 0)
                UserBackupsPanel.Children.Add(CreateEmptyMessage("No preserved user files were found in this backup folder."));
            StatusText.Text = $"Found {files.Length} preserved user file(s).";
        }
        catch (Exception ex)
        {
            UserBackupsPanel.Children.Add(CreateEmptyMessage($"Could not read the preserved-files backup folder: {ex.Message}"));
            StatusText.Text = "Preserved user-file listing failed.";
        }
    }

    private void AddUserBackupRow(FileInfo file)
    {
        var checkBox = new CheckBox { VerticalAlignment = VerticalAlignment.Center };
        var grid = CreateRowGrid();
        grid.Children.Add(checkBox);

        string relativePath = Path.GetRelativePath(_userBackupFolder, file.FullName);
        var name = new TextBlock { Text = relativePath, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);

        var modified = new TextBlock
        {
            Text = file.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(modified, 2);
        grid.Children.Add(modified);

        var size = new TextBlock { Text = FormatSize(file.Length), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(size, 3);
        grid.Children.Add(size);

        UserBackupsPanel.Children.Add(grid);
        _userRows.Add((checkBox, file));
    }

    private async void DeleteUserButton_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _userRows.Where(row => row.CheckBox.IsChecked == true).ToArray();
        if (selected.Length == 0)
        {
            StatusText.Text = "Select at least one preserved user file first.";
            return;
        }

        string names = string.Join(Environment.NewLine, selected.Take(12)
            .Select(row => Path.GetRelativePath(_userBackupFolder, row.File.FullName)));
        if (selected.Length > 12)
            names += $"{Environment.NewLine}…and {selected.Length - 12} more";
        var dialog = new PromptDialogWindow("Permanently delete preserved files?",
            $"This permanently deletes the selected files from this machine and cannot be undone.\n\n{names}",
            DialogSeverity.Warning, showConfirmationButtons: true);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        int deleted = 0;
        try
        {
            foreach (var row in selected)
            {
                row.File.Refresh();
                if (row.File.Exists)
                {
                    row.File.Delete();
                    deleted++;
                }
            }
            StatusText.Text = $"Permanently deleted {deleted} preserved user file(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Some preserved files may have been deleted ({deleted}); deletion stopped: {ex.Message}";
        }
        RefreshUserBackups();
    }

    private void OpenUserFolderButton_Click(object? sender, RoutedEventArgs e) => OpenFolder(_userBackupFolder);

    private async void DeleteRemoteButton_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _remoteRows.Where(row => row.CheckBox.IsChecked == true).ToArray();
        if (selected.Length == 0)
        {
            StatusText.Text = "Select at least one remote snapshot first.";
            return;
        }

        string items = string.Join(Environment.NewLine, selected.Take(12).Select(row => Path.GetFileName(row.Entry.RelativePath)));
        if (selected.Length > 12)
            items += $"{Environment.NewLine}…and {selected.Length - 12} more";
        var latestItems = selected.Where(row => _remoteRows
            .Where(other => string.Equals(other.Device, row.Device, StringComparison.OrdinalIgnoreCase))
            .All(other => other.Number <= row.Number)).ToArray();
        string caution = latestItems.Length == 0
            ? "Selected snapshots will be moved to Proton Drive trash and can be restored there."
            : $"WARNING: {latestItems.Length} selected snapshot(s) are the latest for their device(s). Removing one removes that device's newest recovery point.\n\n" +
              string.Join(Environment.NewLine, latestItems.Select(row => $"{row.Device}: {Path.GetFileName(row.Entry.RelativePath)}"));
        var dialog = new PromptDialogWindow("Move remote snapshots to trash?", $"{caution}\n\nSelected snapshots:\n{items}",
            latestItems.Length > 0 ? DialogSeverity.Warning : DialogSeverity.Question, showConfirmationButtons: true);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        StatusText.Text = "Moving selected remote snapshots to Proton Drive trash…";
        try
        {
            var store = new ProtonDriveRemoteStore(_settings.ProtonDriveCliPath);
            foreach (var row in selected)
            {
                ProtonCommandResult result = await store.TrashAsync(row.Entry.RemotePath, _ => { });
                if (!result.Succeeded)
                    throw new IOException($"Could not trash {Path.GetFileName(row.Entry.RelativePath)}: {result.Output}");
            }
            StatusText.Text = $"Moved {selected.Length} remote snapshot(s) to Proton Drive trash.";
            await RefreshRemoteSnapshotsAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Remote deletion did not complete: {ex.Message}";
            await RefreshRemoteSnapshotsAsync();
        }
    }

    private async void DeleteLocalButton_Click(object? sender, RoutedEventArgs e)
    {
        var selected = _localRows.Where(row => row.CheckBox.IsChecked == true).ToArray();
        if (selected.Length == 0)
        {
            StatusText.Text = "Select at least one local backup first.";
            return;
        }

        string names = string.Join(Environment.NewLine, selected.Take(12).Select(row => row.File.Name));
        if (selected.Length > 12)
            names += $"{Environment.NewLine}…and {selected.Length - 12} more";
        var dialog = new PromptDialogWindow("Permanently delete local backups?",
            $"This permanently deletes the selected files from this machine and cannot be undone.\n\n{names}",
            DialogSeverity.Warning, showConfirmationButtons: true);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        int deleted = 0;
        try
        {
            foreach (var row in selected)
            {
                row.File.Refresh();
                if (row.File.Exists)
                {
                    row.File.Delete();
                    deleted++;
                }
            }
            StatusText.Text = $"Permanently deleted {deleted} local backup(s).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Some local backups may have been deleted ({deleted}); deletion stopped: {ex.Message}";
        }
        RefreshLocalBackups();
    }

    private void OpenFolderButton_Click(object? sender, RoutedEventArgs e) => OpenFolder(_localBackupFolder);

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string command = OperatingSystem.IsWindows() ? "explorer" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            var startInfo = new ProcessStartInfo(command) { UseShellExecute = false };
            startInfo.ArgumentList.Add(folder);
            Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open the backup folder: {ex.Message}";
        }
    }

    private static Grid CreateRowGrid() => new()
    {
        ColumnDefinitions = new ColumnDefinitions("Auto,*,150,90"),
        ColumnSpacing = 12,
        MinHeight = 42,
        Margin = new Thickness(4, 2),
    };

    private static TextBlock CreateEmptyMessage(string message) => new()
    {
        Text = message,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(6, 12)
    };

    private static DateTime GetLocalBackupTime(FileInfo file)
    {
        Match match = BackupTimestamp.Match(file.Name);
        return match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime timestamp)
            ? timestamp
            : file.LastWriteTimeUtc;
    }

    private static string FormatSize(long? bytes)
    {
        if (bytes is null)
            return "Unknown";
        double size = bytes.Value;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {units[unit]}";
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();
}
