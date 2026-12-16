# Responses API tools

This document is the project-level inventory of tools added to Responses API requests by `Responses.cs`. It distinguishes OpenAI-hosted tools from application-executed function tools so that “tool” does not imply the same execution model for every entry.

> Update this inventory whenever a tool is added, removed, renamed, or its permissions or behavior change. The request-building and dispatch implementation in `Responses.cs` is the source of truth.

## Tool categories at a glance

| Category | Execution | Tools in this project | Included when |
|---|---|---|---|
| OpenAI-hosted: web | OpenAI performs web search as part of the Responses API request. | `web_search` | The web search option is active in the current tool selection. |
| OpenAI-hosted: image generation | OpenAI performs image generation as part of the Responses API request. | `image_generation` | The image-generation option is active in the current tool selection. |
| Application-local: AI Edit Image | The model requests a function call; this application validates/dispatches it and executes the local operation, then sends the result back to the model. | The functions are listed below. | AI Image Editing enabled, |
| Application-local: developer tools | The model requests a function call; this application validates/dispatches it and executes the local operation, then sends the result back to the model. | The functions listed below. | Developer tools are enabled, a repository/workspace root is available, and the individual tool's option allows it. Some write and project-operation tools are also excluded in read-only mode. |
| External MCP tools | Discovered from configured MCP servers and invoked through the MCP session. These are not the application's internal Responses function tools. | Not catalogued here. | MCP servers are configured and expose tools. |

The hosted tools and local functions may be combined in a request. MCP tools are a separate integration category and are intentionally outside this local-function inventory.

## OpenAI-hosted tools

These are tool types in the Responses request, not local C# functions dispatched by `LocalToolDispatcher`.

| Tool | Purpose and configuration | Execution / result |
|---|---|---|
| `web_search` | Web search. The request sets `SearchContextSize` from `WebSearchContextSize`. | OpenAI-hosted; this application does not execute a local web-search function. |
| `image_generation` | Image generation. The request uses the application's image-generation settings: `ImageGenQuality`, `ImageGenSize`, `ImageGenOutputFormat`, `ImageGenOutputCompression`, `ImageGenBackground`, and `ImageGenModel`. Compression is passed only for `jpeg` and `webp` output formats. | OpenAI-hosted; generated image output is handled as part of the Responses result. |

When image generation is the only selected tool, the request selects it explicitly with `ToolChoice`; otherwise the configured tools use automatic choice.

## Application-local developer functions

These are `type: "function"` entries supplied to the model. The model can request one, but the application—not the model—executes it. The function schema rejects additional properties. Tool availability is controlled by `DeveloperToolsOptions` and is not guaranteed merely because a tool appears in this catalog.

### AI Image Editing

| Function | Purpose | Inputs | Availability / effects |
|---|---|---|---|
| `img_command` | Run one command through the application's restricted image-context console. It lets the model inspect and process images using existing `img` commands. | Required: `command` (one command string). | Available when **AI Image Editing** is selected under Available Tools. The session starts in the `img` context with its working directory at the User Images root. |

The model is instructed to begin with `help`; command-specific help such as `convert -h` is also available and returned as tool output. The current allowlist is `help`, `pwd`, `ls`, `cd`, `info`, `preview`, `mkdir`, `rm`, `cp`, `mv`, `resize`, `rotate`, `convert`, and `filter`. Only one command is accepted per call; shell chaining and pipelines are rejected. Commands and results are reported in the Developer Tools Activity window and recorded in a `dgb-<UTC date-time>.txt` log in User Images.

**This is not an operating-system shell and does not expose the other local developer functions, workspace tools, or database tools.** It uses the existing `img` context's User Images permissions; it is not an isolated, per-session filesystem sandbox. In particular, permitted file operations are not limited to files created by the AI, so the AI can affect other content within the existing image-context boundary. There is no WebP-animation creation command in this tool yet. This option is separate from the hosted **Image Generation** tool, which generates new images rather than invoking local image operations.

### Read-only workspace inspection

| Function | Purpose | Inputs | Availability / effects |
|---|---|---|---|
| `search_project_text` | Search text in allowed files under the configured workspace root; return relative paths, line numbers, and snippets. | Required: `query`. Optional: `glob`, `subpath`, `case_sensitive`, `max_results` (1–200). | Requires `SearchProjectTextEnabled`. Read-only. |
| `read_project_file` | Read a text file under the workspace root and return line-numbered text. | Required: `path`. Optional: `start_line`, `end_line` (each at least 1). | Requires `ReadProjectFileEnabled`. Read-only. |
| `list_project_files` | List allowed files under the workspace root. The result reports `total_files` and `truncated`. | Optional: `subpath`, `glob`, `max_results` (1–500; default 100). | Requires `ListProjectFilesEnabled`. Read-only. If truncated, narrow the listing or raise the limit; omitted paths must not be assumed absent. |

### Workspace file changes

