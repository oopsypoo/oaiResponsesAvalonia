using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Buffers.Binary;
using System.Text;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services;

/// <summary>Pushes and pulls numbered, verified SQLite snapshots through the Proton Drive CLI.</summary>
public sealed class ProtonDatabaseSyncService
{
    private static readonly SemaphoreSlim SyncLock = new(1, 1);
    private static readonly Regex SnapshotName = new(@"^db-(\d{6,})-(.+)\.db$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly AppSettings _settings;
    private readonly IRemoteStore _remote;
    private readonly string _databasePath;
    private readonly string _appRoot;

    public ProtonDatabaseSyncService(AppSettings settings, IRemoteStore remote, string? databasePath = null)
    {
        _settings = settings;
        _remote = remote;
        _databasePath = Path.GetFullPath(databasePath ?? oaiResponsesAvalonia.Data.AppDbContext.DatabaseFilePath);
        _appRoot = Path.GetFullPath(settings.AppRoot);
    }

    public Task<ProtonFileSyncResult> PullAsync(Action<string> log, CancellationToken cancellationToken = default) =>
        RunAsync(push: false, log, cancellationToken);

    public Task<ProtonFileSyncResult> PushAsync(Action<string> log, CancellationToken cancellationToken = default) =>
        RunAsync(push: true, log, cancellationToken);

    private async Task<ProtonFileSyncResult> RunAsync(bool push, Action<string> log, CancellationToken cancellationToken)
    {
        if (!RuntimeOptions.Current.DatabaseEnabled)
            return new ProtonFileSyncResult(ProtonFileSyncStatus.Failed, "Database snapshot sync is disabled by the active runtime options.");
        if (!RuntimeOptions.Current.IsSyncEnabled(_settings))
            return new ProtonFileSyncResult(ProtonFileSyncStatus.Failed, "Proton Sync is disabled by settings or a command-line override.");
        if (!await SyncLock.WaitAsync(0, cancellationToken))
            return new ProtonFileSyncResult(ProtonFileSyncStatus.Failed, "Another Proton Sync operation is already running.");

        string workRoot = Path.Combine(_appRoot, "tmp", "proton-db-sync");
        string manifestPath = Path.Combine(_appRoot, "sync-state.json");
        try
        {
            Directory.CreateDirectory(workRoot);
            Directory.CreateDirectory(_appRoot);
            ProtonSyncManifest manifest = await ProtonSyncManifest.LoadAsync(manifestPath);
            await manifest.SaveAsync(manifestPath);
            log($"Database: {_databasePath}{Environment.NewLine}Local sync state: {manifestPath}{Environment.NewLine}");

            string remoteRoot = _settings.ProtonDriveRemoteRoot.TrimEnd('/');
            await _remote.EnsureFolderAsync(remoteRoot, "db", log, cancellationToken);
            string remoteDbFolder = remoteRoot + "/db";
            return push
                ? await PushCoreAsync(remoteDbFolder, manifest, manifestPath, workRoot, log, cancellationToken)
                : await PullCoreAsync(remoteDbFolder, manifest, manifestPath, workRoot, log, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new ProtonFileSyncResult(ProtonFileSyncStatus.Failed, "Database sync was cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log($"Database sync failed: {ex}{Environment.NewLine}");
            return new ProtonFileSyncResult(ProtonFileSyncStatus.Failed, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(workRoot)) Directory.Delete(workRoot, recursive: true); }
            catch (IOException ex) { log($"Could not clean database sync temporary files: {ex.Message}{Environment.NewLine}"); }
            catch (UnauthorizedAccessException ex) { log($"Could not clean database sync temporary files: {ex.Message}{Environment.NewLine}"); }
            SyncLock.Release();
        }
    }

    private async Task<ProtonFileSyncResult> PushCoreAsync(string remoteFolder, ProtonSyncManifest manifest, string manifestPath,
        string workRoot, Action<string> log, CancellationToken cancellationToken)
    {
        if (!File.Exists(_databasePath))
            return Failed("The local database does not exist.");

        IReadOnlyList<RemoteFileEntry> before = await _remote.ListTreeAsync(remoteFolder, log, cancellationToken);
        (int Number, RemoteFileEntry Entry)[] numbered = GetSnapshots(before);
        int highest = numbered.Select(item => item.Number).DefaultIfEmpty(0).Max();
        if (HasDuplicateNumber(numbered, highest))
            return Conflict($"Remote database folder has multiple snapshots numbered {highest}; no snapshot was uploaded.");

        if (manifest.DbSnapshotNumber is null)
        {
            if (highest != 0)
                return Conflict("A remote database snapshot already exists but this device has no synced database baseline. Pull first.");
        }
        else if (highest != manifest.DbSnapshotNumber.Value)
        {
            return Conflict($"Remote database number is {highest}, but this device last synced {manifest.DbSnapshotNumber}. Pull or resolve the remote snapshot before pushing.");
        }

        string snapshotPath = Path.Combine(workRoot, "local-snapshot.db");
        await CreateSnapshotAsync(_databasePath, snapshotPath, cancellationToken);
        string snapshotSha1 = await HashFileAsync(snapshotPath, cancellationToken);
        string logicalHash = await ComputeLogicalDatabaseHashAsync(snapshotPath, cancellationToken);

        if (manifest.DbSnapshotNumber == highest && highest > 0)
        {
            if (string.Equals(logicalHash, manifest.DbLogicalHash, StringComparison.OrdinalIgnoreCase))
                return Ok("Local database contents are unchanged; no snapshot was uploaded.");

            if (string.IsNullOrWhiteSpace(manifest.DbLogicalHash) && numbered.Single(item => item.Number == highest).Entry is { } baseline)
            {
                // Older sync-state files only saved the file SHA-1. SQLite may rewrite
                // physical pages during open/backup/VACUUM without changing database
                // contents, so compare a logical fingerprint to the remote baseline once.
                if (string.Equals(snapshotSha1, manifest.DbSha1, StringComparison.OrdinalIgnoreCase))
                {
                    manifest.DbLogicalHash = logicalHash;
                    await manifest.SaveAsync(manifestPath);
                    return Ok("Local database is unchanged; its logical baseline was initialized.");
                }

                string baselineDirectory = Path.Combine(workRoot, "baseline");
                Directory.CreateDirectory(baselineDirectory);
                if (baseline.Size is null || string.IsNullOrWhiteSpace(baseline.Sha1))
                    return Failed("The remote baseline snapshot is missing size or SHA-1 metadata.");
                ProtonCommandResult baselineDownload = await _remote.DownloadAsync([baseline.RemotePath], baselineDirectory, log, cancellationToken);
                EnsureCommandSuccess(baselineDownload);
                string baselinePath = Path.Combine(baselineDirectory, Path.GetFileName(baseline.RemotePath));
                if (!File.Exists(baselinePath))
                    baselinePath = Directory.GetFiles(baselineDirectory, "*", SearchOption.AllDirectories).SingleOrDefault()
                        ?? throw new FileNotFoundException("The remote baseline snapshot was not found in its temporary folder.");
                if (new FileInfo(baselinePath).Length != baseline.Size.Value ||
                    !string.Equals(await HashFileAsync(baselinePath, cancellationToken), baseline.Sha1, StringComparison.OrdinalIgnoreCase))
                    return Failed("The downloaded remote baseline snapshot failed size or SHA-1 verification.");

                string remoteLogicalHash = await ComputeLogicalDatabaseHashAsync(baselinePath, cancellationToken);
                if (string.Equals(logicalHash, remoteLogicalHash, StringComparison.OrdinalIgnoreCase))
                {
                    manifest.DbLogicalHash = logicalHash;
                    manifest.DbSha1 = baseline.Sha1;
                    await manifest.SaveAsync(manifestPath);
                    return Ok("Local database contents match the remote snapshot; no new snapshot was uploaded.");
                }
            }
        }
        else if (string.Equals(snapshotSha1, manifest.DbSha1, StringComparison.OrdinalIgnoreCase))
        {
            return Ok("Local database is unchanged; no snapshot was uploaded.");
        }

        int nextNumber = checked(highest + 1);
        string device = SanitizeDeviceId(manifest.DeviceId);
        string uploadPath = Path.Combine(workRoot, $"db-{nextNumber:D6}-{device}.db");
        File.Copy(snapshotPath, uploadPath, overwrite: false);
        ProtonCommandResult uploaded = await _remote.UploadAsync([uploadPath], remoteFolder, log, cancellationToken,
            ProtonFileConflictStrategy.Skip);
        EnsureCommandSuccess(uploaded);

        IReadOnlyList<RemoteFileEntry> after = await _remote.ListTreeAsync(remoteFolder, log, cancellationToken);
        (int Number, RemoteFileEntry Entry)[] afterNumbered = GetSnapshots(after);
        (int Number, RemoteFileEntry Entry)[] newSnapshots = afterNumbered.Where(item => item.Number == nextNumber).ToArray();
        if (newSnapshots.Length != 1)
            return Conflict($"Expected exactly one remote snapshot numbered {nextNumber}, found {newSnapshots.Length}. The local sync state was not advanced.");

        RemoteFileEntry confirmed = newSnapshots[0].Entry;
        if (confirmed.Size != new FileInfo(uploadPath).Length || !string.Equals(confirmed.Sha1, snapshotSha1, StringComparison.OrdinalIgnoreCase))
            return Failed("The uploaded database snapshot did not verify against its remote size and SHA-1.");

        manifest.DbSnapshotNumber = nextNumber;
        manifest.DbSha1 = snapshotSha1;
        manifest.DbLogicalHash = logicalHash;
        await manifest.SaveAsync(manifestPath);
        log($"Uploaded and verified database snapshot {Path.GetFileName(uploadPath)}.{Environment.NewLine}");
        return Ok($"Database snapshot {nextNumber} uploaded and verified.");
    }

    private async Task<ProtonFileSyncResult> PullCoreAsync(string remoteFolder, ProtonSyncManifest manifest, string manifestPath,
        string workRoot, Action<string> log, CancellationToken cancellationToken)
    {
        IReadOnlyList<RemoteFileEntry> entries = await _remote.ListTreeAsync(remoteFolder, log, cancellationToken);
        (int Number, RemoteFileEntry Entry)[] numbered = GetSnapshots(entries);
        if (numbered.Length == 0)
            return Ok("No remote database snapshots exist yet.");

        int highest = numbered.Max(item => item.Number);
        if (HasDuplicateNumber(numbered, highest))
            return Conflict($"Remote database folder has multiple snapshots numbered {highest}; choose a snapshot manually before pulling.");
        if (manifest.DbSnapshotNumber == highest)
            return Ok($"Database snapshot {highest} is already current on this device.");
        if (manifest.DbSnapshotNumber is int known && highest < known)
            return Conflict($"Remote database snapshot {highest} is older than the locally recorded snapshot {known}; refusing rollback.");

        // The numbered remote snapshot is the handoff source of truth when it is newer.
        // Do not reject it based on a byte-for-byte VACUUM hash comparison: VACUUM INTO
        // can produce different bytes for logically unchanged SQLite databases. The
        // existing local database is preserved as a backup immediately before install.
        if (manifest.DbSnapshotNumber is not null && !File.Exists(_databasePath))
            log("The local database recorded in sync state is missing; installing the newer remote snapshot.\n");

        RemoteFileEntry remote = numbered.Single(item => item.Number == highest).Entry;
        if (remote.Size is null || string.IsNullOrWhiteSpace(remote.Sha1))
            return Failed("The selected remote database snapshot is missing size or SHA-1 metadata.");

        string downloadRoot = Path.Combine(workRoot, "download");
        Directory.CreateDirectory(downloadRoot);
        ProtonCommandResult downloaded = await _remote.DownloadAsync([remote.RemotePath], downloadRoot, log, cancellationToken);
        EnsureCommandSuccess(downloaded);
        string downloadedPath = Path.Combine(downloadRoot, Path.GetFileName(remote.RemotePath));
        if (!File.Exists(downloadedPath))
            downloadedPath = Directory.GetFiles(downloadRoot, "*", SearchOption.AllDirectories).SingleOrDefault()
                ?? throw new FileNotFoundException("The downloaded database snapshot was not found in the temporary folder.");

        var downloadedInfo = new FileInfo(downloadedPath);
        string downloadedSha1 = await HashFileAsync(downloadedPath, cancellationToken);
        if (downloadedInfo.Length != remote.Size.Value || !string.Equals(downloadedSha1, remote.Sha1, StringComparison.OrdinalIgnoreCase))
            return Failed("The downloaded database snapshot failed size or SHA-1 verification; the current database was not changed.");
        string downloadedLogicalHash = await ComputeLogicalDatabaseHashAsync(downloadedPath, cancellationToken);

        string? databaseDirectory = Path.GetDirectoryName(_databasePath);
        if (string.IsNullOrWhiteSpace(databaseDirectory))
            return Failed("The local database path has no parent directory.");
        Directory.CreateDirectory(databaseDirectory);

        string backupDirectory = Path.Combine(_appRoot, "backups", "proton-sync", "database");
        Directory.CreateDirectory(backupDirectory);
        if (File.Exists(_databasePath))
        {
            string backupPath = Path.Combine(backupDirectory, $"localhistory-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.db");
            // A SQLite snapshot includes committed WAL contents and is safer than copying the live main file.
            await CreateSnapshotAsync(_databasePath, backupPath, cancellationToken);
            log($"Backed up current database to {backupPath}.{Environment.NewLine}");
        }

        // EF/SQLite may retain disposed connections in the connection pool. Close those handles
        // before replacing the database file so subsequent contexts cannot keep using the old inode.
        SqliteConnection.ClearAllPools();
        string installPath = Path.Combine(databaseDirectory, $".localhistory-{Guid.NewGuid():N}.db.tmp");
        File.Copy(downloadedPath, installPath, overwrite: false);
        string? rollbackPath = null;
        try
        {
            if (File.Exists(_databasePath))
            {
                rollbackPath = Path.Combine(databaseDirectory, $".localhistory-{Guid.NewGuid():N}.rollback");
                File.Move(_databasePath, rollbackPath);
            }
            foreach (string suffix in new[] { "-wal", "-shm" })
            {
                string sidecar = _databasePath + suffix;
                if (File.Exists(sidecar)) File.Delete(sidecar);
            }
            File.Move(installPath, _databasePath);
            if (rollbackPath is not null && File.Exists(rollbackPath)) File.Delete(rollbackPath);
        }
        catch
        {
            if (File.Exists(_databasePath)) File.Delete(_databasePath);
            if (rollbackPath is not null && File.Exists(rollbackPath)) File.Move(rollbackPath, _databasePath);
            throw;
        }
        finally
        {
            if (File.Exists(installPath)) File.Delete(installPath);
        }

        manifest.DbSnapshotNumber = highest;
        manifest.DbSha1 = downloadedSha1;
        manifest.DbLogicalHash = downloadedLogicalHash;
        await manifest.SaveAsync(manifestPath);
        log($"Installed and verified remote database snapshot {Path.GetFileName(remote.RemotePath)}.{Environment.NewLine}");
        return Ok($"Database snapshot {highest} pulled and installed. Restart the application to ensure all database users reopen the new file.");
    }

    private static Task CreateSnapshotAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(destinationPath)) File.Delete(destinationPath);

        // Use SQLite's backup API rather than VACUUM INTO. VACUUM rewrites the database
        // pages, so its output hash can change even when the logical database did not.
        // BackupDatabase copies a consistent SQLite snapshot without vacuuming/repacking it,
        // allowing an unchanged pulled database to retain its remote snapshot hash.
        var sourceConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        var destinationConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        using var source = new SqliteConnection(sourceConnectionString.ToString());
        using var destination = new SqliteConnection(destinationConnectionString.ToString());
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
        destination.Close();

        if (!File.Exists(destinationPath))
            throw new IOException("SQLite did not create the requested database snapshot.");
        return Task.CompletedTask;
    }

