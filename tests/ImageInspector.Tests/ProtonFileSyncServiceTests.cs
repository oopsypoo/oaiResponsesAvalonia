using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using oaiResponsesAvalonia;
using oaiResponsesAvalonia.Services;

namespace ImageInspector.Tests;

public sealed class ProtonFileSyncServiceTests
{
    [Fact]
    public async Task PushCreatesMissingRemoteAreaFoldersUnderConfiguredRoot()
    {
        string root = CreateTempDirectory();
        try
        {
            var settings = CreateSettings(root);
            var remote = new FakeRemoteStore("/my-files/app");

            ProtonFileSyncResult result = await new ProtonFileSyncService(settings, remote).PushAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Ok, result.Status);
            Assert.True(remote.FolderExists("/my-files/app/images"));
            Assert.True(remote.FolderExists("/my-files/app/files"));
            Assert.True(remote.FolderExists("/my-files/app/user"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task PullDownloadsMissingRegularFileIntoImagesArea()
    {
        string root = CreateTempDirectory();
        try
        {
            var settings = CreateSettings(root);
            var remote = new FakeRemoteStore("/my-files/app");
            remote.Seed("/my-files/app/images", "from-device.txt", "hello from remote");

            ProtonFileSyncResult result = await new ProtonFileSyncService(settings, remote).PullAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Ok, result.Status);
            Assert.Equal("hello from remote", await File.ReadAllTextAsync(Path.Combine(root, "images", "from-device.txt")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DatabasePushPullThenUnchangedPushDoesNotCreateAnotherSnapshot()
    {
        string root = CreateTempDirectory();
        try
        {
            var settings = CreateSettings(root);
            string databasePath = Path.Combine(root, "localhistory.db");
            CreateSqliteDatabase(databasePath, "stale local value");
            string remoteSnapshotPath = Path.Combine(root, "remote-snapshot.db");
            CreateSqliteDatabase(remoteSnapshotPath, "unchanged remote value");
            var remote = new FakeRemoteStore("/my-files/app");
            remote.SeedBytes("/my-files/app/db", "db-000001-linux@host.db", await File.ReadAllBytesAsync(remoteSnapshotPath));
            var sync = new ProtonDatabaseSyncService(settings, remote, databasePath);

            ProtonFileSyncResult pull = await sync.PullAsync(_ => { });
            Assert.Equal(ProtonFileSyncStatus.Ok, pull.Status);
            Assert.Equal("unchanged remote value", ReadSqliteValue(databasePath));

            ProtonFileSyncResult secondPush = await sync.PushAsync(_ => { });

            Assert.True(secondPush.Status == ProtonFileSyncStatus.Ok, secondPush.Summary);
            Assert.Contains("unchanged", secondPush.Summary, StringComparison.OrdinalIgnoreCase);
            IReadOnlyList<RemoteFileEntry> snapshots = await remote.ListTreeAsync("/my-files/app/db", _ => { });
            Assert.Single(snapshots, entry => !entry.IsDirectory);

            UpdateSqliteValue(databasePath, "genuine local change");
            ProtonFileSyncResult changedPush = await sync.PushAsync(_ => { });
            Assert.Equal(ProtonFileSyncStatus.Ok, changedPush.Status);
            IReadOnlyList<RemoteFileEntry> afterChange = await remote.ListTreeAsync("/my-files/app/db", _ => { });
            Assert.Equal(2, afterChange.Count(entry => !entry.IsDirectory));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DatabasePushUploadsNumberedSnapshotAndStoresBaseline()
    {
        string root = CreateTempDirectory();
        try
        {
            var settings = CreateSettings(root);
            string databasePath = Path.Combine(root, "localhistory.db");
            CreateSqliteDatabase(databasePath, "local value");
            var remote = new FakeRemoteStore("/my-files/app");

            ProtonFileSyncResult result = await new ProtonDatabaseSyncService(settings, remote, databasePath).PushAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Ok, result.Status);
            IReadOnlyList<RemoteFileEntry> snapshots = await remote.ListTreeAsync("/my-files/app/db", _ => { });
            RemoteFileEntry uploaded = Assert.Single(snapshots, entry => !entry.IsDirectory);
            Assert.StartsWith("db-000001-", uploaded.RelativePath, StringComparison.Ordinal);
            using JsonDocument state = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "sync-state.json")));
            Assert.Equal(1, state.RootElement.GetProperty("dbSnapshotNumber").GetInt32());
            Assert.Equal(uploaded.Sha1, state.RootElement.GetProperty("dbSha1").GetString());
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DatabasePullVerifiesInstallsRemoteAndBacksUpExistingDatabase()
    {
        string root = CreateTempDirectory();
        try
        {
            var settings = CreateSettings(root);
            string localPath = Path.Combine(root, "localhistory.db");
            string remoteSnapshotPath = Path.Combine(root, "remote-source.db");
            CreateSqliteDatabase(localPath, "old local value");
            CreateSqliteDatabase(remoteSnapshotPath, "remote value");
            var remote = new FakeRemoteStore("/my-files/app");
            remote.SeedBytes("/my-files/app/db", "db-000001-kubuntu.db", await File.ReadAllBytesAsync(remoteSnapshotPath));

            ProtonFileSyncResult result = await new ProtonDatabaseSyncService(settings, remote, localPath).PullAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Ok, result.Status);
            Assert.Contains("pulled and installed", result.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("remote value", ReadSqliteValue(localPath));
            Assert.Single(Directory.GetFiles(Path.Combine(root, "backups", "proton-sync", "database"), "*.db"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DatabasePullInstallsNewerRemoteSnapshotAndBacksUpChangedLocalDatabase()
    {
        string root = CreateTempDirectory();
        try
        {
            var settings = CreateSettings(root);
            string localPath = Path.Combine(root, "localhistory.db");
            string remoteSnapshotPath = Path.Combine(root, "remote-source.db");
            CreateSqliteDatabase(localPath, "local value not in remote");
            CreateSqliteDatabase(remoteSnapshotPath, "newer remote value");
            await File.WriteAllTextAsync(Path.Combine(root, "sync-state.json"),
                """{"schema":1,"deviceId":"windows@device","files":{},"dbSnapshotNumber":1,"dbSha1":"old-baseline-hash"}""");

            var remote = new FakeRemoteStore("/my-files/app");
            remote.SeedBytes("/my-files/app/db", "db-000002-kubuntu.db", await File.ReadAllBytesAsync(remoteSnapshotPath));

            ProtonFileSyncResult result = await new ProtonDatabaseSyncService(settings, remote, localPath).PullAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Ok, result.Status);
            Assert.Equal("newer remote value", ReadSqliteValue(localPath));
            string[] backups = Directory.GetFiles(Path.Combine(root, "backups", "proton-sync", "database"), "*.db");
            Assert.Single(backups);
            Assert.Equal("local value not in remote", ReadSqliteValue(backups[0]));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void CreateSqliteDatabase(string path, string value)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE sample(value TEXT); INSERT INTO sample(value) VALUES ($value);";
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static void UpdateSqliteValue(string path, string value)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE sample SET value = $value;";
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static string ReadSqliteValue(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM sample;";
        return (string)command.ExecuteScalar()!;
    }

    private static AppSettings CreateSettings(string root) => new()
    {
        AppRoot = root,
        ProtonDriveSyncEnabled = true,
        ProtonDriveRemoteRoot = "/my-files/app"
    };

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "proton-sync-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
