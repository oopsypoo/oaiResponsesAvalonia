using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using oaiResponsesAvalonia;
using oaiResponsesAvalonia.Data;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace oaiResponsesAvalonia.Services;

[Flags]
// Console-only permissions; these do not define or replace the AI/developer-tool access policy.
internal enum ConsoleOperationCapability
{
    None = 0,
    List = 1,
    Read = 2,
    Search = 4,
    ContextSwitch = 8,
    DatabaseRead = 16,
    ImageRead = 32,
    ImageWrite = 64
}

internal enum ConsoleContext
{
    Application,
    Database,
    Workspace,
    Images
}

/// <summary>
/// Implements constrained application commands, not an operating-system shell. Commands are dispatched by the active filesystem or database context.
/// </summary>
internal sealed partial class AppConsoleService
{
    private const int MaximumFileBytes = 32 * 1024;
    private const int MaximumListItems = 200;
    private const int MaximumDatabaseOutputCharacters = 200_000;
    private readonly string _rootDirectory;
    private string _currentDirectory;
    private bool _workspaceEnabled;
    private string? _workspaceRootDirectory;
    private string? _workspaceCurrentDirectory;
    private string? _connectedDatabasePath;
    private ImageLibraryService? _imageLibrary;
    private string? _applicationImagesRoot;
    private string? _userImagesRoot;
    private string _userImagesDisplayName = "user";
    private ImageBrowserLocation? _imageLocation;
    private string? _imageCurrentDirectory;


    public ConsoleContext ActiveContext { get; private set; } = ConsoleContext.Application;
    internal ImageLibraryService? ImageLibrary => _imageLibrary;
    private int? _databaseSessionId;
    private int? _databaseMessageId;
    private bool _databaseMediaDirectory;
    private int? _databaseMediaId;
    private bool _databaseConnected;

