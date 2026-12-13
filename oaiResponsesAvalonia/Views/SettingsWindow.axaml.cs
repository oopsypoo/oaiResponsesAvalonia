using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using oaiResponsesAvalonia.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views
{
    public partial class SettingsWindow : Window
    {
        private readonly IDialogService _dialogs = new AvaloniaDialogService();
        public AppSettings Settings { get; }

        public SettingsWindow() : this(new AppSettings())
        {
        }

        public SettingsWindow(AppSettings settings)
        {
            InitializeComponent();
            Settings = settings;
            DataContext = settings;
        }

        private async void OpenProtonSync_Click(object? sender, RoutedEventArgs e)
        {
            await new ProtonSyncWindow(Settings).ShowDialog(this);
        }

        private async void BrowseAppRoot_Click(object sender, RoutedEventArgs e)
        {
            var selectedPath = await _dialogs.PickFolderAsync(this, "Select Application Root Directory", AppRootTextBox.Text);
            if (string.IsNullOrWhiteSpace(selectedPath))
                return;

            if (await HasWritePermissionAsync(selectedPath))
            {
                AppRootTextBox.Text = selectedPath;
                UpdateSubPathsFromAppRoot();
            }
            else
            {
                await _dialogs.ShowMessageAsync(
                    this,
                    "Access Denied",
                    "You don't have permission to write to this folder. Please choose a different location (like your Documents folder).",
                    DialogSeverity.Warning);
            }
        }

        private async Task<bool> HasWritePermissionAsync(string folderPath)
        {
            string tempFilePath = Path.Combine(folderPath, Path.GetRandomFileName());
            try
            {
                await using (var stream = new FileStream(
                    tempFilePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 1,
                    useAsync: true))
                {
                    await stream.FlushAsync();
                }

                File.Delete(tempFilePath);
                return true;
            }
            catch
            {
                try
                {
                    if (File.Exists(tempFilePath))
                        File.Delete(tempFilePath);
                }
                catch
                {
                }

                return false;
            }
        }

        private async void BrowseImages_Click(object sender, RoutedEventArgs e) => await BrowseFolderAsync(ImagesTextBox);
        private async void BrowseFiles_Click(object sender, RoutedEventArgs e) => await BrowseFolderAsync(FilesTextBox);
        private async void BrowseSavedImages_Click(object sender, RoutedEventArgs e) => await BrowseFolderAsync(SavedImagesFolderTextBox);

        private async Task BrowseFolderAsync(TextBox textBox)
        {
            var folder = await _dialogs.PickFolderAsync(this, "Select the save location", GetInitialFolderPath(textBox));
            if (string.IsNullOrWhiteSpace(folder))
                return;

            if (await HasWritePermissionAsync(folder))
            {
                textBox.Text = folder;
            }
            else
            {
                await _dialogs.ShowMessageAsync(
                    this,
                    "Permission Denied",
                    "The application does not have permission to write to this folder. Please select a different location.",
                    DialogSeverity.Warning);
            }
        }

        private string? GetInitialFolderPath(TextBox textBox)
        {
            try
            {
                string appRoot = AppRootTextBox.Text?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(appRoot))
                    return null;

                appRoot = Path.GetFullPath(appRoot);

                if (ReferenceEquals(textBox, SavedImagesFolderTextBox))
                {
                    string savedImagesLocation = SavedImagesFolderTextBox.Text?.Trim() ?? string.Empty;
                    if (Path.IsPathFullyQualified(savedImagesLocation))
                        return Path.GetFullPath(savedImagesLocation);

                    string imagesDirectory = ResolveConfiguredPath(appRoot, ImagesTextBox.Text);
                    return string.IsNullOrWhiteSpace(savedImagesLocation)
                        ? imagesDirectory
                        : Path.GetFullPath(Path.Combine(imagesDirectory, savedImagesLocation));
                }

                return ResolveConfiguredPath(appRoot, textBox.Text);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                return null;
            }
        }

        private static string ResolveConfiguredPath(string basePath, string? configuredPath)
        {
            string path = configuredPath?.Trim() ?? string.Empty;
            return Path.GetFullPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(basePath, path));
        }

        private void UpdateSubPathsFromAppRoot()
        {
            var appRoot = AppRootTextBox.Text;
            if (string.IsNullOrWhiteSpace(appRoot))
                return;

            ImagesTextBox.Text = Path.Combine(appRoot, "images");
            FilesTextBox.Text = Path.Combine(appRoot, "files");
        }

        private async void BrowseTool_Click(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string targetName } || this.FindControl<TextBox>(targetName) is not { } target)
                return;

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select a developer tool executable",
                AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Executable or script") { Patterns = new[] { "*" } } }
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
                target.Text = path;
        }

        private async void TestWebTools_Click(object? sender, RoutedEventArgs e)
        {
            var results = new System.Collections.Generic.List<string>();
            var settings = Settings.WebTools ??= new WebToolsSettings();
            foreach (string id in new[] { "linkinator", "lychee", "w3c", "vnu", "node" })
            {
                if (!WebToolRegistry.IsEnabled(id, settings))
                {
                    results.Add($"{id}: disabled");
                    continue;
                }

                string? executable = WebToolRegistry.Resolve(id, settings);
                if (executable is null)
                {
                    results.Add($"{id}: not found (set a path or install it on PATH)");
                    continue;
                }

                try
                {
                    string extension = Path.GetExtension(executable);
                    if (OperatingSystem.IsWindows() && (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)))
                    {
                        results.Add($"{id}: found at {executable}; batch launchers are detected but not executed by this test");
                        continue;
                    }

                    var startInfo = new ProcessStartInfo
                    {
                        FileName = executable,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    startInfo.ArgumentList.Add(id == "w3c" ? "--help" : "--version");
                    using var process = Process.Start(startInfo);
                    if (process is null)
                    {
                        results.Add($"{id}: found at {executable}, but could not start");
                        continue;
                    }
                    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = process.StandardError.ReadToEndAsync();
                    using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
                    try { await process.WaitForExitAsync(timeout.Token); }
                    catch (OperationCanceledException)
                    {
                        try { process.Kill(true); } catch { }
                        results.Add($"{id}: found at {executable}, but test timed out");
                        continue;
                    }
                    string output = (await stdout) + " " + (await stderr);
                    output = string.Join(" ", output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
                    if (output.Length > 180) output = output[..180] + "…";
                    results.Add($"{id}: {(process.ExitCode == 0 ? "ready" : $"responded (exit {process.ExitCode})")} at {executable}{(output.Length > 0 ? $" — {output}" : string.Empty)}");
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    results.Add($"{id}: found at {executable}, but could not start ({ex.Message})");
                }
            }
            results.Add(settings.LocalFallbackEnabled ? "local fallback: enabled (limited local HTML/CSS checks)" : "local fallback: disabled");
            ToolTestResultTextBlock.Text = string.Join(Environment.NewLine, results);
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            Settings.WebTools ??= new WebToolsSettings();
            string[] allowedLinkCheckerIds = { "linkinator", "lychee", "w3c", "local" };
            string[] requestedPriority = (Settings.WebTools.LinkCheckerPriority ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim().ToLowerInvariant())
                .ToArray();
            if (requestedPriority.Any(item => !allowedLinkCheckerIds.Contains(item, StringComparer.OrdinalIgnoreCase)))
            {
                await _dialogs.ShowMessageAsync(this, "Invalid Link Checker Priority", "Use only linkinator, lychee, w3c, and local, separated by commas.", DialogSeverity.Warning);
                return;
            }

            Settings.SavedImagesFolder = SavedImagesFolderTextBox.Text?.Trim() ?? string.Empty;
            if (!AppSettings.IsValidSavedImagesFolder(Settings.SavedImagesFolder))
            {
                await _dialogs.ShowMessageAsync(
                    this,
                    "Invalid User Images Location",
                    "Choose a folder, or enter a single folder name such as 'user' to create it under the Images Folder.",
                    DialogSeverity.Warning);
                return;
            }

            try
            {
                string imagesDirectory = Path.Combine(Settings.AppRoot, Settings.ImagesFolder);
                string savedImagesDirectory = Settings.GetSavedImagesDirectory(imagesDirectory);
                Directory.CreateDirectory(savedImagesDirectory);

                if (!await HasWritePermissionAsync(savedImagesDirectory))
                {
                    await _dialogs.ShowMessageAsync(
                        this,
                        "Permission Denied",
                        "The application cannot write to the selected User Images folder. Choose another folder.",
                        DialogSeverity.Warning);
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                await _dialogs.ShowMessageAsync(
                    this,
                    "Invalid User Images Location",
                    ex.Message,
                    DialogSeverity.Warning);
                return;
            }

            AppSettings.SaveSettings(Settings);
            Close(true);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Close(false);
    }
}
