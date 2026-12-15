using System.Collections.Generic;

namespace oaiResponsesAvalonia.Services
{
    /// <summary>Machine-local configuration for curated developer web tools.</summary>
    public sealed class WebToolsSettings
    {
        public bool LinkinatorEnabled { get; set; } = true;
        public string LinkinatorPath { get; set; } = string.Empty;
        public bool LycheeEnabled { get; set; } = true;
        public string LycheePath { get; set; } = string.Empty;
        public bool W3cLinkCheckerEnabled { get; set; } = true;
        public string W3cLinkCheckerPath { get; set; } = string.Empty;
        public bool VnuEnabled { get; set; } = true;
        public string VnuPath { get; set; } = string.Empty;
        public bool NodeEnabled { get; set; } = true;
        public string NodePath { get; set; } = string.Empty;
        public bool LocalFallbackEnabled { get; set; } = true;
        public string LinkCheckerPriority { get; set; } = "linkinator,lychee,w3c,local";
        public Dictionary<string, string> LastTestedVersions { get; set; } = new();
        public Dictionary<string, string> LastTestedPaths { get; set; } = new();
    }
}
