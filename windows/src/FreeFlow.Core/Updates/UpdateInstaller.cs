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
    /// Copies the new exe next to the target, verifies that copy, then swaps by renaming. On any
    /// failure the original exe is back in place before the exception reaches the caller.
    /// </summary>
    public void Swap(string newExe, UpdateFile expected)
    {
        Retry(() => File.Copy(newExe, IncomingPath, overwrite: true));
        try
        {
            // Verify the bytes that will actually be installed, not only the earlier download.
            UpdateManifest.VerifyFile(IncomingPath, expected);
            Retry(() => File.Move(_target, BackupPath, overwrite: true));
            try
            {
                Retry(() => File.Move(IncomingPath, _target));
            }
            catch
            {
                Retry(() => File.Move(BackupPath, _target, overwrite: true));
                throw;
            }
        }
        finally
        {
            TryDelete(IncomingPath);
        }
    }

    /// <summary>Puts the previous exe back. Returns false when there is none.</summary>
    public bool Rollback()
    {
        if (!File.Exists(BackupPath)) return false;
        Retry(() => File.Move(BackupPath, _target, overwrite: true));
        return true;
    }

    /// <summary>Removes the previous exe once the new version runs. Best effort.</summary>
    public void Commit() => TryDelete(BackupPath);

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
