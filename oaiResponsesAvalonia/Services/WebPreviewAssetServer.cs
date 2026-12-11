using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services;

internal sealed class WebPreviewAssetServer : IAsyncDisposable
{
    private static readonly string[] AllowedExtensions =
    {
        ".html", ".htm", ".css", ".js", ".mjs", ".json", ".map", ".svg",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".avif",
        ".woff", ".woff2", ".ttf", ".otf", ".eot"
    };

    private readonly HttpListener _listener;
    private readonly string _root;
    private readonly string _rootPrefix;
    private readonly string _pathPrefix;
    private readonly StringComparison _pathComparison;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _requestLoop;
    private bool _disposed;

    private WebPreviewAssetServer(HttpListener listener, string root, string pathPrefix, Uri baseUri)
    {
        _listener = listener;
        _root = root;
        _rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        _pathPrefix = pathPrefix;
        _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        BaseUri = baseUri;
        _requestLoop = ProcessRequestsAsync();
    }

    public Uri BaseUri { get; }

    public static WebPreviewAssetServer Start(string projectRoot)
    {
        if (!Directory.Exists(projectRoot))
            throw new DirectoryNotFoundException("The web project folder does not exist.");

        string root = ResolveExistingPath(projectRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The resolved web project folder does not exist.");

        string token = Guid.NewGuid().ToString("N");
        string pathPrefix = $"/{token}/";
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int port = GetAvailablePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}{pathPrefix}");
            try
            {
                listener.Start();
                return new WebPreviewAssetServer(listener, root, pathPrefix, new Uri($"http://127.0.0.1:{port}{pathPrefix}"));
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        throw new InvalidOperationException("Could not start the local web preview server.");
    }

    public Uri GetFileUri(string relativePath)
    {
        string[] segments = relativePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        string escapedPath = string.Join("/", segments.Select(Uri.EscapeDataString));
        return new Uri(BaseUri, escapedPath);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _stop.Cancel();
        _listener.Close();
        try { await _requestLoop.ConfigureAwait(false); }
        catch { }
        _stop.Dispose();
    }

    internal static string ResolveExistingPath(string fullPath)
    {
        string absolute = Path.GetFullPath(fullPath);
        string current = Path.GetPathRoot(absolute) ?? throw new InvalidOperationException("Invalid absolute path.");
        string remainder = absolute[current.Length..];
        foreach (string part in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.GetFullPath(Path.Combine(current, part));
            FileSystemInfo info = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : new FileInfo(candidate);
            if (!info.Exists)
                throw new FileNotFoundException("A path component does not exist.", candidate);

            FileSystemInfo? target = info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
            current = Path.GetFullPath(target?.FullName ?? candidate);
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
    }

    private static int GetAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task ProcessRequestsAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (HttpListenerException) when (_stop.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { return; }
            await ServeRequestAsync(context);
        }
    }

    private async Task ServeRequestAsync(HttpListenerContext context)
    {
        try
        {
            var request = context.Request;
            var response = context.Response;
            if (request.HttpMethod is not ("GET" or "HEAD"))
            {
                response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                return;
            }

            string requestPath = request.Url?.AbsolutePath ?? string.Empty;
            if (!requestPath.StartsWith(_pathPrefix, StringComparison.Ordinal))
            {
                response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }

            string relativePath;
            try { relativePath = Uri.UnescapeDataString(requestPath[_pathPrefix.Length..]); }
            catch (UriFormatException)
            {
                response.StatusCode = (int)HttpStatusCode.BadRequest;
                return;
            }

            relativePath = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(_root, relativePath));
                if (!IsInsideRoot(candidate))
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    return;
                }

                candidate = ResolveExistingPath(candidate);
                if (!IsInsideRoot(candidate))
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    return;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }

            if (Directory.Exists(candidate))
            {
                string indexHtml = Path.Combine(candidate, "index.html");
                string indexHtm = Path.Combine(candidate, "index.htm");
                candidate = File.Exists(indexHtml) ? indexHtml : indexHtm;
                if (!File.Exists(candidate))
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    return;
                }

                candidate = ResolveExistingPath(candidate);
                if (!IsInsideRoot(candidate))
                {
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    return;
                }
            }

            string extension = Path.GetExtension(candidate);
            if (!File.Exists(candidate) || !AllowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }

            response.ContentType = GetContentType(extension);
            response.Headers[HttpResponseHeader.CacheControl] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            using var file = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            response.ContentLength64 = file.Length;
            if (request.HttpMethod == "GET")
                await file.CopyToAsync(response.OutputStream);
        }
        catch
        {
            try { context.Response.StatusCode = (int)HttpStatusCode.InternalServerError; }
            catch { }
        }
        finally
        {
            try { context.Response.Close(); }
            catch { }
        }
    }

    private bool IsInsideRoot(string path)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return normalized.StartsWith(_rootPrefix, _pathComparison) || string.Equals(normalized, _root, _pathComparison);
    }

    private static string GetContentType(string extension) => extension.ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".json" or ".map" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".eot" => "application/vnd.ms-fontobject",
        _ => "application/octet-stream"
    };
}
