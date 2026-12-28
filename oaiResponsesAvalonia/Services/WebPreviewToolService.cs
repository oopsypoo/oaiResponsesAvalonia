using Avalonia.Threading;
using oaiResponsesAvalonia.Views;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services;

public sealed class WebPreviewToolService
{
    private readonly WorkspaceGuard _guard;

    public WebPreviewToolService(WorkspaceGuard guard)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
    }

    public async Task<string> OpenPreviewAsync(string folder, string entryFile)
    {
        WebPreviewAssetServer? server = null;
        try
        {
            string projectFolder = _guard.ResolveRelativeDirectory(folder);
            string workspaceRoot = WebPreviewAssetServer.ResolveExistingPath(_guard.RootFullPath);
            string canonicalProjectFolder = WebPreviewAssetServer.ResolveExistingPath(projectFolder);
            if (!IsWithin(workspaceRoot, canonicalProjectFolder))
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    status = "path_outside_workspace",
                    message = "The resolved preview folder is outside the configured workspace."
                });
            }

            entryFile = string.IsNullOrWhiteSpace(entryFile) ? "index.html" : entryFile;
            if (Path.IsPathRooted(entryFile))
                throw new InvalidOperationException("The entry file must be relative to the selected project folder.");

            string entryCandidate = Path.GetFullPath(Path.Combine(canonicalProjectFolder, entryFile));
            if (!IsWithin(canonicalProjectFolder, entryCandidate))
                throw new InvalidOperationException("The entry file must remain inside the selected project folder.");

            string canonicalEntryFile = WebPreviewAssetServer.ResolveExistingPath(entryCandidate);
            if (!IsWithin(canonicalProjectFolder, canonicalEntryFile))
                throw new InvalidOperationException("The entry file resolves outside the selected project folder.");
            if (!File.Exists(canonicalEntryFile))
                throw new FileNotFoundException("The requested HTML entry file was not found.", entryFile);

            string extension = Path.GetExtension(canonicalEntryFile);
            if (!extension.Equals(".html", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The preview entry file must be an .html or .htm file.");
            }

            server = WebPreviewAssetServer.Start(canonicalProjectFolder);
            string relativeEntryPath = Path.GetRelativePath(canonicalProjectFolder, canonicalEntryFile);
            Uri entryUri = server.GetFileUri(relativeEntryPath);
            string title = Path.GetFileName(Path.TrimEndingDirectorySeparator(canonicalProjectFolder));
            if (string.IsNullOrWhiteSpace(title))
                title = "Web project";

            var previewWindow = new WebPreviewWindow(title, server, entryUri);
            await Dispatcher.UIThread.InvokeAsync(previewWindow.Show);
            server = null; // The window owns the server and stops it when closed.

            return JsonSerializer.Serialize(new
            {
                ok = true,
                status = "preview_opened",
                folder = _guard.ToRelativePath(projectFolder),
                entry_file = Path.GetRelativePath(projectFolder, canonicalEntryFile).Replace(Path.DirectorySeparatorChar, '/'),
                address = entryUri.ToString(),
                message = "The local preview window is open. The project is served read-only on loopback and the server stops when the window closes."
            });
        }
        catch (Exception ex)
        {
            if (server is not null)
                await server.DisposeAsync();

            return JsonSerializer.Serialize(new
            {
                ok = false,
                status = "preview_failed",
                error = ex.Message
            });
        }
    }

    public async Task<string> OpenLocalServerPreviewAsync(string address)
    {
        try
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) ||
                uri is null ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !uri.IsLoopback ||
                !string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new InvalidOperationException("The preview URL must be an absolute HTTP(S) URL hosted on localhost or a loopback IP address, with no embedded credentials.");
            }

            string title = $"Local server — {uri.Host}:{uri.Port}";
            var previewWindow = new WebPreviewWindow(title, uri);
            await Dispatcher.UIThread.InvokeAsync(previewWindow.Show);

            return JsonSerializer.Serialize(new
            {
                ok = true,
                status = "preview_opened",
                address = uri.ToString(),
                message = "The local development server is open in the NativeWebView window. The server process remains managed separately in Developer Tools Activity."
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                status = "preview_failed",
                error = ex.Message
            });
        }
    }

    private static bool IsWithin(string root, string path)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string prefix = Path.EndsInDirectorySeparator(normalizedRoot) ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, comparison) || string.Equals(normalizedPath, normalizedRoot, comparison);
    }
}
