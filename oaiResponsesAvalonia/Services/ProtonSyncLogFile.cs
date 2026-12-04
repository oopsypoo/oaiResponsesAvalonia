using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace oaiResponsesAvalonia.Services;

/// <summary>Mirrors a Proton sync run's log output to a timestamped file under the app root.</summary>
public sealed class ProtonSyncLogFile : IDisposable
{
    private const int MaxLogFiles = 50;
    private readonly object _gate = new();
    private StreamWriter? _writer;

    public string? Path { get; }

    private ProtonSyncLogFile(StreamWriter? writer, string? path)
    {
        _writer = writer;
        Path = path;
    }

    public static ProtonSyncLogFile Create(string appRoot, string direction)
    {
        try
        {
            string directory = System.IO.Path.Combine(appRoot, "logs", "proton-sync");
            Directory.CreateDirectory(directory);
            string name = $"{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{direction}.log";
            string path = System.IO.Path.Combine(directory, name);
            var writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
            {
                AutoFlush = true
            };
            Prune(directory);
            return new ProtonSyncLogFile(writer, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ProtonSyncLogFile(null, null);
        }
    }

    public void Write(string text)
    {
        lock (_gate)
        {
            if (_writer is null)
                return;
            try { _writer.Write(text); }
            catch (IOException) { _writer = null; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private static void Prune(string directory)
    {
        try
        {
            foreach (FileInfo old in new DirectoryInfo(directory).GetFiles("*.log")
                .OrderByDescending(file => file.Name, StringComparer.Ordinal).Skip(MaxLogFiles))
                old.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
