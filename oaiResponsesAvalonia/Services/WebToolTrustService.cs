using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services;

/// <summary>
/// Stores user-approved fingerprints for configured external web tools in the platform credential store.
/// Standalone files are pinned individually; Windows batch launchers pin every regular file in their package directory.
/// </summary>
public sealed class WebToolTrustService
{
    private const int MaximumPackageFiles = 10000;
    private const long MaximumPackageBytes = 2L * 1024 * 1024 * 1024;
    private readonly ICredentialService _credentials;

    public WebToolTrustService(ICredentialService credentials)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
    }

    public async Task<string> GetFingerprintAsync(string toolId, string executablePath)
    {
        string canonicalPath = Path.GetFullPath(executablePath);
        if (!File.Exists(canonicalPath))
            throw new FileNotFoundException("The configured tool executable was not found.", canonicalPath);

        string extension = Path.GetExtension(canonicalPath);
        bool packageLauncher = extension.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)));

        byte[] hash = packageLauncher
            ? await HashDirectoryAsync(Path.GetDirectoryName(canonicalPath)!).ConfigureAwait(false)
            : await HashFileAsync(canonicalPath).ConfigureAwait(false);

        return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    public async Task TrustFingerprintAsync(string toolId, string executablePath, string fingerprint)
    {
        string canonicalPath = Path.GetFullPath(executablePath);
        if (string.IsNullOrWhiteSpace(fingerprint) || !fingerprint.StartsWith("sha256:", StringComparison.Ordinal))
            throw new ArgumentException("A SHA-256 fingerprint is required for approval.", nameof(fingerprint));
        await _credentials.SaveAsync(GetCredentialId(toolId, canonicalPath), fingerprint).ConfigureAwait(false);
    }

    public async Task<TrustCheckResult> CheckAsync(string toolId, string executablePath)
    {
        string canonicalPath = Path.GetFullPath(executablePath);
        string credentialId = GetCredentialId(toolId, canonicalPath);
        string? approved = await _credentials.GetAsync(credentialId).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(approved))
            return new TrustCheckResult(TrustStatus.NotApproved, null, null);

        string actual = await GetFingerprintAsync(toolId, canonicalPath).ConfigureAwait(false);
        return string.Equals(approved, actual, StringComparison.Ordinal)
            ? new TrustCheckResult(TrustStatus.Matches, approved, actual)
            : new TrustCheckResult(TrustStatus.Changed, approved, actual);
    }

    public Task<bool> ForgetAsync(string toolId, string executablePath) =>
        _credentials.DeleteAsync(GetCredentialId(toolId, Path.GetFullPath(executablePath)));

    private static string GetCredentialId(string toolId, string canonicalPath) =>
        $"web-tool-user-trust:{toolId.Trim().ToLowerInvariant()}:{canonicalPath}";

    private static async Task<byte[]> HashFileAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return await SHA256.HashDataAsync(stream).ConfigureAwait(false);
    }

    private static async Task<byte[]> HashDirectoryAsync(string root)
    {
        string canonicalRoot = Path.GetFullPath(root);
        var pendingDirectories = new Stack<string>();
        var files = new List<string>();
        pendingDirectories.Push(canonicalRoot);
        while (pendingDirectories.Count > 0)
        {
            string directory = pendingDirectories.Pop();
            var directoryInfo = new DirectoryInfo(directory);
            if ((directoryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The batch-tool package contains a symbolic link or reparse point; refusing to fingerprint an ambiguous package.");

            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("The batch-tool package contains a symbolic link or reparse point; refusing to fingerprint an ambiguous package.");
                if ((attributes & FileAttributes.Directory) != 0)
                    pendingDirectories.Push(entry);
                else
                {
                    files.Add(entry);
                    if (files.Count > MaximumPackageFiles)
                        throw new InvalidOperationException($"The batch-tool package contains more than {MaximumPackageFiles} files; refusing to create a trust fingerprint.");
                }
            }
        }

        files.Sort((left, right) => StringComparer.Ordinal.Compare(Path.GetRelativePath(canonicalRoot, left), Path.GetRelativePath(canonicalRoot, right)));
        using var aggregate = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;
        foreach (string file in files)
        {
            var info = new FileInfo(file);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The batch-tool package contains a symbolic link or reparse point; refusing to fingerprint an ambiguous package.");
            totalBytes = checked(totalBytes + info.Length);
            if (totalBytes > MaximumPackageBytes)
                throw new InvalidOperationException($"The batch-tool package exceeds {MaximumPackageBytes / (1024 * 1024)} MB; refusing to create a trust fingerprint.");

            byte[] relativePath = Encoding.UTF8.GetBytes(Path.GetRelativePath(canonicalRoot, file).Replace('\\', '/'));
            aggregate.AppendData(BitConverter.GetBytes(relativePath.Length));
            aggregate.AppendData(relativePath);
            aggregate.AppendData(BitConverter.GetBytes(info.Length));
            byte[] fileHash = await HashFileAsync(file).ConfigureAwait(false);
            aggregate.AppendData(fileHash);
        }
        return aggregate.GetHashAndReset();
    }
}

public enum TrustStatus
{
    NotApproved,
    Matches,
    Changed
}

public sealed record TrustCheckResult(TrustStatus Status, string? ApprovedFingerprint, string? CurrentFingerprint);
