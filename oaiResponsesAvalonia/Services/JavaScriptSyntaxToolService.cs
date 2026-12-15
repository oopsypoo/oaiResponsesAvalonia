using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    /// <summary>
    /// Checks JavaScript syntax with an already-installed Node.js executable.
    /// Node's --check mode parses the file without executing it.
    /// </summary>
    public sealed class JavaScriptSyntaxToolService
    {
        private const int MaximumOutputCharacters = 12000;
        private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(30);

        private readonly DeveloperToolsOptions _options;
        private readonly WorkspaceGuard _guard;

        public JavaScriptSyntaxToolService(DeveloperToolsOptions options, WorkspaceGuard guard)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        }

        public async Task<string> CheckProjectFileAsync(string path)
        {
            try
            {
                string fullPath = _guard.ResolveRelativeFile(path);
                if (!string.Equals(Path.GetExtension(fullPath), ".js", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        status = "unsupported_file_type",
                        path,
                        message = "Node.js syntax checking is supported for .js files."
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

                if (!_options.WebTools.NodeEnabled)
                {
                    return JsonSerializer.Serialize(new { ok = true, syntax_checked = false, status = "node_disabled", path, message = "Node.js is disabled in File > Settings > Web Tools...; no syntax check was performed." });
                }

                string? nodePath = WebToolRegistry.Resolve("node", _options.WebTools);
                if (nodePath is null)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        syntax_checked = false,
                        status = "node_not_found",
                        path,
                        message = "No enabled Node.js executable was found in the configured path or on PATH; no JavaScript syntax check was performed.",
                        recommendation = "Install Node.js and configure its executable path in File > Settings > Web Tools..., or make node available on PATH, then ask to check this JavaScript file again."
                    });
                }

                using (var credentials = new KtsuCredentialService())
                {
                    TrustCheckResult trust = await new WebToolTrustService(credentials).CheckAsync("node", nodePath).ConfigureAwait(false);
                    if (trust.Status != TrustStatus.Matches)
                    {
                        return JsonSerializer.Serialize(new
                        {
                            ok = true,
                            syntax_checked = false,
                            status = trust.Status == TrustStatus.Changed ? "node_fingerprint_changed" : "node_not_user_verified",
                            path,
                            node = nodePath,
                            message = "The configured Node.js executable is not currently user-verified. Review and approve its fingerprint in File > Settings > Web Tools before syntax checking."
                        });
                    }
                }

                return await RunNodeCheckAsync(path, fullPath, nodePath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    status = "javascript_check_error",
                    path,
                    error = ex.Message
                });
            }
        }

        private static async Task<string> RunNodeCheckAsync(string relativePath, string fullPath, string nodePath)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = nodePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--check");
            startInfo.ArgumentList.Add(fullPath);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    syntax_checked = false,
                    status = "node_start_failed",
                    path = relativePath,
                    node = nodePath,
                    message = "The Node.js syntax checker could not be started."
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
                    syntax_checked = false,
                    status = "node_check_timeout",
                    path = relativePath,
                    node = nodePath,
                    message = $"Node.js did not finish the syntax check within {ProcessTimeout.TotalSeconds:0} seconds."
                });
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            string output = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            if (output.Length > MaximumOutputCharacters)
                output = output[..MaximumOutputCharacters] + "\n[Output truncated.]";

            return JsonSerializer.Serialize(new
            {
                ok = true,
                syntax_checked = true,
                status = process.ExitCode == 0 ? "syntax_valid" : "syntax_error",
                path = relativePath,
                checker = "Node.js --check",
                command = $"{WebToolRegistry.Quote(nodePath)} --check {WebToolRegistry.Quote(fullPath)}",
                node = nodePath,
                exit_code = process.ExitCode,
                output = string.IsNullOrWhiteSpace(output) ? null : output
            });
        }

        private static string? FindNodeExecutable()
        {
            string[] names = OperatingSystem.IsWindows()
                ? new[] { "node.exe" }
                : new[] { "node", "nodejs" };
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

            foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(directory.Trim(), name);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch (ArgumentException) { }
                    catch (NotSupportedException) { }
                    catch (PathTooLongException) { }
                }
            }

            return null;
        }
    }
}
