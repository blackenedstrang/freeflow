using FreeFlow.Core.Updates;
using FreeFlow.Windows.Platform;

namespace FreeFlow.Windows;

/// <summary>
/// Checks for updates while the app runs, and downloads and hands over to the installer on request.
/// Runs on the UI thread. Nothing is downloaded or installed without the user pressing a button.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TestMode.IsEnabled ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);

    private readonly AppController _controller;
    private readonly UpdateClient? _client;
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly string _updatesDirectory;
    private DateTime _lastCheckUtc = DateTime.MinValue;
    private bool _checking;

    public UpdateService(AppController controller)
    {
        _controller = controller;
        var root = TestMode.DataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FreeFlow");
        _updatesDirectory = Path.Combine(root, "updates");
        if (BuildInfo.CanUpdate) _client = new UpdateClient(TestMode.UpdateFeed ?? UpdateFeed.GitHub, BuildInfo.UpdatePublicKey);
        _timer.Interval = (int)FirstCheckDelay.TotalMilliseconds;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    /// <summary>The newest update found so far, or null.</summary>
    public AvailableUpdate? Available { get; private set; }

    public bool IsInstalling { get; private set; }

    /// <summary>Raised when <see cref="Available"/> changes.</summary>
    public event Action? Changed;

    /// <summary>Raised when an automatic check finds an update the user has not skipped.</summary>
    public event Action<AvailableUpdate>? UpdateFound;

    /// <summary>Raised when the helper is waiting for this process to end.</summary>
    public event Action? RestartRequired;

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_timer.Interval != 60_000)
        {
            _timer.Interval = 60_000;
            if (!IsInstalling) RemoveLeftovers();
        }

        var settings = _controller.Settings;
        if (_client is null || !settings.AutomaticUpdateChecks || IsInstalling || _checking) return;
        // Wall-clock based, so a PC that was asleep checks soon after waking up.
        var elapsed = DateTime.UtcNow - _lastCheckUtc;
        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromHours(settings.UpdateCheckIntervalHours)) return;
        try
        {
            var update = await CheckAsync().ConfigureAwait(true);
            if (update is not null && update.Version.ToString() != _controller.Settings.SkippedUpdateVersion) UpdateFound?.Invoke(update);
        }
        catch (Exception ex) when (ex is UpdateException or OperationCanceledException)
        {
            // Offline or GitHub unavailable: stay quiet and try again at the next interval.
        }
    }

    /// <summary>Checks now. Throws UpdateException with a user-facing message when the check fails.</summary>
    public async Task<AvailableUpdate?> CheckAsync()
    {
        if (_client is null) throw new UpdateException("This is a development build, which does not update itself.");
        if (_checking) return Available;
        _checking = true;
        _lastCheckUtc = DateTime.UtcNow;
        try
        {
            Available = await _client.CheckAsync(BuildInfo.Version, BuildInfo.UpdateFileName, _shutdown.Token).ConfigureAwait(true);
            Changed?.Invoke();
            return Available;
        }
        finally
        {
            _checking = false;
        }
    }

    public void Skip(AvailableUpdate update) => _controller.SetSkippedUpdateVersion(update.Version.ToString());

    /// <summary>Downloads, verifies and hands over to the new version. Returns only by raising RestartRequired or throwing.</summary>
    public async Task InstallAsync(AvailableUpdate update, IProgress<double> progress, IProgress<string> status, CancellationToken cancel)
    {
        if (_client is null || IsInstalling) return;
        var target = Environment.ProcessPath ?? throw new UpdateException("FreeFlow could not find its own program file.");
        if (!UpdateInstaller.CanWriteTo(Path.GetDirectoryName(target)!))
        {
            throw new UpdateException("FreeFlow can't write to its own folder. Move FreeFlow.exe to a folder you own (for example %LOCALAPPDATA%\\Programs\\FreeFlow), or download the update from the releases page.");
        }

        IsInstalling = true;
        var staged = Path.Combine(_updatesDirectory, update.Version.ToString(), "FreeFlow.exe");
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _shutdown.Token);
            status.Report("Downloading…");
            await _client.DownloadAsync(update, staged, progress, linked.Token).ConfigureAwait(true);
            await WaitUntilIdleAsync(status, linked.Token).ConfigureAwait(true);
            status.Report("Starting the new version…");
            await UpdateProcess.StartHelperAsync(staged, target, update.File).ConfigureAwait(true);
            // From here the helper owns the update. A dictation started meanwhile may still finish.
            await WaitUntilIdleAsync(status, CancellationToken.None).ConfigureAwait(true);
            RestartRequired?.Invoke();
        }
        catch
        {
            IsInstalling = false;
            RemoveLeftovers();
            throw;
        }
    }

    /// <summary>Waits until no dictation has been running for two seconds (pasting and clipboard restore included).</summary>
    private async Task WaitUntilIdleAsync(IProgress<string> status, CancellationToken cancel)
    {
        for (var idle = 0; idle < 4;)
        {
            var busy = _controller.IsRecording || _controller.IsTranscribing;
            if (busy) status.Report("Waiting for your dictation to finish…");
            idle = busy ? 0 : idle + 1;
            await Task.Delay(500, cancel).ConfigureAwait(true);
        }
    }

    /// <summary>Deletes downloads and the previous exe of finished updates. Files still in use are left for next time.</summary>
    private void RemoveLeftovers()
    {
        try
        {
            if (Directory.Exists(_updatesDirectory)) Directory.Delete(_updatesDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (Environment.ProcessPath is { } exe) new UpdateInstaller(exe).Commit();
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _timer.Dispose();
        _client?.Dispose();
    }
}
