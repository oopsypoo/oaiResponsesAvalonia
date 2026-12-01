using System;
using System.Linq;

namespace oaiResponsesAvalonia.Services;

/// <summary>Command-line overrides for capabilities that are disabled for this run.</summary>
public sealed record RuntimeOptions(bool NoSync = false, bool Offline = false)
{
    public static RuntimeOptions Current { get; private set; } = new();

    public bool DatabaseEnabled => !Offline;
    public bool NetworkEnabled => !Offline;
    public bool OpenAiEnabled => NetworkEnabled;

    public bool IsSyncEnabled(AppSettings settings) =>
        !Offline && !NoSync && settings.ProtonDriveSyncEnabled;

    public static string[] FilterFrameworkArguments(string[] args) => args
        .Where(arg => !string.Equals(arg, "--offline", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(arg, "--no-sync", StringComparison.OrdinalIgnoreCase))
        .ToArray();

    public static void Configure(string[] args)
    {
        bool offline = false;
        bool noSync = false;

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--offline", StringComparison.OrdinalIgnoreCase))
                offline = true;
            else if (string.Equals(arg, "--no-sync", StringComparison.OrdinalIgnoreCase))
                noSync = true;
        }

        Current = new RuntimeOptions(NoSync: noSync, Offline: offline);
    }
}