| Function | Purpose | Inputs | Availability / effects |
|---|---|---|---|
| `write_project_file` | Create or write a text file inside the workspace root. | Required: `path`, `content`. Optional: `create_if_missing`, `overwrite_existing`. | Requires developer tools enabled, `WriteProjectFileEnabled`, and not `ReadOnlyOnly`. Writes are limited by the application's allowed file types and workspace guard. Subject to write-confirmation settings. |
| `replace_in_project_file` | Replace exact text in an existing allowed text file inside the workspace root. | Required: `path`, `find`, `replace`. Optional: `replace_all`, `expected_match_count` (at least 0). | Requires developer tools enabled, `ReplaceInProjectFileEnabled`, and not `ReadOnlyOnly`. Subject to write-confirmation settings. |

### Web development tools

| Function | Purpose | Inputs | Availability / effects |
|---|---|---|---|
| `validate_web_file` | Run an already-installed local vnu validator against one HTML (`.html`/`.htm`), CSS (`.css`), or SVG (`.svg`) workspace file. | Required: `path` (workspace-relative path). | Requires Developer Tools and an available workspace root. Uses the configured executable path in File > Settings > Web Tools... first, then known vnu aliases on `PATH`. Before launch, requires a user-approved fingerprint in the platform credential store and blocks if the checked fingerprint no longer matches. It does not download a validator or upload files. Disabled or unavailable vnu results in a no-validation message and optional W3C references. The AI calls it after creating/editing supported files and when the user explicitly asks for validation. Checks one file per call. |
| `check_javascript_syntax` | Parse a workspace `.js` file using `node --check`; the file is not executed. | Required: `path` (workspace-relative path). | Requires Developer Tools and an available workspace root. Uses the configured Node.js path first, then known aliases on `PATH`. Requires a user-approved executable fingerprint in the platform credential store and blocks if the checked fingerprint no longer matches. Missing/disabled Node.js results in a heads-up and installation/configuration suggestion. Syntax checking only; not linting or testing. |
| `get_web_tool_help` | Run `--help` for one configured, enabled known web tool (`vnu`, `node`, `linkinator`, `lychee`, or `w3c`) and return bounded output. | Required: `tool` (one of the known IDs). | Runs only the selected tool's help option; arbitrary commands are not accepted. Requires a matching user-approved fingerprint in the platform credential store. The exact command is shown in tool activity. |
| `check_project_links` | Check links in a local project folder using the configured checker priority. | Required: `folder` (workspace-relative; empty string means workspace root). Optional: `website_url` for W3C Link Checker, `check_external`, `check_css`, and `check_fragments`. | Requires Developer Tools and an available workspace root. In File > Settings > Web Tools..., users configure tools grouped by HTML, CSS, SVG, JavaScript syntax, and link-checking capabilities; settings show detected path, last-tested version/probe, command templates, and explicit fingerprint-approval controls. Exact executed commands appear in tool activity. Users can set link-checker priority. External checker executables require a matching user-approved fingerprint before execution; a mismatch is blocked until reviewed and approved again. Fingerprints are stored through Ktsu Credential Cache in the platform credential store (Windows) or libsecret (Linux). Standalone files are pinned individually; `.sh` launchers and Windows `.bat`/`.cmd` launchers pin regular files in the containing directory (external dependencies are not covered). Linkinator/Lychee are preferred for local folder scans; W3C Link Checker is only used with a reachable HTTP(S) URL. If no professional local-folder checker can run, the built-in fallback checks a limited set of HTML/CSS local references and explicitly recommends Linkinator or Lychee. External requests are optional for local checkers. Folder symlinks/reparse points or excessive safety-scan size are rejected. |
| `preview_web_project` | Serve a static project folder read-only on loopback and open it in the application’s Avalonia `NativeWebView` window. | Required: `folder` (workspace-relative; empty string means workspace root). Optional: `entry_file` (relative to folder; defaults to `index.html`). | Requires Developer Tools and an available workspace root. The AI is instructed to call it only when the user explicitly asks to preview/open a web page. The server is local and stops when the preview window closes; it does not publish files or run framework/build commands. Previewed HTML and JavaScript execute in the WebView. |

#### Web tool approval and system hardening

Approval records a fingerprint of the selected file or package and checks it before launch; it does not verify the publisher. A mismatch in the fingerprinted contents prevents launch. Dependencies outside the fingerprint scope, including dependencies loaded by extensionless scripts, can change without another approval. A writable file can also be replaced between the check and launch. Approved tools are not sandboxed and run with the application's user-account permissions.

For additional protection, restrict write access to tool installations, their dependencies, and their parent directories to trusted administrators, and use trusted sources for updates. Operating-system controls can provide further hardening, but require configuration and do not replace sandboxing:

- **Linux:** [fs-verity](https://docs.kernel.org/filesystems/fsverity.html) protects individual read-only files against corruption; for protection against malicious replacement, pair it with authenticated digests or an enforced integrity policy such as IMA appraisal, and protect the containing directories.
- **Windows:** Restrict installation-directory and dependency permissions using Windows access controls. [App Control for Business](https://learn.microsoft.com/en-us/windows/security/application-security/application-control/app-control-for-business/appcontrol) can restrict which code is allowed to run through policies; coverage varies by code and script host.

These controls are administered outside the application and are not enabled or verified by it.

### .NET project operations

| Function | Purpose | Inputs | Availability / effects |
|---|---|---|---|
| `create_dotnet_solution` | Create a constrained .NET solution and one project in a new direct-child folder under the workspace root. | Required: `solution_name`, `project_name`, `template`, `output_directory`. Optional: `framework`. Supported templates in the schema: `console`, `classlib`, `wpf`, `winforms`, `webapi`, `mvc`, `xunit`. | Requires developer tools enabled, `CreateDotNetSolutionEnabled`, and not `ReadOnlyOnly`. The application constructs the `dotnet` operation; arbitrary shell commands are not accepted. May update the active workspace root to the created folder. Subject to execution-confirmation settings. |
| `build_dotnet_project` | Build an existing .NET project or solution and return bounded build output. | Required: `target_path` (`.csproj`, `.sln`, or `.slnx`). Optional: `configuration` (`Debug` or `Release`; default `Debug`). | Requires developer tools enabled, `BuildDotNetProjectEnabled`, and not `ReadOnlyOnly`. Subject to execution-confirmation settings. |
| `test_dotnet_project` | Run `dotnet test` for a project or solution and return bounded output and the command exit status. A successful command does not necessarily mean tests were discovered. | Required: `target_path` (`.csproj`, `.sln`, or `.slnx`). Optional: `configuration` (`Debug` or `Release`; default `Debug`). | Requires developer tools enabled, `TestDotNetProjectEnabled`, and not `ReadOnlyOnly`. Uses the build timeout and is subject to execution-confirmation settings. Testing can build and execute project code. |
| `clean_dotnet_project` | Clean build outputs for a project or solution. A solution target cleans all projects in it. | Required: `target_path` (`.csproj`, `.sln`, or `.slnx`). Optional: `configuration` (`Debug` or `Release`; default `Debug`). | Requires developer tools enabled, `BuildDotNetProjectEnabled`, and not `ReadOnlyOnly`. Subject to execution-confirmation settings. |
| `rebuild_dotnet_project` | Clean and then build a project or solution. A solution target rebuilds all projects in it. | Required: `target_path` (`.csproj`, `.sln`, or `.slnx`). Optional: `configuration` (`Debug` or `Release`; default `Debug`). | Requires developer tools enabled, `BuildDotNetProjectEnabled`, and not `ReadOnlyOnly`. Subject to execution-confirmation settings. |
| `run_dotnet_project` | Run an already-built .NET project using `dotnet run --no-build`; the application tracks the process. | Required: `project_path` (`.csproj`). Optional: `configuration` (`Debug` or `Release`; default `Debug`). | Requires developer tools enabled, `RunDotNetProjectEnabled`, and not `ReadOnlyOnly`. Subject to execution-confirmation settings. |

### Processes started by Developer Tools

| Function | Purpose | Inputs | Availability / effects |
|---|---|---|---|
| `get_running_processes` | List processes launched by Developer Tools in this application instance. | None. | Included with the `RunDotNetProjectEnabled` tools. Read-only process information. |
| `get_process_output` | Return bounded standard output and standard error for a Developer Tools-launched process. | Required: `process_id`. | Included with the `RunDotNetProjectEnabled` tools. Read-only process information. |
| `stop_running_process` | Stop a process previously launched by Developer Tools. | Required: `process_id`. | Included with the `RunDotNetProjectEnabled` tools; classified as an execution tool for confirmation purposes. Stops a tracked process. |

## Local function call lifecycle and safeguards

1. `GetToolsForCurrentSelection()` adds the selected hosted tools. `GetLocalFunctionTools(...)` adds local function definitions allowed by `DeveloperToolsOptions`; MCP definitions, when present, are appended separately.
2. The request uses automatic tool choice when tools are available, except that image generation alone is explicitly selected.
3. The Responses API may return a function-call request. `RunToolLoopAsync(...)` classifies local calls as read/default, write, or project/process execution calls. It uses `LocalToolDispatcher`, the file/search/project services, and `WorkspaceGuard` to handle internal developer functions.
4. Confirmation requirements come from the relevant settings: `RequireConfirmation`, `RequireWriteConfirmation`, or `RequireExecutionConfirmation`. The application asks through `confirmLocalCallAsync` when a confirmation is required **and** that callback is supplied. A denied call is returned to the model as a failed tool output; an approved call is executed and its output is sent back in a `function_call_output`.
5. The request loop continues until the model returns a response with no further function calls.

Local file and process operations are intended to be handled deterministically; the request disables parallel tool calls when developer tools are enabled (or MCP tools are present).

> Confirmation is an application-level safeguard, not a property of the Responses API function schema. Verify that the calling UI supplies the confirmation callback whenever confirmation is intended to be enforced.

## Maintenance checklist for new tools

- [ ] Put the tool in the correct category: OpenAI-hosted, application-local function, or MCP.
- [ ] Document the exact API-facing name and the user-visible purpose.
- [ ] Record required/optional arguments, validation limits, availability switches, and read/write/execute effects.
- [ ] Describe approval behavior, workspace boundaries, and any data returned to the model.
- [ ] Update dispatcher/hosted-tool configuration and tests alongside this inventory.
