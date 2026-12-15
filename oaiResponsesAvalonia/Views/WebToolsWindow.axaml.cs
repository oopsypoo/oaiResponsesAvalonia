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
    private readonly KtsuCredentialService _credentialService = new();
    private readonly WebToolTrustService _trustService;
    private readonly AppSettings _settings;
    private readonly WebToolsSettings _draft;

    public WebToolsWindow() : this(AppSettings.LoadSettings()) { }

    public WebToolsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        _trustService = new WebToolTrustService(_credentialService);
        _draft = Copy(settings.WebTools ?? new WebToolsSettings());
        Closed += (_, _) => _credentialService.Dispose();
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

    private async void TrustTool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        SyncPathFieldsToDraft();
        if (!WebToolRegistry.IsEnabled(id, _draft))
        {
            await _dialogs.ShowMessageAsync(this, "Tool Disabled", "Enable this tool before approving it for AI use.", DialogSeverity.Information);
            return;
        }

        string? executable = WebToolRegistry.Resolve(id, _draft);
        if (string.IsNullOrWhiteSpace(executable))
        {
            await _dialogs.ShowMessageAsync(this, "Tool Not Found", "Set an executable path or install the tool on PATH first.", DialogSeverity.Warning);
            return;
        }

        try
        {
            string fingerprint = await _trustService.GetFingerprintAsync(id, executable);
            string extension = Path.GetExtension(executable);
            bool package = extension.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
                (OperatingSystem.IsWindows() && (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)));
            string scope = package
                ? "The fingerprint covers every regular file in the launcher's containing directory. Changes to any file there will require approval again. Dependencies outside that directory are not covered."
                : "The fingerprint covers this executable file only; other tools or runtime dependencies are not covered by this approval.";
            bool approved = await _dialogs.ConfirmAsync(this, "Approve this developer tool?",
                $"You are allowing the application and its AI tools to execute this program. Only approve it if you trust its source.\n\nTool: {WebToolRegistry.GetLabel(id)}\nPath: {Path.GetFullPath(executable)}\nSHA-256: {fingerprint[7..]}\n\n{scope}\n\nThis records a user-approved fingerprint in the platform credential store. It does not independently verify the publisher or prove where the download came from.");
            if (!approved) return;

            await _trustService.TrustFingerprintAsync(id, executable, fingerprint);
            SetTrustStatus(id, $"User verified — SHA-256 {fingerprint[7..]}");
            await _dialogs.ShowMessageAsync(this, "Tool Approved", $"{WebToolRegistry.GetLabel(id)} is now user-verified. The fingerprint will be checked before the app runs it.", DialogSeverity.Information);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(this, "Could Not Approve Tool", ex.Message, DialogSeverity.Error);
        }
    }

    private async void RevokeTool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        SyncPathFieldsToDraft();
        string? executable = WebToolRegistry.Resolve(id, _draft);
        if (string.IsNullOrWhiteSpace(executable))
        {
            await _dialogs.ShowMessageAsync(this, "Tool Not Found", "Configure the same executable path that was previously approved before revoking its approval.", DialogSeverity.Information);
            return;
        }

        bool confirmed = await _dialogs.ConfirmAsync(this, "Revoke tool approval?",
            $"Remove the user-approved fingerprint for {WebToolRegistry.GetLabel(id)} at:\n{Path.GetFullPath(executable)}\n\nThe application will refuse to run it until you approve it again.");
        if (!confirmed) return;
        try
        {
            bool removed = await _trustService.ForgetAsync(id, executable);
            SetTrustStatus(id, removed ? "approval revoked" : "no saved approval for this path");
            await _dialogs.ShowMessageAsync(this, "Approval Revoked", removed ? "The saved fingerprint was removed." : "No saved approval existed for this executable path.", DialogSeverity.Information);
        }
        catch (Exception ex)
        {
            await _dialogs.ShowMessageAsync(this, "Could Not Revoke Approval", ex.Message, DialogSeverity.Error);
        }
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

            TrustCheckResult trust;
            try
            {
                trust = await _trustService.CheckAsync(id, executable);
            }
            catch (Exception ex)
            {
                SetTrustStatus(id, "could not check: " + ex.Message);
                results.Add($"{WebToolRegistry.GetLabel(id)}: not run because its fingerprint could not be checked ({ex.Message})");
                continue;
            }
            if (trust.Status != TrustStatus.Matches)
            {
                string trustText = trust.Status == TrustStatus.Changed ? "approved fingerprint no longer matches" : "not user-verified";
                SetTrustStatus(id, trustText);
                SetVersion(id, trustText);
                results.Add($"{WebToolRegistry.GetLabel(id)}: not run because it is {trustText}. Use Review and trust after inspecting the executable. Path: {executable}");
                continue;
            }

            SetTrustStatus(id, "User verified — fingerprint matches");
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

    private void SetTrustStatus(string id, string value)
    {
        string controlName = id switch
        {
            "vnu" => "VnuTrustText",
            "node" => "NodeTrustText",
            "linkinator" => "LinkinatorTrustText",
            "lychee" => "LycheeTrustText",
            "w3c" => "W3cTrustText",
            _ => string.Empty
        };
        if (controlName.Length > 0 && this.FindControl<TextBlock>(controlName) is { } label)
            label.Text = "User verification: " + value;
    }

    private void SyncPathFieldsToDraft()
    {
        _draft.VnuPath = VnuPathTextBox.Text ?? string.Empty;
        _draft.NodePath = NodePathTextBox.Text ?? string.Empty;
        _draft.LinkinatorPath = LinkinatorPathTextBox.Text ?? string.Empty;
        _draft.LycheePath = LycheePathTextBox.Text ?? string.Empty;
        _draft.W3cLinkCheckerPath = W3cPathTextBox.Text ?? string.Empty;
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
