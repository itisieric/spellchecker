using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using LLMAutocorrect.Configuration;
using LLMAutocorrect.Logging;

namespace LLMAutocorrect.Updates;

internal static class StartupUpdater
{
    internal const string InstanceMutex = @"Local\LLMAutocorrect.Singleton";
    internal const string ApplyArgument = "--apply-spellchecker-update";
    internal const string ProbeArgument = "--verify-spellchecker-update";
    internal const string SkipArgument = "--skip-startup-update";

    internal static bool ShouldCheck(AppSettings settings, string[] arguments, bool bundled) =>
        bundled && settings.AutomaticallyUpdateOnStartup && !settings.PrivateMode &&
        !arguments.Contains(SkipArgument, StringComparer.Ordinal) &&
        !arguments.Contains("--shutdown-smoke", StringComparer.Ordinal);

    internal static async Task<bool> TryHandOffAsync(string executable, DiagnosticsLogger logger)
    {
        StartupUpdateFiles? files = null;
        ReleaseCandidate? candidate = null;
        var phase = "Check";
        try
        {
            files = new StartupUpdateFiles(executable);
            using var http = GitHubReleaseClient.CreateHttpClient();
            var client = new GitHubReleaseClient(http);
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                candidate = await client.FindAsync(AppVersion.Current, timeout.Token);
            if (candidate is null)
            {
                await LogAsync(logger, "NoNewerStableRelease");
                return false;
            }

            phase = "Download";
            files.PrepareDownload();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
                await client.DownloadAsync(candidate, files.Download, timeout.Token);

            phase = "HandOff";
            files.CopyHelper();
            await LogAsync(logger, "VerifiedDownload", candidate.Version);
            using var helper = Start(files.Helper, ApplyArgument, candidate.Version.ToString(), candidate.Hash,
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception ex) when (IsUpdateFailure(ex))
        {
            if (files is not null && candidate is not null) DiscardDownload(files);
            await LogAsync(logger, phase + "Deferred", candidate?.Version, ex);
            return false;
        }
    }

    internal static async Task<int> ApplyFromHelperAsync(string executable, string[] arguments, DiagnosticsLogger logger)
    {
        if (!AppVersion.IsBundled || arguments.Length != 4 || !AppVersion.TryParseStable(arguments[1], out var version) ||
            version <= AppVersion.Current || !GitHubReleaseClient.IsHash(arguments[2]) ||
            !int.TryParse(arguments[3], NumberStyles.None, CultureInfo.InvariantCulture, out var parentId) || parentId <= 0)
            return 1;

        StartupUpdateFiles files;
        try
        {
            files = StartupUpdateFiles.FromHelper(executable);
            await WaitForLauncherAsync(parentId, files.Installed);
        }
        catch (Exception ex) when (IsUpdateFailure(ex))
        {
            await LogAsync(logger, "HandOffDeferred", version, ex);
            return 1;
        }

        using var mutex = new Mutex(false, InstanceMutex);
        if (!TryOwn(mutex, TimeSpan.FromSeconds(2)))
        {
            await LogAsync(logger, "AnotherInstanceRunning", version);
            return 1;
        }

        try
        {
            var switched = false;
            try
            {
                if (!AppVersion.MatchesExecutable(files.Installed, AppVersion.Current))
                    throw new InvalidDataException("Installed executable changed before update.");
                GitHubReleaseClient.ValidateFile(files.Download, arguments[2], version);
                await ProbeAsync(files.Download, version);
                files.SwitchExecutable();
                switched = true;
            }
            catch (Exception ex) when (IsUpdateFailure(ex))
            {
                DiscardDownload(files);
                await LogAsync(logger, "InstallDeferred", version, ex);
            }

            try
            {
                // The new process waits briefly for this instance to release the mutex.
                using var app = Start(files.Installed, SkipArgument);
                if (switched) await LogAsync(logger, "Installed", version);
                return 0;
            }
            catch (Exception ex) when (IsUpdateFailure(ex))
            {
                await LogAsync(logger, "LaunchFailed", version, ex);
                if (!switched) return 1;
                try
                {
                    files.RestorePrevious();
                    using var app = Start(files.Installed, SkipArgument);
                    await LogAsync(logger, "RestoredPrevious", version);
                    return 0;
                }
                catch (Exception rollbackError) when (IsUpdateFailure(rollbackError))
                {
                    await LogAsync(logger, "RestoreFailed", version, rollbackError);
                    return 1;
                }
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static bool TryOwn(Mutex mutex, TimeSpan wait)
    {
        try { return mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; }
    }

    private static async Task WaitForLauncherAsync(int pid, string installed)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; } // It may have exited before this helper even initialized.
        using (process)
        {
            if (process.HasExited) return;
            try
            {
                using var module = process.MainModule;
                if (!string.Equals(module?.FileName, installed, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Updater launcher did not match the installation.");
            }
            catch (Exception ex) when ((ex is Win32Exception or InvalidOperationException) && process.HasExited)
            {
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await process.WaitForExitAsync(timeout.Token);
        }
    }

    private static async Task ProbeAsync(string executable, Version expectedVersion)
    {
        using var probe = Start(executable, ProbeArgument, expectedVersion.ToString());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await probe.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!probe.HasExited) probe.Kill();
            throw;
        }
        if (probe.ExitCode != 0) throw new InvalidDataException("The downloaded build could not start.");
    }

    private static Process Start(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the update process.");
    }

    private static void DiscardDownload(StartupUpdateFiles files)
    {
        try { files.RemoveDownload(); }
        catch (Exception ex) when (IsUpdateFailure(ex)) { }
    }

    private static bool IsUpdateFailure(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or System.Security.SecurityException or HttpRequestException or
        OperationCanceledException or JsonException or Win32Exception or InvalidOperationException or ArgumentException;

    private static Task LogAsync(DiagnosticsLogger logger, string result, Version? target = null, Exception? error = null) =>
        logger.WriteAsync("StartupUpdate", new Dictionary<string, object?>
        {
            ["Result"] = result,
            ["Version"] = AppVersion.Current.ToString(),
            ["TargetVersion"] = target?.ToString(),
            ["FailureKind"] = error?.GetType().Name,
            ["HttpStatus"] = (error as HttpRequestException)?.StatusCode
        });
}
