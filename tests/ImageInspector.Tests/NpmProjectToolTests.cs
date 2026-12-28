using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using oaiResponsesAvalonia;
using oaiResponsesAvalonia.Services;

namespace ImageInspector.Tests;

public sealed class NpmProjectToolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task NpmTool_RejectsReadOnlyModeUnsafeScriptsAndSensitiveConfigKeys()
    {
        var options = new DeveloperToolsOptions { RepositoryRoot = _root, ReadOnlyOnly = true };
        var guard = new WorkspaceGuard(options);
        var service = new NpmProjectToolService(options, guard, new NpmCliService(), new DeveloperProcessManager());

        using JsonDocument readOnly = JsonDocument.Parse(await service.ExecuteAsync("test", "", "", "", [], false));
        Assert.False(readOnly.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("read-only", readOnly.RootElement.GetProperty("error").GetString());

        options.ReadOnlyOnly = false;
        using JsonDocument unsafeScript = JsonDocument.Parse(await service.ExecuteAsync("run", "dev & whoami", "", "", [], false));
        Assert.False(unsafeScript.RootElement.GetProperty("ok").GetBoolean());

        using JsonDocument sensitiveConfig = JsonDocument.Parse(await service.ExecuteAsync("config_get", "", "", "_authToken", [], false));
        Assert.False(sensitiveConfig.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task NpmInstall_RejectsFlagsAndShellSyntaxInPackageSpecs()
    {
        var options = new DeveloperToolsOptions { RepositoryRoot = _root, ReadOnlyOnly = false };
        var service = new NpmProjectToolService(options, new WorkspaceGuard(options), new NpmCliService(), new DeveloperProcessManager());

        using JsonDocument flag = JsonDocument.Parse(await service.ExecuteAsync("install", "", "", "", ["--registry=https://example.invalid"], false));
        using JsonDocument shellSyntax = JsonDocument.Parse(await service.ExecuteAsync("install", "", "", "", ["three&whoami"], false));

        Assert.False(flag.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(shellSyntax.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task NpmUpdate_RejectsVersionSpecsFlagsAndInstallOnlyOptions()
    {
        var options = new DeveloperToolsOptions { RepositoryRoot = _root, ReadOnlyOnly = false };
        var service = new NpmProjectToolService(options, new WorkspaceGuard(options), new NpmCliService(), new DeveloperProcessManager());

        using JsonDocument versionSpec = JsonDocument.Parse(await service.ExecuteAsync("update", "", "", "", ["three@latest"], false));
        using JsonDocument flag = JsonDocument.Parse(await service.ExecuteAsync("update", "", "", "", ["--global"], false));
        using JsonDocument devDependency = JsonDocument.Parse(await service.ExecuteAsync("update", "", "", "", [], true));
        using JsonDocument tooMany = JsonDocument.Parse(await service.ExecuteAsync("update", "", "", "", Enumerable.Repeat("three", 21).ToArray(), false));

        Assert.False(versionSpec.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(flag.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(devDependency.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(tooMany.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void NpmTool_IsAdvertisedOnlyOutsideReadOnlyModeAndRequiresExecutionConfirmation()
    {
        using var responses = new Responses("npm tool test");
        var options = new DeveloperToolsOptions { Enabled = true, ReadOnlyOnly = false };
        MethodInfo getTools = typeof(Responses).GetMethod("GetLocalFunctionTools", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo isExecution = typeof(Responses).GetMethod("IsExecutionDeveloperTool", BindingFlags.Static | BindingFlags.NonPublic)!;

        bool IsAdvertised() => JsonSerializer.Serialize((object[])getTools.Invoke(responses, [options])!).Contains("\"name\":\"npm_project\"");

        Assert.True(IsAdvertised());
        Assert.Contains("\"install\"", JsonSerializer.Serialize((object[])getTools.Invoke(responses, [options])!));
        Assert.Contains("\"update\"", JsonSerializer.Serialize((object[])getTools.Invoke(responses, [options])!));
        Assert.True((bool)isExecution.Invoke(null, ["npm_project"])!);
        options.ReadOnlyOnly = true;
        Assert.False(IsAdvertised());
    }

    [Fact]
    public void NpmCli_StartInfoUsesTheWorkspaceRootAsItsWorkingDirectory()
    {
        ProcessStartInfo startInfo = NpmCliService.CreateStartInfo(_root, "run", "dev");

        Assert.Equal(Path.GetFullPath(_root), startInfo.WorkingDirectory);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
    }
}
