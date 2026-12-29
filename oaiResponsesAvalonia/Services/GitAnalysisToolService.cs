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

        public async Task<string> CompareAsync(string? requestedBaseRef, string? requestedTargetRef)
        {
            string root = _options.RepositoryRoot?.Trim() ?? string.Empty;
            if (root.Length == 0 || !Directory.Exists(root))
                return Error("No accessible workspace root is configured.");

            string repositoryStatus = await _statusService.GetStatusAsync(root).ConfigureAwait(false);
            if (!IsRepositoryStatus(repositoryStatus))
                return Error(repositoryStatus);

            string baseRef = requestedBaseRef?.Trim() ?? string.Empty;
            if (baseRef.Length == 0)
            {
                GitCommandResult upstream = await RunGitCommandAsync(root, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}").ConfigureAwait(false);
                if (upstream.ExitCode != 0 || string.IsNullOrWhiteSpace(upstream.Output))
                    return Error("No upstream branch is configured. Supply base_ref explicitly; no default branch is guessed.");
                baseRef = upstream.Output.Trim();
            }

            string targetRef = string.IsNullOrWhiteSpace(requestedTargetRef) ? "HEAD" : requestedTargetRef.Trim();
            if (!IsValidRefInput(baseRef) || !IsValidRefInput(targetRef))
                return Error("Base and target must be non-empty Git revision names of at most 256 characters.");

            GitCommandResult baseResolution = await RunGitCommandAsync(root, "rev-parse", "--verify", "--end-of-options", baseRef + "^{commit}").ConfigureAwait(false);
            if (baseResolution.ExitCode != 0)
                return Error($"Could not resolve base ref '{baseRef}' to a commit.");

            GitCommandResult targetResolution = await RunGitCommandAsync(root, "rev-parse", "--verify", "--end-of-options", targetRef + "^{commit}").ConfigureAwait(false);
            if (targetResolution.ExitCode != 0)
                return Error($"Could not resolve target ref '{targetRef}' to a commit.");

            string baseCommit = baseResolution.Output.Trim();
            string targetCommit = targetResolution.Output.Trim();
            GitCommandResult mergeBaseResult = await RunGitCommandAsync(root, "merge-base", baseCommit, targetCommit).ConfigureAwait(false);
            if (mergeBaseResult.ExitCode != 0 || string.IsNullOrWhiteSpace(mergeBaseResult.Output))
                return Error("Git could not find a merge base for the requested refs; their histories may be unrelated.");

            string mergeBase = mergeBaseResult.Output.Trim();
            GitCommandResult filesResult = await RunGitCommandAsync(root, "diff", "--no-ext-diff", "--no-textconv", "--no-color", "--find-renames", "--name-status", "-z", mergeBase, targetCommit, "--").ConfigureAwait(false);
            if (filesResult.ExitCode != 0)
                return Error("Git could not list files in the requested comparison.");

            GitCommandResult commitsResult = await RunGitCommandAsync(root, "log", "--no-decorate", "--max-count=31", "--date=iso-strict", "--format=%H%x09%ad%x09%an%x09%s", mergeBase + ".." + targetCommit).ConfigureAwait(false);
            if (commitsResult.ExitCode != 0)
                return Error("Git could not read commits in the requested comparison.");

            GitCommandResult diffResult = await RunGitCommandAsync(root, "diff", "--no-ext-diff", "--no-textconv", "--no-color", "--find-renames", mergeBase, targetCommit, "--").ConfigureAwait(false);
            if (diffResult.ExitCode != 0)
                return Error("Git could not read the requested comparison diff.");

            var allFiles = ParseNameStatus(filesResult.Output);
            var files = allFiles.Take(MaximumChangedFiles).ToArray();
            bool filesTruncated = allFiles.Count > files.Length;
            string[] commitLines = commitsResult.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string commitText = string.Join(Environment.NewLine, commitLines.Take(30));
            bool commitsTruncated = commitLines.Length > 30 || commitText.Length > MaximumHistoryCharacters;
            bool diffTruncated = diffResult.Output.Length > MaximumDiffCharacters;

            return JsonSerializer.Serialize(new
            {
                ok = true,
                baseRef,
                baseCommit,
                targetRef,
                targetCommit,
                comparison = "merge-base-to-target (equivalent to git diff base...target)",
                mergeBase,
                workingTreeChangesIncluded = false,
                fetchPerformed = false,
                refFreshnessNote = "Remote-tracking refs may reflect the last fetch; this tool does not contact a remote.",
                files,
                totalFiles = allFiles.Count,
                filesTruncated,
                commits = Truncate(commitText, MaximumHistoryCharacters),
                commitsTruncated,
                diff = diffTruncated
                    ? diffResult.Output.Substring(0, MaximumDiffCharacters) + Environment.NewLine + "[Diff truncated by AI Git tool limit.]"
                    : diffResult.Output,
                diffTruncated
            });
        }

        private static bool IsValidRefInput(string value) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Contains('\0');

        private static async Task<GitCommandResult> RunGitCommandAsync(string root, params string[] arguments)
        {
            try
            {
                var startInfo = CreateGitStartInfo(root);
                foreach (string argument in arguments)
                    startInfo.ArgumentList.Add(argument);

                using var process = new Process { StartInfo = startInfo };
                if (!process.Start())
                    return new GitCommandResult(-1, string.Empty, "Git could not be started.");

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
                    return new GitCommandResult(-1, string.Empty, "Git command timed out.");
                }

                return new GitCommandResult(process.ExitCode, await outputTask.ConfigureAwait(false), await errorTask.ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                return new GitCommandResult(-1, string.Empty, ex.Message);
            }
        }

        private static System.Collections.Generic.List<object> ParseNameStatus(string output)
        {
            string[] entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var files = new System.Collections.Generic.List<object>();
            for (int index = 0; index < entries.Length;)
            {
                string status = entries[index++];
                if (index >= entries.Length)
                    break;
                string path = entries[index++];
                if ((status.StartsWith("R", StringComparison.Ordinal) || status.StartsWith("C", StringComparison.Ordinal)) && index < entries.Length)
                {
                    string previousPath = path;
                    path = entries[index++];
                    files.Add(new { status, path, previousPath });
                }
                else
                {
                    files.Add(new { status, path });
                }
            }

            return files;
        }

        private sealed record GitCommandResult(int ExitCode, string Output, string Error);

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
