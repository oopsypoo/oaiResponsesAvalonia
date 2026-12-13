using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace oaiResponsesAvalonia.Services
{
    public static class WebToolRegistry
    {
        public static readonly IReadOnlyDictionary<string, string[]> Aliases = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["linkinator"] = new[] { "linkinator", "linkinator-linux", "linkinator-win.exe", "linkinator.exe" },
            ["lychee"] = new[] { "lychee", "lychee.exe" },
            ["w3c"] = new[] { "checklink", "checklink.bat", "checklink.exe" },
            ["vnu"] = new[] { "vnu", "vnu.sh", "vnu.exe", "vnu.bat" },
            ["node"] = new[] { "node", "node.exe", "nodejs" }
        };

        public static string? Resolve(string toolId, WebToolsSettings settings)
        {
            if (!Aliases.TryGetValue(toolId, out string[]? aliases)) return null;
            string configured = toolId.ToLowerInvariant() switch
            {
                "linkinator" => settings.LinkinatorPath,
                "lychee" => settings.LycheePath,
                "w3c" => settings.W3cLinkCheckerPath,
                "vnu" => settings.VnuPath,
                "node" => settings.NodePath,
                _ => string.Empty
            };

            configured = configured?.Trim().Trim('"') ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (File.Exists(configured)) return Path.GetFullPath(configured);
                if (!Path.IsPathRooted(configured))
                {
                    string? fromPath = FindOnPath(new[] { configured });
                    if (fromPath is not null) return fromPath;
                }
                return null;
            }

            return FindOnPath(aliases);
        }

        public static string? FindOnPath(IEnumerable<string> names)
        {
            string[] pathDirectories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            string[] candidates = names.ToArray();
            foreach (string directory in pathDirectories)
            {
                try
                {
                    if (!Directory.Exists(directory.Trim())) continue;
                    foreach (string file in Directory.EnumerateFiles(directory.Trim()))
                    {
                        string fileName = Path.GetFileName(file);
                        if (candidates.Any(name => string.Equals(fileName, name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                            return file;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                }
            }
            return null;
        }

        public static bool IsEnabled(string toolId, WebToolsSettings settings) => toolId.ToLowerInvariant() switch
        {
            "linkinator" => settings.LinkinatorEnabled,
            "lychee" => settings.LycheeEnabled,
            "w3c" => settings.W3cLinkCheckerEnabled,
            "vnu" => settings.VnuEnabled,
            "node" => settings.NodeEnabled,
            _ => false
        };
    }
}
