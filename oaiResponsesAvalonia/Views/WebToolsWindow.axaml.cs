using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using oaiResponsesAvalonia.Services;
using System;
using System.Collections.Generic;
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

    public WebToolsWindow() : this(AppSettings.LoadSettings()) { }

    public WebToolsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _draft = Copy(settings.WebTools ?? new WebToolsSettings());
        DataContext = _draft;
        RefreshStatusLabels();
    }

    private void ToolPath_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (DataContext is WebToolsSettings) RefreshStatusLabels();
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
        var results = new List<string>();
        foreach (string id in new[] { "vnu", "node", "linkinator", "lychee", "w3c" })
        {
            if (!WebToolRegistry.IsEnabled(id, _draft))
            {
                SetVersion(id, "disabled");
                results.Add($"{WebToolRegistry.GetLabel(id)}: disabled");
                continue;
            }

            string? executable = WebToolRegistry.Resolve(id, _draft);
            if (executable is null)
            {
                SetVersion(id, "not found");
                results.Add($"{WebToolRegistry.GetLabel(id)}: not found (set a path or install it on PATH)");
                continue;
            }

            string argument = id == "w3c" ? "--help" : "--version";
            string command = $"{WebToolRegistry.Quote(executable)} {argument}";
            try
            {
                using var process = new Process { StartInfo = CreateStartInfo(executable, argument) };
                if (!process.Start()) throw new InvalidOperationException("Process.Start returned false.");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(12));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { }
                    SetVersion(id, "probe timed out");
                    results.Add($"{WebToolRegistry.GetLabel(id)}: found at {executable}, but {argument} timed out");
                    continue;
                }

                string output = string.Join(" ", ((await stdout) + " " + (await stderr))
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
                if (output.Length > 220) output = output[..220] + "…";
                string version = output.Length == 0 ? $"responded (exit {process.ExitCode})" : output;
                SetVersion(id, version);
                _draft.LastTestedPaths[id] = executable;
                results.Add($"{WebToolRegistry.GetLabel(id)}: {(process.ExitCode == 0 ? "ready" : $"responded (exit {process.ExitCode})")} at {executable}{(output.Length > 0 ? " — " + output : string.Empty)}\nCommand: {command}");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                SetVersion(id, "could not run: " + ex.Message);
                results.Add($"{WebToolRegistry.GetLabel(id)}: found at {executable}, but could not run ({ex.Message})\nCommand: {command}");
            }
        }
        results.Add(_draft.LocalFallbackEnabled ? "Built-in local fallback: enabled (limited checks only)" : "Built-in local fallback: disabled");
        ToolTestResultTextBlock.Text = string.Join(Environment.NewLine + Environment.NewLine, results);
        RefreshStatusLabels();
    }

    private static ProcessStartInfo CreateStartInfo(string executable, string argument)
    {
        bool batch = OperatingSystem.IsWindows() &&
            (Path.GetExtension(executable).Equals(".bat", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(executable).Equals(".cmd", StringComparison.OrdinalIgnoreCase));
        var start = new ProcessStartInfo
        {
            FileName = batch ? (Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe") : executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (batch)
        {
            if (executable.IndexOfAny(new[] { '&', '|', '<', '>', '^', '%', '!', '(', ')', '\"' }) >= 0)
                throw new InvalidOperationException("Batch path contains command-interpreter metacharacters; use a direct executable path instead.");
            start.Arguments = $"/d /s /c \"\"{executable}\" {argument}\"";
        }
        else
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    private void SetVersion(string id, string value)
    {
        _draft.LastTestedVersions[id] = value;
        _draft.LastTestedPaths[id] = WebToolRegistry.Resolve(id, _draft) ?? string.Empty;
    }

    private void RefreshStatusLabels()
    {
        VnuStatusText.Text = FormatStatus("vnu");
        NodeStatusText.Text = FormatStatus("node");
        LinkinatorStatusText.Text = FormatStatus("linkinator");
        LycheeStatusText.Text = FormatStatus("lychee");
        W3cStatusText.Text = FormatStatus("w3c");
        HtmlCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("html", _draft);
        CssCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("css", _draft);
        SvgCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("svg", _draft);
        JavaScriptCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("javascript", _draft) + " (parses only; does not execute)";
        LinkinatorCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("linkinator", _draft);
        LycheeCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("lychee", _draft);
        W3cCommandText.Text = "Command: " + WebToolRegistry.GetCommandPreview("w3c", _draft);
    }

    private string FormatStatus(string id)
    {
        bool enabled = WebToolRegistry.IsEnabled(id, _draft);
        string? resolved = enabled ? WebToolRegistry.Resolve(id, _draft) : null;
        string version = _draft.LastTestedVersions.TryGetValue(id, out string? stored) ? stored : "not checked";
        return $"Status: {(enabled ? resolved ?? "not found" : "disabled")} | Version/probe: {version}";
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

        _draft.VnuPath = VnuPathTextBox.Text ?? string.Empty;
        _draft.NodePath = NodePathTextBox.Text ?? string.Empty;
        _draft.LinkinatorPath = LinkinatorPathTextBox.Text ?? string.Empty;
        _draft.LycheePath = LycheePathTextBox.Text ?? string.Empty;
        _draft.W3cLinkCheckerPath = W3cPathTextBox.Text ?? string.Empty;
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
        LinkCheckerPriority = source.LinkCheckerPriority,
        LastTestedVersions = new Dictionary<string, string>(source.LastTestedVersions ?? new()),
        LastTestedPaths = new Dictionary<string, string>(source.LastTestedPaths ?? new())
    };

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
