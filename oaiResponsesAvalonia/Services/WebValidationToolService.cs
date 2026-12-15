using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    /// <summary>
    /// Validates local HTML, CSS, and SVG files with an already-installed vnu launcher.
    /// No files are uploaded and no validator is downloaded by this service.
    /// </summary>
    public sealed class WebValidationToolService
    {
        private const int MaximumOutputCharacters = 25000;
        private const int MaximumDiagnostics = 100;
        private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(45);

        private readonly DeveloperToolsOptions _options;
        private readonly WorkspaceGuard _guard;

        public WebValidationToolService(DeveloperToolsOptions options, WorkspaceGuard guard)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        }

        public async Task<string> GetConfiguredToolHelpAsync(string toolId)
        {
            string id = (toolId ?? string.Empty).Trim().ToLowerInvariant();
            if (id is not ("vnu" or "node" or "linkinator" or "lychee" or "w3c"))
                return JsonSerializer.Serialize(new { ok = false, status = "unsupported_tool", message = "Supported tool IDs: vnu, node, linkinator, lychee, w3c." });
            if (!WebToolRegistry.IsEnabled(id, _options.WebTools))
                return JsonSerializer.Serialize(new { ok = false, status = "tool_disabled", tool = id, message = "Enable this tool in File > Settings > Web Tools first." });

            string? executable = WebToolRegistry.Resolve(id, _options.WebTools);
            if (executable is null)
                return JsonSerializer.Serialize(new { ok = false, status = "tool_not_found", tool = id, message = "No configured or recognized executable was found." });

            using var credentials = new KtsuCredentialService();
            TrustCheckResult trust = await new WebToolTrustService(credentials).CheckAsync(id, executable).ConfigureAwait(false);
            if (trust.Status != TrustStatus.Matches)
                return JsonSerializer.Serialize(new { ok = false, status = trust.Status == TrustStatus.Changed ? "tool_fingerprint_changed" : "tool_not_user_verified", tool = id, executable, message = "This configured tool is not currently user-verified. Review and approve its fingerprint in File > Settings > Web Tools before asking the AI to run it." });

            string command = $"{WebToolRegistry.Quote(executable)} --help";
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                bool batch = OperatingSystem.IsWindows() && (Path.GetExtension(executable).Equals(".bat", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(executable).Equals(".cmd", StringComparison.OrdinalIgnoreCase));
                if (batch)
                {
                    if (ContainsCmdMetacharacters(executable) || executable.Contains('"'))
                        return JsonSerializer.Serialize(new { ok = false, status = "unsafe_batch_path", tool = id, command, message = "Refusing to invoke a batch file whose path contains command-interpreter metacharacters." });
                    start.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                    start.Arguments = $"/d /s /c \"\"{executable}\" --help\"";
                }
                else
                {
                    start.ArgumentList.Add("--help");
                }

                using var process = new Process { StartInfo = start };
                if (!process.Start()) return JsonSerializer.Serialize(new { ok = false, status = "start_failed", tool = id, command });
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { }
                    return JsonSerializer.Serialize(new { ok = false, status = "help_timeout", tool = id, command, message = "The help command exceeded 15 seconds." });
                }
                string output = string.IsNullOrWhiteSpace(await stdout.ConfigureAwait(false)) ? await stderr.ConfigureAwait(false) : await stdout.ConfigureAwait(false);
                if (output.Length > 18000) output = output[..18000] + "\n[Output truncated.]";
                return JsonSerializer.Serialize(new { ok = true, status = "help_returned", tool = id, executable, command, exit_code = process.ExitCode, output });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return JsonSerializer.Serialize(new { ok = false, status = "help_start_failed", tool = id, command, error = ex.Message });
            }
        }

        public async Task<string> ValidateProjectFileAsync(string path)
        {
            try
            {
                string fullPath = _guard.ResolveRelativeFile(path);
                string extension = Path.GetExtension(fullPath);
                string? format = extension.ToLowerInvariant() switch
                {
                    ".html" or ".htm" => "html",
                    ".css" => "css",
                    ".svg" => "svg",
                    _ => null
                };

                if (format is null)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        status = "unsupported_file_type",
                        path,
                        message = "Local vnu validation is supported for .html, .htm, .css, and .svg files."
                    });
                }

                var file = new FileInfo(fullPath);
                if (!file.Exists)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        status = "file_not_found",
                        path,
                        message = "The workspace file does not exist."
                    });
                }

                if (file.Length > _options.MaxFileBytes)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        status = "file_too_large",
                        path,
                        message = $"The file exceeds the configured read limit of {_options.MaxFileBytes} bytes."
                    });
                }

                if (!_options.WebTools.VnuEnabled)
                {
                    return JsonSerializer.Serialize(new { ok = true, validated = false, status = "validator_disabled", path, message = "vnu is disabled in File > Settings > Web Tools...; no validation was performed." });
                }

                VnuLauncher? launcher = FindVnuLauncher(_options.WebTools);
                if (launcher is null)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        validated = false,
                        status = "validator_not_found",
                        path,
                        message = "No enabled local vnu launcher was found in the configured path or on PATH; no validation was performed.",
                        recommendation = "Install vnu, then configure its executable path in File > Settings > Web Tools... (or make a known vnu launcher available on PATH). Alternatively, use the W3C Nu checker for HTML/SVG or the W3C CSS Validator.",
                        online_validators = new
                        {
                            html_and_svg = "https://validator.w3.org/nu/",
                            css = "https://jigsaw.w3.org/css-validator/"
                        }
                    });
                }

                using (var credentials = new KtsuCredentialService())
                {
                    TrustCheckResult trust = await new WebToolTrustService(credentials).CheckAsync("vnu", launcher.Value.Path).ConfigureAwait(false);
                    if (trust.Status != TrustStatus.Matches)
                    {
                        return JsonSerializer.Serialize(new
                        {
                            ok = true,
                            validated = false,
                            status = trust.Status == TrustStatus.Changed ? "validator_fingerprint_changed" : "validator_not_user_verified",
                            path,
                            validator = launcher.Value.Path,
                            message = "The configured vnu tool is not currently user-verified. Review and approve its fingerprint in File > Settings > Web Tools before validation."
                        });
                    }
                }

                return await RunVnuAsync(path, fullPath, format, launcher.Value).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    status = "validation_tool_error",
                    path,
                    error = ex.Message
                });
            }
        }

        private static async Task<string> RunVnuAsync(string relativePath, string fullPath, string format, VnuLauncher launcher)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = launcher.IsBatchFile ? (Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe") : launcher.Path,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (launcher.IsBatchFile)
            {
                if (ContainsCmdMetacharacters(launcher.Path) || ContainsCmdMetacharacters(fullPath) ||
                    launcher.Path.Contains('\"') || fullPath.Contains('\"'))
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        validated = false,
                        status = "unsafe_batch_path",
                        path = relativePath,
                        validator = launcher.Path,
                    command = $"{WebToolRegistry.Quote(launcher.Path)} --stdout --format json --{format} {WebToolRegistry.Quote(fullPath)}",
                        message = "The validator is a batch launcher, but its path or the target file path contains command-interpreter characters; refusing to invoke it. Use vnu.exe or a shell launcher instead."
                    });
                }

                // cmd.exe /s /c has special quote-stripping rules. Build its command line
                // as raw Arguments rather than passing a quoted command through ArgumentList,
                // which adds another Windows quoting layer around the whole command.
                startInfo.Arguments = $"/d /s /c \"\"{launcher.Path}\" --stdout --format json --{format} \"{fullPath}\"\"";
            }
            else
            {
                startInfo.ArgumentList.Add("--stdout");
                startInfo.ArgumentList.Add("--format");
                startInfo.ArgumentList.Add("json");
                startInfo.ArgumentList.Add("--" + format);
                startInfo.ArgumentList.Add(fullPath);
            }

            string command = launcher.IsBatchFile
                ? $"{WebToolRegistry.Quote(startInfo.FileName)} {startInfo.Arguments}"
                : $"{WebToolRegistry.Quote(launcher.Path)} --stdout --format json --{format} {WebToolRegistry.Quote(fullPath)}";
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    validated = false,
                    status = "validator_start_failed",
                    path = relativePath,
                    validator = launcher.Path,
                    command,
                    message = "The local vnu process could not be started."
                });
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new System.Threading.CancellationTokenSource(ProcessTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    validated = false,
                    status = "validator_timeout",
                    path = relativePath,
                    validator = launcher.Path,
                    command,
                    message = $"The local validator did not finish within {ProcessTimeout.TotalSeconds:0} seconds."
                });
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            string output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            if (output.Length > MaximumOutputCharacters)
                output = output[..MaximumOutputCharacters] + "\n[Output truncated.]";

            if (TryReadDiagnostics(output, out List<object> diagnostics, out int errors, out int warnings))
            {
                string status = errors > 0 ? "invalid" : warnings > 0 ? "valid_with_warnings" : "valid";
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    validated = true,
                    status,
                    path = relativePath,
                    validator = launcher.Path,
                    command,
                    error_count = errors,
                    warning_count = warnings,
                    diagnostics,
                    truncated = diagnostics.Count >= MaximumDiagnostics
                });
            }

            return JsonSerializer.Serialize(new
            {
                ok = false,
                validated = false,
                status = "unrecognized_validator_output",
                path = relativePath,
                validator = launcher.Path,
                    command,
                exit_code = process.ExitCode,
                output
            });
        }

        private static bool TryReadDiagnostics(string output, out List<object> diagnostics, out int errors, out int warnings)
        {
            diagnostics = new List<object>();
            errors = 0;
            warnings = 0;

            try
            {
                using JsonDocument document = JsonDocument.Parse(output);
                if (!document.RootElement.TryGetProperty("messages", out JsonElement messages) || messages.ValueKind != JsonValueKind.Array)
                    return false;

                foreach (JsonElement item in messages.EnumerateArray())
                {
                    string type = GetJsonString(item, "type") ?? "info";
                    if (string.Equals(type, "warning", StringComparison.OrdinalIgnoreCase)) warnings++;
                    else if (!string.Equals(type, "info", StringComparison.OrdinalIgnoreCase)) errors++;

                    if (diagnostics.Count < MaximumDiagnostics)
                    {
                        diagnostics.Add(new
                        {
                            type,
                            line = GetJsonInt(item, "lastLine"),
                            column = GetJsonInt(item, "lastColumn"),
                            message = GetJsonString(item, "message") ?? "Validator returned a diagnostic without a message."
                        });
                    }
                }

                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string? GetJsonString(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static int? GetJsonInt(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
                ? number
                : null;
        }

        private static VnuLauncher? FindVnuLauncher(WebToolsSettings settings)
        {
            string? candidate = WebToolRegistry.Resolve("vnu", settings);
            if (candidate is null) return null;
            string extension = Path.GetExtension(candidate);
            bool batch = OperatingSystem.IsWindows() &&
                (string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase));
            return new VnuLauncher(candidate, batch);
        }

        private static bool ContainsCmdMetacharacters(string value)
        {
            return value.IndexOfAny(new[] { '&', '|', '<', '>', '^', '(', ')', '%', '!' }) >= 0;
        }

        private readonly record struct VnuLauncher(string Path, bool IsBatchFile);
    }
}
