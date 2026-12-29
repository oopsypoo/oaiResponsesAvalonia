using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    /// <summary>
    /// Provides bounded, read-only Git context to local AI tools.
    /// </summary>
    public sealed class GitAnalysisToolService
    {
        private const int MaximumChangedFiles = 200;
        private const int MaximumDiffCharacters = 60_000;
        private const int MaximumHistoryCharacters = 30_000;
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

        private readonly DeveloperToolsOptions _options;
        private readonly GitStatusService _statusService;

        public GitAnalysisToolService(DeveloperToolsOptions options, GitStatusService? statusService = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _statusService = statusService ?? new GitStatusService();
        }

        public async Task<string> GetStatusAsync()
        {
            string status = await _statusService.GetStatusAsync(_options.RepositoryRoot).ConfigureAwait(false);
            bool available = IsRepositoryStatus(status);
            return JsonSerializer.Serialize(new { ok = available, status = Truncate(status, 30_000) });
        }

        public async Task<string> GetChangedFilesAsync()
        {
            string status = await _statusService.GetStatusAsync(_options.RepositoryRoot).ConfigureAwait(false);
            if (!IsRepositoryStatus(status))
                return Error(status);

            var changes = await _statusService.GetChangedFilesAsync(_options.RepositoryRoot).ConfigureAwait(false);
            var selected = changes.Take(MaximumChangedFiles).Select(change => new
            {
                status = change.Status,
                path = change.Path
            }).ToArray();

            return JsonSerializer.Serialize(new
            {
                ok = true,
                files = selected,
                total = changes.Count,
                truncated = changes.Count > selected.Length
            });
        }

        public async Task<string> GetDiffAsync(string relativePath)
        {
            if (!TryValidateRepositoryPath(relativePath, out string error))
                return JsonSerializer.Serialize(new { ok = false, error });

            string repositoryStatus = await _statusService.GetStatusAsync(_options.RepositoryRoot).ConfigureAwait(false);
            if (!IsRepositoryStatus(repositoryStatus))
                return Error(repositoryStatus);

            var changes = await _statusService.GetChangedFilesAsync(_options.RepositoryRoot).ConfigureAwait(false);
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string status = changes.FirstOrDefault(change => string.Equals(change.Path, relativePath, pathComparison))?.Status ?? string.Empty;
            string diff = await _statusService.GetDiffAsync(_options.RepositoryRoot, new GitFileChange(status, relativePath)).ConfigureAwait(false);
            bool truncated = diff.Length > MaximumDiffCharacters;
            return JsonSerializer.Serialize(new
            {
                ok = true,
                path = relativePath,
                diff = truncated ? diff.Substring(0, MaximumDiffCharacters) + Environment.NewLine + "[Diff truncated by AI Git tool limit.]" : diff,
                truncated
            });
        }

        public async Task<string> GetRecentCommitsAsync(int? requestedLimit, string? relativePath)
        {
            int requested = requestedLimit.GetValueOrDefault(10);
            int limit = Math.Clamp(requested <= 0 ? 10 : requested, 1, 30);
            string root = _options.RepositoryRoot?.Trim() ?? string.Empty;
            if (root.Length == 0 || !Directory.Exists(root))
                return Error("No accessible workspace root is configured.");

            if (!string.IsNullOrWhiteSpace(relativePath) && !TryValidateRepositoryPath(relativePath, out string pathError))
                return Error(pathError);

            var startInfo = CreateGitStartInfo(root);
            startInfo.ArgumentList.Add("log");
            startInfo.ArgumentList.Add("--max-count=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--date=iso-strict");
            startInfo.ArgumentList.Add("--format=%H%x09%ad%x09%an%x09%s");
            startInfo.ArgumentList.Add("--no-decorate");
            if (!string.IsNullOrWhiteSpace(relativePath))
            {
                startInfo.ArgumentList.Add("--");
                startInfo.ArgumentList.Add(":(literal)" + relativePath);
            }

            try
            {
                using var process = new Process { StartInfo = startInfo };
                if (!process.Start())
                    return Error("Git could not be started.");

                Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
                Task<string> errorTask = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(CommandTimeout);
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return Error("Git history lookup timed out.");
                }

                string output = await outputTask.ConfigureAwait(false);
                string error = await errorTask.ConfigureAwait(false);
                if (process.ExitCode != 0)
                    return Error(string.IsNullOrWhiteSpace(error) ? "Git could not read commit history." : error.Trim());

                bool truncated = output.Length > MaximumHistoryCharacters;
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    path = string.IsNullOrWhiteSpace(relativePath) ? null : relativePath,
                    commits = truncated ? output.Substring(0, MaximumHistoryCharacters) : output,
                    truncated
                });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is FileNotFoundException)
            {
                return Error("Git was not found on PATH.");
            }
            catch (Exception ex)
            {
                return Error("Git history lookup failed: " + ex.Message);
            }
        }

        private bool TryValidateRepositoryPath(string relativePath, out string error)
        {
            error = string.Empty;
            string root = _options.RepositoryRoot?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(relativePath) || root.Length == 0 || !Directory.Exists(root))
            {
                error = "A non-empty repository-relative path and accessible workspace root are required.";
                return false;
            }

            try
            {
                if (Path.IsPathRooted(relativePath))
                {
                    error = "Only repository-relative paths are accepted.";
                    return false;
                }

                string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
                StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!fullPath.StartsWith(fullRoot, comparison))
                {
                    error = "The path is outside the configured repository root.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "The path is invalid: " + ex.Message;
                return false;
            }
        }

        private static ProcessStartInfo CreateGitStartInfo(string root)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-C");
            startInfo.ArgumentList.Add(Path.GetFullPath(root));
            startInfo.ArgumentList.Add("--no-optional-locks");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("core.quotepath=false");
            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            return startInfo;
        }

        private static bool IsRepositoryStatus(string status) =>
            status.StartsWith("Git repository status", StringComparison.Ordinal);

        private static string Error(string message) => JsonSerializer.Serialize(new { ok = false, error = message });

        private static string Truncate(string value, int maximumCharacters) =>
            value.Length <= maximumCharacters ? value : value.Substring(0, maximumCharacters) + Environment.NewLine + "[Output truncated by AI Git tool limit.]";
    }
}
