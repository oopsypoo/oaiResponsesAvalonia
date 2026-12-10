using System;
using System.Linq;

namespace oaiResponsesAvalonia.Services;

/// <summary>Command-line overrides for capabilities that are disabled for this run.</summary>
public sealed record RuntimeOptions(bool NoSync = false, bool Offline = false, bool NoLogs = false)
{
    public static RuntimeOptions Current { get; private set; } = new();

    public bool DatabaseEnabled => !Offline && !NoLogs;
    public bool NetworkEnabled => !Offline;
    public bool OpenAiEnabled => NetworkEnabled;

    public bool IsSyncEnabled(AppSettings settings)
    {
#if DEBUG
        // Debug builds use disposable local data and must never touch the live Proton sync area.
        return false;
#else
        return !Offline && !NoSync && settings.ProtonDriveSyncEnabled;
#endif
    }

    public static string[] FilterFrameworkArguments(string[] args) => args
        .Where(arg => !string.Equals(arg, "--offline", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(arg, "--no-sync", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(arg, "--no-logs", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    public static void Configure(string[] args)
    {
        bool offline = false;
        bool noSync = false;
        bool noLogs = false;

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--offline", StringComparison.OrdinalIgnoreCase))
                offline = true;
            else if (string.Equals(arg, "--no-sync", StringComparison.OrdinalIgnoreCase))
                noSync = true;
            else if (string.Equals(arg, "--no-logs", StringComparison.OrdinalIgnoreCase))
                noLogs = true;
        }

        Current = new RuntimeOptions(NoSync: noSync, Offline: offline, NoLogs: noLogs);
    }
}
