using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using FreeFlow.Core.Updates;

namespace FreeFlow.Windows.Platform;

/// <summary>What this exe knows about itself. Only official release builds carry an update key.</summary>
internal static class BuildInfo
{
    public static Version Version { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);

    /// <summary>Public key that signs updates, set at build time by the release workflow; "" in other builds.</summary>
    public static string UpdatePublicKey { get; } = Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdatePublicKey")?.Value ?? "";

    public static bool CanUpdate => UpdatePublicKey.Length != 0;

    public static string UpdateFileName =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "FreeFlow-windows-arm64.exe" : "FreeFlow-windows-x64.exe";
}

/// <summary>
/// Command lines and hand-over between the three processes of an update:
/// 1. the installed app starts the verified download with --apply-update and quits once it is running;
/// 2. that helper swaps the exe, starts it with --finish-update and waits for it to report success;
/// 3. the updated app reports success, or the helper restores the previous exe and starts that.
/// The new build therefore has to prove it runs on this PC before anything is replaced.
/// </summary>
internal static class UpdateProcess
{
    public const string ApplyArgument = "--apply-update";
    public const string FinishArgument = "--finish-update";
    public const string FailedArgument = "--update-failed";

    private static readonly TimeSpan HelperStartTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromHours(1);
    private static readonly TimeSpan NewVersionStartTimeout = TimeSpan.FromSeconds(90);

    private static EventWaitHandle HelperReady(string token) => new(false, EventResetMode.ManualReset, @"Local\FreeFlow.Windows.UpdateHelper." + token);

    private static EventWaitHandle NewVersionReady(string token) => new(false, EventResetMode.ManualReset, @"Local\FreeFlow.Windows.UpdateDone." + token);

    /// <summary>Starts the helper and returns once it is running. Throws, changing nothing, when it does not start.</summary>
    public static async Task StartHelperAsync(string stagedExe, string targetExe, UpdateFile file)
    {
        var token = Guid.NewGuid().ToString("N");
        using var ready = HelperReady(token);
        Process? helper;
        try
        {
            helper = Start(stagedExe, ApplyArgument, targetExe, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), token, file.Size.ToString(CultureInfo.InvariantCulture), file.Sha256);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new UpdateException("Windows did not allow the new version to start. The current version was kept.", ex);
        }

        using (helper)
        {
            var started = await Task.Run(() =>
            {
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed < HelperStartTimeout)
                {
                    if (ready.WaitOne(200)) return true;
                    if (helper.HasExited) return ready.WaitOne(0);
                }

                return false;
            }).ConfigureAwait(true);
            if (started) return;
            TryKill(helper);
        }

        throw new UpdateException("The new version did not start on this PC. The current version was kept.");
    }

    /// <summary>Entry point of the helper process. Never shows UI; the app it starts reports the outcome.</summary>
    public static int RunHelper(string[] args)
    {
        if (args.Length != 6
            || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var parentId)
            || !Guid.TryParseExact(args[3], "N", out _)
            || !long.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || Environment.ProcessPath is not { } self
            || !Path.IsPathFullyQualified(args[1]) || !File.Exists(args[1]))
        {
            return 2;
        }

        var (target, token) = (args[1], args[3]);
        Process? parent = null;
        try
        {
            parent = Process.GetProcessById(parentId);
        }
        catch (ArgumentException)
        {
            // Already gone.
        }

        using (var ready = HelperReady(token)) ready.Set();
        if (parent is not null)
        {
            using (parent)
            {
                // The app waits for a running dictation before it quits. If it never does, change nothing.
                if (!parent.WaitForExit(ParentExitTimeout)) return 3;
            }
        }

        var installer = new UpdateInstaller(target);
        try
        {
            installer.Swap(self, new UpdateFile(Path.GetFileName(self), size, args[5]));
        }
        catch (Exception ex) when (ex is UpdateException or IOException or UnauthorizedAccessException)
        {
            // Swap put the previous exe back.
            StartQuietly(target, FailedArgument);
            return 4;
        }

        using var done = NewVersionReady(token);
        if (StartQuietly(target, FinishArgument, token) is { } updated)
        {
            using (updated)
            {
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed < NewVersionStartTimeout)
                {
                    if (done.WaitOne(200))
                    {
                        installer.Commit();
                        return 0;
                    }

                    if (updated.HasExited) break;
                }

                TryKill(updated);
            }
        }

        try
        {
            installer.Rollback();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 5; // The previous exe is still next to the target as ".old".
        }

        StartQuietly(target, FailedArgument);
        return 4;
    }

    /// <summary>Tells the waiting helper that this updated version started properly.</summary>
    public static void ReportStarted(string token)
    {
        if (!Guid.TryParseExact(token, "N", out _)) return;
        using var done = NewVersionReady(token);
        done.Set();
    }

    private static Process Start(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("The process did not start.");
    }

    private static Process? StartQuietly(string exe, params string[] args)
    {
        try
        {
            return Start(exe, args);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill();
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}
