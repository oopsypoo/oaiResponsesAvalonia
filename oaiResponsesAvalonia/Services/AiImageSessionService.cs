using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using oaiResponsesAvalonia.Services;

namespace oaiResponsesAvalonia.Services;

internal sealed class AiImageSessionService
{
    private static readonly HashSet<string> AllowedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "help", "pwd", "ls", "cd", "info", "preview",
        "mkdir", "rm", "cp", "mv", "resize", "rotate", "convert", "filter"
    };

    private readonly AppConsoleService _console;
    private readonly string _logPath;

    public AiImageSessionService(Func<IReadOnlyList<string>>? previewImageProvider = null)
    {
        AppSettings settings = AppSettings.LoadSettings();
        string applicationImages = Path.GetFullPath(Path.Combine(settings.AppRoot, settings.ImagesFolder));
        string userImages = settings.GetSavedImagesDirectory(applicationImages);
        Directory.CreateDirectory(userImages);

        _logPath = Path.Combine(userImages, $"dgb-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}Z.txt");
        _console = new AppConsoleService { PreviewImageProvider = previewImageProvider };

        AppConsoleResult enterImages = _console.Execute("img");
        if (enterImages.Kind == "error")
            throw new InvalidOperationException(enterImages.Output);

        AppConsoleResult enterUserImages = _console.Execute("cd user");
        if (enterUserImages.Kind == "error")
            throw new InvalidOperationException(enterUserImages.Output);

        AppendLog("AI image session started. Context=img; working directory=user.");
    }

    public string Execute(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return JsonSerializer.Serialize(new { ok = false, error = "command is required.", log_file = _logPath });

        string trimmed = command.Trim();
        string commandName = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        if (!AllowedCommands.Contains(commandName))
        {
            string denied = $"Command '{commandName}' is not available in the AI image session. Use 'help' to see image commands.";
            AppendLog($"> {trimmed}\n{denied}");
            return JsonSerializer.Serialize(new { ok = false, error = denied, log_file = _logPath });
        }

        // No shell is involved; reject command chaining and pipelines to keep each tool call
        // to exactly one image-context command.
        if (trimmed.Contains('|') || trimmed.Contains(';') || trimmed.Contains('\n') || trimmed.Contains('\r') ||
            trimmed.Contains("&&", StringComparison.Ordinal) || trimmed.Contains("||", StringComparison.Ordinal))
        {
            const string error = "Only one image-context command may be issued per tool call; shell operators are not supported.";
            AppendLog($"> {trimmed}\n{error}");
            return JsonSerializer.Serialize(new { ok = false, error, log_file = _logPath });
        }

        AppConsoleResult result = _console.Execute(trimmed);
        bool ok = result.Kind != "error" && !result.Output.StartsWith("error:", StringComparison.OrdinalIgnoreCase);
        AppendLog($"> {trimmed}\n{result.Output}");

        return JsonSerializer.Serialize(new
        {
            ok,
            command = trimmed,
            output = result.Output,
            prompt = result.Prompt,
            log_file = _logPath
        });
    }

    private void AppendLog(string content)
    {
        File.AppendAllText(_logPath,
            $"[{DateTimeOffset.UtcNow:O}] {content}{Environment.NewLine}{Environment.NewLine}",
            System.Text.Encoding.UTF8);
    }
}
