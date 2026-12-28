using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace oaiResponsesAvalonia.Services
{
    public sealed class NpmCliService
    {
        private const int MaxOutputCharacters = 65536;

        public async Task<ProcessExecutionResult> ExecuteAsync(string workingDirectory, TimeSpan timeout, params string[] arguments)
        {
            var result = new ProcessExecutionResult();
            var stopwatch = Stopwatch.StartNew();

            try
            {
                using var process = new Process { StartInfo = CreateStartInfo(workingDirectory, arguments) };
                if (!process.Start())
                {
                    result.Error = "Unable to start npm.";
                    return result;
                }

                result.Started = true;
                Task<LimitedTextResult> stdoutTask = ReadLimitedAsync(process.StandardOutput);
                Task<LimitedTextResult> stderrTask = ReadLimitedAsync(process.StandardError);
                Task exitTask = process.WaitForExitAsync();
                if (await Task.WhenAny(exitTask, Task.Delay(timeout)) != exitTask)
                {
                    result.TimedOut = true;
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Best-effort cleanup after a timeout.
                    }

                    await exitTask;
                }

                LimitedTextResult stdout = await stdoutTask;
                LimitedTextResult stderr = await stderrTask;
                result.StandardOutput = stdout.Text;
                result.StandardError = stderr.Text;
                result.OutputTruncated = stdout.Truncated || stderr.Truncated;
                result.ExitCode = process.ExitCode;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
            }
            finally
            {
                stopwatch.Stop();
                result.DurationMs = stopwatch.ElapsedMilliseconds;
            }

            return result;
        }

        internal static ProcessStartInfo CreateStartInfo(string workingDirectory, params string[] arguments)
        {
            if (!Directory.Exists(workingDirectory))
                throw new DirectoryNotFoundException("The workspace root does not exist.");

            var startInfo = new ProcessStartInfo
            {
                WorkingDirectory = Path.GetFullPath(workingDirectory),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (OperatingSystem.IsWindows())
            {
                // npm is commonly exposed as npm.cmd on Windows. All callers pass only
                // validated, single-token arguments, so no user-supplied shell syntax is accepted.
                startInfo.FileName = "cmd.exe";
                startInfo.Arguments = "/d /s /c \"npm.cmd " + string.Join(" ", arguments ?? Array.Empty<string>()) + "\"";
            }
            else
            {
                startInfo.FileName = "npm";
                foreach (string argument in arguments ?? Array.Empty<string>())
                    startInfo.ArgumentList.Add(argument);
            }

            return startInfo;
        }

        private static async Task<LimitedTextResult> ReadLimitedAsync(StreamReader reader)
        {
            var builder = new StringBuilder();
            var buffer = new char[4096];
            bool truncated = false;
            int read;

            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                int remaining = MaxOutputCharacters - builder.Length;
                if (remaining > 0)
                    builder.Append(buffer, 0, Math.Min(remaining, read));
                if (read > remaining)
                    truncated = true;
            }

            return new LimitedTextResult(builder.ToString(), truncated);
        }

        private sealed class LimitedTextResult
        {
            public LimitedTextResult(string text, bool truncated)
            {
                Text = text;
                Truncated = truncated;
            }

            public string Text { get; }
            public bool Truncated { get; }
        }
    }
}
