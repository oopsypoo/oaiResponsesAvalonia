using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    public sealed class NpmProjectToolService
    {
        private static readonly Regex SafeScriptName = new("^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$", RegexOptions.CultureInvariant);
        private static readonly Regex SafeHelpTopic = new("^[a-z][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant);
        private static readonly Regex SafePackageSpec = new("^(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*(?:@[A-Za-z0-9][A-Za-z0-9._~-]*)?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex SafePackageName = new("^(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly HashSet<string> SafeConfigKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "cache", "prefix", "user-agent", "save-exact", "fund", "audit", "engine-strict"
        };

        private readonly DeveloperToolsOptions _options;
        private readonly WorkspaceGuard _guard;
        private readonly NpmCliService _npmCli;
        private readonly DeveloperProcessManager _processManager;

        public NpmProjectToolService(
            DeveloperToolsOptions options,
            WorkspaceGuard guard,
            NpmCliService npmCli,
            DeveloperProcessManager processManager)
        {
            _options = options;
            _guard = guard;
            _npmCli = npmCli;
            _processManager = processManager;
        }

        public async Task<string> ExecuteAsync(string operation, string script, string topic, string configKey, string[] packages, bool devDependency)
        {
            try
            {
                if (_options.ReadOnlyOnly)
                    throw new InvalidOperationException("npm execution is unavailable while Developer Tools are in read-only mode.");

                string safeOperation = (operation ?? string.Empty).Trim().ToLowerInvariant();
                switch (safeOperation)
                {
                    case "run":
                        ValidateToken(script, SafeScriptName, "script");
                        return await _processManager.StartNpmRunAsync(_guard.RootFullPath, script);

                    case "install":
                        string[] safePackages = packages ?? Array.Empty<string>();
                        if (safePackages.Length > 20)
                            throw new InvalidOperationException("A maximum of 20 package specifications can be installed at once.");
                        foreach (string package in safePackages)
                            ValidateToken(package, SafePackageSpec, "package specification");
                        if (devDependency && safePackages.Length == 0)
                            throw new InvalidOperationException("dev_dependency can only be used when installing named packages.");
                        return await _processManager.StartNpmInstallAsync(_guard.RootFullPath, safePackages, devDependency);

                    case "update":
                        string[] updatePackages = packages ?? Array.Empty<string>();
                        if (updatePackages.Length > 20)
                            throw new InvalidOperationException("A maximum of 20 package names can be updated at once.");
                        if (devDependency)
                            throw new InvalidOperationException("dev_dependency applies only to npm install, not npm update.");
                        foreach (string package in updatePackages)
                            ValidateToken(package, SafePackageName, "package name");
                        return await _processManager.StartNpmUpdateAsync(_guard.RootFullPath, updatePackages);

                    case "test":
                        return await ExecuteCapturedAsync("test");

                    case "list_scripts":
                        return await ExecuteCapturedAsync("run");

                    case "help":
                        ValidateToken(topic, SafeHelpTopic, "topic");
                        return await ExecuteCapturedAsync("help", topic);

                    case "config_get":
                        string safeConfigKey = configKey ?? string.Empty;
                        if (!SafeConfigKeys.Contains(safeConfigKey))
                            throw new InvalidOperationException("Only approved, non-secret npm configuration keys can be read.");
                        return await ExecuteCapturedAsync("config", "get", safeConfigKey);

                    default:
                        throw new InvalidOperationException("Supported npm operations are list_scripts, test, run, install, update, help, and config_get.");
                }
            }
            catch (Exception ex)
            {
                return Serialize(new { ok = false, operation, error = ex.Message });
            }
        }

        private async Task<string> ExecuteCapturedAsync(params string[] arguments)
        {
            ProcessExecutionResult result = await _npmCli.ExecuteAsync(
                _guard.RootFullPath,
                TimeSpan.FromSeconds(Math.Max(1, _options.BuildTimeoutSeconds)),
                arguments);

            return Serialize(new
            {
                ok = result.Ok,
                operation = "npm " + string.Join(" ", arguments),
                working_directory = _guard.RootFullPath,
                exit_code = result.ExitCode,
                timed_out = result.TimedOut,
                duration_ms = result.DurationMs,
                output_truncated = result.OutputTruncated,
                standard_output = result.StandardOutput,
                standard_error = result.StandardError,
                error = string.IsNullOrWhiteSpace(result.Error) ? null : result.Error
            });
        }

        private static void ValidateToken(string value, Regex pattern, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(value) || !pattern.IsMatch(value))
                throw new InvalidOperationException($"A valid {parameterName} is required.");
        }

        private static string Serialize(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
    }
}
