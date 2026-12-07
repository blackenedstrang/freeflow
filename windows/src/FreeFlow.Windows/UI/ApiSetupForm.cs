using System.Drawing;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;
using FreeFlow.Windows.Platform;

namespace FreeFlow.Windows.UI;

/// <summary>First-run / "Re-run Setup" window: provider credentials and microphone. Port of SetupView.</summary>
internal sealed class ApiSetupForm : Form
{
    private readonly AppController _controller;
    private readonly TextBox _apiKey;
    private readonly TextBox _baseUrl;
    private readonly TextBox _transcriptionUrl;
    private readonly TextBox _transcriptionKey;
    private readonly ComboBox _microphone;
    private readonly CheckBox _launchAtLogin;
    private readonly Button _save;
    private readonly Label _status;

    public ApiSetupForm(AppController controller)
    {
        _controller = controller;
        var settings = controller.Settings;
        Text = "FreeFlow Setup";
        Icon = TrayIcons.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? Font;
        ClientSize = new Size(640, 520);
        MinimumSize = new Size(560, 480);

        var grid = FormLayout.Grid();
        FormLayout.Header(grid, "Welcome to FreeFlow");
        FormLayout.Note(grid, "Hold Right Ctrl, speak, and release: FreeFlow transcribes, cleans up, and pastes the text where your cursor is. "
            + "FreeFlow uses your own API key (Groq by default, free tier available) — audio and text go only to the provider you configure.");
        var link = new LinkLabel { Text = "Get a free Groq API key (console.groq.com/keys)", AutoSize = true, Margin = new Padding(22, 0, 3, 8) };
        link.LinkClicked += (_, _) => FormLayout.OpenUrl("https://console.groq.com/keys");
        grid.RowCount++;
        grid.Controls.Add(link, 0, grid.RowCount - 1);
        grid.SetColumnSpan(link, 2);

        FormLayout.Header(grid, "Provider");
        _apiKey = FormLayout.Row(grid, "API key", new TextBox { UseSystemPasswordChar = true, Text = controller.ApiKey });
        _baseUrl = FormLayout.Row(grid, "API base URL", new TextBox { Text = settings.ApiBaseUrl },
            "OpenAI-compatible endpoint. Leave as is for Groq.");
        _transcriptionUrl = FormLayout.Row(grid, "Transcription URL", new TextBox { Text = settings.TranscriptionApiUrl, PlaceholderText = "Optional — defaults to the API base URL" });
        _transcriptionKey = FormLayout.Row(grid, "Transcription key", new TextBox { UseSystemPasswordChar = true, Text = controller.TranscriptionApiKey, PlaceholderText = "Optional — defaults to the API key" });

        FormLayout.Header(grid, "Microphone");
        _microphone = FormLayout.Row(grid, "Input device", MicrophoneChoice(settings.SelectedMicrophoneId),
            "If recording fails, allow desktop apps to use the microphone in Windows Settings › Privacy › Microphone.");
        _launchAtLogin = FormLayout.Check(grid, "Launch FreeFlow when I sign in", SafeStartupEnabled());

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 48, Padding = new Padding(8) };
        _save = new Button { Text = "Validate && Save", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        _status = new Label { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(3, 9, 12, 3) };
        buttons.Controls.AddRange([_save, cancel, _status]);
        _save.Click += async (_, _) => await SaveAsync();
        Controls.Add(grid);
        Controls.Add(buttons);
        AcceptButton = _save;
        CancelButton = cancel;
    }

    internal static bool SafeStartupEnabled()
    {
        try
        {
            return StartupRegistration.IsEnabled;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    internal static ComboBox MicrophoneChoice(string selectedId)
    {
        var options = new List<(string, string)> { ("", "System default") };
        try
        {
            options.AddRange(AudioRecorder.ListDevices().Select(d => (d.Id, d.Name)));
        }
        catch (AudioRecorderException)
        {
            // Listing failed; the system default still works.
        }

        if (selectedId.Length != 0 && options.All(o => o.Item1 != selectedId)) options.Add((selectedId, selectedId + " (not connected)"));
        return FormLayout.Choice(options, selectedId);
    }

    private async Task SaveAsync()
    {
        _save.Enabled = false;
        _status.Text = "Validating…";
        try
        {
            var validated = await ApiConfigurationSaveFlow.ValidateAsync(_apiKey.Text, _baseUrl.Text, _transcriptionUrl.Text, _transcriptionKey.Text).ConfigureAwait(true);
            if (validated is null)
            {
                _status.Text = "Invalid API key or URL — check and try again.";
                return;
            }

            // The main provider must stay a different service from every backup provider.
            var probe = new AppSettings
            {
                ApiBaseUrl = validated.BaseUrl,
                TranscriptionApiUrl = validated.TranscriptionApiUrl,
                BackupProviders = _controller.Settings.BackupProviders,
            };
            if (ProviderRoster.Validate(probe) is { } conflict)
            {
                _status.Text = "Not saved: " + conflict;
                return;
            }

            var settings = _controller.Settings;
            settings.ApiBaseUrl = validated.BaseUrl;
            settings.TranscriptionApiUrl = validated.TranscriptionApiUrl;
            settings.SelectedMicrophoneId = FormLayout.Selected(_microphone, "");
            settings.HasCompletedSetup = true;
            _controller.ApplySettings(settings, validated.ApiKey, validated.TranscriptionApiKey);
            try
            {
                StartupRegistration.SetEnabled(_launchAtLogin.Checked);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // Non-fatal; the toggle is also in the tray menu.
            }

            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (ex is TranscriptionException or HttpRequestException or UriFormatException or ProviderNetworkException or ProviderTimeoutException or TaskCanceledException)
        {
            _status.Text = "Could not validate: " + ex.Message;
        }
        finally
        {
            if (!IsDisposed) _save.Enabled = true;
        }
    }
}