    private static async Task<string> ComputeLogicalDatabaseHashAsync(string path, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        await using var connection = new SqliteConnection(connectionString.ToString());
        await connection.OpenAsync(cancellationToken);

        using IncrementalHash databaseHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var tables = new List<(string Name, string Sql)>();
        await using (var schemaCommand = connection.CreateCommand())
        {
            schemaCommand.CommandText = "SELECT type, name, tbl_name, COALESCE(sql, '') FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name, tbl_name;";
            await using SqliteDataReader reader = await schemaCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string type = reader.GetString(0);
                string name = reader.GetString(1);
                string tableName = reader.GetString(2);
                string sql = reader.GetString(3);
                AppendHashField(databaseHash, type);
                AppendHashField(databaseHash, name);
                AppendHashField(databaseHash, tableName);
                AppendHashField(databaseHash, sql);
                if (type == "table") tables.Add((name, sql));
            }
        }

        foreach ((string tableName, _) in tables.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string quotedTable = "\"" + tableName.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            await using var tableCommand = connection.CreateCommand();
            tableCommand.CommandText = $"SELECT * FROM {quotedTable};";
            await using SqliteDataReader reader = await tableCommand.ExecuteReaderAsync(cancellationToken);
            var rowHashes = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                using IncrementalHash rowHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (int column = 0; column < reader.FieldCount; column++)
                {
                    object value = reader.GetValue(column);
                    switch (value)
                    {
                        case DBNull:
                            AppendHashField(rowHash, "null", ReadOnlySpan<byte>.Empty);
                            break;
                        case byte[] bytes:
                            AppendHashField(rowHash, "blob", bytes);
                            break;
                        case string text:
                            AppendHashField(rowHash, "text", Encoding.UTF8.GetBytes(text));
                            break;
                        case double number:
                            AppendHashField(rowHash, "real", Encoding.UTF8.GetBytes(number.ToString("R", CultureInfo.InvariantCulture)));
                            break;
                        default:
                            AppendHashField(rowHash, "integer", Encoding.UTF8.GetBytes(Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)));
                            break;
                    }
                }
                rowHashes.Add(Convert.ToHexString(rowHash.GetHashAndReset()));
            }
            rowHashes.Sort(StringComparer.Ordinal);
            AppendHashField(databaseHash, tableName);
            foreach (string rowHash in rowHashes) AppendHashField(databaseHash, rowHash);
            AppendHashField(databaseHash, rowHashes.Count.ToString(CultureInfo.InvariantCulture));
        }

        return Convert.ToHexString(databaseHash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendHashField(IncrementalHash hash, string value) =>
        AppendHashField(hash, "text", Encoding.UTF8.GetBytes(value));

    private static void AppendHashField(IncrementalHash hash, string type, ReadOnlySpan<byte> value)
    {
        byte[] typeBytes = Encoding.UTF8.GetBytes(type);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, typeBytes.Length);
        hash.AppendData(length);
        hash.AppendData(typeBytes);
        BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA1.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static (int Number, RemoteFileEntry Entry)[] GetSnapshots(System.Collections.Generic.IReadOnlyList<RemoteFileEntry> entries) =>
        entries.Where(entry => !entry.IsDirectory)
            .Select(entry => (Entry: entry, Match: SnapshotName.Match(Path.GetFileName(entry.RelativePath))))
            .Where(item => item.Match.Success && int.TryParse(item.Match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(item => (int.Parse(item.Match.Groups[1].Value, CultureInfo.InvariantCulture), item.Entry))
            .ToArray();

    private static bool HasDuplicateNumber((int Number, RemoteFileEntry Entry)[] snapshots, int number) =>
        snapshots.Count(item => item.Number == number) > 1;

    private static string SanitizeDeviceId(string deviceId)
    {
        string safe = new(deviceId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '@' ? ch : '-').ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "unknown-device" : safe;
    }

    private static void EnsureCommandSuccess(ProtonCommandResult result)
    {
        if (!result.Succeeded)
            throw new IOException($"Command failed: {result.Command}{Environment.NewLine}{result.Output}");
    }

    private static ProtonFileSyncResult Ok(string summary) => new(ProtonFileSyncStatus.Ok, summary);
    private static ProtonFileSyncResult Failed(string summary) => new(ProtonFileSyncStatus.Failed, summary);
    private static ProtonFileSyncResult Conflict(string summary) => new(ProtonFileSyncStatus.Conflict, summary);
}
