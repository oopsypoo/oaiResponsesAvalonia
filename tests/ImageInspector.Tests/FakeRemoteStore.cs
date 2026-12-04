using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using oaiResponsesAvalonia.Services;

namespace ImageInspector.Tests;

internal sealed class FakeRemoteStore : IRemoteStore
{
    private readonly object _gate = new();
    private readonly string _root;
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal) { "/my-files" };
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public List<string> Listings { get; } = new();
    public List<(string Folder, int Count)> Uploads { get; } = new();
    public bool DropUploads { get; set; }

    public FakeRemoteStore(string root)
    {
        _root = Normalize(root);
        AddFolderParents(_root);
    }

    public Task EnsureFolderAsync(string parentFolder, string name, Action<string> log, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Join(parentFolder, name);
        lock (_gate)
        {
            AddFolderParents(path);
            _folders.Add(path);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteFileEntry>> ListTreeAsync(string remoteFolder, Action<string> log, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string folder = Normalize(remoteFolder);
        var result = new List<RemoteFileEntry>();
        lock (_gate)
        {
        Listings.Add(folder);
        foreach (string childFolder in _folders.Where(path => IsDescendant(folder, path)).OrderBy(path => path, StringComparer.Ordinal))
        {
            string relative = childFolder[(folder.Length + 1)..];
            result.Add(new RemoteFileEntry(relative, childFolder, true, null, null, null));
        }
        foreach ((string path, byte[] content) in _files.Where(pair => IsDescendant(folder, pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string relative = path[(folder.Length + 1)..];
            result.Add(new RemoteFileEntry(relative, path, false, content.LongLength,
                Convert.ToHexString(SHA1.HashData(content)).ToLowerInvariant(), DateTimeOffset.UtcNow));
        }
        }
        return Task.FromResult<IReadOnlyList<RemoteFileEntry>>(result);
    }

    public Task<ProtonCommandResult> UploadAsync(IReadOnlyList<string> localPaths, string remoteFolder, Action<string> log,
        CancellationToken cancellationToken = default, ProtonFileConflictStrategy fileConflictStrategy = ProtonFileConflictStrategy.Skip)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string folder = Normalize(remoteFolder);
        lock (_gate)
        {
        Uploads.Add((folder, localPaths.Count));
        AddFolderParents(folder);
        _folders.Add(folder);
        foreach (string localPath in localPaths)
        {
            byte[] bytes = File.ReadAllBytes(localPath);
            string path = Join(folder, Path.GetFileName(localPath));
            if (_files.ContainsKey(path) && fileConflictStrategy == ProtonFileConflictStrategy.Skip)
            {
                if (!_files[path].SequenceEqual(bytes))
                    return Task.FromResult(new ProtonCommandResult("fake upload", 1, false, "File already exists"));
                continue;
            }
            if (!DropUploads)
                _files[path] = bytes;
        }
        }
        return Task.FromResult(new ProtonCommandResult("fake upload", 0, false, string.Empty));
    }

    public Task<ProtonCommandResult> DownloadAsync(IReadOnlyList<string> remotePaths, string localFolder, Action<string> log,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(localFolder);
        foreach (string remotePath in remotePaths)
        {
            string path = Normalize(remotePath);
            if (!_files.TryGetValue(path, out byte[]? content))
                return Task.FromResult(new ProtonCommandResult("fake download", 1, false, "Remote file not found"));
            string output = Path.Combine(localFolder, Path.GetFileName(path));
            File.WriteAllBytes(output, content);
        }
        return Task.FromResult(new ProtonCommandResult("fake download", 0, false, string.Empty));
    }

    public Task<ProtonCommandResult> TrashAsync(string remotePath, Action<string> log, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _files.Remove(Normalize(remotePath));
        return Task.FromResult(new ProtonCommandResult("fake trash", 0, false, string.Empty));
    }

    public void Seed(string remoteFolder, string name, string content) => SeedBytes(remoteFolder, name, System.Text.Encoding.UTF8.GetBytes(content));

    public void SeedBytes(string remoteFolder, string name, byte[] bytes)
    {
        string folder = Normalize(remoteFolder);
        AddFolderParents(folder);
        _folders.Add(folder);
        _files[Join(folder, name)] = bytes.ToArray();
    }

    public string Read(string remoteFolder, string name) => System.Text.Encoding.UTF8.GetString(_files[Join(remoteFolder, name)]);

    public bool FolderExists(string path) => _folders.Contains(Normalize(path));

    private void AddFolderParents(string path)
    {
        string normalized = Normalize(path);
        string current = string.Empty;
        foreach (string part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            _folders.Add(current);
        }
    }

    private static string Join(string left, string right) => Normalize(left) + "/" + right.Trim('/');
    private static string Normalize(string path) => "/" + path.Replace('\\', '/').Trim('/');
    private static bool IsDescendant(string parent, string path) => path.Length > parent.Length && path.StartsWith(parent + "/", StringComparison.Ordinal);
}