    public AppConsoleService(bool developerToolsEnabled = false, string? workspaceRoot = null)
    {
        _rootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.DataDirectory));
        Directory.CreateDirectory(_rootDirectory);
        _currentDirectory = _rootDirectory;

        string? normalizedWorkspaceRoot = !string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot))
            : null;
        _workspaceEnabled = developerToolsEnabled && normalizedWorkspaceRoot is not null && !IsReparsePoint(normalizedWorkspaceRoot);
        _workspaceRootDirectory = normalizedWorkspaceRoot;
        _workspaceCurrentDirectory = normalizedWorkspaceRoot;
    }

    public AppConsoleWorkspaceConfigurationChange? UpdateWorkspaceConfiguration(bool developerToolsEnabled, string? workspaceRoot)
    {
        string? normalizedWorkspaceRoot = !string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot)
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot))
            : null;
        bool nextWorkspaceEnabled = developerToolsEnabled && normalizedWorkspaceRoot is not null && !IsReparsePoint(normalizedWorkspaceRoot);
        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool rootChanged = !string.Equals(_workspaceRootDirectory, normalizedWorkspaceRoot, pathComparison);
        bool wasWorkspaceActive = ActiveContext == ConsoleContext.Workspace;
        bool wasWorkspaceEnabled = _workspaceEnabled;

        _workspaceRootDirectory = normalizedWorkspaceRoot;
        _workspaceEnabled = nextWorkspaceEnabled;
        if (rootChanged)
            _workspaceCurrentDirectory = normalizedWorkspaceRoot;

        if (wasWorkspaceActive && !nextWorkspaceEnabled)
        {
            ActiveContext = ConsoleContext.Application;
            string reason = !developerToolsEnabled
                ? "Developer Tools turned off. Workspace access revoked; switched to app context."
                : "Workspace root is unavailable. Workspace access revoked; switched to app context.";
            return new AppConsoleWorkspaceConfigurationChange(reason, CancelActiveWorkspacePager: true);
        }

        if (!nextWorkspaceEnabled && wasWorkspaceEnabled)
        {
            string reason = !developerToolsEnabled
                ? "Developer Tools turned off; workspace context is now unavailable."
                : "Workspace root is unavailable; workspace context is now unavailable.";
            return new AppConsoleWorkspaceConfigurationChange(reason, CancelActiveWorkspacePager: false);
        }

        if (rootChanged)
        {
            string newRoot = normalizedWorkspaceRoot ?? "(not configured or unavailable)";
            string resetNotice = wasWorkspaceActive && nextWorkspaceEnabled ? " Workspace context reset to its root." : string.Empty;
            return new AppConsoleWorkspaceConfigurationChange($"Workspace root changed. New workspace root: {newRoot}.{resetNotice}", CancelActiveWorkspacePager: wasWorkspaceActive);
        }

        if (!wasWorkspaceEnabled && nextWorkspaceEnabled)
            return new AppConsoleWorkspaceConfigurationChange($"Developer Tools enabled. Workspace context is available at {normalizedWorkspaceRoot}.", CancelActiveWorkspacePager: false);

        return null;
    }

    public string Prompt => ActiveContext switch
    {
        ConsoleContext.Database => $"db[{Path.GetFileName(_connectedDatabasePath)}]:{GetDatabaseLocation()} $ ",
        ConsoleContext.Workspace => $"workspace:{GetRelativeCurrentDirectory(workspace: true)} $ ",
        ConsoleContext.Images => $"img:{GetImagePromptLocation()} $ ",
        _ => $"app:~{GetRelativeCurrentDirectory()} $ "
    };

    private string CurrentFilesystemRoot => ActiveContext == ConsoleContext.Workspace
        ? _workspaceRootDirectory ?? throw new InvalidOperationException("workspace context is not configured.")
        : _rootDirectory;

    private string CurrentFilesystemDirectory => ActiveContext == ConsoleContext.Workspace
        ? _workspaceCurrentDirectory ?? CurrentFilesystemRoot
        : _currentDirectory;

    private ConsoleOperationCapability AllowedCapabilities => ActiveContext switch
    {
        ConsoleContext.Workspace => ConsoleOperationCapability.List | ConsoleOperationCapability.Read | ConsoleOperationCapability.Search | ConsoleOperationCapability.ContextSwitch,
        ConsoleContext.Images => ConsoleOperationCapability.List | ConsoleOperationCapability.Read | ConsoleOperationCapability.Search | ConsoleOperationCapability.ImageRead | ConsoleOperationCapability.ImageWrite | ConsoleOperationCapability.ContextSwitch,
        ConsoleContext.Database => ConsoleOperationCapability.List | ConsoleOperationCapability.Search | ConsoleOperationCapability.ContextSwitch | ConsoleOperationCapability.DatabaseRead,
        _ => ConsoleOperationCapability.List | ConsoleOperationCapability.Read | ConsoleOperationCapability.Search | ConsoleOperationCapability.ContextSwitch | ConsoleOperationCapability.DatabaseRead
    };

    public AppConsoleResult Execute(string commandLine)
    {
        try
        {
            List<string> args = ExpandShortOptions(TokenizeCommandLine(commandLine));
            if (args.Count == 0)
                return new AppConsoleResult(string.Empty, Prompt);

            string pagerMode = string.Empty;
            string[]? pipedGrepArguments = null;
            int pipeIndex = args.IndexOf("|");
            if (pipeIndex >= 0)
            {
                if (pipeIndex == 0 || args.IndexOf("|", pipeIndex + 1) >= 0 || pipeIndex == args.Count - 1)
                    throw new InvalidOperationException("usage: <command> | grep <search-term> OR <command> | more|less");

                string[] pipeCommand = args.Skip(pipeIndex + 1).ToArray();
                if (pipeCommand[0].Equals("grep", StringComparison.OrdinalIgnoreCase))
                {
                    if (pipeCommand.Length == 1)
                        throw new InvalidOperationException("usage: <command> | grep <search-term>");
                    pipedGrepArguments = pipeCommand.Skip(1).ToArray();
                }
                else if (pipeCommand.Length == 1 && pipeCommand[0].ToLowerInvariant() is "more" or "less")
                {
                    pagerMode = pipeCommand[0].ToLowerInvariant();
                }
                else
                {
                    throw new InvalidOperationException("usage: <command> | grep <search-term> OR <command> | more|less");
                }
                args = args.Take(pipeIndex).ToList();
            }

            if (pipedGrepArguments?.Any(IsHelpOption) == true)
            {
                if (pipedGrepArguments.Length != 1)
                    throw new InvalidOperationException("-h/--help cannot be combined with other parameters.");
                return new AppConsoleResult(GetCommandHelp(["grep"]), Prompt, PagerMode: pagerMode);
            }

            int helpIndex = args.FindIndex(IsHelpOption);
            if (helpIndex >= 0)
            {
                if (helpIndex != args.Count - 1 || helpIndex > 1)
                    throw new InvalidOperationException("-h/--help cannot be combined with other parameters.");
                string[] helpArgs = args.Take(helpIndex).ToArray();
                return new AppConsoleResult(GetCommandHelp(helpArgs), Prompt, PagerMode: pagerMode);
            }

            string command = args[0].ToLowerInvariant();
            bool grepReadsFile = command == "grep" && args.Skip(1).Count(argument => !argument.StartsWith("-", StringComparison.Ordinal)) > 1;
            List<TerminalImagePreview>? imagePreviews = null;
            string[]? openImagePaths = null;
            int previewWidth = 8;
            int previewHeight = 4;
            EnsureCommandCapability(command, grepReadsFile);
            if (pipedGrepArguments is not null)
                EnsureCapability(ConsoleOperationCapability.Search, "grep");
            string output = command switch
            {
                "help" => GetContextHelpText(),
                "pwd" => ActiveContext == ConsoleContext.Database ? GetDatabaseLocation() : ActiveContext == ConsoleContext.Images ? GetImageWorkingDirectory() : CurrentFilesystemDirectory,
                "ls" => ActiveContext == ConsoleContext.Database ? ListDatabaseLocation(args.Skip(1).ToArray()) : ListDirectory(args.Skip(1).ToArray()),
                "cd" => ActiveContext == ConsoleContext.Database ? ChangeDatabaseLocation(args.Skip(1).ToArray()) : ActiveContext == ConsoleContext.Images ? ChangeImageDirectory(args.Skip(1).ToArray()) : ChangeDirectory(args.Skip(1).ToArray()),
                "cat" when ActiveContext != ConsoleContext.Database => ReadFile(args.Skip(1).ToArray()),
                "cat" => throw new InvalidOperationException("cat is a filesystem-context command. Switch to application or workspace context to use it."),
                "grep" => Grep(args.Skip(1).ToArray(), null),
                "workspace" => EnterWorkspace(args.Skip(1).ToArray()),
                "img" => EnterImages(args.Skip(1).ToArray()),
                "info" => GetImageInfo(args.Skip(1).ToArray()),
                "preview" => CreateTerminalImagePreview(args.Skip(1).ToArray(), out imagePreviews, out openImagePaths, out previewWidth, out previewHeight),
                "mkdir" or "rm" or "cp" or "mv" or "resize" or "rotate" or "convert" or "filter" or "svgwebp" or "svgpng" => ExecuteImageWrite(command, args.Skip(1).ToArray()),
                "app" or "application" => SwitchToApplication(args.Skip(1).ToArray()),
                "database" => SwitchToDatabase(args.Skip(1).ToArray()),
                "connect" => ConnectDatabase(args.Skip(1).ToArray()),
                "disconnect" => DisconnectDatabase(args.Skip(1).ToArray()),
                "sessions" => HandleSessions(args.Skip(1).ToArray()),
                "find" => FindSessions(args.Skip(1).ToArray()),
                "tables" => HandleTables(args.ToArray()),
                "describe" => HandleDescribe(args.Skip(1).ToArray()),
                "messages" => HandleMessages(args.Skip(1).ToArray()),
                "show" when ActiveContext == ConsoleContext.Database => ShowCurrentDatabaseMessage(args.Skip(1).ToArray()),
                "columns" when ActiveContext == ConsoleContext.Database && args.Count == 1 => ListCurrentMessageColumns(),
                "columns" when ActiveContext == ConsoleContext.Database => throw new InvalidOperationException("usage: columns"),
                "columns" => throw new InvalidOperationException("columns is available only in the database context."),
                "show" => throw new InvalidOperationException("show is available only in the database context."),
                "db" => HandleDatabaseAlias(args.Skip(1).ToArray()),
                "clear" => "\u001b[2J\u001b[H",
                "quit" or "exit" => "Goodbye.",
                _ => $"{command}: command not found. Type 'help' to see available commands."
            };

            if (pipedGrepArguments is not null)
                output = Grep(pipedGrepArguments, output);

            bool closeWindow = command is "quit" or "exit";
            bool knownCommand = command is "help" or "pwd" or "ls" or "cd" or "cat" or "grep" or
                "connect" or "disconnect" or "workspace" or "img" or "info" or "preview" or "mkdir" or "rm" or "cp" or "mv" or "resize" or "rotate" or "convert" or "filter" or "svgwebp" or "svgpng" or "app" or "application" or "database" or "sessions" or "find" or "tables" or "describe" or "messages" or "show" or "columns" or "db" or "clear" or "quit" or "exit";
            string kind = !knownCommand ? "error" : command is "connect" or "disconnect" or "workspace" or "img" or "app" or "application" or "database" ? "success" : "normal";
            return new AppConsoleResult(output, closeWindow ? string.Empty : Prompt, closeWindow, kind, pagerMode, imagePreviews, openImagePaths, previewWidth, previewHeight);
        }
        catch (Exception ex)
        {
            string diagnosticSuffix = ex.Data["SvgDiagnosticPath"] is string path
                ? $" (SVG diagnostic bundle: {path})"
                : string.Empty;
            return new AppConsoleResult($"error: {ex.Message}{diagnosticSuffix}", Prompt, Kind: "error");
        }
    }

    private void EnsureCommandCapability(string command, bool grepReadsFile = false)
    {
        if (command == "connect" && ActiveContext != ConsoleContext.Application)
            throw new InvalidOperationException("switch to application context before connecting to a database.");
        if (command is "info" or "preview" or "mkdir" or "rm" or "cp" or "mv" or "resize" or "rotate" or "convert" or "filter" or "svgwebp" or "svgpng" && ActiveContext != ConsoleContext.Images)
            throw new InvalidOperationException($"'{command}' requires the img context. Use 'img' to enter it.");
        if (command is "sessions" or "find" or "tables" or "describe" or "messages" or "show" or "columns" && ActiveContext != ConsoleContext.Database)
            throw new InvalidOperationException($"'{command}' requires the database context. Use 'database' to switch contexts.");

        ConsoleOperationCapability required = command switch
        {
            "ls" => ConsoleOperationCapability.List,
            "info" or "preview" => ConsoleOperationCapability.ImageRead,
            "mkdir" or "rm" or "cp" or "mv" or "resize" or "rotate" or "convert" or "filter" or "svgwebp" or "svgpng" => ConsoleOperationCapability.ImageWrite,
            "cat" => ConsoleOperationCapability.Read,
            "grep" => ConsoleOperationCapability.Search | (grepReadsFile ? ConsoleOperationCapability.Read : ConsoleOperationCapability.None),
            "connect" or "disconnect" or "workspace" or "img" or "app" or "application" or "database" => ConsoleOperationCapability.ContextSwitch,
            "sessions" or "find" or "tables" or "describe" or "messages" or "show" or "columns" => ConsoleOperationCapability.DatabaseRead,
            "db" => ConsoleOperationCapability.DatabaseRead,
            _ => ConsoleOperationCapability.None
        };

        EnsureCapability(required, command);
    }

    private void EnsureCapability(ConsoleOperationCapability required, string operation)
    {
        if ((AllowedCapabilities & required) != required)
            throw new InvalidOperationException($"'{operation}' is not available in the {ActiveContext.ToString().ToLowerInvariant()} context.");
    }

    private string EnterWorkspace(string[] args)
    {
        if (args.Length != 0)
            throw new InvalidOperationException("usage: workspace");
        if (!_workspaceEnabled || _workspaceRootDirectory is null)
            throw new InvalidOperationException("workspace context is unavailable. Enable Developer Tools and configure an existing workspace root first.");

        ActiveContext = ConsoleContext.Workspace;
        return $"workspace context active at {_workspaceRootDirectory} (read-only).";
    }

    private string EnterImages(string[] args)
    {
        if (args.Length != 0)
            throw new InvalidOperationException("usage: img");

        EnsureImageLibrary();
        _imageLocation = null;
        _imageCurrentDirectory = null;
        ActiveContext = ConsoleContext.Images;
        return $"img context active. Application Images are read-only; mkdir, rm, cp, mv, resize, rotate, convert and filter write only inside the User Images folder '{_userImagesDisplayName}' at {_userImagesRoot}.";
    }

    private void EnsureImageLibrary()
    {
        if (_imageLibrary is not null)
            return;

        AppSettings settings = AppSettings.LoadSettings();
        string applicationImages = Path.GetFullPath(Path.Combine(settings.AppRoot, settings.ImagesFolder));
        string userImages = settings.GetSavedImagesDirectory(applicationImages);
        string configuredUserName = settings.SavedImagesFolder?.Trim() ?? string.Empty;
        string displayName = Path.IsPathFullyQualified(configuredUserName)
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(configuredUserName))
            : configuredUserName;
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = "user-images";

        _imageLibrary = new ImageLibraryService(applicationImages, userImages);
        _applicationImagesRoot = _imageLibrary.GetRoot(ImageBrowserLocation.ApplicationImages);
        _userImagesRoot = _imageLibrary.GetRoot(ImageBrowserLocation.UserImages);
        _userImagesDisplayName = displayName;
    }

    private string GetImagePromptLocation()
    {
        if (_imageLocation is not ImageBrowserLocation location || _imageCurrentDirectory is null)
            return "/";

        string rootName = location == ImageBrowserLocation.ApplicationImages ? "images" : _userImagesDisplayName;
        string relative = Path.GetRelativePath(_imageLibrary!.GetRoot(location), _imageCurrentDirectory);
        return "/" + rootName + (relative == "." ? string.Empty : "/" + relative.Replace(Path.DirectorySeparatorChar, '/'));
    }

    private string GetImageWorkingDirectory()
    {
        EnsureImageLibrary();
        if (_imageLocation is not ImageBrowserLocation location || _imageCurrentDirectory is null)
            return $"images: {_applicationImagesRoot}{Environment.NewLine}{_userImagesDisplayName}: {_userImagesRoot}";

        return _imageCurrentDirectory;
    }

    private string ListImageDirectory(string[] args)
    {
        EnsureImageLibrary();
        LsOptions options = ParseLsArgs(args);
        string[] paths = options.Paths;
        bool showHidden = options.ShowHidden;
        bool detailed = options.Detailed;

        if (paths.Length == 1 && paths[0] == "@")
            return ListPreviewImages();

        string? directoryAtRoot = null;
        if (_imageLocation is null || _imageCurrentDirectory is null)
        {
            if (paths.Length == 0)
                return $"images/  (Application Images){Environment.NewLine}{_userImagesDisplayName}/  (User Images)";

            string rootName = paths[0];
            if (rootName.Equals("images", StringComparison.OrdinalIgnoreCase) || rootName.Equals("application", StringComparison.OrdinalIgnoreCase))
                directoryAtRoot = _applicationImagesRoot;
            else if (rootName.Equals("user", StringComparison.OrdinalIgnoreCase) || rootName.Equals(_userImagesDisplayName, StringComparison.OrdinalIgnoreCase))
                directoryAtRoot = _userImagesRoot;
            else
                throw new DirectoryNotFoundException($"no image location named '{rootName}'. Use 'ls' to see the available roots.");
        }

        if (paths.Length == 1 && HasWildcard(paths[0]) && directoryAtRoot is null)
            return ListWildcardEntries(paths[0], options, images: true);

        string directory = directoryAtRoot ?? (paths.Length == 0 ? _imageCurrentDirectory! : ResolveImageDirectory(paths[0]));
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"not a directory: {paths.FirstOrDefault() ?? directory}");

        return FormatLsEntries(Directory.EnumerateFileSystemEntries(directory), options) ?? "(empty)";
    }

    private string ChangeImageDirectory(string[] args)
    {
        if (args.Length > 1)
            throw new InvalidOperationException("usage: cd [path]");
        EnsureImageLibrary();

        string target = args.FirstOrDefault() ?? "/";
        if (target is "/" or "~")
        {
            _imageLocation = null;
            _imageCurrentDirectory = null;
            return string.Empty;
        }

        if (_imageLocation is null || _imageCurrentDirectory is null)
        {
            if (target.Equals("images", StringComparison.OrdinalIgnoreCase) || target.Equals("application", StringComparison.OrdinalIgnoreCase))
            {
                _imageLocation = ImageBrowserLocation.ApplicationImages;
                _imageCurrentDirectory = _imageLibrary!.GetRoot(_imageLocation.Value);
                return string.Empty;
            }
            if (target.Equals("user", StringComparison.OrdinalIgnoreCase) || target.Equals(_userImagesDisplayName, StringComparison.OrdinalIgnoreCase))
            {
                _imageLocation = ImageBrowserLocation.UserImages;
                _imageCurrentDirectory = _imageLibrary!.GetRoot(_imageLocation.Value);
                return string.Empty;
            }
            throw new DirectoryNotFoundException($"no image location named '{target}'. Use 'ls' to see the available roots.");
        }

        string currentRoot = _imageLibrary!.GetRoot(_imageLocation.Value);
        if (target == ".." && string.Equals(_imageCurrentDirectory, currentRoot, GetPathComparison()))
        {
            _imageLocation = null;
            _imageCurrentDirectory = null;
            return string.Empty;
        }

        string destination = ResolveImageDirectory(target);
        if (!Directory.Exists(destination))
            throw new DirectoryNotFoundException($"no such image folder: {target}");
        _imageCurrentDirectory = _imageLibrary.GetSafeCurrentDirectory(_imageLocation.Value, destination);
        return string.Empty;
    }

    private string ResolveImageDirectory(string path)
    {
        if (_imageLocation is not ImageBrowserLocation location || _imageCurrentDirectory is null)
            throw new InvalidOperationException("choose an image root first with 'cd images' or 'cd user'.");
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("path cannot be empty.");

        string root = _imageLibrary!.GetRoot(location);
        string normalized = path.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized) && !path.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("absolute host paths are not available; use a path relative to the selected image root.");
        string candidate = path.StartsWith("/", StringComparison.Ordinal)
            ? Path.Combine(root, normalized.TrimStart(Path.DirectorySeparatorChar))
            : Path.Combine(_imageCurrentDirectory, normalized);
        candidate = Path.GetFullPath(candidate);
        string safeDirectory = _imageLibrary.GetSafeCurrentDirectory(location, candidate);
        EnsureImageNoReparsePoints(location, safeDirectory);
        return safeDirectory;
    }

    private string ResolveImageFilePath(string path)
    {
        if (_imageLocation is not ImageBrowserLocation location || _imageCurrentDirectory is null)
            throw new InvalidOperationException("select an image root with 'cd images' or 'cd user' before reading a file.");
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("path cannot be empty.");

        string root = _imageLibrary!.GetRoot(location);
        string normalized = path.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized) && !path.StartsWith("/", StringComparison.Ordinal))
            throw new InvalidOperationException("absolute host paths are not available; use a path relative to the selected image root.");
        string filePath = Path.GetFullPath(path.StartsWith("/", StringComparison.Ordinal)
            ? Path.Combine(root, normalized.TrimStart(Path.DirectorySeparatorChar))
            : Path.Combine(_imageCurrentDirectory, normalized));
        string parent = Path.GetDirectoryName(filePath) ?? root;
        _imageLibrary.GetSafeCurrentDirectory(location, parent);
        EnsureImageNoReparsePoints(location, filePath);
        return filePath;
    }

    private void EnsureImageNoReparsePoints(ImageBrowserLocation location, string path)
    {
        string root = _imageLibrary!.GetRoot(location);
        string fullPath = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, GetPathComparison()))
            throw new InvalidOperationException("path is outside the selected image root.");

        string current = root;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && IsReparsePoint(current))
                throw new InvalidOperationException("symbolic links and reparse points are not followed by the app console.");
        }
    }

    private string CreateTerminalImagePreview(string[] args, out List<TerminalImagePreview>? imagePreviews, out string[]? openImagePaths, out int previewWidth, out int previewHeight)
    {
        imagePreviews = null;
        openImagePaths = null;
        previewWidth = 8;
        previewHeight = 4;
        bool openInWindow = false;
        var patterns = new List<string>();
        for (int index = 0; index < args.Length; index++)
        {
            string argument = args[index];
            if (argument is "-o" or "--open")
            {
                openInWindow = true;
                continue;
            }
            string? sizeValue = argument == "-s"
                ? index + 1 < args.Length ? args[++index] : throw new InvalidOperationException("-s requires a size such as 8x4.")
                : argument.StartsWith("--size=", StringComparison.Ordinal) ? argument[7..] : null;
            if (sizeValue is not null)
            {
                string[] dimensions = sizeValue.Split('x', 'X');
                if (dimensions.Length != 2 || !int.TryParse(dimensions[0], out previewWidth) || !int.TryParse(dimensions[1], out previewHeight) || previewWidth < 1 || previewWidth > 40 || previewHeight < 1 || previewHeight > 20)
                    throw new InvalidOperationException("preview size must be width x height (for example, 8x4); width must be 1-40 and height 1-20.");
                continue;
            }
            if (argument.StartsWith("-", StringComparison.Ordinal))
                throw new InvalidOperationException($"unknown preview option: {argument}");
            patterns.Add(argument);
        }
        if (patterns.Count == 0)
            throw new InvalidOperationException("usage: preview [-o|--open] [-s <width>x<height>|--size=<width>x<height>] <image-or-pattern ...>");
        args = patterns.ToArray();
        if (args.Length == 0)
            throw new InvalidOperationException("usage: preview <image-or-pattern ...>");
        if ((_imageLocation is null || _imageCurrentDirectory is null) && args.Any(p => !ImgCommandHelpers.IsPreviewReference(p)))
            throw new InvalidOperationException("select an image root with 'cd images' or 'cd user' before using preview (or use @N preview references).");
        if (args.Any(Path.IsPathRooted))
            throw new InvalidOperationException("image paths must be relative to the selected image folder.");

        string[] imagePaths = args
            .SelectMany(pattern => ExpandFileMatches(pattern, workspace: false, images: true))
            .Distinct(PathComparer)
            .ToArray();
        const int maximumPreviewCount = 24;
        string[] displayedPaths = imagePaths.Take(maximumPreviewCount).ToArray();
        if (openInWindow)
        {
            openImagePaths = displayedPaths;
            string openOmittedMessage = imagePaths.Length > displayedPaths.Length
                ? $" Showing the first {displayedPaths.Length} of {imagePaths.Length} matches."
                : string.Empty;
            return $"Opening {displayedPaths.Length} image(s) in the inspector.{openOmittedMessage}";
        }
        foreach (string imagePath in displayedPaths)
            EnsureImageNoReparsePoints(IsUnderRoot(_applicationImagesRoot!, imagePath) ? ImageBrowserLocation.ApplicationImages : ImageBrowserLocation.UserImages, imagePath);

        // Tiles are only a few cells wide, so decode them at roughly 2x cell pixels instead of 320px.
        int thumbnailSize = Math.Clamp(Math.Max(previewWidth * 16, previewHeight * 32), 96, 512);
        ImageLibraryService imageLibrary = _imageLibrary!;
        imagePreviews = displayedPaths
            .AsParallel()
            .AsOrdered()
            .Select(imagePath => new TerminalImagePreview(
                Path.GetFileName(imagePath),
                Convert.ToBase64String(imageLibrary.CreateThumbnail(imagePath, thumbnailSize))))
            .ToList();

        string omittedMessage = imagePaths.Length > displayedPaths.Length
            ? $" Showing the first {displayedPaths.Length} of {imagePaths.Length} matches."
            : string.Empty;
        return $"Rendering {displayedPaths.Length} read-only image preview(s).{omittedMessage}";
    }

    private string GetImageInfo(string[] args)
    {
        if (args.Length == 0)
            throw new InvalidOperationException("usage: info <image-pattern ...>");
        if ((_imageLocation is null || _imageCurrentDirectory is null) && args.Any(p => !ImgCommandHelpers.IsPreviewReference(p)))
            throw new InvalidOperationException("select an image root with 'cd images' or 'cd user' before using info (or use @N preview references).");
        if (args.Any(Path.IsPathRooted))
            throw new InvalidOperationException("image paths must be relative to the selected image folder.");

        string[] imagePaths = args.SelectMany(pattern => ExpandFileMatches(pattern, workspace: false, images: true)).Distinct(PathComparer).ToArray();
        var imageInfo = imagePaths.Select(imagePath =>
        {
            ImageAssetPreview preview = _imageLibrary!.CreatePreview(imagePath);
            return $"Name: {Path.GetFileName(imagePath)}{Environment.NewLine}Path: {imagePath}{Environment.NewLine}Dimensions: {preview.Width} × {preview.Height}{Environment.NewLine}Format: {preview.Format}{Environment.NewLine}Frames: {preview.FrameCount}{Environment.NewLine}Transparency: {(preview.HasTransparency ? "yes" : "no")}";
        });
        return string.Join(Environment.NewLine + Environment.NewLine, imageInfo);


    }

    private static StringComparison GetPathComparison() => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private string SwitchToApplication(string[] args)
    {
        if (args.Length != 0)
            throw new InvalidOperationException("usage: app");
        ActiveContext = ConsoleContext.Application;
        return "application-data context active.";
    }

    private string SwitchToDatabase(string[] args)
    {
        if (args.Length != 0)
            throw new InvalidOperationException("usage: database");
        EnsureDatabaseConnected();
        ActiveContext = ConsoleContext.Database;
        return $"database context active: {Path.GetFileName(_connectedDatabasePath)}.";
    }

    private string HandleDatabaseAlias(string[] args)
    {
        if (args.Length == 0 || (args.Length == 1 && args[0].Equals("help", StringComparison.OrdinalIgnoreCase)))
            return GetDatabaseHelpText();
        return HandleDatabaseBrowser(args);
    }

    private string GetContextHelpText() => ActiveContext switch
    {
        ConsoleContext.Database => GetDatabaseHelpText(),
        ConsoleContext.Workspace => FormatContextHelp(WorkspaceHelpText),
        ConsoleContext.Images => FormatContextHelp(ImagesHelpText),
        _ => FormatContextHelp(FilesystemHelpText)
    };

    // Keep help content below as plain text. Apply ANSI styling only in these helpers; never embed
    // escape sequences in descriptions. Leave prose uncolored, reserve green for examples/code, and
    // preserve the existing warning/error output paths. Keep terminal.js's pager ANSI-aware.
    private const string HelpReset = "\u001b[0m";
    private const string HelpCommandStyle = "\u001b[1;96m"; // Bright cyan, bold.
    private const string HelpSubcommandStyle = "\u001b[1;97m"; // White, bold.
    private const string HelpFlagStyle = "\u001b[96m"; // Cyan.
    private const string HelpPlaceholderStyle = "\u001b[3;93m"; // Italic bright yellow.
    private const string HelpHeadingStyle = "\u001b[1;95m"; // Bold bright magenta.
    private const string HelpExampleStyle = "\u001b[32m"; // Green; use for command examples only.

    private static string FormatHelpHeading(string heading) => HelpHeadingStyle + heading + HelpReset;

    private static string FormatContextHelp(string text)
    {
        // Avoid double styling when database help is reached through the context-help dispatcher.
        if (text.Contains("\u001b[", StringComparison.Ordinal))
            return text;

        string[] lines = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        var formatted = new StringBuilder();
        for (int index = 0; index < lines.Length; index++)
        {
            if (index > 0)
                formatted.Append('\n');

            string line = lines[index];
            if (line is "NAVIGATION" or "COLUMNS AND SEARCH" or "NOTES")
            {
                formatted.Append(FormatHelpHeading(line));
                continue;
            }
            int separator = line.StartsWith("  ", StringComparison.Ordinal) ? line.IndexOf("  ", 2, StringComparison.Ordinal) : -1;
            if (separator > 2)
            {
                string usage = line[2..separator].TrimEnd();
                formatted.Append("  ").Append(FormatHelpUsage(usage)).Append(line[(2 + usage.Length)..]);
            }
            else
            {
                formatted.Append(line);
            }
        }
        return formatted.ToString();
    }

    private static string FormatHelpUsage(string usage)
    {
        string[] tokens = usage.Split(' ');
        var formatted = new StringBuilder();
        bool firstCommand = true;
        bool nextSubcommand = false;

        foreach (string token in tokens)
        {
            if (formatted.Length > 0)
                formatted.Append(' ');
            if (token.Length == 0)
                continue;

            string style = string.Empty;
            string visibleToken = token;
            if (firstCommand)
            {
                style = HelpCommandStyle;
                firstCommand = false;
                nextSubcommand = true;
            }
            else if (token.StartsWith('<') && token.EndsWith('>'))
            {
                style = HelpPlaceholderStyle;
                nextSubcommand = false;
            }
            else if (token.StartsWith("--", StringComparison.Ordinal) || (token.StartsWith('-') && token.Length > 1))
            {
                style = HelpFlagStyle;
                nextSubcommand = false;
            }
            else if (token.StartsWith('[') || token.EndsWith(']'))
            {
                bool hasOpeningBracket = token.StartsWith('[');
                bool hasClosingBracket = token.EndsWith(']');
                int innerStart = hasOpeningBracket ? 1 : 0;
                int innerLength = token.Length - innerStart - (hasClosingBracket ? 1 : 0);
                string inner = token.Substring(innerStart, innerLength);
                string innerStyle = inner.StartsWith("-", StringComparison.Ordinal) ? HelpFlagStyle : HelpPlaceholderStyle;
                visibleToken = (hasOpeningBracket ? "[" : string.Empty) + innerStyle + inner + HelpReset + (hasClosingBracket ? "]" : string.Empty);
                nextSubcommand = false;
            }
            else if (nextSubcommand && token is not ("|" or "OR"))
            {
                style = HelpSubcommandStyle;
                nextSubcommand = false;
            }
            else if (token is "|" or "OR")
            {
                nextSubcommand = token == "|";
            }

            if (style.Length > 0)
                formatted.Append(style).Append(visibleToken).Append(HelpReset);
            else
                formatted.Append(visibleToken);
        }

        return formatted.ToString();
    }

    private string GetCommandHelp(string[] args)
    {
        if (args.Length == 0 || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            return GetContextHelpText();

        string command = args[0].ToLowerInvariant();
        bool databaseAlias = command == "db";
        if (databaseAlias)
        {
            args = args.Skip(1).ToArray();
            command = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";
            if (command == "help")
                return GetDatabaseHelpText();
        }

        string synopsis = command switch
        {
            "ls" when ActiveContext == ConsoleContext.Database || databaseAlias => "usage: ls [--columns N[,N...]]\nLists sessions at /, messages inside a session, or fields inside a message.",
            "ls" when ActiveContext == ConsoleContext.Images => "usage: ls [-a] [-l] [-r] [-S|-t|-X|--sort=<key>] [path-or-pattern]\nLists files and folders in the selected image folder; folders are always listed first. File-name patterns may use * and ? (for example, *.png). Short options can be combined, for example -lat.\n\t-a\tInclude hidden entries.\n\t-l\tLong format: type, size in bytes, last-modified time, and name.\n\t-r, --reverse\tReverse the sort order.\n\t--sort=<key>\tSort by name (default, A-Z), size (largest first), time (newest first), or type.\n\t-S\tShortcut for --sort=size.\n\t-t\tShortcut for --sort=time.\n\t-X\tShortcut for --sort=type.",
            "ls" => "usage: ls [-a] [-l] [-r] [-S|-t|-X|--sort=<key>] [path-or-pattern]\nLists entries in the current filesystem context (application data or workspace); folders are always listed first. File-name patterns may use * and ? (for example, *.txt). Short options can be combined, for example -lat.\n\t-a\tInclude hidden entries.\n\t-l\tLong format: type, size in bytes, last-modified time, and name.\n\t-r, --reverse\tReverse the sort order.\n\t--sort=<key>\tSort by name (default, A-Z), size (largest first), time (newest first), or type.\n\t-S\tShortcut for --sort=size.\n\t-t\tShortcut for --sort=time.\n\t-X\tShortcut for --sort=type.",
            "grep" => "usage: grep <search-term> <file-pattern ...> OR <command> | grep <search-term>\nSearches literal text, case-insensitively, with line numbers and colored matches by default. File-name patterns may use * and ?; file search is available in filesystem contexts, while piped output can be searched in database context too.",
            "cd" when ActiveContext == ConsoleContext.Database || databaseAlias => "usage: cd <session-id|message-id|media|..|/>\nNavigates sessions, messages, and a message's media records; does not change filesystem directories.",
            "cd" when ActiveContext == ConsoleContext.Images => "usage: cd [path]\nSelects images or the configured User Images folder, then navigates within it. Use cd / to return to the image roots.",
            "cd" => "usage: cd [path]\nChanges directory within the current filesystem context.",
            "pwd" when ActiveContext == ConsoleContext.Database || databaseAlias => "usage: pwd\nShows the current database location.",
            "pwd" when ActiveContext == ConsoleContext.Images => "usage: pwd\nShows the full path of the selected image folder, or both configured roots at the img root.",
            "pwd" => "usage: pwd\nShows the current app-data directory.",
            "show" when ActiveContext == ConsoleContext.Database || databaseAlias => "usage: show [--column <name>|--field <name>]\nRequires a message location. Without an option, displays all message fields; with a column, displays one value and pretty-prints JSON.",
            "columns" when ActiveContext == ConsoleContext.Database || databaseAlias => "usage: columns\nRequires a message or media-record location. Lists field names and their 1-based indexes.",
            "connect" => "usage: connect [database-file]\nConnects read-only to a database file under app data and switches this terminal to database context.",
            "disconnect" => "usage: disconnect\nDisconnects and returns this terminal to application-data context.",
            "cat" => "usage: cat <file-pattern ...>\nDisplays small text files in filesystem contexts. File-name patterns may use * and ?; multiple matches are shown with file-name headings.",
            "workspace" => "usage: workspace\nEnters the configured workspace context in read-only mode. Requires Developer Tools to be enabled and an existing workspace root.",
            "img" => "usage: img\nEnters the image context. Application Images are read-only; write commands (mkdir, rm, cp, mv, resize, rotate, convert, filter, svgwebp, svgpng) write only inside the User Images folder. Use ls to see image roots, then cd images or cd user.",
            "rm" => "usage: rm [-r] <image-or-folder ...>\nDeletes images or folders inside User Images (never Application Images, never the User Images folder itself). Folders need -r and are deleted with their contents. Image patterns may use * and ?.\n\t-r, --recursive\tDelete folders and everything in them.",
            "mkdir" => "usage: mkdir [-p] <folder ...>\nCreates folders inside User Images. Relative paths start at the current User Images folder (or the User Images root when browsing Application Images); a leading / starts at the root.\n\t-p, --parents\tCreate missing parent folders; no error if the folder exists.",
            "cp" => "usage: cp <image-or-pattern ...> [destination] [-d <dir>] [-o <name>] [-b <body>] [--force]\nCopies images from either image root into User Images (the current User Images folder, or its root, by default). A destination is an existing folder, or a new name when one image is copied; a name without extension keeps the original extension. Name collisions are auto-numbered (name_2.png).\n\t-d, --dir <dir>\tDestination folder inside User Images; created if missing.\n\t-o, --output <name>\tFile name for a single image.\n\t-b, --body <body>\tName a batch <body>_01, <body>_02, ... (cannot be combined with -o).\n\t--force\tOverwrite an existing file instead of auto-numbering (-o and plain names).",
            "mv" => "usage: mv <image-or-pattern ...> <destination> [-d <dir>] [-o <name>] [-b <body>] [--force]\nMoves or renames images inside User Images; Application Images cannot be moved (use cp). A destination is an existing folder, or a new name when one image is moved; a name without extension keeps the original extension. Collisions are auto-numbered.\n\t-d, --dir <dir>\tDestination folder inside User Images; created if missing.\n\t-o, --output <name>\tNew file name for a single image.\n\t-b, --body <body>\tRename a batch <body>_01, <body>_02, ... (cannot be combined with -o).\n\t--force\tOverwrite an existing file instead of auto-numbering.",
            "resize" => "usage: resize <image-or-pattern ...> -s <size> [-d <dir>] [-o <name>] [-b <body>] [-q <1-100>] [--exact] [--no-transparency] [--background <colour>] [--force]\nWrites resized copies into User Images (name_resized.ext by default); the originals are never changed. The aspect ratio is kept unless --exact is given.\n\t-s, --size <size>\tW=512 or H=512 (one side, keeps aspect ratio), 50% (scale), or 800x600 with --exact.\n\t--exact\tAllow WxH to change the aspect ratio.\n\t-d, --dir <dir>\tDestination folder inside User Images; created if missing.\n\t-o, --output <name>\tFile name for a single image; its extension selects the format.\n\t-b, --body <body>\tName a batch <body>_01, <body>_02, ... (cannot be combined with -o).\n\t-q, --quality <n>\tJPG/WebP quality 1-100 (default 90).\n\t--no-transparency\tFlatten transparency onto the background colour.\n\t--background <colour>\tColour used when flattening (default white); name or #rrggbb.\n\t--force\tOverwrite an existing output file instead of auto-numbering.",
            "rotate" => "usage: rotate <image-or-pattern ...> -a <degrees> [--canvas expand|keep] [-d <dir>] [-o <name>] [-b <body>] [-q <1-100>] [--no-transparency] [--background <colour>] [--force]\nWrites rotated copies into User Images (name_rotated.ext by default). Any angle is allowed; positive is clockwise. By default angles that are not multiples of 90 enlarge the canvas so nothing is cut off, leaving transparent corners (white in JPG); --canvas keep keeps the original canvas size and scales the whole rotated image down to fit it.\n\t-a, --angle <degrees>\tRotation angle, for example 90 or -37.5.\n\t--canvas <expand|keep>\texpand (default) grows the canvas to fit the rotated image; keep retains the original canvas size and shrinks the image to fit.\n\t-d, --dir <dir>\tDestination folder inside User Images; created if missing.\n\t-o, --output <name>\tFile name for a single image.\n\t-b, --body <body>\tName a batch <body>_01, <body>_02, ... (cannot be combined with -o).\n\t-q, --quality <n>\tJPG/WebP quality 1-100 (default 90).\n\t--no-transparency\tFlatten transparency onto the background colour.\n\t--background <colour>\tColour used when flattening (default white); name or #rrggbb.\n\t--force\tOverwrite an existing output file instead of auto-numbering.",
            "convert" => "usage: convert <image-or-pattern ...> <png|jpg|webp|bmp|ico> [-s <sizes>] [-q <1-100>] [--no-transparency] [--background <colour>] [-d <dir>] [-o <name>] [-b <body>] [--force]\nConverts images to another format in User Images; the source format is detected automatically and only the first frame is used. Transparency is kept by default (JPG cannot store it and is flattened).\n\t-t, --to <format>\tTarget format; may also be the last argument.\n\t-s, --size <sizes>\tico only: one frame per size, for example 256,128,64 (1-256; default 256,128,64,48,32,16).\n\t-q, --quality <n>\tJPG/WebP quality 1-100 (default 90).\n\t--no-transparency\tFlatten transparency onto the background colour.\n\t--background <colour>\tColour used when flattening (default white); name or #rrggbb.\n\t-d, --dir <dir>\tDestination folder inside User Images; created if missing.\n\t-o, --output <name>\tFile name for a single image.\n\t-b, --body <body>\tName a batch <body>_01, <body>_02, ... (cannot be combined with -o).\n            \t--force\tOverwrite an existing output file instead of auto-numbering.\n\nAnimated WebP (multi-frame): convert -t webp --frames \"[img, w, h, x, y, duration, blend, dispose], [img2, ...]\" [--canvas WxH] [--loop forever|N] [--duration ms] [--method 0-6] [-q N] [-o <name>]\nCreates one animation from the listed images, with the same options and limits as the Create Animation window (2-300 frames). --frames switches convert to animation mode; without it convert handles one image per output.\n\t--frames <list>\tOne [..] group per frame, in order; the image is required, every other field may be left empty or omitted. Quote the list.\n\t  img\tImage in the img context (@N preview references work); first frame only.\n\t  w, h\tFrame size in pixels; give both or neither (neither fits the image to the canvas and centres it).\n\t  x, y\tOffset of the frame on the canvas (default 0,0); needs w and h and must fit in the canvas.\n\t  duration\tMilliseconds 1-60000 (default --duration).\n\t  blend\t1/true alpha-blends over the previous frame; 0/false (default) replaces it.\n\t  dispose\t1/true (default) clears the frame's area afterwards; 0/false keeps it.\n\t--canvas <WxH>\tCanvas size, 1-8192 per side (default: first image scaled so its longer side is 480).\n\t--loop <forever|N>\tforever (default, also true/0), false (play once), or a repeat count 1-10000.\n\t--duration <ms>\tDefault frame duration (default 100).\n\t--method <0-6>\tWebP encoder effort (default 4).\n\t-q, --quality\tWebP quality for animations defaults to 100.\n\tExample: convert -t webp --frames \"[a.png], [b.png,200,200,40,40,250,1,0]\" --canvas 480x480 --loop 3 -o spin",
            "filter" => "usage: filter <grayscale|sepia|invert|blur|sharpen|brightness|contrast|red|green|blue|mixer> <image-or-pattern ...> [-n <amount>] [-m <r1,r2,r3,g1,g2,g3,b1,b2,b3>] [-d <dir>] [-o <name>] [-b <body>] [--force]\nWrites filtered copies into User Images (name_<filter>.ext by default); the originals are never changed.\n\t-n, --amount <value>\tblur/sharpen strength (default 3, max 50); brightness/contrast factor (default 1.2, 1 = unchanged, max 10); red/green/blue channel multiplier (default 1, 0 removes the channel, max 10).\n\t-m, --matrix <9 numbers>\tmixer only: R'=a,b,c G'=d,e,f B'=g,h,i, each in -10..10 (identity: 1,0,0,0,1,0,0,0,1; swap red/green: 0,1,0,1,0,0,0,0,1).\n\t-d, --dir <dir>\tDestination folder inside User Images; created if missing.\n\t-o, --output <name>\tFile name for a single image.\n\t-b, --body <body>\tName a batch <body>_01, <body>_02, ... (cannot be combined with -o).\n\t-q, --quality <n>\tJPG/WebP quality 1-100 (default 90).\n\t--no-transparency\tFlatten transparency onto the background colour.\n\t--background <colour>\tColour used when flattening (default white); name or #rrggbb.\n\t--force\tOverwrite an existing output file instead of auto-numbering.",
            "svgpng" => "usage: svgpng [--canvas WxH] [-d folder] [-o name.png] [--force] --svg-raw <SVG markup through end of command>\nRenders a static SVG to one transparent PNG using the installed Skia SVG renderer. Embedded data:image/svg+xml images are rasterized in memory first; advanced SVG filters may still differ from browser rendering. Only the final PNG is written inside User Images. Defaults to 256x256; CSS/SMIL animation is not sampled. Prefer --svg-raw for AI-generated SVG: put all options before it, then append the SVG markup unquoted as the final command text. This preserves XML quotes and apostrophes exactly. The older --svg quoted form remains supported for simple markup.",
            "svgwebp" => "usage: svgwebp [--canvas WxH] [--frames 2-300] [--duration ms] [--min-width 0.01-1] [--loop forever|N] [--method 0-6] [-q 1-100] [-d folder] [-o name.webp] [--force] --svg-raw <SVG markup through end of command>\nRenders a static SVG into in-memory PNG frames, progressively squashes them horizontally to simulate a turn around the vertical axis, and encodes one animated WebP. Embedded data:image/svg+xml images are rasterized in memory first; advanced SVG filters may still differ from browser rendering. The SVG is not saved; only the final WebP is written inside User Images. SVG CSS/SMIL animation is not sampled. Defaults: 256x256, 24 frames, 80 ms, loop forever, minimum width scale 0.04, quality 100, method 4. Prefer --svg-raw for AI-generated SVG: put all options before it, then append the SVG markup unquoted as the final command text. This preserves XML quotes and apostrophes exactly. The older --svg quoted form remains supported for simple markup.",
            "info" => "usage: info <image-pattern ...>\nShows dimensions, format, frame count, and transparency for images in the selected image folder. File-name patterns may use * and ? (for example, *.png).",
            "preview" => "usage: preview [-o|--open] [-s <width>x<height>|--size=<width>x<height>] <image-or-pattern ...>\nDisplays up to 24 inline thumbnails, or opens them in the image inspector. File-name patterns may use * and ?.\n\t-o, --open\tOpen the matches in the resizable inspector (zoom, mouse-wheel zoom, previous/next, Save As of an unchanged copy).\n\t-s, --size=<w>x<h>\tThumbnail size in terminal cells (default 8x4; width 1-40, height 1-20).",
            "app" or "application" => "usage: app\nReturns to the application-data context.",
            "database" => "usage: database\nSwitches to the currently connected database context.",
            "find" => "usage: find sessions [--sid ID] [--has-media] [--role VALUE] [--content TEXT] [--model VALUE] [--reasoning-level VALUE] [--tool VALUE] [--same-message]\nFilters combine with AND. By default filters may match different messages; --same-message requires one message to satisfy all message filters. Results show session IDs and matching message IDs in one column per message filter; content is not printed.",
            "sessions" when ActiveContext == ConsoleContext.Database => "usage: sessions list [--limit N] | sessions show <id>\nLists recent sessions or displays session details.",
            "tables" when ActiveContext == ConsoleContext.Database => "usage: tables\nLists database tables read-only.",
            "describe" when ActiveContext == ConsoleContext.Database => "usage: describe <table>\nShows database column details.",
            "messages" when ActiveContext == ConsoleContext.Database => "usage: messages show <id> [--field <column>]\nDisplays stored message fields or one selected field.",
            "help" => GetContextHelpText(),
            _ => "No help is available for '" + command + "' in the current context.\n" + GetContextHelpText()
        };
        string context = ActiveContext == ConsoleContext.Database
            ? $"database '{Path.GetFileName(_connectedDatabasePath)}' at {GetDatabaseLocation()}"
            : ActiveContext == ConsoleContext.Workspace
                ? $"workspace at {CurrentFilesystemDirectory}"
                : ActiveContext == ConsoleContext.Images
                    ? $"img at {GetImagePromptLocation()}"
                    : databaseAlias
                    ? "database (not connected)"
                    : $"application data at {_currentDirectory}";

        int explanationStart = synopsis.IndexOf('\n');
        if (!synopsis.StartsWith("usage: ", StringComparison.OrdinalIgnoreCase))
            return $"{synopsis.TrimEnd()}\n\n{FormatHelpHeading("CONTEXT")}\n  {context}";

        string usage = explanationStart >= 0 ? synopsis[..explanationStart][7..] : synopsis[7..];
        string[] explanationLines = explanationStart >= 0 ? synopsis[(explanationStart + 1)..].Split('\n') : [];
        string explanation = string.Join("\n  ", explanationLines.Where(line => !line.StartsWith('\t')));
        string[][] options = explanationLines.Where(line => line.StartsWith('\t')).Select(line => line.TrimStart('\t').Split('\t', 2)).ToArray();
        string optionsSection = string.Empty;
        if (options.Length > 0)
        {
            int width = options.Max(option => option[0].Length);
            optionsSection = $"\n\n{FormatHelpHeading("OPTIONS")}\n" + string.Join("\n", options.Select(option =>
                $"  {HelpFlagStyle}{option[0].PadRight(width)}{HelpReset}  {(option.Length > 1 ? option[1] : string.Empty)}"));
        }
        return $"{HelpCommandStyle}{(databaseAlias ? $"db {command}" : command)}{HelpReset}\n\n{FormatHelpHeading("USAGE")}\n  {FormatHelpUsage(usage)}\n\n{FormatHelpHeading("EXPLANATION")}\n  {explanation}{optionsSection}\n\n{FormatHelpHeading("CONTEXT")}\n  {context}";


    }

    private string ListDirectory(string[] args)
    {
        if (ActiveContext == ConsoleContext.Images)
            return ListImageDirectory(args);

        LsOptions options = ParseLsArgs(args);
        string[] paths = options.Paths;

        bool workspace = ActiveContext == ConsoleContext.Workspace;
        if (paths.Length == 1 && HasWildcard(paths[0]))
            return ListWildcardEntries(paths[0], options, images: false, workspace);

        string directory = paths.Length == 0 ? CurrentFilesystemDirectory : ResolvePath(paths[0], workspace);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"not a directory: {paths.FirstOrDefault() ?? directory}");
        EnsureNoReparsePoints(directory, workspace);

        return FormatLsEntries(Directory.EnumerateFileSystemEntries(directory), options) ?? "(empty)";
    }

    private sealed record LsOptions(bool ShowHidden, bool Detailed, string SortKey, bool Reverse, string[] Paths);

    private const string LsUsage = "usage: ls [-a] [-l] [-r] [-S|-t|-X|--sort=name|size|time|type] [path-or-pattern]";

    private static LsOptions ParseLsArgs(string[] args)
    {
        bool showHidden = false, detailed = false, reverse = false;
        string sortKey = "name";
        var paths = new List<string>();
        foreach (string arg in args)
        {
            if (arg.StartsWith("--sort=", StringComparison.Ordinal))
            {
                sortKey = arg["--sort=".Length..].ToLowerInvariant();
                if (sortKey is not ("name" or "size" or "time" or "type"))
                    throw new InvalidOperationException($"unknown sort key '{sortKey}'; use name, size, time, or type.");
            }
            else if (arg == "--reverse")
            {
                reverse = true;
            }
            else if (arg.StartsWith("-", StringComparison.Ordinal) && arg.Length > 1 && !arg.StartsWith("--", StringComparison.Ordinal))
            {
                foreach (char flag in arg.AsSpan(1))
                {
                    switch (flag)
                    {
                        case 'a': showHidden = true; break;
                        case 'l': detailed = true; break;
                        case 'r': reverse = true; break;
                        case 'S': sortKey = "size"; break;
                        case 't': sortKey = "time"; break;
                        case 'X': sortKey = "type"; break;
                        default: throw new InvalidOperationException(LsUsage);
                    }
                }
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(LsUsage);
            }
            else
            {
                paths.Add(arg);
            }
        }

        if (paths.Count > 1)
            throw new InvalidOperationException(LsUsage);
        return new LsOptions(showHidden, detailed, sortKey, reverse, paths.ToArray());
    }

    // Shared by every filesystem listing: filters, sorts (folders first), limits, and formats. Returns null when nothing is listed.
    private string? FormatLsEntries(IEnumerable<string> candidates, LsOptions options)
    {
        var items = new List<(string Name, bool IsDirectory, string Type, long Size, DateTime Modified)>();
        foreach (string path in candidates)
        {
            if (IsReparsePoint(path))
                continue;
            string name = Path.GetFileName(path);
            if (!options.ShowHidden && (name.StartsWith(".", StringComparison.Ordinal) || IsHidden(path)))
                continue;
            bool isDirectory = Directory.Exists(path);
            long size = isDirectory ? 0 : new FileInfo(path).Length;
            DateTime modified = isDirectory ? Directory.GetLastWriteTime(path) : File.GetLastWriteTime(path);
            items.Add((name, isDirectory, GetEntryType(path, isDirectory), size, modified));
        }

        int sign = options.Reverse ? -1 : 1;
        items.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;
            int result = options.SortKey switch
            {
                "size" => b.Size.CompareTo(a.Size),
                "time" => b.Modified.CompareTo(a.Modified),
                "type" => string.CompareOrdinal(a.Type, b.Type),
                _ => 0
            };
            if (result == 0)
                result = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return result * sign;
        });

        var entries = new List<string>();
        foreach (var item in items)
        {
            string label = item.Name + (item.IsDirectory ? "/" : string.Empty);
            entries.Add(options.Detailed
                ? $"{item.Type,-4} {item.Size,12} {item.Modified:yyyy-MM-dd HH:mm}  {label}"
                : label);
            if (entries.Count >= MaximumListItems)
            {
                entries.Add($"... listing limited to {MaximumListItems} entries");
                break;
            }
        }

        if (entries.Count == 0)
            return null;
        return options.Detailed
            ? "Type  Size (bytes)  Last modified     Name\n" + string.Join("\n", entries)
            : string.Join("\n", entries);
    }

    private string ChangeDirectory(string[] args)
    {
        if (args.Length > 1)
            throw new InvalidOperationException("usage: cd [path]");

        bool workspace = ActiveContext == ConsoleContext.Workspace;
        string root = workspace ? CurrentFilesystemRoot : _rootDirectory;
        string target = args.Length == 0 || args[0] == "~" ? root : ResolvePath(args[0], workspace);
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException($"no such directory: {args.FirstOrDefault()}");

        EnsureNoReparsePoints(target, workspace);
        if (workspace)
            _workspaceCurrentDirectory = target;
        else
            _currentDirectory = target;
        return string.Empty;
    }

    private string ReadFile(string[] args)
    {
        if (args.Length == 0)
            throw new InvalidOperationException("usage: cat <file-pattern ...>");

        bool workspace = ActiveContext == ConsoleContext.Workspace;
        bool images = ActiveContext == ConsoleContext.Images;
        string[] files = args.SelectMany(pattern => ExpandFileMatches(pattern, workspace, images)).Distinct(PathComparer).ToArray();
        if (files.Length == 0)
            throw new FileNotFoundException("no files matched the supplied path pattern.");
        if (files.Length > 1)
            return string.Join(Environment.NewLine + Environment.NewLine, files.Select(path => $"==> {Path.GetFileName(path)} <=={Environment.NewLine}{ReadTextFile(path, workspace, images)}"));
        string filePath = files[0];

        if (!images)
            EnsureNoReparsePoints(filePath, workspace);
        return ReadConsoleText(filePath);
    }

    private string ReadTextFile(string filePath, bool workspace, bool images)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"no such file: {filePath}");
        if (images)
            EnsureImageNoReparsePoints(_imageLocation!.Value, filePath);
        else
            EnsureNoReparsePoints(filePath, workspace);
        return ReadConsoleText(filePath);
    }

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".ico", ".gif", ".tif", ".tiff"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".csv", ".log", ".yml", ".yaml", ".ini", ".cfg", ".config",
        ".cs", ".axaml", ".js", ".ts", ".html", ".css", ".sql", ".sh", ".ps1", ".bat", ".cmd"
    };

    // Four-character type tag for 'ls -l': dir, img, txt, bin, or file when unknown.
    private static string GetEntryType(string path, bool isDirectory)
    {
        if (isDirectory)
            return "dir";
        string extension = Path.GetExtension(path);
        if (ImageExtensions.Contains(extension))
            return "img";
        if (TextExtensions.Contains(extension))
            return "txt";
        return KnownBinaryExtensions.Contains(extension) ? "bin" : "file";
    }

    private static readonly HashSet<string> KnownBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".ico", ".gif", ".tif", ".tiff",
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".mp3", ".wav", ".flac", ".ogg",
        ".zip", ".7z", ".rar", ".gz", ".exe", ".dll", ".pdf", ".db", ".sqlite"
    };

    private string ReadConsoleText(string filePath)
    {
        var info = new FileInfo(filePath);
        string name = Path.GetFileName(filePath);
        string extension = Path.GetExtension(filePath);
        if (extension.Length > 0 && KnownBinaryExtensions.Contains(extension))
        {
            string hint = _imageLibrary is not null && ActiveContext == ConsoleContext.Images
                ? " Use 'info' or 'preview' for images."
                : string.Empty;
            throw new InvalidOperationException($"{name}: {extension.TrimStart('.').ToUpperInvariant()} is not a text file and cannot be displayed.{hint}");
        }
        if (info.Length > MaximumFileBytes)
            throw new InvalidOperationException($"{name}: file is larger than the {MaximumFileBytes / 1024} KiB console limit.");

        byte[] bytes = File.ReadAllBytes(filePath);
        Encoding encoding;
        int offset;
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
            (encoding, offset) = (new UTF32Encoding(false, false, true), 4);
        else if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            (encoding, offset) = (new UTF32Encoding(true, false, true), 4);
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            (encoding, offset) = (new UnicodeEncoding(false, false, true), 2);
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            (encoding, offset) = (new UnicodeEncoding(true, false, true), 2);
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            (encoding, offset) = (new UTF8Encoding(false, true), 3);
        else
        {
            if (bytes.Contains((byte)0))
                throw new InvalidOperationException($"{name}: not a text file (contains binary data).");
            (encoding, offset) = (new UTF8Encoding(false, true), 0);
        }

        try
        {
            return encoding.GetString(bytes, offset, bytes.Length - offset).TrimEnd('\r', '\n');
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidOperationException($"{name}: not a text file (invalid {encoding.WebName} content).");
        }
    }

    /// <summary>
    /// Searches confined text files or piped output with a literal, case-insensitive term.
    /// </summary>
    private string Grep(string[] args, string? input)
    {
        var operands = new List<string>();
        foreach (string argument in args)
        {
            if (argument is "-n" or "-i")
                continue; // Line numbers and case-insensitive matching are the console defaults.
            if (argument.StartsWith("-", StringComparison.Ordinal))
                throw new InvalidOperationException("usage: grep <search-term> [file]; supported options: -n -i (both enabled by default)");
            operands.Add(argument);
        }

        if (operands.Count < 1 || (input is not null ? operands.Count != 1 : operands.Count < 2))
            throw new InvalidOperationException("usage: grep <search-term> [file], or <command> | grep <search-term>");
        if (input is not null && operands.Count != 1)
            throw new InvalidOperationException("when filtering piped output, provide only the search term: <command> | grep <search-term>");

        string searchTerm = operands[0];
        if (string.IsNullOrEmpty(searchTerm))
            throw new InvalidOperationException("search term cannot be empty.");

        if (input is null)
        {
            if (operands.Count < 2)
                throw new InvalidOperationException("grep needs a file in filesystem context or input from a pipe; example: ls | grep notes");
            if (ActiveContext == ConsoleContext.Database)
                throw new InvalidOperationException("grep file search is available only in application or workspace context; in database context, pipe a command such as ls to grep.");
            return GrepFiles(operands.Skip(1).ToArray(), searchTerm);
        }

        string[] lines = input.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
        var matches = new List<string>();
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex];
            if (line.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            matches.Add($"{lineIndex + 1}:" + ColorizeMatches(line, searchTerm));
        }
        return matches.Count == 0 ? "(no matches)" : string.Join("\n", matches);
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool HasWildcard(string value) => value.Contains('*') || value.Contains('?');

    /// <summary>Supplies the full paths of the images currently shown in the preview panel, in panel order.</summary>
    public Func<IReadOnlyList<string>>? PreviewImageProvider { get; set; }

    private string[] ResolvePreviewReference(string token)
    {
        EnsureImageLibrary();
        if (PreviewImageProvider is null)
            throw new InvalidOperationException("the preview panel is not available in this console.");

        IReadOnlyList<string> panel = PreviewImageProvider();
        var resolved = new List<string>();
        foreach (int index in ImgCommandHelpers.ParsePreviewReference(token, panel.Count))
        {
            string full = Path.GetFullPath(panel[index]);
            ImageBrowserLocation? location = IsUnderRoot(_applicationImagesRoot!, full) ? ImageBrowserLocation.ApplicationImages
                : IsUnderRoot(_userImagesRoot!, full) ? ImageBrowserLocation.UserImages
                : null;
            if (location is null)
                throw new InvalidOperationException($"preview image @{index + 1} is outside the image folders and cannot be used.");
            if (!File.Exists(full))
                throw new FileNotFoundException($"preview image @{index + 1} no longer exists.");
            EnsureImageNoReparsePoints(location.Value, full);
            resolved.Add(full);
        }
        return resolved.ToArray();
    }

    private bool IsUnderRoot(string root, string fullPath)
    {
        string relative = Path.GetRelativePath(root, fullPath);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, GetPathComparison());
    }

    private string ListPreviewImages()
    {
        EnsureImageLibrary();
        if (PreviewImageProvider is null)
            throw new InvalidOperationException("the preview panel is not available in this console.");
        IReadOnlyList<string> panel = PreviewImageProvider();
        if (panel.Count == 0)
            return "(the preview panel is empty)";

        var lines = new List<string>();
        for (int i = 0; i < panel.Count; i++)
        {
            string full = Path.GetFullPath(panel[i]);
            string where = IsUnderRoot(_applicationImagesRoot!, full) ? "Application Images"
                : IsUnderRoot(_userImagesRoot!, full) ? "User Images"
                : "outside the image folders (unavailable)";
            lines.Add($"@{i + 1}  {Path.GetFileName(full)}  ({where})");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private string[] ExpandFileMatches(string pattern, bool workspace, bool images)
    {
        if (images && ImgCommandHelpers.IsPreviewReference(pattern))
            return ResolvePreviewReference(pattern);

        if (!HasWildcard(pattern))
            return [images ? ResolveImageFilePath(pattern) : ResolvePath(pattern, workspace)];

        string normalized = pattern.Replace('/', Path.DirectorySeparatorChar);
        string fileNamePattern = Path.GetFileName(normalized);
        string directoryPart = Path.GetDirectoryName(normalized) ?? string.Empty;
        if (directoryPart.Length == 0)
            directoryPart = ".";
        if (HasWildcard(directoryPart))
            throw new InvalidOperationException("wildcards are supported in file names, not directory names.");

        string directory = images ? ResolveImageDirectory(directoryPart) : ResolvePath(directoryPart, workspace);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"no such directory: {directoryPart}");

        var matches = Directory.EnumerateFiles(directory)
            .Where(path => !IsReparsePoint(path)
                && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(fileNamePattern, Path.GetFileName(path), OperatingSystem.IsWindows()))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (string match in matches)
        {
            if (images)
                EnsureImageNoReparsePoints(_imageLocation!.Value, match);
            else
                EnsureNoReparsePoints(match, workspace);
        }
        if (matches.Length == 0)
            throw new FileNotFoundException($"no files match pattern: {pattern}");
        return matches;
    }

    private string ListWildcardEntries(string pattern, LsOptions options, bool images, bool workspace = false)
    {
        string normalized = pattern.Replace('/', Path.DirectorySeparatorChar);
        string namePattern = Path.GetFileName(normalized);
        string directoryPart = Path.GetDirectoryName(normalized) ?? string.Empty;
        if (directoryPart.Length == 0)
            directoryPart = ".";
        if (HasWildcard(directoryPart))
            throw new InvalidOperationException("wildcards are supported in file names, not directory names.");

        string directory = images ? ResolveImageDirectory(directoryPart) : ResolvePath(directoryPart, workspace);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"no such directory: {directoryPart}");

        IEnumerable<string> matches = Directory.EnumerateFileSystemEntries(directory)
            .Where(path => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(namePattern, Path.GetFileName(path), OperatingSystem.IsWindows()));
        return FormatLsEntries(matches, options) ?? throw new FileNotFoundException($"no entries match pattern: {pattern}");
    }

    private string GrepFiles(string[] patterns, string searchTerm)
    {
        if (ActiveContext == ConsoleContext.Database)
            throw new InvalidOperationException("grep file search is available only in filesystem contexts.");
        bool workspace = ActiveContext == ConsoleContext.Workspace;
        bool images = ActiveContext == ConsoleContext.Images;
        string[] files = patterns.SelectMany(pattern => ExpandFileMatches(pattern, workspace, images)).Distinct(PathComparer).ToArray();
        var output = new List<string>();
        foreach (string file in files)
        {
            string text = ReadTextFile(file, workspace, images);
            string[] lines = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
            var matches = new List<string>();
            for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
            {
                if (lines[lineIndex].IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) >= 0)
                    matches.Add($"{lineIndex + 1}:" + ColorizeMatches(lines[lineIndex], searchTerm));
            }
            if (matches.Count == 0)
                continue;
            if (files.Length > 1)
                output.Add($"==> {Path.GetFileName(file)} <==");
            output.AddRange(matches);
        }
        return output.Count == 0 ? "(no matches)" : string.Join("\n", output);
    }

    private static string ColorizeMatches(string line, string searchTerm)
    {
        const string highlight = "\u001b[1;31m";
        const string reset = "\u001b[0m";
        var output = new StringBuilder();
        int cursor = 0;
        while (cursor < line.Length)
        {
            int match = line.IndexOf(searchTerm, cursor, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
            {
                output.Append(line, cursor, line.Length - cursor);
                break;
            }
            output.Append(line, cursor, match - cursor);
            output.Append(highlight).Append(line, match, searchTerm.Length).Append(reset);
            cursor = match + searchTerm.Length;
        }
        return output.ToString();
    }

    private string ConnectDatabase(string[] args)
    {
        if (args.Length > 1)
            throw new InvalidOperationException("usage: connect [database-file]");
        if (_databaseConnected)
        {
            ActiveContext = ConsoleContext.Database;
            return $"already connected to {Path.GetFileName(_connectedDatabasePath)} (read-only); database context is active. Use disconnect before switching databases.";
        }

        string databasePath = args.Length == 0 ? AppDbContext.DatabaseFilePath : ResolvePath(args[0]);
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("application database was not found", databasePath);

        EnsureNoReparsePoints(databasePath);
        using AppDbContext db = CreateReadOnlyDbContext(databasePath);
        if (!db.Database.CanConnect())
            throw new InvalidOperationException($"could not connect to database file '{Path.GetFileName(databasePath)}'.");
        _connectedDatabasePath = databasePath;
        _databaseSessionId = null;
        _databaseMediaDirectory = false;
        _databaseMediaId = null;
        _databaseMessageId = null;
        
        
        _databaseConnected = true;
        ActiveContext = ConsoleContext.Database;
        return $"connected to {Path.GetFileName(databasePath)} (read-only). Database context is active; use 'ls' to browse.";
    }

    private string DisconnectDatabase(string[] args)
    {
        if (args.Length > 0)
            throw new InvalidOperationException("usage: disconnect");
        if (!_databaseConnected)
        {
            ActiveContext = ConsoleContext.Application;
            return "not connected; returned to application-data context.";
        }

        _databaseConnected = false;
        ActiveContext = ConsoleContext.Application;
        _connectedDatabasePath = null;
        _databaseSessionId = null;
        _databaseMediaDirectory = false;
        _databaseMediaId = null;
        _databaseMessageId = null;
        
        
        return "disconnected from the database.";
    }

    private string HandleSessions(string[] args)
    {
        if (args.Length == 0)
            throw new InvalidOperationException("usage: sessions list [--limit N] | sessions show <id>");
        if (!_databaseConnected)
            throw new InvalidOperationException("connect to the application database first.");

        using AppDbContext db = CreateReadOnlyDbContext(ConnectedDatabasePath);

        return args[0].ToLowerInvariant() switch
        {
            "list" => ListSessions(db, args.Skip(1).ToArray()),
            "show" => ShowSession(db, args.Skip(1).ToArray()),
            _ => throw new InvalidOperationException("usage: sessions list [--limit N] | sessions show <id>")
        };
    }

    private static string ListSessions(AppDbContext db, string[] args)
    {
        int limit = 20;
        if (args.Length == 2 && args[0] == "--limit" &&
            int.TryParse(args[1], out int requestedLimit) && requestedLimit is >= 1 and <= 100)
        {
            limit = requestedLimit;
        }
        else if (args.Length != 0)
        {
            throw new InvalidOperationException("usage: sessions list [--limit 1..100]");
        }

        var sessions = db.Sessions.AsNoTracking()
            .OrderByDescending(session => session.LastUsedAt)
            .Take(limit)
            .Select(session => new
            {
                session.Id,
                session.Title,
                session.LastUsedAt,
                MessageCount = session.Messages.Count
            })
            .ToList();

        if (sessions.Count == 0)
            return "no sessions found.";

        return string.Join("\n", sessions.Select(session =>
            $"{session.Id,5}  {session.LastUsedAt.ToLocalTime():yyyy-MM-dd HH:mm}  {session.MessageCount,3} messages  {OneLine(session.Title, 72)}"));
    }

    private static string ShowSession(AppDbContext db, string[] args)
    {
        if (args.Length != 1 || !int.TryParse(args[0], out int id) || id <= 0)
            throw new InvalidOperationException("usage: sessions show <id>");

        var session = db.Sessions.AsNoTracking()
            .Where(item => item.Id == id)
            .Select(item => new { item.Id, item.Title, item.CreatedAt, item.LastUsedAt })
            .FirstOrDefault();
        if (session is null)
            return $"session {id} not found.";

        var messages = db.Messages.AsNoTracking()
            .Where(message => message.ChatSessionId == id)
            .OrderByDescending(message => message.Timestamp)
            .Take(10)
            .Select(message => new { message.Id, message.Role, message.Content, message.Timestamp })
            .ToList();

        var lines = new List<string>
        {
            $"Session {session.Id}: {session.Title}",
            $"Created: {session.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            $"Last used: {session.LastUsedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            "Recent messages (up to 10):"
        };

        foreach (var message in messages.AsEnumerable().Reverse())
        {
            string content = OneLine(message.Content, 240);
            lines.Add($"[message {message.Id} · {message.Timestamp.ToLocalTime():HH:mm:ss}] {message.Role}: {content}");
        }

        return string.Join("\n", lines);
    }

    private string FindSessions(string[] args)
    {
        EnsureDatabaseConnected();
        if (args.Length == 0 || args[0].Equals("-h", StringComparison.OrdinalIgnoreCase) || args[0].Equals("--help", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("usage: find sessions [--sid ID] [--has-media] [--role VALUE] [--content TEXT] [--model VALUE] [--reasoning-level VALUE] [--tool VALUE] [--same-message]");
        if (!args[0].Equals("sessions", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("usage: find sessions [filters]");

        int? sessionId = null;
        bool hasMedia = false;
        bool sameMessage = false;
        string? role = null, content = null, model = null, reasoningLevel = null, tool = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < args.Length; i++)
        {
            string flag = args[i];
            string canonicalFlag = flag.ToLowerInvariant() switch
            {
                "--content-contains" => "--content",
                "--model-used" => "--model",
                "--active-tool" or "--active-tools" => "--tool",
                _ => flag.ToLowerInvariant()
            };
            if (!seen.Add(canonicalFlag))
                throw new InvalidOperationException($"duplicate option: {flag}");
            switch (flag.ToLowerInvariant())
            {
                case "--same-message": sameMessage = true; break;
                case "--has-media": hasMedia = true; break;
                case "--sid":
                    sessionId = ParseFindValue(args, ref i, flag, positiveInteger: true) is string sidText && int.TryParse(sidText, out int sid) ? sid : throw new InvalidOperationException("--sid requires a positive session ID.");
                    break;
                case "--role": role = ParseFindValue(args, ref i, flag); break;
                case "--content":
                case "--content-contains": content = ParseFindValue(args, ref i, flag); break;
                case "--model":
                case "--model-used": model = ParseFindValue(args, ref i, flag); break;
                case "--reasoning-level": reasoningLevel = ParseFindValue(args, ref i, flag); break;
                case "--tool":
                case "--active-tool":
                case "--active-tools": tool = ParseFindValue(args, ref i, flag); break;
                default: throw new InvalidOperationException($"unknown find option '{flag}'. Use 'find -h' for usage.");
            }
        }

        if (!hasMedia && role is null && content is null && model is null && reasoningLevel is null && tool is null && sessionId is null)
            throw new InvalidOperationException("specify at least one filter. Use 'find -h' for usage.");

        using AppDbContext db = CreateReadOnlyDbContext(ConnectedDatabasePath);
        var messages = db.Messages.AsNoTracking()
            .Where(message => sessionId == null || message.ChatSessionId == sessionId.Value)
            .Select(message => new FindMessage(message.Id, message.ChatSessionId, message.Role, message.Content, message.ModelUsed, message.ReasoningLevel, message.ActiveTools))
            .ToList();
        var mediaCounts = db.Media.AsNoTracking()
            .GroupBy(media => media.ChatMessageId)
            .Select(group => new { MessageId = group.Key, Count = group.Count() })
            .ToDictionary(item => item.MessageId, item => item.Count);

        var filters = new List<(string Header, Func<FindMessage, bool> Matches)>();
        if (hasMedia) filters.Add(("--has-media", message => mediaCounts.ContainsKey(message.Id)));
        if (role is not null) filters.Add(("--role", message => string.Equals(message.Role, role, StringComparison.OrdinalIgnoreCase)));
        if (content is not null) filters.Add(("--content", message => message.Content?.Contains(content, StringComparison.OrdinalIgnoreCase) == true));
        if (model is not null) filters.Add(("--model", message => string.Equals(message.ModelUsed, model, StringComparison.OrdinalIgnoreCase)));
        if (reasoningLevel is not null) filters.Add(("--reasoning-level", message => string.Equals(message.ReasoningLevel, reasoningLevel, StringComparison.OrdinalIgnoreCase)));
        if (tool is not null) filters.Add(("--tool", message => ActiveToolMatches(message.ActiveTools, tool)));

        var sessions = db.Sessions.AsNoTracking()
            .Where(item => sessionId == null || item.Id == sessionId.Value)
            .Select(item => new { item.Id })
            .ToList();
        var matchingRows = new List<string[]>();
        foreach (var session in sessions.OrderBy(item => item.Id))
        {
            FindMessage[] sessionMessages = messages.Where(message => message.SessionId == session.Id).OrderBy(message => message.Id).ToArray();
            var matchesByFilter = filters.Select(filter => sessionMessages.Where(filter.Matches).ToArray()).ToArray();
            if (filters.Count > 0 && matchesByFilter.Any(matches => matches.Length == 0))
                continue;

            FindMessage[] sameMessageMatches = [];
            if (sameMessage && filters.Count > 0)
            {
                sameMessageMatches = sessionMessages.Where(message => filters.All(filter => filter.Matches(message))).ToArray();
                if (sameMessageMatches.Length == 0)
                    continue;
            }

            if (filters.Count == 0)
            {
                matchingRows.Add(new[] { session.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }
            else
            {
                FindMessage[] evidenceMessages = sameMessage
                    ? sameMessageMatches
                    : matchesByFilter.SelectMany(matches => matches).DistinctBy(message => message.Id).OrderBy(message => message.Id).ToArray();
                foreach (FindMessage message in evidenceMessages)
                {
                    var row = new List<string> { session.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                    for (int filterIndex = 0; filterIndex < filters.Count; filterIndex++)
                    {
                        bool isMatch = sameMessage || filters[filterIndex].Matches(message);
                        row.Add(isMatch ? message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
                    }
                    matchingRows.Add(row.ToArray());
                    if (matchingRows.Count >= MaximumListItems)
                        break;
                }
            }
            if (matchingRows.Count >= MaximumListItems)
                break;
        }

        if (matchingRows.Count == 0)
            return "no matching sessions found.";

        var headers = new List<string> { "SessionId" };
        headers.AddRange(filters.Select(filter => filter.Header));
        return FormatFindResults(headers.ToArray(), matchingRows);
    }

    private static string ParseFindValue(string[] args, ref int index, string option, bool positiveInteger = false)
    {
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[index + 1]))
            throw new InvalidOperationException($"{option} requires a value.");
        string value = args[++index];
        if (positiveInteger && (!int.TryParse(value, out int id) || id <= 0))
            throw new InvalidOperationException("--sid requires a positive session ID.");
        return value;
    }

    private static string FormatFindResults(string[] headers, List<string[]> rows)
    {
        int[] widths = headers.Select((header, index) => Math.Max(header.Length, rows.Max(row => row[index].Length))).ToArray();
        var output = new List<string> { string.Join("  ", headers.Select((header, index) => header.PadRight(widths[index]))).TrimEnd() };
        output.Add(string.Join("  ", widths.Select(width => new string('-', width))));
        output.AddRange(rows.Select(row => string.Join("  ", row.Select((value, index) => value.PadRight(widths[index]))).TrimEnd()));
        if (rows.Count >= MaximumListItems)
            output.Add($"... results limited to {MaximumListItems} rows");
        return string.Join("\n", output);
    }

    private static IEnumerable<string> ParseActiveToolNames(string? activeTools)
    {
        if (string.IsNullOrWhiteSpace(activeTools)) return [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(activeTools);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
                return document.RootElement.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty).Where(item => item.Length > 0).ToArray();
        }
        catch (JsonException) { }
        return activeTools.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Trim().Trim('"').Trim('[', ']')).Where(item => item.Length > 0).ToArray();
    }

    private static bool ActiveToolMatches(string? activeTools, string requestedTool) =>
        ParseActiveToolNames(activeTools).Any(item => string.Equals(item, requestedTool, StringComparison.OrdinalIgnoreCase));

    private sealed record FindMessage(int Id, int SessionId, string Role, string Content, string ModelUsed, string ReasoningLevel, string ActiveTools);

    private string HandleTables(string[] args)
    {
        if (args.Length != 1)
            throw new InvalidOperationException("usage: tables");
        EnsureDatabaseConnected();

        using SqliteConnection connection = OpenReadOnlyDatabase();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name COLLATE NOCASE;";
        using SqliteDataReader reader = command.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read())
            tables.Add(reader.GetString(0));

        return tables.Count == 0 ? "no tables found." : string.Join("\n", tables);
    }

    private string HandleDescribe(string[] args)
    {
        if (args.Length != 1)
            throw new InvalidOperationException("usage: describe <table>");
        EnsureDatabaseConnected();

        using SqliteConnection connection = OpenReadOnlyDatabase();
        string tableName = FindTableName(connection, args[0]);
        List<DatabaseColumn> columns = ReadTableColumns(connection, tableName);
        if (columns.Count == 0)
            return $"table '{tableName}' has no columns.";

        var lines = new List<string>
        {
            $"{tableName} columns:",
            "Name  Type  NotNull  Default  PrimaryKey"
        };
        lines.AddRange(columns.Select(column =>
            $"{column.Name}  {column.Type}  {(column.NotNull ? "yes" : "no")}  {column.DefaultValue ?? "(none)"}  {(column.PrimaryKey ? "yes" : "no")}"));
        return string.Join("\n", lines);
    }

    private string HandleMessages(string[] args)
    {
        if (args.Length < 2 || !string.Equals(args[0], "show", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(args[1], out int id) || id <= 0 ||
            (args.Length != 2 && (args.Length != 4 || args[2] != "--field" || string.IsNullOrWhiteSpace(args[3]))))
        {
            throw new InvalidOperationException("usage: messages show <id> [--field <column>]");
        }
        EnsureDatabaseConnected();

        using SqliteConnection connection = OpenReadOnlyDatabase();
        string tableName = FindTableName(connection, "Messages");
        List<DatabaseColumn> columns = ReadTableColumns(connection, tableName);
        if (!columns.Any(column => string.Equals(column.Name, "Id", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Messages table has no Id column.");

        string? selectedField = args.Length == 4 ? args[3] : null;
        if (selectedField is not null && !columns.Any(column => string.Equals(column.Name, selectedField, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"unknown Messages column '{selectedField}'. Use 'describe Messages' to see available columns.");

        string query = selectedField is null
            ? $"SELECT * FROM {QuoteIdentifier(tableName)} WHERE {QuoteIdentifier(columns.First(column => string.Equals(column.Name, "Id", StringComparison.OrdinalIgnoreCase)).Name)} = $id LIMIT 1;"
            : $"SELECT {QuoteIdentifier(columns.First(column => string.Equals(column.Name, selectedField, StringComparison.OrdinalIgnoreCase)).Name)} FROM {QuoteIdentifier(tableName)} WHERE {QuoteIdentifier(columns.First(column => string.Equals(column.Name, "Id", StringComparison.OrdinalIgnoreCase)).Name)} = $id LIMIT 1;";
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
            return $"message {id} not found.";

        if (selectedField is not null)
        {
            string actualName = reader.GetName(0);
            string value = FormatDatabaseValue(actualName, reader.GetValue(0));
            if (value.Length > MaximumDatabaseOutputCharacters)
                return $"{actualName} is {value.Length:N0} characters; it exceeds the console display limit of {MaximumDatabaseOutputCharacters:N0} characters.";
            return $"Message {id} · {actualName}\n{value}";
        }

        var output = new StringBuilder($"Message {id}\n");
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string name = reader.GetName(i);
            string value = FormatDatabaseValue(name, reader.GetValue(i));
            string entry = $"\n{name}:\n{value}\n";
            if (output.Length + entry.Length > MaximumDatabaseOutputCharacters)
            {
                output.Append($"\nOutput reached the {MaximumDatabaseOutputCharacters:N0}-character display limit. Use 'messages show {id} --field {name}' to inspect this column individually.");
                break;
            }
            output.Append(entry);
        }
        return output.ToString().TrimEnd();
    }

    private string HandleDatabaseBrowser(string[] args)
    {
        EnsureDatabaseConnected();
        if (args.Length == 0)
            throw new InvalidOperationException("usage: ls [--columns 1,3] | cd <id|..|/> | pwd | show [--column column] | columns");

        return args[0].ToLowerInvariant() switch
        {
            "ls" => ListDatabaseLocation(args.Skip(1).ToArray()),
            "cd" => ChangeDatabaseLocation(args.Skip(1).ToArray()),
            "pwd" when args.Length == 1 => GetDatabaseLocation(),
            "show" => ShowCurrentDatabaseMessage(args.Skip(1).ToArray()),
            "columns" when args.Length == 1 => ListCurrentMessageColumns(),
            _ => throw new InvalidOperationException("usage: ls [--columns 1,3] | cd <id|..|/> | pwd | show [--column column] | columns")
        };
    }

    private string ListDatabaseLocation(string[] args)
    {
        List<int>? selectedColumns = ParseColumnArguments(args);
        if (_databaseMediaId is int mediaId)
            return ListMediaFields(mediaId, selectedColumns);
        if (_databaseMediaDirectory && _databaseMessageId is int parentMessageId)
            return ListMessageMedia(parentMessageId, selectedColumns);
        using AppDbContext db = CreateReadOnlyDbContext(ConnectedDatabasePath);
        if (_databaseMessageId is int messageId)
        {
            return ListMessageFields(messageId, selectedColumns);
        }

        if (_databaseSessionId is int sessionId)
            return ListSessionMessages(sessionId, selectedColumns);
        return ListDatabaseSessions(db, selectedColumns);
    }

    private string ChangeDatabaseLocation(string[] args)
    {
        if (args.Length != 1)
            throw new InvalidOperationException("usage: cd <session-id|message-id|media|..|/>");
        string target = args[0];
        if (target is "/" or "~")
        {
            _databaseSessionId = null;
        _databaseMediaDirectory = false;
        _databaseMediaId = null;
            _databaseMessageId = null;
        
        
            return string.Empty;
        }
        if (target == ".." && _databaseMediaId.HasValue)
        {
            _databaseMediaId = null;
            return string.Empty;
        }
        if (target == ".." && _databaseMediaDirectory)
        {
            _databaseMediaDirectory = false;
            return string.Empty;
        }
        if (target == "..")
        {
            if (_databaseMediaId.HasValue) _databaseMediaId = null;
                
            else if (_databaseMediaDirectory) _databaseMediaDirectory = false;
                
            else if (_databaseMessageId.HasValue)
                _databaseMessageId = null;
        
        
            else if (_databaseSessionId.HasValue)
                _databaseSessionId = null;
        _databaseMediaDirectory = false;
        _databaseMediaId = null;
            return string.Empty;
        }
        if (_databaseMessageId.HasValue && !_databaseMediaDirectory && target.Equals("media", StringComparison.OrdinalIgnoreCase))
        {
            _databaseMediaDirectory = true;
            return string.Empty;
        }
        if (!int.TryParse(target, out int id) || id <= 0)
            throw new InvalidOperationException("database navigation expects a numeric session or message id.");

        using SqliteConnection connection = OpenReadOnlyDatabase();
        if (_databaseMediaDirectory && _databaseMessageId is int parentMessageId)
        {
            string mediaTable = FindTableName(connection, "Media");
            List<DatabaseColumn> mediaColumns = ReadTableColumns(connection, mediaTable);
            string mediaIdColumn = FindColumn(mediaColumns, "Id").Name;
            string mediaMessageColumn = FindColumn(mediaColumns, "ChatMessageId").Name;
            using SqliteCommand mediaCommand = connection.CreateCommand();
            mediaCommand.CommandText = $"SELECT 1 FROM {QuoteIdentifier(mediaTable)} WHERE {QuoteIdentifier(mediaIdColumn)} = $id AND {QuoteIdentifier(mediaMessageColumn)} = $messageId LIMIT 1;";
            mediaCommand.Parameters.AddWithValue("$id", id);
            mediaCommand.Parameters.AddWithValue("$messageId", parentMessageId);
            if (mediaCommand.ExecuteScalar() is null)
                throw new DirectoryNotFoundException($"media {id} not found for message {parentMessageId}.");
            _databaseMediaId = id;
            return string.Empty;
        }

        if (_databaseSessionId is null)
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM Sessions WHERE Id = $id LIMIT 1;";
            command.Parameters.AddWithValue("$id", id);
            if (command.ExecuteScalar() is null)
                throw new DirectoryNotFoundException($"session {id} not found.");
            _databaseSessionId = id;
            return string.Empty;
        }

        string messagesTable = FindTableName(connection, "Messages");
        List<DatabaseColumn> columns = ReadTableColumns(connection, messagesTable);
        string idColumn = FindColumn(columns, "Id").Name;
        string sessionColumn = FindColumn(columns, "ChatSessionId").Name;
        using SqliteCommand messageCommand = connection.CreateCommand();
        messageCommand.CommandText = $"SELECT 1 FROM {QuoteIdentifier(messagesTable)} WHERE {QuoteIdentifier(idColumn)} = $id AND {QuoteIdentifier(sessionColumn)} = $sessionId LIMIT 1;";
        messageCommand.Parameters.AddWithValue("$id", id);
        messageCommand.Parameters.AddWithValue("$sessionId", _databaseSessionId.Value);
        if (messageCommand.ExecuteScalar() is null)
            throw new DirectoryNotFoundException($"message {id} not found in session {_databaseSessionId}.");
        _databaseMessageId = id;
        return string.Empty;
    }

    private string ListDatabaseSessions(AppDbContext db, List<int>? selectedColumns)
    {
        var sessions = db.Sessions.AsNoTracking()
            .OrderByDescending(session => session.LastUsedAt)
            .Take(MaximumListItems)
            .Select(session => new { session.Id, session.LastUsedAt, MessageCount = session.Messages.Count, session.Title })
            .ToList();
        var rows = sessions.Select(session => new[]
        {
            session.Id.ToString(),
            session.LastUsedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            session.MessageCount.ToString(),
            OneLine(session.Title, 80)
        }).ToList();
        return FormatBrowserTable(new[] { "Id", "LastUsedAt", "MessageCount", "Title" }, rows, selectedColumns);
    }

    private string ListSessionMessages(int sessionId, List<int>? selectedColumns)
    {
        using SqliteConnection connection = OpenReadOnlyDatabase();
        string table = FindTableName(connection, "Messages");
        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
        string idColumn = FindColumn(columns, "Id").Name;
        string sessionColumn = FindColumn(columns, "ChatSessionId").Name;
        string timeColumn = columns.FirstOrDefault(column => string.Equals(column.Name, "Timestamp", StringComparison.OrdinalIgnoreCase))?.Name ?? idColumn;
        string[] headers = columns.Select(column => column.Name).Append("MediaIds").ToArray();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(sessionColumn)} = $sessionId ORDER BY {QuoteIdentifier(timeColumn)} DESC LIMIT {MaximumListItems};";
        command.Parameters.AddWithValue("$sessionId", sessionId);
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                row[i] = OneLine(FormatDatabaseValue(reader.GetName(i), reader.GetValue(i)), 90);
            rows.Add(row);
        }
        reader.Close();
        int messageIdIndex = Array.FindIndex(headers, header => string.Equals(header, "Id", StringComparison.OrdinalIgnoreCase));
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            int rowMessageId = int.Parse(rows[rowIndex][messageIdIndex], System.Globalization.CultureInfo.InvariantCulture);
            rows[rowIndex] = rows[rowIndex].Append(ListMediaIds(connection, rowMessageId)).ToArray();
        }
        if (selectedColumns is null)
        {
            selectedColumns = new List<int>();
            foreach (string preferred in new[] { "Id", "Role", "Timestamp", "Content", "MediaIds" })
            {
                int index = Array.FindIndex(headers, header => string.Equals(header, preferred, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                    selectedColumns.Add(index + 1);
            }
            if (selectedColumns.Count == 0)
                selectedColumns.Add(1);
        }
        return FormatBrowserTable(headers, rows, selectedColumns);
    }

    private string ListMessageMedia(int messageId, List<int>? selectedColumns)
    {
        using SqliteConnection connection = OpenReadOnlyDatabase();
        string table = FindTableName(connection, "Media");
        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
        string messageColumn = FindColumn(columns, "ChatMessageId").Name;
        string idColumn = FindColumn(columns, "Id").Name;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(messageColumn)} = $messageId ORDER BY {QuoteIdentifier(idColumn)};";
        command.Parameters.AddWithValue("$messageId", messageId);
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int index = 0; index < reader.FieldCount; index++)
                row[index] = OneLine(FormatDatabaseValue(reader.GetName(index), reader.GetValue(index)), 100);
            rows.Add(row);
        }
        return FormatBrowserTable(columns.Select(column => column.Name).ToArray(), rows, selectedColumns);
    }

    private string ListMediaFields(int mediaId, List<int>? selectedColumns)
    {
        using SqliteConnection connection = OpenReadOnlyDatabase();
        string table = FindTableName(connection, "Media");
        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
        string idColumn = FindColumn(columns, "Id").Name;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(idColumn)} = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", mediaId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
            return $"media {mediaId} not found.";
        if (selectedColumns?.Any(index => index > reader.FieldCount) == true)
            throw new InvalidOperationException($"column number out of range; this media record has {reader.FieldCount} fields.");
        var lines = new List<string> { "#  Column                 Value" };
        for (int index = 0; index < reader.FieldCount; index++)
        {
            string name = reader.GetName(index);
            if (selectedColumns is null || selectedColumns.Contains(index + 1))
                lines.Add($"{index + 1,2} {name,-22} {OneLine(FormatDatabaseValue(name, reader.GetValue(index)), 100)}");
        }
        return string.Join("\n", lines);
    }

    private static string ListMediaIds(SqliteConnection connection, int messageId)
    {
        try
        {
            string table = FindTableName(connection, "Media");
            List<DatabaseColumn> columns = ReadTableColumns(connection, table);
            string idColumn = FindColumn(columns, "Id").Name;
            string messageColumn = FindColumn(columns, "ChatMessageId").Name;
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT {QuoteIdentifier(idColumn)} FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(messageColumn)} = $messageId ORDER BY {QuoteIdentifier(idColumn)};";
            command.Parameters.AddWithValue("$messageId", messageId);
            var ids = new List<string>();
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
                ids.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
            return ids.Count == 0 ? "—" : string.Join(",", ids);
        }
        catch (InvalidOperationException)
        {
            return "—";
        }
    }

    private string ListMessageFields(int messageId, List<int>? selectedColumns)
    {
        using SqliteConnection connection = OpenReadOnlyDatabase();
        string table = FindTableName(connection, "Messages");
        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
        string idColumn = FindColumn(columns, "Id").Name;
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(idColumn)} = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", messageId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
            return $"message {messageId} not found.";
        if (selectedColumns?.Any(index => index > reader.FieldCount) == true)
            throw new InvalidOperationException($"column number out of range; this message has {reader.FieldCount} fields.");
        var lines = new List<string> { "#  Column                 Value" };
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string name = reader.GetName(i);
            if (selectedColumns is null || selectedColumns.Contains(i + 1))
                lines.Add($"{i + 1,2} {name,-22} {OneLine(FormatDatabaseValue(name, reader.GetValue(i)), 100)}");
        }
        reader.Close();
        string mediaIds = ListMediaIds(connection, messageId);
        lines.Add(string.Empty);
        if (mediaIds == "—")
        {
            lines.Add("Related media: none");
        }
        else
        {
            int mediaCount = mediaIds.Split(',').Length;
            lines.Add($"Related media ({mediaCount}) · Media.ChatMessageId → Messages.Id: {mediaIds}");
            lines.Add("Use 'cd media' to browse these records.");
        }
        return string.Join("\n", lines);
    }

    private string ShowCurrentDatabaseMessage(string[] args)
    {
        if (_databaseMediaId is int mediaId)
            return ShowCurrentMedia(mediaId, args);
        return ShowCurrentDatabaseMessageCore(args);
    }

    private string ShowCurrentMedia(int mediaId, string[] args)
    {
        if (args.Length != 0 && (args.Length != 2 || args[0] is not ("--field" or "--column")))
            throw new InvalidOperationException("usage: show [--column <field>]");
        using SqliteConnection connection = OpenReadOnlyDatabase();
        string table = FindTableName(connection, "Media");
        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
        string idColumn = FindColumn(columns, "Id").Name;
        string? selectedField = args.Length == 2 ? args[1] : null;
        if (selectedField is not null && !columns.Any(column => string.Equals(column.Name, selectedField, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"unknown Media column '{selectedField}'.");
        string selection = selectedField is null ? "*" : QuoteIdentifier(columns.First(column => string.Equals(column.Name, selectedField, StringComparison.OrdinalIgnoreCase)).Name);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT {selection} FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(idColumn)} = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", mediaId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
            return $"media {mediaId} not found.";
        if (selectedField is not null)
            return $"Media {mediaId} · {reader.GetName(0)}\n{FormatDatabaseValue(reader.GetName(0), reader.GetValue(0))}";
        var output = new StringBuilder($"Media {mediaId}\n");
        for (int index = 0; index < reader.FieldCount; index++)
            output.Append($"\n{reader.GetName(index)}:\n{FormatDatabaseValue(reader.GetName(index), reader.GetValue(index))}\n");
        return output.ToString().TrimEnd();
    }

    private string ShowCurrentDatabaseMessageCore(string[] args)
    {
        if (_databaseMessageId is not int messageId)
            throw new InvalidOperationException("navigate to a message with 'cd <message-id>' first.");
        if (args.Length == 0)
            return HandleMessages(["show", messageId.ToString()]);
        if (args.Length == 2 && args[0] is "--field" or "--column")
            return HandleMessages(["show", messageId.ToString(), "--field", args[1]]);
        throw new InvalidOperationException("usage: show [--column column]");
    }

    private string ListCurrentMessageColumns()
    {
        if (_databaseMediaId.HasValue || _databaseMediaDirectory)
        {
            using SqliteConnection mediaConnection = OpenReadOnlyDatabase();
            string mediaTable = FindTableName(mediaConnection, "Media");
            List<DatabaseColumn> mediaColumns = ReadTableColumns(mediaConnection, mediaTable);
            return string.Join("\n", mediaColumns.Select((column, index) => $"{index + 1,2}  {column.Name}"));
        }
        if (_databaseMessageId is not int messageId)
            throw new InvalidOperationException("navigate to a message with 'cd <message-id>' first.");
        using SqliteConnection connection = OpenReadOnlyDatabase();
        string table = FindTableName(connection, "Messages");
        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
        return string.Join("\n", columns.Select((column, index) => $"{index + 1,2}  {column.Name}"));
    }

    private static List<int>? ParseColumnArguments(string[] args)
    {
        if (args.Length == 0)
            return null;
        if (args.Length != 2 || args[0] != "--columns")
            throw new InvalidOperationException("usage: ls [--columns 1,3,4]");
        var result = new List<int>();
        foreach (string part in args[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out int index) || index < 1 || result.Contains(index))
                throw new InvalidOperationException("column selection must contain unique, comma-separated 1-based numbers (use columns for message fields).");
            result.Add(index);
        }
        if (result.Count == 0)
            throw new InvalidOperationException("provide at least one column number.");
        return result;
    }

    private static string FormatBrowserTable(string[] headers, List<string[]> rows, List<int>? selectedColumns)
    {
        if (rows.Count == 0)
            return "(empty)";
        int[] indexes = selectedColumns?.ToArray() ?? Enumerable.Range(1, headers.Length).ToArray();
        if (indexes.Any(index => index > headers.Length))
            throw new InvalidOperationException($"column number out of range; this listing has {headers.Length} columns.");
        var output = new List<string> { "#  " + string.Join("  ", indexes.Select(index => $"{index}:{headers[index - 1]}")) };
        for (int row = 0; row < rows.Count; row++)
            output.Add($"{row + 1,2} " + string.Join("  ", indexes.Select(index => rows[row][index - 1])));
        if (rows.Count >= MaximumListItems)
            output.Add($"... listing limited to {MaximumListItems} rows");
        return string.Join("\n", output);
    }

    private static DatabaseColumn FindColumn(List<DatabaseColumn> columns, string name) =>
        columns.FirstOrDefault(column => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"Messages table is missing required column '{name}'.");

    private string GetDatabaseLocation()
    {
        if (_databaseMessageId is int messageId)
        {
            if (_databaseMediaId is int mediaId)
                return $"/sessions/{_databaseSessionId}/messages/{messageId}/media/{mediaId}";
            if (_databaseMediaDirectory)
                return $"/sessions/{_databaseSessionId}/messages/{messageId}/media";
            return $"/sessions/{_databaseSessionId}/messages/{messageId}";
        }
        return _databaseSessionId is int sessionId ? $"/sessions/{sessionId}" : "/";
    }

    private string ConnectedDatabasePath => _connectedDatabasePath ?? throw new InvalidOperationException("connect to a database first.");

    private void EnsureDatabaseConnected()
    {
        if (!_databaseConnected)
            throw new InvalidOperationException("connect to the application database first.");
    }

    private SqliteConnection OpenReadOnlyDatabase()
    {
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = ConnectedDatabasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static string FindTableName(SqliteConnection connection, string requestedName)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name COLLATE NOCASE;";
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            string name = reader.GetString(0);
            if (string.Equals(name, requestedName, StringComparison.OrdinalIgnoreCase))
                return name;
        }
        throw new InvalidOperationException($"unknown table '{requestedName}'. Use 'tables' to see available tables.");
    }

    private static List<DatabaseColumn> ReadTableColumns(SqliteConnection connection, string tableName)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(tableName)});";
        using SqliteDataReader reader = command.ExecuteReader();
        var columns = new List<DatabaseColumn>();
        while (reader.Read())
        {
            columns.Add(new DatabaseColumn(
                reader.GetString(1),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                reader.GetInt32(3) != 0,
                reader.IsDBNull(4) ? null : Convert.ToString(reader.GetValue(4)),
                reader.GetInt32(5) != 0));
        }
        return columns;
    }

    private static string QuoteIdentifier(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string FormatDatabaseValue(string columnName, object value)
    {
        if (value is DBNull)
            return "(NULL)";
        if (value is byte[] bytes)
            return $"0x{Convert.ToHexString(bytes)}";

        string text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(text) && (columnName.EndsWith("Json", StringComparison.OrdinalIgnoreCase) ||
            text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[')))
        {
            try
            {
                using JsonDocument json = JsonDocument.Parse(text);
                text = JsonSerializer.Serialize(json.RootElement, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (JsonException)
            {
                // Preserve malformed or non-JSON values exactly as stored.
            }
        }
        return MakeControlCharactersVisible(text);
    }

    private static string MakeControlCharactersVisible(string value)
    {
        var output = new StringBuilder(value.Length);
        foreach (char character in value)
        {
            if (character == '\n' || character == '\r' || character == '\t' || !char.IsControl(character))
                output.Append(character);
            else
                output.Append($"\\\\u{(int)character:x4}");
        }
        return output.ToString();
    }

    private sealed record DatabaseColumn(string Name, string Type, bool NotNull, string? DefaultValue, bool PrimaryKey);

    public AppConsoleCompletionResult GetPathCompletions(string commandLine)
    {
        int tokenStart = FindCurrentTokenStart(commandLine);
        string rawToken = commandLine[tokenStart..];
        string prefix = commandLine[..tokenStart];

        List<string> precedingArgs;
        try
        {
            precedingArgs = Tokenize(prefix);
        }
        catch
        {
            return new AppConsoleCompletionResult(tokenStart, []);
        }

        if (precedingArgs.Count == 0)
        {
            string typedCommand = DecodeCompletionToken(rawToken);
            string[] commands = ActiveContext switch
            {
                ConsoleContext.Database => ["help", "pwd", "ls", "cd", "grep", "disconnect", "sessions", "find", "tables", "describe", "messages", "show", "columns", "db", "workspace", "img", "app", "clear", "quit", "exit"],
                ConsoleContext.Workspace => ["help", "pwd", "ls", "cd", "cat", "grep", "workspace", "img", "app", "database", "disconnect", "clear", "quit", "exit"],
                ConsoleContext.Images => ["help", "pwd", "ls", "cd", "cat", "grep", "info", "preview", "mkdir", "rm", "cp", "mv", "resize", "rotate", "convert", "filter", "svgwebp", "svgpng", "img", "app", "database", "workspace", "clear", "quit", "exit"],
                _ => ["help", "pwd", "ls", "cd", "cat", "grep", "connect", "disconnect", "workspace", "database", "img", "clear", "quit", "exit"]
            };
            return new AppConsoleCompletionResult(tokenStart, commands.Where(item => item.StartsWith(typedCommand, StringComparison.OrdinalIgnoreCase)).ToArray());
        }

        string command = precedingArgs[0].ToLowerInvariant();
        if (command == "find")
        {
            string typed = DecodeCompletionToken(rawToken);
            string[] findArgs = precedingArgs.Skip(1).ToArray();
            if (findArgs.Length == 0)
                return new AppConsoleCompletionResult(tokenStart, new[] { "sessions" }.Where(item => item.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).ToArray());
            if (!findArgs[0].Equals("sessions", StringComparison.OrdinalIgnoreCase))
                return new AppConsoleCompletionResult(tokenStart, []);

            string? valueOption = findArgs.Length > 1 ? findArgs[^1].ToLowerInvariant() : null;
            string[] valueOptions = ["--sid", "--role", "--content", "--content-contains", "--model", "--model-used", "--reasoning-level", "--tool", "--active-tool", "--active-tools"];
            if (valueOption is not null && valueOptions.Contains(valueOption, StringComparer.OrdinalIgnoreCase))
            {
                if (ActiveContext != ConsoleContext.Database || valueOption is "--content" or "--content-contains")
                    return new AppConsoleCompletionResult(tokenStart, []);
                try
                {
                    using AppDbContext db = CreateReadOnlyDbContext(ConnectedDatabasePath);
                    IEnumerable<string> values = valueOption == "--sid"
                        ? db.Sessions.AsNoTracking().Select(item => item.Id.ToString()).ToList()
                        : valueOption == "--role"
                            ? db.Messages.AsNoTracking().Select(item => item.Role).Distinct().ToList()
                            : valueOption is "--model" or "--model-used"
                                ? db.Messages.AsNoTracking().Select(item => item.ModelUsed).Distinct().ToList()
                                : valueOption == "--reasoning-level"
                                    ? db.Messages.AsNoTracking().Select(item => item.ReasoningLevel).Distinct().ToList()
                                    : db.Messages.AsNoTracking().Select(item => item.ActiveTools).Distinct().ToList()
                                        .SelectMany(ParseActiveToolNames).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    return new AppConsoleCompletionResult(tokenStart, values.Where(value => !string.IsNullOrWhiteSpace(value) && value.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).Take(50).ToArray());
                }
                catch { return new AppConsoleCompletionResult(tokenStart, []); }
            }

            string[] findFlags = ["--sid", "--has-media", "--role", "--content", "--model", "--reasoning-level", "--tool", "--same-message"];
            return new AppConsoleCompletionResult(tokenStart, findFlags.Where(item => item.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).ToArray());
        }
        if (command == "db" || (ActiveContext == ConsoleContext.Database && command == "cd"))
        {
            string typed = DecodeCompletionToken(rawToken);
            if (command == "db" && precedingArgs.Count == 1)
            {
                string[] subcommands = ["help", "ls", "cd", "pwd", "show", "columns"];
                return new AppConsoleCompletionResult(tokenStart, subcommands.Where(item => item.StartsWith(typed, StringComparison.OrdinalIgnoreCase)).ToArray());
            }
            if (ActiveContext == ConsoleContext.Database && ((command == "db" && precedingArgs.Count == 2 && precedingArgs[1].Equals("cd", StringComparison.OrdinalIgnoreCase)) || (command == "cd" && precedingArgs.Count == 1)))
            {
                string typedId = DecodeCompletionToken(rawToken);
                if (_databaseMessageId.HasValue && !_databaseMediaDirectory)
                    return new AppConsoleCompletionResult(tokenStart, new[] { "..", "media" }.Where(item => item.StartsWith(typedId, StringComparison.OrdinalIgnoreCase)).ToArray());
                if (_databaseMediaDirectory && _databaseMessageId is int parentMessageId)
                {
                    using SqliteConnection mediaConnection = OpenReadOnlyDatabase();
                    string mediaTable = FindTableName(mediaConnection, "Media");
                    List<DatabaseColumn> mediaColumns = ReadTableColumns(mediaConnection, mediaTable);
                    using SqliteCommand mediaIdsCommand = mediaConnection.CreateCommand();
                    mediaIdsCommand.CommandText = $"SELECT {QuoteIdentifier(FindColumn(mediaColumns, "Id").Name)} FROM {QuoteIdentifier(mediaTable)} WHERE {QuoteIdentifier(FindColumn(mediaColumns, "ChatMessageId").Name)} = $messageId ORDER BY {QuoteIdentifier(FindColumn(mediaColumns, "Id").Name)} DESC LIMIT 100;";
                    mediaIdsCommand.Parameters.AddWithValue("$messageId", parentMessageId);
                    var mediaCandidates = new List<string> { ".." };
                    using SqliteDataReader mediaReader = mediaIdsCommand.ExecuteReader();
                    while (mediaReader.Read())
                    {
                        string mediaId = Convert.ToString(mediaReader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                        if (mediaId.StartsWith(typedId, StringComparison.Ordinal)) mediaCandidates.Add(mediaId);
                    }
                    return new AppConsoleCompletionResult(tokenStart, mediaCandidates);
                }
                try
                {
                    using SqliteConnection connection = OpenReadOnlyDatabase();
                    using SqliteCommand commandForIds = connection.CreateCommand();
                    if (_databaseSessionId is int sessionId)
                    {
                        string table = FindTableName(connection, "Messages");
                        List<DatabaseColumn> columns = ReadTableColumns(connection, table);
                        commandForIds.CommandText = $"SELECT {QuoteIdentifier(FindColumn(columns, "Id").Name)} FROM {QuoteIdentifier(table)} WHERE {QuoteIdentifier(FindColumn(columns, "ChatSessionId").Name)} = $sessionId ORDER BY {QuoteIdentifier(FindColumn(columns, "Id").Name)} DESC LIMIT 100;";
                        commandForIds.Parameters.AddWithValue("$sessionId", sessionId);
                    }
                    else
                    {
                        commandForIds.CommandText = "SELECT Id FROM Sessions ORDER BY LastUsedAt DESC LIMIT 100;";
                    }
                    using SqliteDataReader reader = commandForIds.ExecuteReader();
                    var databaseCandidates = new List<string> { "..", "/" };
                    while (reader.Read())
                    {
                        string id = Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                        if (id.StartsWith(typed, StringComparison.Ordinal)) databaseCandidates.Add(id);
                    }
                    return new AppConsoleCompletionResult(tokenStart, databaseCandidates);
                }
                catch { return new AppConsoleCompletionResult(tokenStart, ["..", "/"]); }
            }
            return new AppConsoleCompletionResult(tokenStart, []);
        }
        if (ActiveContext == ConsoleContext.Images && command is "mkdir" or "rm" or "cp" or "mv" or "resize" or "rotate" or "convert" or "filter" or "svgwebp" or "svgpng")
        {
            string typedArgument = DecodeCompletionToken(rawToken);
            string? previous = precedingArgs.Count > 1 ? precedingArgs[^1] : null;
            bool previousIsDirOption = previous is "-d" or "--dir";
            if (typedArgument.StartsWith("-", StringComparison.Ordinal) && !previousIsDirOption)
                return new AppConsoleCompletionResult(tokenStart, GetImageWriteFlags(command)
                    .Where(option => option.StartsWith(typedArgument, StringComparison.OrdinalIgnoreCase)).ToArray());
            if (previous is not null && previous.StartsWith("-", StringComparison.Ordinal) && !previousIsDirOption && !IsImageWriteSwitch(previous))
                return new AppConsoleCompletionResult(tokenStart, command == "convert" && previous is "-t" or "--to"
                    ? new[] { "png", "jpg", "webp", "ico", "bmp" }.Where(item => item.StartsWith(typedArgument, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : Array.Empty<string>());
            if (command == "filter" && !precedingArgs.Skip(1).Any(arg => !arg.StartsWith("-", StringComparison.Ordinal)) && !previousIsDirOption)
                return new AppConsoleCompletionResult(tokenStart, new[] { "grayscale", "sepia", "invert", "blur", "sharpen", "brightness", "contrast", "red", "green", "blue", "mixer" }
                    .Where(item => item.StartsWith(typedArgument, StringComparison.OrdinalIgnoreCase)).ToArray());
            if (command == "convert" && precedingArgs.Skip(1).Any(arg => !arg.StartsWith("-", StringComparison.Ordinal)) && !previousIsDirOption &&
                typedArgument.IndexOfAny(['/', (char)92, '.', '*', '?']) < 0)
            {
                var formats = new[] { "png", "jpg", "webp", "ico", "bmp" }.Where(item => item.StartsWith(typedArgument, StringComparison.OrdinalIgnoreCase)).ToList();
                formats.AddRange(GetImagePathCompletions(command, rawToken, tokenStart).Candidates);
                return new AppConsoleCompletionResult(tokenStart, formats);
            }
            return GetImagePathCompletions(command, rawToken, tokenStart, command is "mkdir" || previousIsDirOption);
        }
        if (ActiveContext == ConsoleContext.Images && command == "preview")
        {
            string typedPreviewArgument = DecodeCompletionToken(rawToken);
            if (precedingArgs.LastOrDefault()?.Equals("-s", StringComparison.OrdinalIgnoreCase) == true)
                return new AppConsoleCompletionResult(tokenStart, []);
            if (typedPreviewArgument.StartsWith("-", StringComparison.Ordinal))
            {
                string[] previewOptions = ["-o", "--open", "-s", "--size="];
                return new AppConsoleCompletionResult(tokenStart, previewOptions.Where(option => option.StartsWith(typedPreviewArgument, StringComparison.OrdinalIgnoreCase)).ToArray());
            }
            return GetImagePathCompletions(command, rawToken, tokenStart);
        }
        if (ActiveContext == ConsoleContext.Images &&
            (command is "cd" or "ls" or "info" or "cat" || (command == "grep" && precedingArgs.Count >= 2)))
            return GetImagePathCompletions(command, rawToken, tokenStart);
        if (ActiveContext == ConsoleContext.Database && command != "cd")
            return new AppConsoleCompletionResult(tokenStart, []);
        if (command is not ("cd" or "cat" or "ls" or "connect"))
            return new AppConsoleCompletionResult(tokenStart, []);

        string typedPath = DecodeCompletionToken(rawToken);
        if (command == "ls" && typedPath.StartsWith("-", StringComparison.Ordinal) && typedPath.IndexOfAny(['/', (char)92]) < 0)
            return new AppConsoleCompletionResult(tokenStart, []);

        int separatorIndex = Math.Max(typedPath.LastIndexOf('/'), typedPath.LastIndexOf((char)92));
        string directoryPart = separatorIndex < 0 ? string.Empty : typedPath[..(separatorIndex + 1)];
        string namePrefix = separatorIndex < 0 ? typedPath : typedPath[(separatorIndex + 1)..];
        string directory;

        try
        {
            bool workspace = ActiveContext == ConsoleContext.Workspace;
            directory = string.IsNullOrEmpty(directoryPart) ? CurrentFilesystemDirectory : ResolvePath(directoryPart, workspace);
        }
        catch
        {
            return new AppConsoleCompletionResult(tokenStart, []);
        }

        if (!Directory.Exists(directory))
            return new AppConsoleCompletionResult(tokenStart, []);

        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var candidates = new List<string>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory)
                         .OrderBy(path => !Directory.Exists(path))
                         .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileName(entry);
                if (!name.StartsWith(namePrefix, comparison) || IsReparsePoint(entry))
                    continue;
                if ((name.StartsWith(".", StringComparison.Ordinal) || IsHidden(entry)) && !typedPath.Contains("/.", StringComparison.Ordinal) && !typedPath.Contains("\\\\.", StringComparison.Ordinal))
                    continue;

                string separator = typedPath.Contains((char)92) && !typedPath.Contains('/') ? "\\\\" : "/";
                string completedPath = directoryPart + name + (Directory.Exists(entry) ? separator : string.Empty);
                candidates.Add(EscapeCompletionPath(completedPath));
                if (candidates.Count >= MaximumListItems)
                    break;
            }
        }
        catch
        {
            return new AppConsoleCompletionResult(tokenStart, []);
        }

        return new AppConsoleCompletionResult(tokenStart, candidates);
    }

    private static bool IsImageWriteSwitch(string option) =>
        option is "--force" or "--no-transparency" or "--exact" or "-p" or "--parents" or "-r" or "--recursive";

    private static string[] GetImageWriteFlags(string command) => command switch
    {
        "mkdir" => ["-p", "--parents"],
        "rm" => ["-r", "--recursive"],
        "cp" or "mv" => ["-d", "--dir", "-o", "--output", "-b", "--body", "--force"],
        "resize" => ["-s", "--size", "--exact", "-d", "--dir", "-o", "--output", "-b", "--body", "-q", "--quality", "--no-transparency", "--background", "--force"],
        "rotate" => ["-a", "--angle", "--canvas", "-d", "--dir", "-o", "--output", "-b", "--body", "-q", "--quality", "--no-transparency", "--background", "--force"],
        "convert" => ["-t", "--to", "-s", "--size", "-q", "--quality", "-d", "--dir", "-o", "--output", "-b", "--body", "--no-transparency", "--background", "--force"],
        _ => ["-n", "--amount", "-d", "--dir", "-o", "--output", "-b", "--body", "-q", "--quality", "--force"]
    };

    private AppConsoleCompletionResult GetImagePathCompletions(string command, string rawToken, int tokenStart, bool directoriesOnly = false)
    {
        string typedPath = DecodeCompletionToken(rawToken);
        try
        {
            EnsureImageLibrary();
            int separatorIndex = Math.Max(typedPath.LastIndexOf('/'), typedPath.LastIndexOf((char)92));
            string directoryPart = separatorIndex < 0 ? string.Empty : typedPath[..(separatorIndex + 1)];
            string namePrefix = separatorIndex < 0 ? typedPath : typedPath[(separatorIndex + 1)..];

            if (_imageLocation is null || _imageCurrentDirectory is null)
            {
                if (separatorIndex >= 0 || command is not ("cd" or "ls"))
                    return new AppConsoleCompletionResult(tokenStart, []);
                string[] roots = ["images", "application", "user", _userImagesDisplayName];
                return new AppConsoleCompletionResult(tokenStart, roots
                    .Where(item => item.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(EscapeCompletionPath).ToArray());
            }

            string directory = string.IsNullOrEmpty(directoryPart)
                ? _imageCurrentDirectory
                : ResolveImageDirectory(directoryPart.TrimEnd('/', (char)92));
            var entries = Directory.EnumerateFileSystemEntries(directory)
                .Where(path => !IsReparsePoint(path))
                .OrderBy(path => !Directory.Exists(path))
                .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();
            if (command == "cd" && directoryPart.Length == 0 && "..".StartsWith(namePrefix, StringComparison.Ordinal))
                candidates.Add("..");

            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                bool isDirectory = Directory.Exists(entry);
                if ((command == "cd" || directoriesOnly) && !isDirectory)
                    continue;
                if (command is "info" or "cat" or "grep" or "preview" && isDirectory)
                    continue;
                if (!name.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string separator = typedPath.Contains((char)92) && !typedPath.Contains('/') ? "\\" : "/";
                string completed = directoryPart + name + (isDirectory ? separator : string.Empty);
                candidates.Add(EscapeCompletionPath(completed));
            }
            return new AppConsoleCompletionResult(tokenStart, candidates.Take(MaximumListItems).ToArray());
        }
        catch
        {
            return new AppConsoleCompletionResult(tokenStart, []);
        }
    }

    private static int FindCurrentTokenStart(string line)
    {
        bool escaped = false;
        char quote = (char)0;
        int start = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char character = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (character == (char)92 && quote != (char)39)
            {
                escaped = true;
                continue;
            }
            if (quote != (char)0)
            {
                if (character == quote)
                    quote = (char)0;
                continue;
            }
            if (character is (char)39 or '\"')
            {
                quote = character;
                continue;
            }
            if (char.IsWhiteSpace(character))
                start = i + 1;
        }
        return start;
    }

    private static string DecodeCompletionToken(string token)
    {
        token = token.TrimStart((char)39, '\"');
        return token.Replace("\\\\ ", " ", StringComparison.Ordinal);
    }

    private static string EscapeCompletionPath(string path) => path.Replace(" ", "\\\\ ", StringComparison.Ordinal);

    private string ResolvePath(string userPath, bool workspace = false)
    {
        if (string.IsNullOrWhiteSpace(userPath))
            throw new InvalidOperationException("path cannot be empty.");

        string root = workspace ? CurrentFilesystemRoot : _rootDirectory;
        string currentDirectory = workspace ? CurrentFilesystemDirectory : _currentDirectory;
        string normalized = userPath.Replace('/', Path.DirectorySeparatorChar);
        string candidate;
        if (userPath == "~")
        {
            candidate = root;
        }
        else if (userPath.StartsWith("~/", StringComparison.Ordinal) || userPath.StartsWith("~\\", StringComparison.Ordinal))
        {
            candidate = Path.Combine(root, normalized[2..]);
        }
        else if (userPath.StartsWith("/", StringComparison.Ordinal))
        {
            candidate = Path.Combine(root, normalized.TrimStart(Path.DirectorySeparatorChar));
        }
        else if (Path.IsPathRooted(normalized))
        {
            throw new InvalidOperationException("absolute host paths are not available; use a path relative to the current context root.");
        }
        else
        {
            candidate = Path.Combine(currentDirectory, normalized);
        }

        string fullPath = Path.GetFullPath(candidate);
        string relativePath = Path.GetRelativePath(root, fullPath);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Path.IsPathRooted(relativePath) || relativePath == ".." || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException(workspace ? "path is outside the configured workspace." : "path is outside the app data directory.");

        EnsureNoReparsePoints(fullPath, workspace);
        return fullPath;
    }

    private void EnsureNoReparsePoints(string path, bool workspace = false)
    {
        string root = workspace ? CurrentFilesystemRoot : _rootDirectory;
        string fullPath = Path.GetFullPath(path);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (fullPath.Equals(root, comparison))
            return;

        string relative = Path.GetRelativePath(root, fullPath);
        string current = root;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && IsReparsePoint(current))
                throw new InvalidOperationException("symbolic links and reparse points are not followed by the app console.");
        }
    }

    private bool IsHidden(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Hidden) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private string GetRelativeCurrentDirectory(bool workspace = false)
    {
        string root = workspace ? CurrentFilesystemRoot : _rootDirectory;
        string directory = workspace ? CurrentFilesystemDirectory : _currentDirectory;
        string relative = Path.GetRelativePath(root, directory);
        return relative == "." ? string.Empty : "/" + relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static AppDbContext CreateReadOnlyDbContext(string databasePath)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;
        return new AppDbContext(options);
    }

    private static string OneLine(string? value, int maxLength)
    {
        string text = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= maxLength ? text : text[..maxLength] + "…";
    }

    private static bool IsHelpOption(string argument) =>
        argument.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
        argument.Equals("--help", StringComparison.OrdinalIgnoreCase);

    private static List<string> ExpandShortOptions(List<string> arguments)
    {
        var expanded = new List<string>(arguments.Count);
        foreach (string argument in arguments)
        {
            if (argument.Length <= 2 || argument[0] != '-' || argument.StartsWith("--", StringComparison.Ordinal) ||
                !argument[1..].All(character => character is >= 'a' and <= 'z' or >= 'A' and <= 'Z'))
            {
                expanded.Add(argument);
                continue;
            }

            if (argument[1..].Any(character => char.ToLowerInvariant(character) == 'h'))
                throw new InvalidOperationException("-h cannot be combined with other short options.");

            foreach (char option in argument[1..])
                expanded.Add("-" + option);
        }

        return expanded;
    }

    private static List<string> TokenizeCommandLine(string text)
    {
        // SVG markup commonly contains both quote styles, whitespace, and URL data. Let the SVG
        // commands accept an unquoted raw tail so the general command tokenizer cannot alter it.
        int commandStart = 0;
        while (commandStart < text.Length && char.IsWhiteSpace(text[commandStart]))
            commandStart++;
        int commandEnd = commandStart;
        while (commandEnd < text.Length && !char.IsWhiteSpace(text[commandEnd]))
            commandEnd++;

        ReadOnlySpan<char> command = text.AsSpan(commandStart, commandEnd - commandStart);
        if (command.Equals("svgpng", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("svgwebp", StringComparison.OrdinalIgnoreCase))
        {
            const string rawMarker = "--svg-raw";
            int markerIndex = text.IndexOf(rawMarker, commandEnd, StringComparison.Ordinal);
            if (markerIndex >= 0 &&
                (markerIndex == 0 || char.IsWhiteSpace(text[markerIndex - 1])) &&
                markerIndex + rawMarker.Length < text.Length &&
                char.IsWhiteSpace(text[markerIndex + rawMarker.Length]))
            {
                List<string> prefix = Tokenize(text[..markerIndex]);
                int svgStart = markerIndex + rawMarker.Length;
                while (svgStart < text.Length && char.IsWhiteSpace(text[svgStart]))
                    svgStart++;
                if (svgStart == text.Length)
                    throw new InvalidOperationException("--svg-raw requires SVG markup after the marker.");

                prefix.Add("--svg");
                prefix.Add(text[svgStart..]);
                return prefix;
            }
        }

        return Tokenize(text);
    }

    private static List<string> Tokenize(string text)
    {
        var result = new List<string>();
        var token = new StringBuilder();
        char quote = '\0';
        bool escaping = false;
        bool tokenStarted = false;

        foreach (char character in text)
        {
            if (escaping)
            {
                token.Append(character);
                escaping = false;
                tokenStarted = true;
                continue;
            }

            if (character == '\\' && quote != '\'')
            {
                escaping = true;
                tokenStarted = true;
                continue;
            }

            if (quote != '\0')
            {
                if (character == quote)
                    quote = '\0';
                else
                    token.Append(character);
                tokenStarted = true;
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                tokenStarted = true;
            }
            else if (char.IsWhiteSpace(character))
            {
                if (tokenStarted)
                {
                    result.Add(token.ToString());
                    token.Clear();
                    tokenStarted = false;
                }
            }
            else
            {
                token.Append(character);
                tokenStarted = true;
            }
        }

        if (escaping)
            token.Append('\\');
        if (quote != '\0')
            throw new InvalidOperationException("unclosed quote.");
        if (tokenStarted)
            result.Add(token.ToString());

        return result;
    }

    private const string FilesystemHelpText =
        "Application console — not a general-purpose or operating-system shell. Commands are implemented by this application; they do not run Linux, PowerShell, or other shell commands.\n" +
        "Context: application data. Filesystem access is confined to the app-data directory.\n\n" +
        "  help                         Show help for the current context\n" +
        "  pwd                          Show the current app-data directory\n" +
        "  ls [-alr] [-S|-t|-X] [path]  List files; -l long format, -r reverse, -S/-t/-X sort by size/time/type (see: help ls)\n" +
        "  cd [path]                    Change directory within app data\n" +
        "  cat <file>                   Display a small text file\n" +
        "  grep <term> <file>           Search text (case-insensitive, numbered, colored)\n" +
        "  <command> | grep <term>      Filter command output\n" +
        "  connect [database-file]     Connect read-only; switches to database context\n" +
        "  workspace                   Enter the configured workspace (read-only)\n" +
        "  img                         Enter the image context (browse images; write commands save to User Images)\n" +
        "  quit                         Close this terminal window\n\n" +
        "Use app to return here from another context. Workspace access requires Developer Tools and a configured existing root.\n" +
        "grep searches literal text; -n and -i are enabled by default, and matches are colored. It is an application command, not system grep.\n" +
        "Long output: append | more or | less (Space/Down to advance, q to quit).";

    private const string ImagesHelpText =
        "Application console — img context. Application Images are never modified, but any image there can be read, processed or copied; results are saved inside the User Images folder. This is not a general-purpose or operating-system shell.\n" +
        "Image browsing is confined to the configured Application Images and User Images folders. The user folder is displayed by its configured folder name even when stored elsewhere.\n\n" +
        "  help                         Show image-context help\n" +
        "  pwd                          Show full configured image-folder path(s)\n" +
        "  ls [-alr] [-S|-t|-X] [path]  List files and folders; -l long format, -r reverse, -S/-t/-X sort by size/time/type (see: help ls)\n" +
        "  cd [images|user|folder]      Select an image root or navigate folders; cd / returns to the roots\n" +
        "  cat <file>                   Display a small text file\n" +
        "  grep <term> <file>           Search text; command output can also be piped to grep\n" +
        "  info <image>                 Show dimensions, format, frames, and transparency\n" +
         "  preview [-o] [-s 8x4|--size=8x4] <image-or-pattern>  Inline grid or zoomable inspector; Save As copies originals\n" +
        "  mkdir [-p] <folder>          Create a folder inside User Images\n" +
        "  rm [-r] <image-or-folder>    Delete images or folders inside User Images\n" +
        "  cp <image> [destination]     Copy an image into User Images (see: help cp)\n" +
        "  mv <image> <destination>     Move or rename an image inside User Images (see: help mv)\n" +
        "  resize <image> -s <size>     Resized copy: W=512, H=512, 50% or 800x600 --exact (see: help resize)\n" +
        "  rotate <image> -a <degrees>  Rotated copy; any angle (see: help rotate)\n" +
        "  convert <image> <format>     Convert to png, jpg, webp, bmp or ico (see: help convert)\n" +
        "  convert -t webp --frames ... Create an animated WebP from several images (see: help convert)\n" +
        "  svgwebp --svg ...             Render a static SVG into a looping WebP (see: help svgwebp)\n" +
        "  svgpng --svg ...              Render a static SVG into a transparent PNG (see: help svgpng)\n" +
        "  filter <name> <image>        grayscale, sepia, invert, blur, sharpen, brightness, contrast, red/green/blue channel gain, mixer (see: help filter)\n" +
        "  app                          Return to application-data context\n" +
        "  database                     Switch to the connected database context\n" +
        "  workspace                    Switch to the configured workspace (read-only)\n\n" +
        "Preview panel: @1, @2, @1-3 and @all name the images currently shown in the preview panel (ls @ lists them with their numbers). They work wherever an image is expected, for example: resize @2 -s W=512, cp @1 @3 -d holiday. The numbers follow the panel and can change, so run ls @ first.\n" +
        "Original images are never modified: resize, rotate, convert and filter write new files. Output goes to the current User Images folder (or the User Images root when browsing Application Images). -d <dir> chooses a folder, -o <name> names one file, -b <body> names a numbered batch; name collisions are auto-numbered unless --force is given. A command handles at most 200 images. At the img root, ls shows the application image root and the configured User Images folder name; pwd reports their actual full paths.\n" +
        "Long output: append | more or | less (Space/Down to advance, q to quit).";

    private const string WorkspaceHelpText =
        "Application console — workspace context (read-only). This is not a general-purpose or operating-system shell.\n" +
        "Filesystem access is confined to the configured workspace root; symbolic links and reparse points are not followed.\n\n" +
        "  help                         Show workspace help\n" +
        "  pwd                          Show the current workspace directory\n" +
        "  ls [-alr] [-S|-t|-X] [path]  List workspace files; -l long format, -r reverse, -S/-t/-X sort by size/time/type (see: help ls)\n" +
        "  cd [path]                    Change directory within the workspace\n" +
        "  cat <file>                   Display a small text file\n" +
        "  grep <term> <file>           Search workspace text\n" +
        "  <command> | grep <term>      Filter command output\n" +
        "  app                          Return to application-data context\n" +
        "  database                     Switch to the connected database context\n" +
        "  img                          Enter the image context (browse images; write commands save to User Images)\n" +
        "  disconnect                   Disconnect the database and return to app context\n\n" +
        "Workspace commands are application-provided, not operating-system commands. File creation, modification, builds, and process execution are not available here yet.";

    private string GetDatabaseHelpText() => FormatContextHelp(
        "Application console — not a general-purpose or operating-system shell. Commands are implemented by this application; they do not run Linux, PowerShell, or other shell commands.\n" +
        $"Context: {(_databaseConnected ? $"database '{Path.GetFileName(_connectedDatabasePath)}' at {GetDatabaseLocation()}" : "database (not connected)")}. {(_databaseConnected ? "Use workspace or app to switch contexts; the database connection remains available until disconnect." : "Run connect [database-file] from app context to enter this context.")}\n\n" +
        "  help                         Show help for the current context\n" +
        "  ls [--columns N[,N...]]      List sessions, messages, fields, or media records at the current location\n" +
        "  <command> | grep <term>      Search output with numbered, case-insensitive, colored matches\n" +
        "  find sessions [filters]      Search sessions by message fields and media; see find -h\n" +
        "  cd <id|media|..|/>           Enter a session, message, or its media; move up or to root\n" +
        "  pwd                          Show the current database location\n" +
        "  show [--column <name>]       Show fields of the current message or media record\n" +
        "  columns                      List message/media fields and 1-based indexes\n" +
        "  sessions list [--limit N]    List recent sessions (1-100)\n" +
        "  sessions show <id>           Show session details and recent messages\n" +
        "  tables                       List database tables (read-only)\n" +
        "  describe <table>             Show database column details\n" +
        "  messages show <id> [--field <column>]  Show message data\n" +
        "  workspace                   Switch to the configured workspace (read-only)\n" +
        "  img                          Enter the image context (browse images; write commands save to User Images)\n" +
        "  app                          Return to application-data context\n" +
        "  disconnect                   Disconnect and return to application-data context\n\n" +
        "NAVIGATION\n" +
        "  At /, ls lists sessions. Inside a session, ls lists messages\n" +
        "  (including related MediaIds). Inside a message, ls lists fields;\n" +
        "  cd media enters related Media records, if any.\n\n" +
        "COLUMNS AND SEARCH\n" +
        "  ls --columns 1,4 selects 1-based columns in the current listing.\n" +
        "  columns lists message-field indexes.\n" +
        "  find filters combine with AND; --same-message requires all message\n" +
        "  filters to match one message. Results show matching message IDs,\n" +
        "  sorted by session ID.\n\n" +
        "NOTES\n" +
        "  show at a message or media record displays all fields; --column\n" +
        "  (or --field) selects one field and pretty-prints JSON.\n" +
        "  The optional 'db' prefix is accepted (for example, db ls), but\n" +
        "  is not required. Use command -h or --help for command help.\n" +
        "  grep searches literal text in piped application output; -n and -i\n" +
        "  are defaults and matches are colored. This is not system grep.\n" +
        "  Long output: append | more or | less; Space/Down advances, q quits.");



    /* Obsolete fixed help text retained only as a reference; active help is context-sensitive above.
    private const string HelpText =
        "Available commands:\n" +
        "  help                     Show this help\n" +
        "  pwd                      Show the current app-data directory\n" +
        "  ls [-a] [path]           List files and folders\n" +
        "  cd [path]                Change directory (confined to app data)\n" +
        "  cat <file>               Display a small text file\n" +
        "  connect [file]           Connect to a database file in app data (read-only)\n" +
        "  disconnect               Disconnect from the database\n" +
        "  db help                  Explain database browsing commands and locations\n" +
        "  db ls [--columns 1,3]    Browse sessions, messages, or message fields\n" +
        "  db cd <id|..|/>          Navigate into a session/message or move up\n" +
        "  db pwd                  Show the current database location\n" +
        "  db show [--column name]  Show a message or one of its fields\n" +
        "  db columns              List message field names and 1-based indexes\n" +
        "  sessions list [--limit N] List recent sessions (1-100)\n" +
        "  sessions show <id>       Show session details and recent messages\n" +
        "  tables                   List database tables (read-only)\n" +
        "  describe <table>         Show database column details\n" +
        "  messages show <id>       Show every stored message field\n" +
        "  messages show <id> --field <column>  Show one message field\n" +
        "  <command> | more|less    Page long output (Space/Down; q to quit)\n" +
        "  clear                    Clear the terminal display\n" +
        "  quit                     End the console session and close the window\n" +
        "\nThis is an app console, not an operating-system shell. File access is limited to the app data directory.";
    */
}

internal sealed record TerminalImagePreview(string FileName, string Base64);

internal sealed record AppConsoleResult(string Output, string Prompt, bool CloseWindow = false, string Kind = "normal", string PagerMode = "", List<TerminalImagePreview>? ImagePreviews = null, string[]? OpenImagePaths = null, int PreviewWidth = 8, int PreviewHeight = 4);
internal sealed record AppConsoleWorkspaceConfigurationChange(string Message, bool CancelActiveWorkspacePager);

internal sealed record AppConsoleCompletionResult(int ReplaceFrom, IReadOnlyList<string> Candidates);
