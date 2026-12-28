using FreeFlow.Core.Updates;
using FreeFlow.Windows.Platform;

namespace FreeFlow.Windows.UI;

/// <summary>Notification-area icon and menu. Port of the macOS MenuBarView.</summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    public const string ReleasesUrl = "https://github.com/blackenedstrang/freeflow/releases";

    private readonly AppController _controller;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _recordItem = new();
    private readonly ToolStripMenuItem _pasteAgainItem = new("Paste Last Transcript");
    private readonly ToolStripMenuItem _lastTranscriptItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _microphoneMenu = new("Microphone");
    private readonly ToolStripMenuItem _launchAtLoginItem = new("Launch at Login");
    private SettingsForm? _settingsForm;
    private readonly ToolStripMenuItem _updateItem = new() { Visible = false };
    private readonly UpdateService _updates;
    private ApiSetupForm? _setupForm;
    private UpdateForm? _updateForm;
    private bool _balloonIsUpdate;

    /// <param name="updateFailed">True when the last update did not work and the previous version was restored.</param>
    public TrayApplicationContext(AppController controller, bool updateFailed = false)
    {
        _controller = controller;
        _updates = new UpdateService(controller);
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"FreeFlow v{BuildInfo.Version}") { Enabled = false });
        _updateItem.Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold);
        _updateItem.Click += (_, _) => ShowUpdate();
        menu.Items.Add(_updateItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        _recordItem.Click += (_, _) => _controller.ToggleRecording();
        menu.Items.Add(_recordItem);
        _pasteAgainItem.Click += (_, _) => _controller.PasteLastTranscript();
        menu.Items.Add(_pasteAgainItem);
        menu.Items.Add(_lastTranscriptItem);
        menu.Items.Add("Open Run Log", null, (_, _) => ShowSettings(SettingsForm.RunLogTab));
        menu.Items.Add("Paste Custom Word to Vocabulary", null, (_, _) => AddClipboardWord());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_microphoneMenu);
        _launchAtLoginItem.Click += (_, _) => ToggleLaunchAtLogin();
        menu.Items.Add(_launchAtLoginItem);
        menu.Items.Add("Re-run Setup…", null, (_, _) => ShowSetup());
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings(0));
        menu.Items.Add("Check for Updates…", null, async (_, _) => await CheckForUpdatesAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit FreeFlow", null, (_, _) => ExitThread());
        menu.Opening += (_, _) => RefreshMenu();

        _tray = new NotifyIcon { Icon = TrayIcons.Idle, ContextMenuStrip = menu, Visible = true, Text = "FreeFlow" };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowSettings(0);
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_balloonIsUpdate) ShowUpdate();
        };
        _updates.Changed += RefreshUpdateItem;
        _updates.UpdateFound += OnUpdateFound;
        _updates.RestartRequired += ExitThread;
        if (updateFailed) Balloon(8000, "The update could not be installed, so the previous version was restored. Nothing was lost.", ToolTipIcon.Warning);
        _controller.StateChanged += RefreshState;
        RefreshState();
        RefreshMenu();
        if (!_controller.HasApiKey || !_controller.Settings.HasCompletedSetup) ShowSetup();
    }

    private void RefreshState()
    {
        var status = _controller.ErrorMessage is { Length: > 0 } error && _controller.Status == "Error" ? "Error: " + error : _controller.Status;
        _statusItem.Text = status.Length > 80 ? status[..77] + "…" : status;
        var tip = $"FreeFlow {BuildInfo.Version} — {status}";
        _tray.Text = tip.Length > 127 ? tip[..126] : tip;
        _tray.Icon = _controller.IsRecording ? TrayIcons.Recording : _controller.IsTranscribing ? TrayIcons.Transcribing : TrayIcons.Idle;
        _recordItem.Text = _controller.IsRecording ? "Stop Recording" : "Start Dictating";
    }

    private void RefreshMenu()
    {
        RefreshState();
        var last = _controller.LastTranscript;
        _pasteAgainItem.Enabled = last.Length != 0;
        _lastTranscriptItem.Text = last.Length == 0 ? "No transcripts yet" : "“" + (last.Length > 60 ? last[..57] + "…" : last) + "”";
        _launchAtLoginItem.Checked = ApiSetupForm.SafeStartupEnabled();
        _microphoneMenu.DropDownItems.Clear();
        var selected = _controller.Settings.SelectedMicrophoneId;
        AddMicrophone("", "System Default", selected);
        try
        {
            foreach (var device in AudioRecorder.ListDevices()) AddMicrophone(device.Id, device.Name, selected);
        }
        catch (AudioRecorderException)
        {
            // Keep only the system default entry.
        }
    }

    private void AddMicrophone(string id, string name, string selected)
    {
        var item = new ToolStripMenuItem(name) { Checked = id == selected };
        item.Click += (_, _) =>
        {
            var settings = _controller.Settings;
            settings.SelectedMicrophoneId = id;
            _controller.ApplySettings(settings, _controller.ApiKey, _controller.TranscriptionApiKey);
        };
        _microphoneMenu.DropDownItems.Add(item);
    }

    private void ToggleLaunchAtLogin()
    {
        try
        {
            StartupRegistration.SetEnabled(!ApiSetupForm.SafeStartupEnabled());
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Balloon(4000, "Could not change the startup setting.", ToolTipIcon.Warning);
        }
    }

    private void AddClipboardWord()
    {
        var added = _controller.AddClipboardToVocabulary();
        Balloon(3000, added is null ? "Copy a word first, then choose this again." : "Added to vocabulary: " + added, ToolTipIcon.Info);
    }

    private void Balloon(int milliseconds, string text, ToolTipIcon icon, bool isUpdate = false)
    {
        _balloonIsUpdate = isUpdate;
        _tray.ShowBalloonTip(milliseconds, "FreeFlow", text, icon);
    }

    private void RefreshUpdateItem()
    {
        _updateItem.Visible = _updates.Available is not null;
        if (_updates.Available is { } update) _updateItem.Text = $"Update to {update.Version}…";
    }

    private void OnUpdateFound(AvailableUpdate update)
    {
        if (_updateForm is { IsDisposed: false }) return;
        // The end-to-end test can't click a tray balloon, so it gets the window directly.
        if (TestMode.IsEnabled) ShowUpdate();
        else Balloon(10000, $"FreeFlow {update.Version} is available. Click here to see what's new and install it.", ToolTipIcon.Info, isUpdate: true);
    }

    private async Task CheckForUpdatesAsync()
    {
        if (!BuildInfo.CanUpdate)
        {
            // Development builds have no update key: show the releases instead.
            FormLayout.OpenUrl(ReleasesUrl);
            return;
        }

        try
        {
            if (await _updates.CheckAsync().ConfigureAwait(true) is not null) ShowUpdate();
            else MessageBox.Show($"You have the latest version ({BuildInfo.Version}).", "FreeFlow", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (UpdateException ex)
        {
            MessageBox.Show(ex.Message, "FreeFlow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (OperationCanceledException)
        {
            // Quitting.
        }
    }

    private void ShowUpdate()
    {
        if (_updateForm is not { IsDisposed: false })
        {
            if (_updates.Available is not { } update) return;
            _updateForm = new UpdateForm(_updates, update);
            _updateForm.FormClosed += (_, _) => _updateForm = null;
            _updateForm.Show();
        }

        _updateForm.Activate();
    }

    private void ShowSetup()
    {
        if (_setupForm is { IsDisposed: false })
        {
            _setupForm.Activate();
            return;
        }

        _setupForm = new ApiSetupForm(_controller);
        _setupForm.FormClosed += (_, _) => _setupForm = null;
        _setupForm.Show();
        _setupForm.Activate();
    }

    private void ShowSettings(int tab)
    {
        if (_settingsForm is not { IsDisposed: false })
        {
            _settingsForm = new SettingsForm(_controller);
            _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        }

        _settingsForm.SelectTab(tab);
        _settingsForm.Show();
        if (_settingsForm.WindowState == FormWindowState.Minimized) _settingsForm.WindowState = FormWindowState.Normal;
        _settingsForm.Activate();
    }

    protected override void ExitThreadCore()
    {
        _controller.StateChanged -= RefreshState;
        _settingsForm?.Close();
        _setupForm?.Close();
        _updateForm?.Close();
        _updates.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
