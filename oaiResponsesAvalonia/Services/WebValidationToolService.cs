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

                VnuLauncher? launcher = FindVnuLauncher();
                if (launcher is null)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        validated = false,
                        status = "validator_not_found",
                        path,
                        message = "No local vnu launcher was found on PATH; no validation was performed.",
                        recommendation = "Install vnu locally and ensure vnu, vnu.sh, vnu.exe, or vnu.bat is available on PATH. Alternatively, use the W3C Nu checker for HTML/SVG or the W3C CSS Validator.",
                        online_validators = new
                        {
                            html_and_svg = "https://validator.w3.org/nu/",
                            css = "https://jigsaw.w3.org/css-validator/"
                        }
                    });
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
                if (ContainsCmdMetacharacters(launcher.Path) || ContainsCmdMetacharacters(fullPath))
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        validated = false,
                        status = "unsafe_batch_path",
                        path = relativePath,
                        validator = launcher.Path,
                        message = "The validator is a batch launcher, but its path or the target file path contains command-interpreter characters; refusing to invoke it. Use vnu.exe or a shell launcher instead."
                    });
                }

                string command = $"\"\"{launcher.Path}\" --stdout --format json --{format} \"{fullPath}\"\"";
                startInfo.ArgumentList.Add("/d");
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add(command);
            }
            else
            {
                startInfo.ArgumentList.Add("--stdout");
                startInfo.ArgumentList.Add("--format");
                startInfo.ArgumentList.Add("json");
                startInfo.ArgumentList.Add("--" + format);
                startInfo.ArgumentList.Add(fullPath);
            }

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

        private static VnuLauncher? FindVnuLauncher()
        {
            string[] names = OperatingSystem.IsWindows()
                ? new[] { "vnu.exe", "vnu.bat", "vnu.cmd", "vnu", "vnu.sh" }
                : new[] { "vnu", "vnu.sh" };
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

            foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(directory.Trim(), name);
                        if (File.Exists(candidate))
                        {
                            string extension = Path.GetExtension(candidate);
                            bool batch = OperatingSystem.IsWindows() &&
                                (string.Equals(extension, ".bat", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(extension, ".cmd", StringComparison.OrdinalIgnoreCase));
                            return new VnuLauncher(candidate, batch);
                        }
                    }
                    catch (ArgumentException) { }
                    catch (NotSupportedException) { }
                    catch (PathTooLongException) { }
                }
            }

            return null;
        }

        private static bool ContainsCmdMetacharacters(string value)
        {
            return value.IndexOfAny(new[] { '&', '|', '<', '>', '^', '(', ')', '%', '!' }) >= 0;
        }

        private readonly record struct VnuLauncher(string Path, bool IsBatchFile);
    }
}
