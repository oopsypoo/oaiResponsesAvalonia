using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using oaiResponsesAvalonia.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Views;

public partial class WebToolsWindow : Window
{
    private readonly IDialogService _dialogs = new AvaloniaDialogService();
    private readonly AppSettings _settings;
    private readonly WebToolsSettings _draft;

    public WebToolsWindow() : this(AppSettings.LoadSettings())
    {
    }

    public WebToolsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _draft = Copy(settings.WebTools ?? new WebToolsSettings());
        DataContext = _draft;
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
        foreach (string id in new[] { "linkinator", "lychee", "w3c", "vnu", "node" })
        {
            if (!WebToolRegistry.IsEnabled(id, _draft))
            {
                results.Add($"{id}: disabled");
                continue;
            }

            string? executable = WebToolRegistry.Resolve(id, _draft);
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
        results.Add(_draft.LocalFallbackEnabled ? "local fallback: enabled (limited local HTML/CSS checks)" : "local fallback: disabled");
        ToolTestResultTextBlock.Text = string.Join(Environment.NewLine, results);
    }

    private async void Save_Click(object? sender, RoutedEventArgs e)
    {
        string[] allowedLinkCheckerIds = { "linkinator", "lychee", "w3c", "local" };
        string[] requestedPriority = (_draft.LinkCheckerPriority ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim().ToLowerInvariant())
            .ToArray();
        if (requestedPriority.Any(item => !allowedLinkCheckerIds.Contains(item, StringComparer.OrdinalIgnoreCase)))
        {
            await _dialogs.ShowMessageAsync(this, "Invalid Link Checker Priority", "Use only linkinator, lychee, w3c, and local, separated by commas.", DialogSeverity.Warning);
            return;
        }

        _settings.WebTools = Copy(_draft);
        try
        {
            AppSettings.SaveSettings(_settings);
            Close(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            await _dialogs.ShowMessageAsync(this, "Could Not Save Web Tools", ex.Message, DialogSeverity.Warning);
        }
    }

    private static WebToolsSettings Copy(WebToolsSettings source) => new()
    {
        LinkinatorEnabled = source.LinkinatorEnabled,
        LinkinatorPath = source.LinkinatorPath,
        LycheeEnabled = source.LycheeEnabled,
        LycheePath = source.LycheePath,
        W3cLinkCheckerEnabled = source.W3cLinkCheckerEnabled,
        W3cLinkCheckerPath = source.W3cLinkCheckerPath,
        VnuEnabled = source.VnuEnabled,
        VnuPath = source.VnuPath,
        NodeEnabled = source.NodeEnabled,
        NodePath = source.NodePath,
        LocalFallbackEnabled = source.LocalFallbackEnabled,
        LinkCheckerPriority = source.LinkCheckerPriority
    };

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
