namespace FreeFlow.Core.Updates;

/// <summary>
/// Swaps the installed exe for a verified new one, keeping the old one until the new version has
/// proved that it starts. File operations only, so it can be tested without real executables.
/// </summary>
public sealed class UpdateInstaller
{
    private readonly string _target;
    private readonly int _attempts;
    private readonly TimeSpan _retryDelay;

    public UpdateInstaller(string targetExe, int attempts = 20, TimeSpan? retryDelay = null)
    {
        _target = targetExe;
        _attempts = attempts;
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(500);
    }

    public string BackupPath => _target + ".old";
    public string IncomingPath => _target + ".new";

    /// <summary>True when the exe's folder can be written without admin rights.</summary>
    public static bool CanWriteTo(string directory)
    {
        var probe = Path.Combine(directory, ".freeflow-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies the new exe next to the target, verifies that copy, then replaces the target in one step.
    /// There is an exe at the target path at every moment, so a crash or shutdown can't leave none.
    /// </summary>
    public void Swap(string newExe, UpdateFile expected)
    {
        try
        {
            Retry(() => CopyToDisk(newExe, IncomingPath));
            // Verify the bytes that will actually be installed, not only the earlier download.
            UpdateManifest.VerifyFile(IncomingPath, expected);
            Retry(() => CopyToDisk(_target, BackupPath));
            Retry(() => File.Move(IncomingPath, _target, overwrite: true));
        }
        catch
        {
            // The target was not touched; remove the copies.
            Commit();
            throw;
        }
    }

    /// <summary>Copies and flushes to disk, so a power cut after the swap can't leave a damaged file.</summary>
    private static void CopyToDisk(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
        target.Flush(flushToDisk: true);
    }

    /// <summary>Puts the previous exe back. Returns false when there is none.</summary>
    public bool Rollback()
    {
        if (!File.Exists(BackupPath)) return false;
        Retry(() => File.Move(BackupPath, _target, overwrite: true));
        return true;
    }

    /// <summary>Removes the previous exe and any unfinished copy once the new version runs. Best effort.</summary>
    public void Commit()
    {
        TryDelete(BackupPath);
        TryDelete(IncomingPath);
    }

    private void Retry(Action action)
    {
        // The old process may still be closing, and virus scanners briefly lock new executables.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < _attempts && ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException)
            {
                Thread.Sleep(_retryDelay);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
