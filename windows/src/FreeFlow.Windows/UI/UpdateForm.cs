using System.Drawing;
using FreeFlow.Core.Updates;
using FreeFlow.Windows.Platform;

namespace FreeFlow.Windows.UI;

/// <summary>Shows an available update with its release notes and installs it on request.</summary>
internal sealed class UpdateForm : Form
{
    private readonly UpdateService _service;
    private readonly AvailableUpdate _update;
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Bottom, Height = 18, Visible = false };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(10, 6, 10, 0), AutoEllipsis = true };
    private readonly Button _install = new() { Text = "Install now", AutoSize = true };
    private readonly Button _later = new() { Text = "Later", AutoSize = true };
    private readonly Button _skip = new() { Text = "Skip this version", AutoSize = true };
    private readonly CancellationTokenSource _cancel = new();
    private bool _handedOver;

    public UpdateForm(UpdateService service, AvailableUpdate update)
    {
        _service = service;
        _update = update;
        Text = "FreeFlow Update";
        Icon = TrayIcons.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = SystemFonts.MessageBoxFont ?? Font;
        ClientSize = new Size(560, 420);
        MinimumSize = new Size(440, 320);

        var released = update.PublishedAt is { } date ? $", released {date.LocalDateTime:d}" : "";
        var header = new Label
        {
            Dock = DockStyle.Top,
            Height = 58,
            Padding = new Padding(10, 10, 10, 0),
            Text = $"FreeFlow {update.Version} is available{released}.\r\nYou have {BuildInfo.Version}. Download size: {update.File.Size / 1024.0 / 1024.0:0} MB. Your settings, keys and run log are kept.",
        };
        var notes = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = update.Notes.ReplaceLineEndings("\r\n"),
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 46, Padding = new Padding(8) };
        buttons.Controls.AddRange([_install, _later, _skip]);
        Controls.Add(notes);
        Controls.Add(header);
        Controls.Add(_status);
        Controls.Add(_progress);
        Controls.Add(buttons);
        AcceptButton = _install;

        _install.Click += async (_, _) => await InstallAsync();
        _later.Click += (_, _) => Close();
        _skip.Click += (_, _) =>
        {
            _service.Skip(_update);
            Close();
        };
        Shown += (_, _) => _install.Focus();
    }

    private async Task InstallAsync()
    {
        _install.Enabled = false;
        _skip.Enabled = false;
        _later.Text = "Cancel";
        _progress.Visible = true;
        try
        {
            await _service.InstallAsync(
                _update,
                new Progress<double>(value => _progress.Value = Math.Clamp((int)(value * 100), 0, 100)),
                new Progress<string>(text =>
                {
                    _status.Text = text;
                    if (!text.StartsWith("Starting", StringComparison.Ordinal)) return;
                    _handedOver = true; // Past the point of cancelling.
                    _later.Enabled = false;
                }),
                _cancel.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            _handedOver = false;
            _status.Text = ex is UpdateException ? ex.Message : "The update failed. The current version was kept.";
            _progress.Visible = false;
            _install.Enabled = true;
            _install.Text = "Try again";
            _skip.Enabled = true;
            _later.Enabled = true;
            _later.Text = "Later";
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The update can't be stopped any more; keep its status visible until the restart.
        if (_handedOver && !_service.IsRestarting && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _cancel.Cancel();
        base.OnFormClosed(e);
    }
}
