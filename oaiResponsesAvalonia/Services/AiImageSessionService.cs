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
        "mkdir", "rm", "cp", "mv", "resize", "rotate", "convert", "filter", "svgwebp", "svgpng"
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
        string loggedCommand = commandName.Equals("svgwebp", StringComparison.OrdinalIgnoreCase)
            ? "svgwebp --svg <inline SVG markup omitted from session log>"
            : commandName.Equals("svgpng", StringComparison.OrdinalIgnoreCase)
                ? "svgpng --svg <inline SVG markup omitted from session log>"
                : trimmed;
        if (!AllowedCommands.Contains(commandName))
        {
            string denied = $"Command '{commandName}' is not available in the AI image session. Use 'help' to see image commands.";
            AppendLog($"> {loggedCommand}\n{denied}");
            return JsonSerializer.Serialize(new { ok = false, error = denied, log_file = _logPath });
        }

        // No shell is involved; reject command chaining and pipelines to keep each tool call
        // to exactly one image-context command.
        if (ContainsShellOperatorOutsideQuotes(trimmed))
        {
            const string error = "Only one image-context command may be issued per tool call; shell operators are not supported.";
            AppendLog($"> {loggedCommand}\n{error}");
            return JsonSerializer.Serialize(new { ok = false, error, log_file = _logPath });
        }

        AppConsoleResult result = _console.Execute(trimmed);
        bool ok = result.Kind != "error" && !result.Output.StartsWith("error:", StringComparison.OrdinalIgnoreCase);
        AppendLog($"> {loggedCommand}\n{result.Output}");

        return JsonSerializer.Serialize(new
        {
            ok,
            command = loggedCommand,
            output = result.Output,
            prompt = result.Prompt,
            log_file = _logPath
        });
    }

    private static string GetCommandSyntaxForValidation(string command)
    {
        int commandStart = 0;
        while (commandStart < command.Length && char.IsWhiteSpace(command[commandStart]))
            commandStart++;

        int commandEnd = commandStart;
        while (commandEnd < command.Length && !char.IsWhiteSpace(command[commandEnd]))
            commandEnd++;

        ReadOnlySpan<char> commandName = command.AsSpan(commandStart, commandEnd - commandStart);
        if (!commandName.Equals("svgpng", StringComparison.OrdinalIgnoreCase) &&
            !commandName.Equals("svgwebp", StringComparison.OrdinalIgnoreCase))
            return command;

        const string rawMarker = "--svg-raw";
        int markerIndex = command.IndexOf(rawMarker, commandEnd, StringComparison.Ordinal);
        if (markerIndex < 0 ||
            (markerIndex > 0 && !char.IsWhiteSpace(command[markerIndex - 1])) ||
            markerIndex + rawMarker.Length >= command.Length ||
            !char.IsWhiteSpace(command[markerIndex + rawMarker.Length]))
            return command;

        // Keep the marker in the validated prefix; only the literal payload is exempt.
        return command[..(markerIndex + rawMarker.Length)];
    }

    internal static bool ContainsShellOperatorOutsideQuotes(string command)
    {
        // For SVG commands, the raw payload is data rather than command syntax. Inspect only
        // the command/options before --svg-raw so XML entities such as &amp; and semicolons in
        // embedded data are not mistaken for shell operators.
        string commandSyntax = GetCommandSyntaxForValidation(command);
        char quote = '\0';
        bool escaping = false;
        for (int index = 0; index < commandSyntax.Length; index++)
        {
            char current = commandSyntax[index];
            if (escaping)
            {
                escaping = false;
                continue;
            }
            if (current == '\\' && quote != '\'')
            {
                escaping = true;
                continue;
            }
            if (quote != '\0')
            {
                if (current == quote)
                    quote = '\0';
                continue;
            }
            if (current is '\'' or '"')
            {
                quote = current;
                continue;
            }
            if (current is '\n' or '\r' or ';' or '|')
                return true;
            if (current == '&' && index + 1 < commandSyntax.Length && commandSyntax[index + 1] == '&')
                return true;
        }
        return false;
    }

    private void AppendLog(string content)
    {
        File.AppendAllText(_logPath,
            $"[{DateTimeOffset.UtcNow:O}] {content}{Environment.NewLine}{Environment.NewLine}",
            System.Text.Encoding.UTF8);
    }
}
