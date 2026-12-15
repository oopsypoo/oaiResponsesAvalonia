using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    public sealed class ProjectLinkCheckToolService
    {
        private const int MaxFiles = 5000;
        private const int MaxFindings = 500;
        private const int MaxOutputCharacters = 50000;
        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
        private static readonly Regex HtmlAttribute = new("\\b(?:href|src|poster|action)\\s*=\\s*([\\\"'])(.*?)\\1", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex SrcSet = new("\\bsrcset\\s*=\\s*([\\\"'])(.*?)\\1", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CssUrl = new("url\\(\\s*([\\\"']?)(.*?)\\1\\s*\\)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CssImport = new("@import\\s+(?:url\\()?\\s*([\\\"'])(.*?)\\1", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlId = new("\\b(?:id|name)\\s*=\\s*([\\\"'])(.*?)\\1", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private readonly DeveloperToolsOptions _options;
        private readonly WorkspaceGuard _guard;

        public ProjectLinkCheckToolService(DeveloperToolsOptions options, WorkspaceGuard guard)
        {
            _options = options;
            _guard = guard;
        }

        public async Task<string> CheckAsync(string folder, string websiteUrl, bool checkExternal, bool checkCss, bool checkFragments)
        {
            try
            {
                string fullFolder = _guard.ResolveRelativeDirectory(folder);
                if (HasReparsePoint(fullFolder))
                    return JsonSerializer.Serialize(new { ok = false, status = "symbolic_link_detected", message = "The selected project folder contains a symbolic link/reparse point or exceeded the safety inspection limit. Refusing to scan it because a checker could resolve files outside the workspace." });
                WebToolsSettings settings = _options.WebTools ?? new WebToolsSettings();
                foreach (string tool in GetPriority(settings))
                {
                    if (tool == "local")
                    {
                        if (settings.LocalFallbackEnabled)
                            return JsonSerializer.Serialize(ScanLocally(fullFolder, checkCss, checkFragments));
                        continue;
                    }
                    if (!WebToolRegistry.IsEnabled(tool, settings)) continue;
                    string? executable = WebToolRegistry.Resolve(tool, settings);
                    if (executable is null) continue;
                    if (tool == "w3c")
                    {
                        if (!checkExternal || string.IsNullOrWhiteSpace(websiteUrl)) continue;
                        if (!Uri.TryCreate(websiteUrl, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                            return JsonSerializer.Serialize(new { ok = false, status = "invalid_url", message = "website_url must be an absolute HTTP or HTTPS URL." });
                    }
                    else if (tool is not ("linkinator" or "lychee")) continue;

                    using (var credentials = new KtsuCredentialService())
                    {
                        TrustCheckResult trust = await new WebToolTrustService(credentials).CheckAsync(tool, executable).ConfigureAwait(false);
                        if (trust.Status != TrustStatus.Matches)
                        {
                            return JsonSerializer.Serialize(new
                            {
                                ok = true,
                                link_check_performed = false,
                                status = trust.Status == TrustStatus.Changed ? "checker_fingerprint_changed" : "checker_not_user_verified",
                                checker = tool,
                                executable,
                                message = $"The configured {tool} executable is not currently user-verified. Review and approve its fingerprint in File > Settings > Web Tools before link checking."
                            });
                        }
                    }

                    var run = await TryRunCheckerAsync(tool, executable, fullFolder, websiteUrl, checkExternal, checkCss, checkFragments).ConfigureAwait(false);
                    if (run.Started) return JsonSerializer.Serialize(run.Result);
                }

                if (settings.LocalFallbackEnabled)
                    return JsonSerializer.Serialize(ScanLocally(fullFolder, checkCss, checkFragments));

                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    link_check_performed = false,
                    status = "checker_unavailable",
                    recommendation = "No configured link checker was found. Configure Linkinator or Lychee in File > Settings > Web Tools.... The W3C Link Checker checks a reachable URL, not a local folder."
                });
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { ok = false, status = "link_check_error", error = ex.Message });
            }
        }

        private static IEnumerable<string> GetPriority(WebToolsSettings settings)
        {
            var result = new List<string>();
            foreach (string item in (settings.LinkCheckerPriority ?? string.Empty).Split(','))
            {
                string normalized = item.Trim().ToLowerInvariant();
                if (normalized is "linkinator" or "lychee" or "w3c" or "local" && !result.Contains(normalized)) result.Add(normalized);
            }
            foreach (string standard in new[] { "linkinator", "lychee", "w3c", "local" })
                if (!result.Contains(standard)) result.Add(standard);
            return result;
        }

        private static async Task<(bool Started, object Result)> TryRunCheckerAsync(string tool, string executable, string folder, string websiteUrl, bool checkExternal, bool checkCss, bool checkFragments)
        {
            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = folder,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                if (tool == "linkinator")
                {
                    start.ArgumentList.Add("--recurse");
                    start.ArgumentList.Add("--format");
                    start.ArgumentList.Add("json");
                    if (checkCss) start.ArgumentList.Add("--check-css");
                    if (checkFragments) start.ArgumentList.Add("--check-fragments");
                    if (!checkExternal)
                    {
                        start.ArgumentList.Add("--skip");
                        start.ArgumentList.Add("^https?://");
                    }
                    start.ArgumentList.Add(folder);
                }
                else if (tool == "lychee")
                {
                    start.ArgumentList.Add("--format");
                    start.ArgumentList.Add("json");
                    if (!checkExternal) start.ArgumentList.Add("--offline");
                    start.ArgumentList.Add(folder);
                }
                else
                {
                    start.ArgumentList.Add("--recursive");
                    start.ArgumentList.Add(websiteUrl);
                }

                string command = WebToolRegistry.Quote(executable) + " " + string.Join(" ", start.ArgumentList.Select(WebToolRegistry.Quote));
                using var process = new Process { StartInfo = start };
                if (!process.Start()) return (false, new { });
                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(Timeout);
                try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch { }
                    return (true, new { ok = false, link_check_performed = false, status = "checker_timeout", checker = tool, message = $"{tool} exceeded {Timeout.TotalMinutes:0} minutes." });
                }

                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);
                string output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
                if (output.Length > MaxOutputCharacters) output = output[..MaxOutputCharacters] + "\n[Output truncated.]";
                return (true, new
                {
                    ok = true,
                    link_check_performed = true,
                    status = process.ExitCode == 0 ? "completed" : "completed_with_nonzero_exit",
                    checker = tool,
                    executable,
                    command,
                    exit_code = process.ExitCode,
                    output,
                    note = checkExternal ? "External URL requests may be blocked, rate-limited, or temporarily unavailable; interpret failures accordingly." : "External links were not requested."
                });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return (false, new { });
            }
        }

        private static object ScanLocally(string root, bool checkCss, bool checkFragments)
        {
            var findings = new List<object>();
            int references = 0, skippedExternal = 0, skippedUnsupported = 0;
            string[] excluded = { ".git", "node_modules", "bin", "obj", "vendor", "dist" };
            IEnumerable<string> files = EnumerateFilesSafe(root, excluded).Take(MaxFiles + 1).ToArray();
            string[] selectedFiles = files.Take(MaxFiles).ToArray();
            bool truncated = files.Skip(MaxFiles).Any();

            foreach (string source in selectedFiles)
            {
                string ext = Path.GetExtension(source);
                bool isCss = ext.Equals(".css", StringComparison.OrdinalIgnoreCase);
                if (isCss && !checkCss) continue;
                if (!isCss && !ext.Equals(".html", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".htm", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".svg", StringComparison.OrdinalIgnoreCase)) continue;

                string text;
                try { text = File.ReadAllText(source); }
                catch { skippedUnsupported++; continue; }

                var refs = new List<string>();
                if (isCss)
                {
                    refs.AddRange(CssUrl.Matches(text).Select(m => m.Groups[2].Value));
                    refs.AddRange(CssImport.Matches(text).Select(m => m.Groups[2].Value));
                }
                else
                {
                    refs.AddRange(HtmlAttribute.Matches(text).Select(m => m.Groups[2].Value));
                    foreach (Match match in SrcSet.Matches(text))
                        refs.AddRange(match.Groups[2].Value.Split(',').Select(part => part.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty));
                }

                foreach (string raw in refs)
                {
                    string value = System.Net.WebUtility.HtmlDecode(raw.Trim());
                    if (value.Length == 0 || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Uri.TryCreate(value, UriKind.Absolute, out Uri? absolute) && (absolute.Scheme == "http" || absolute.Scheme == "https")) { skippedExternal++; continue; }
                    if (value.StartsWith("//", StringComparison.Ordinal)) { skippedExternal++; continue; }

                    references++;
                    string pathPart = value.Split('#', '?')[0];
                    string fragment = value.Contains('#') ? value[(value.IndexOf('#') + 1)..].Split('?')[0] : string.Empty;
                    string target = source;
                    if (!string.IsNullOrWhiteSpace(pathPart))
                    {
                        try
                        {
                            string decoded = Uri.UnescapeDataString(pathPart).Replace('/', Path.DirectorySeparatorChar);
                            target = decoded.StartsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                                ? Path.Combine(root, decoded.TrimStart(Path.DirectorySeparatorChar))
                                : Path.Combine(Path.GetDirectoryName(source)!, decoded);
                            target = Path.GetFullPath(target);
                            if (!IsWithin(root, target)) { skippedUnsupported++; continue; }
                            if (Directory.Exists(target))
                            {
                                string index = new[] { "index.html", "index.htm" }.Select(n => Path.Combine(target, n)).FirstOrDefault(File.Exists) ?? string.Empty;
                                target = index;
                            }
                            if (string.IsNullOrEmpty(target) || !File.Exists(target))
                            {
                                AddFinding(findings, new { type = "missing_local_target", source = Path.GetRelativePath(root, source), target = value, message = "Referenced local file was not found." });
                                continue;
                            }
                        }
                        catch { skippedUnsupported++; continue; }
                    }

                    if (checkFragments && fragment.Length > 0 && File.Exists(target))
                    {
                        try
                        {
                            string targetText = File.ReadAllText(target);
                            bool found = HtmlId.Matches(targetText).Any(m => string.Equals(System.Net.WebUtility.HtmlDecode(m.Groups[2].Value), Uri.UnescapeDataString(fragment), StringComparison.Ordinal));
                            if (!found) AddFinding(findings, new { type = "missing_fragment", source = Path.GetRelativePath(root, source), target = value, message = "Referenced fragment identifier was not found (limited local parser)." });
                        }
                        catch { skippedUnsupported++; }
                    }
                }
            }

            return new
            {
                ok = true,
                link_check_performed = true,
                status = findings.Count == 0 ? "no_missing_local_references_found" : "broken_local_references_found",
                checker = "built-in limited local fallback",
                professional_checker_recommended = true,
                recommendation = "For comprehensive crawling, external URL checks, redirects, and broader parsing, configure Linkinator or Lychee in File > Settings > Web Tools....",
                files_scanned = selectedFiles.Length,
                references_link_check_performed = references,
                external_references_not_link_check_performed = skippedExternal,
                unsupported_or_unreadable_references = skippedUnsupported,
                truncated,
                findings
            };
        }

        private static void AddFinding(List<object> findings, object finding)
        {
            if (findings.Count < MaxFindings) findings.Add(finding);
        }

        private static IEnumerable<string> EnumerateFilesSafe(string root, string[] excluded)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(directory).ToArray(); }
                catch { continue; }
                foreach (string entry in entries)
                {
                    if (Directory.Exists(entry))
                    {
                        if (excluded.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase)) continue;
                        try { if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) == 0) pending.Push(entry); } catch { }
                    }
                    else
                    {
                        bool isReparsePoint;
                        try { isReparsePoint = (File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0; }
                        catch { continue; }
                        if (!isReparsePoint) yield return entry;
                    }
                }
            }
        }

        private static bool HasReparsePoint(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            int inspected = 0;
            while (pending.Count > 0 && inspected < 20000)
            {
                string path = pending.Pop();
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
                    if (Directory.Exists(path))
                    {
                        foreach (string child in Directory.EnumerateFileSystemEntries(path))
                        {
                            if (++inspected >= 20000) return true;
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) return true;
                            if (Directory.Exists(child)) pending.Push(child);
                        }
                    }
                }
                catch { return true; }
            }
            return pending.Count > 0;
        }

        private static bool IsWithin(string root, string path)
        {
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string normalizedPath = Path.GetFullPath(path);
            return normalizedPath.StartsWith(normalizedRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || string.Equals(normalizedPath, Path.GetFullPath(root), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
    }
}
