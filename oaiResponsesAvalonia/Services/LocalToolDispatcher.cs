using System.Text.Json;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    public sealed class LocalToolDispatcher
    {
        private readonly ProjectFileToolService _fileService;
        private readonly ProjectSearchToolService _searchService;
        private readonly DotNetProjectToolService _dotNetProjectService;
        private readonly AiImageSessionService? _aiImageSessionService;
        private readonly WebValidationToolService? _webValidationToolService;
        private readonly JavaScriptSyntaxToolService? _javaScriptSyntaxToolService;
        private readonly WebPreviewToolService? _webPreviewToolService;
        private readonly ProjectLinkCheckToolService? _projectLinkCheckToolService;
        private readonly NpmProjectToolService? _npmProjectToolService;
        private readonly GitAnalysisToolService? _gitAnalysisToolService;

        public LocalToolDispatcher(
            ProjectFileToolService fileService,
            ProjectSearchToolService searchService,
            DotNetProjectToolService dotNetProjectService)
            : this(fileService, searchService, dotNetProjectService, null)
        {
        }

        internal LocalToolDispatcher(
            ProjectFileToolService fileService,
            ProjectSearchToolService searchService,
            DotNetProjectToolService dotNetProjectService,
            AiImageSessionService? aiImageSessionService)
            : this(fileService, searchService, dotNetProjectService, aiImageSessionService, null)
        {
        }

        internal LocalToolDispatcher(
            ProjectFileToolService fileService,
            ProjectSearchToolService searchService,
            DotNetProjectToolService dotNetProjectService,
            AiImageSessionService? aiImageSessionService,
            WebValidationToolService? webValidationToolService)
            : this(fileService, searchService, dotNetProjectService, aiImageSessionService, webValidationToolService, null)
        {
        }

        internal LocalToolDispatcher(
            ProjectFileToolService fileService,
            ProjectSearchToolService searchService,
            DotNetProjectToolService dotNetProjectService,
            AiImageSessionService? aiImageSessionService,
            WebValidationToolService? webValidationToolService,
            JavaScriptSyntaxToolService? javaScriptSyntaxToolService)
            : this(fileService, searchService, dotNetProjectService, aiImageSessionService, webValidationToolService, javaScriptSyntaxToolService, null)
        {
        }

        internal LocalToolDispatcher(
            ProjectFileToolService fileService,
            ProjectSearchToolService searchService,
            DotNetProjectToolService dotNetProjectService,
            AiImageSessionService? aiImageSessionService,
            WebValidationToolService? webValidationToolService,
            JavaScriptSyntaxToolService? javaScriptSyntaxToolService,
            WebPreviewToolService? webPreviewToolService)
            : this(fileService, searchService, dotNetProjectService, aiImageSessionService, webValidationToolService, javaScriptSyntaxToolService, webPreviewToolService, null)
        {
        }

        internal LocalToolDispatcher(
            ProjectFileToolService fileService,
            ProjectSearchToolService searchService,
            DotNetProjectToolService dotNetProjectService,
            AiImageSessionService? aiImageSessionService,
            WebValidationToolService? webValidationToolService,
            JavaScriptSyntaxToolService? javaScriptSyntaxToolService,
            WebPreviewToolService? webPreviewToolService,
            ProjectLinkCheckToolService? projectLinkCheckToolService,
            NpmProjectToolService? npmProjectToolService = null,
            GitAnalysisToolService? gitAnalysisToolService = null)
        {
            _fileService = fileService;
            _searchService = searchService;
            _dotNetProjectService = dotNetProjectService;
            _aiImageSessionService = aiImageSessionService;
            _webValidationToolService = webValidationToolService;
            _javaScriptSyntaxToolService = javaScriptSyntaxToolService;
            _webPreviewToolService = webPreviewToolService;
            _projectLinkCheckToolService = projectLinkCheckToolService;
            _npmProjectToolService = npmProjectToolService;
            _gitAnalysisToolService = gitAnalysisToolService;
        }

        public async Task<string> DispatchAsync(string toolName, string argumentsJson)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = doc.RootElement;

            switch (toolName)
            {
                case "read_project_file":
                    return _fileService.ReadProjectFile(
                        GetString(root, "path"),
                        GetInt(root, "start_line"),
                        GetInt(root, "end_line"));

                case "get_web_tool_help":
                    return _webValidationToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "Web tool help is not available." })
                        : await _webValidationToolService.GetConfiguredToolHelpAsync(GetString(root, "tool"));

                case "validate_web_file":
                    return _webValidationToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "Local web validation is not enabled." })
                        : await _webValidationToolService.ValidateProjectFileAsync(GetString(root, "path"));

                case "check_javascript_syntax":
                    return _javaScriptSyntaxToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "JavaScript syntax checking is not enabled." })
                        : await _javaScriptSyntaxToolService.CheckProjectFileAsync(GetString(root, "path"));

                case "preview_local_web_url":
                    return _webPreviewToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "Web project preview is not enabled." })
                        : await _webPreviewToolService.OpenLocalServerPreviewAsync(GetString(root, "url"));

                case "preview_web_project":
                    return _webPreviewToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "Web project preview is not enabled." })
                        : await _webPreviewToolService.OpenPreviewAsync(GetString(root, "folder"), GetString(root, "entry_file"));

                case "check_project_links":
                    return _projectLinkCheckToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "Project link checking is not enabled." })
                        : await _projectLinkCheckToolService.CheckAsync(GetString(root, "folder"), GetString(root, "website_url"), GetBool(root, "check_external") ?? true, GetBool(root, "check_css") ?? true, GetBool(root, "check_fragments") ?? true);

                case "search_project_text":
                    return _searchService.SearchProjectText(
                        GetString(root, "query"),
                        GetString(root, "glob"),
                        GetString(root, "subpath"),
                        GetBool(root, "case_sensitive"),
                        GetInt(root, "max_results"));

                case "list_project_files":
                    return _fileService.ListProjectFiles(
                        GetString(root, "subpath"),
                        GetString(root, "glob"),
                        GetInt(root, "max_results"));

                case "write_project_file":
                    return _fileService.WriteProjectFile(
                        GetString(root, "path"),
                        GetString(root, "content"),
                        GetBool(root, "create_if_missing"),
                        GetBool(root, "overwrite_existing"));

                case "replace_in_project_file":
                    return _fileService.ReplaceInProjectFile(
                        GetString(root, "path"),
                        GetString(root, "find"),
                        GetString(root, "replace"),
                        GetBool(root, "replace_all"),
                        GetInt(root, "expected_match_count"));

                case "create_dotnet_solution":
                    return await _dotNetProjectService.CreateDotNetSolutionAsync(
                        GetString(root, "solution_name"),
                        GetString(root, "project_name"),
                        GetString(root, "template"),
                        GetString(root, "framework"),
                        GetString(root, "output_directory"));

                case "build_dotnet_project":
                    return await _dotNetProjectService.BuildDotNetProjectAsync(
                        GetString(root, "target_path"),
                        GetString(root, "configuration"));

                case "test_dotnet_project":
                    return await _dotNetProjectService.TestDotNetProjectAsync(
                        GetString(root, "target_path"),
                        GetString(root, "configuration"));

                case "clean_dotnet_project":
                    return await _dotNetProjectService.CleanDotNetProjectAsync(
                        GetString(root, "target_path"),
                        GetString(root, "configuration"));

                case "rebuild_dotnet_project":
                    return await _dotNetProjectService.RebuildDotNetProjectAsync(
                        GetString(root, "target_path"),
                        GetString(root, "configuration"));

                case "run_dotnet_project":
                    return await _dotNetProjectService.RunDotNetProjectAsync(
                        GetString(root, "project_path"),
                        GetString(root, "configuration"));

                case "get_running_processes":
                    return _dotNetProjectService.GetRunningProcesses();

                case "get_process_output":
                    return _dotNetProjectService.GetProcessOutput(GetString(root, "process_id"));

                case "stop_running_process":
                    return _dotNetProjectService.StopRunningProcess(GetString(root, "process_id"));

                case "npm_project":
                    return _npmProjectToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, status = "tool_unavailable", error = "npm project tools are not enabled." })
                        : await _npmProjectToolService.ExecuteAsync(
                            GetString(root, "operation"),
                            GetString(root, "script"),
                            GetString(root, "topic"),
                            GetString(root, "config_key"),
                            GetStringArray(root, "packages"),
                            GetBool(root, "dev_dependency") ?? false);

                case "img_command":
                    return _aiImageSessionService is null
                        ? JsonSerializer.Serialize(new { ok = false, error = "AI image Session is not enabled." })
                        : _aiImageSessionService.Execute(GetString(root, "command"));

                case "git_status":
                    return _gitAnalysisToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, error = "AI Git tools are not enabled." })
                        : await _gitAnalysisToolService.GetStatusAsync();

                case "git_changed_files":
                    return _gitAnalysisToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, error = "AI Git tools are not enabled." })
                        : await _gitAnalysisToolService.GetChangedFilesAsync();

                case "git_diff":
                    return _gitAnalysisToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, error = "AI Git tools are not enabled." })
                        : await _gitAnalysisToolService.GetDiffAsync(GetString(root, "path"));

                case "git_recent_commits":
                    return _gitAnalysisToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, error = "AI Git tools are not enabled." })
                        : await _gitAnalysisToolService.GetRecentCommitsAsync(GetInt(root, "limit"), GetString(root, "path"));

                case "git_compare":
                    return _gitAnalysisToolService is null
                        ? JsonSerializer.Serialize(new { ok = false, error = "AI Git tools are not enabled." })
                        : await _gitAnalysisToolService.CompareAsync(GetString(root, "base_ref"), GetString(root, "target_ref"));

                default:
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error = $"Unknown tool: {toolName}"
                    });
            }
        }

        private static string GetString(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString() ?? string.Empty
                : string.Empty;
        }

        private static string[] GetStringArray(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var prop))
                return System.Array.Empty<string>();
            if (prop.ValueKind != JsonValueKind.Array)
                return new[] { string.Empty };

            var values = new System.Collections.Generic.List<string>();
            foreach (JsonElement item in prop.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return new[] { string.Empty };
                values.Add(item.GetString() ?? string.Empty);
            }

            return values.ToArray();
        }

        private static int? GetInt(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number
                ? prop.GetInt32()
                : (int?)null;
        }

        private static bool? GetBool(JsonElement root, string name)
        {
            return root.TryGetProperty(name, out var prop) &&
                   (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False)
                ? prop.GetBoolean()
                : (bool?)null;
        }
    }
}
