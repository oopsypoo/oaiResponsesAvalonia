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
    public async Task PushBatchesFilesAndListsEachAreaOnlyForPlanningAndVerification()
    {
        string root = CreateTempDirectory();
        try
        {
            string imageFolder = Path.Combine(root, "images", "album", "nested");
            string userFolder = Path.Combine(root, "images", "user", "album", "nested");
            Directory.CreateDirectory(imageFolder);
            Directory.CreateDirectory(userFolder);
            for (int i = 0; i < 20; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(imageFolder, $"image-{i:D2}.txt"), $"image {i}");
                await File.WriteAllTextAsync(Path.Combine(userFolder, $"user-{i:D2}.txt"), $"user {i}");
            }
            await File.WriteAllTextAsync(Path.Combine(userFolder, "ignored.tmp"), "not synced");
            var remote = new FakeRemoteStore("/my-files/app");

            ProtonFileSyncResult result = await new ProtonFileSyncService(CreateSettings(root), remote).PushAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Ok, result.Status);
            Assert.Equal(2, remote.Listings.Count(path => path == "/my-files/app/images"));
            Assert.Equal(1, remote.Listings.Count(path => path == "/my-files/app/files"));
            Assert.Equal(3, remote.Listings.Count(path => path == "/my-files/app/user"));
            Assert.Equal(new[] { 16, 4 }, remote.Uploads.Where(upload => upload.Folder == "/my-files/app/images/album/nested").Select(upload => upload.Count));
            Assert.Equal(new[] { 16, 4 }, remote.Uploads.Where(upload => upload.Folder == "/my-files/app/user/album/nested").Select(upload => upload.Count));
            Assert.Equal("image 19", remote.Read("/my-files/app/images/album/nested", "image-19.txt"));
            Assert.Equal("user 19", remote.Read("/my-files/app/user/album/nested", "user-19.txt"));
            IReadOnlyList<RemoteFileEntry> images = await remote.ListTreeAsync("/my-files/app/images", _ => { });
            IReadOnlyList<RemoteFileEntry> user = await remote.ListTreeAsync("/my-files/app/user", _ => { });
            Assert.DoesNotContain(images, entry => entry.RelativePath.StartsWith("user/", StringComparison.Ordinal));
            Assert.DoesNotContain(user, entry => entry.RelativePath.EndsWith(".tmp", StringComparison.Ordinal));
            using JsonDocument state = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "sync-state.json")));
            Assert.Equal(20, state.RootElement.GetProperty("files").EnumerateObject().Count());

            remote.Listings.Clear();
            remote.Uploads.Clear();
            ProtonFileSyncResult unchanged = await new ProtonFileSyncService(CreateSettings(root), remote).PushAsync(_ => { });
            Assert.Equal(ProtonFileSyncStatus.Ok, unchanged.Status);
            Assert.Empty(remote.Uploads);
            Assert.Equal(1, remote.Listings.Count(path => path == "/my-files/app/images"));
            Assert.Equal(2, remote.Listings.Count(path => path == "/my-files/app/user"));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData("images")]
    [InlineData("user")]
    public async Task PushFailsWhenBatchUploadIsNotPresentInConfirmation(string area)
    {
        string root = CreateTempDirectory();
        try
        {
            string folder = area == "user" ? Path.Combine(root, "images", "user") : Path.Combine(root, "images");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "missing.txt"), "content");
            var remote = new FakeRemoteStore("/my-files/app") { DropUploads = true };

            ProtonFileSyncResult result = await new ProtonFileSyncService(CreateSettings(root), remote).PushAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Failed, result.Status);
            Assert.Contains("verification failed", result.Summary, StringComparison.OrdinalIgnoreCase);
            using JsonDocument state = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "sync-state.json")));
            Assert.Empty(state.RootElement.GetProperty("files").EnumerateObject());
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task PushPreservesImmutableConflictsAndReconcilesTrackedUserEdits()
    {
        string root = CreateTempDirectory();
        try
        {
            string imageFolder = Path.Combine(root, "images");
            string userFolder = Path.Combine(imageFolder, "user");
            Directory.CreateDirectory(userFolder);
            string userPath = Path.Combine(userFolder, "tracked.txt");
            await File.WriteAllTextAsync(userPath, "original");
            var remote = new FakeRemoteStore("/my-files/app");
            var sync = new ProtonFileSyncService(CreateSettings(root), remote);
            Assert.Equal(ProtonFileSyncStatus.Ok, (await sync.PushAsync(_ => { })).Status);

            await File.WriteAllTextAsync(userPath, "edited");
            await File.WriteAllTextAsync(Path.Combine(imageFolder, "conflict.txt"), "local");
            remote.Seed("/my-files/app/images", "conflict.txt", "remote");

            ProtonFileSyncResult result = await sync.PushAsync(_ => { });

            Assert.Equal(ProtonFileSyncStatus.Conflict, result.Status);
            Assert.Equal("local", await File.ReadAllTextAsync(Path.Combine(imageFolder, "conflict.txt")));
            Assert.Equal("remote", remote.Read("/my-files/app/images", "conflict.txt"));
            Assert.Equal("edited", remote.Read("/my-files/app/user", "tracked.txt"));
            using JsonDocument state = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "sync-state.json")));
            string expectedHash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes("edited"))).ToLowerInvariant();
            Assert.Equal(expectedHash, state.RootElement.GetProperty("files").GetProperty("tracked.txt").GetProperty("baseSha1").GetString());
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
