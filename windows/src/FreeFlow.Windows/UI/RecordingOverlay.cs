using System.Drawing;
using System.Drawing.Drawing2D;
using FreeFlow.Core.Shortcuts;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.UI;

internal enum OverlayState
{
    Hidden,
    Initializing,
    Recording,
    Transcribing,
    Error,
}

/// <summary>
/// Small always-on-top pill near the bottom of the active screen. It never takes focus (so paste
/// goes to the user's app) and is excluded from screen capture (so it never appears in the
/// context screenshot). Port of the macOS RecordingOverlay.
/// </summary>
internal sealed class RecordingOverlay : Form
{
    private const int LevelCount = 24;
    private readonly System.Windows.Forms.Timer _animation = new() { Interval = 33 };
    private readonly System.Windows.Forms.Timer _errorDismiss = new();
    private readonly float[] _levels = new float[LevelCount];
    private float _targetLevel;
    private OverlayState _state = OverlayState.Hidden;
    private RecordingTriggerMode _mode = RecordingTriggerMode.Hold;
    private bool _isCommandMode;
    private bool _showTimer;
    private DateTime _startedAt;
    private string _message = "";
    private bool _isNotice;
    private int _tick;
    private Rectangle _stopButton;

    public RecordingOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(24, 24, 27);
        Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
        _animation.Tick += (_, _) => Animate();
        _errorDismiss.Tick += (_, _) =>
        {
            _errorDismiss.Stop();
            if (_state == OverlayState.Error) Dismiss();
        };
    }

    /// <summary>Raised when the stop button (toggle mode) is clicked.</summary>
    public event Action? StopRequested;

    public OverlayState State => _state;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 10 2004+; earlier builds just ignore it (the overlay is then visible in screenshots).
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = MA_NOACTIVATE;
            return;
        }

        base.WndProc(ref m);
    }

    public void ShowInitializing(RecordingTriggerMode mode, bool isCommandMode)
    {
        _mode = mode;
        _isCommandMode = isCommandMode;
        SetState(OverlayState.Initializing);
    }

    public void ShowRecording(RecordingTriggerMode mode, bool isCommandMode, bool showTimer)
    {
        _mode = mode;
        _isCommandMode = isCommandMode;
        _showTimer = showTimer;
        _startedAt = DateTime.UtcNow;
        Array.Clear(_levels);
        SetState(OverlayState.Recording);
    }

    public void SetTriggerMode(RecordingTriggerMode mode)
    {
        _mode = mode;
        Invalidate();
    }

    public void ShowTranscribing() => SetState(OverlayState.Transcribing);

    public void ShowError(string message, TimeSpan duration)
    {
        _isNotice = false;
        ShowMessage(message, duration);
    }

    /// <summary>Informational message (blue dot), e.g. that a backup provider was used.</summary>
    public void ShowNotice(string message, TimeSpan duration)
    {
        _isNotice = true;
        ShowMessage(message, duration);
    }

    private void ShowMessage(string message, TimeSpan duration)
    {
        _message = message;
        SetState(OverlayState.Error);
        _errorDismiss.Interval = (int)Math.Max(500, duration.TotalMilliseconds);
        _errorDismiss.Start();
    }

    /// <summary>Keeps the overlay visible a little longer to flag a fallback (raw transcript used).</summary>
    public void DismissAfter(TimeSpan delay, string message)
    {
        ShowError(message, delay);
    }

    public void UpdateLevel(float level) => _targetLevel = Math.Clamp(level, 0f, 1f);

    public void Dismiss()
    {
        _errorDismiss.Stop();
        SetState(OverlayState.Hidden);
    }

    private void SetState(OverlayState state)
    {
        if (state != OverlayState.Error) _errorDismiss.Stop();
        _state = state;
        if (state == OverlayState.Hidden)
        {
            _animation.Stop();
            Hide();
            return;
        }

        LayoutForState();
        if (!Visible)
        {
            Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        _animation.Start();
        Invalidate();
    }

    private void LayoutForState()
    {
        var scale = DeviceDpi / 96f;
        var width = _state switch
        {
            OverlayState.Error => 420,
            OverlayState.Recording => 220 + (_showTimer ? 48 : 0) + (_mode == RecordingTriggerMode.Toggle ? 28 : 0) + (_isCommandMode ? 40 : 0),
            _ => 150,
        };
        var height = _state == OverlayState.Error ? 56 : 40;
        var size = new Size((int)(width * scale), (int)(height * scale));
        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        Bounds = new Rectangle(screen.Left + ((screen.Width - size.Width) / 2), screen.Bottom - size.Height - (int)(24 * scale), size.Width, size.Height);
        using var path = RoundedRect(new RectangleF(0, 0, size.Width, size.Height), size.Height / 2f);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    private void Animate()
    {
        _tick++;
        if (_state == OverlayState.Recording)
        {
            Array.Copy(_levels, 1, _levels, 0, LevelCount - 1);
            _levels[^1] = _targetLevel;
        }

        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_state == OverlayState.Recording && _mode == RecordingTriggerMode.Toggle && _stopButton.Contains(e.Location))
        {
            StopRequested?.Invoke();
        }
        else if (_state == OverlayState.Error)
        {
            Dismiss();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var scale = DeviceDpi / 96f;
        var bounds = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        using (var path = RoundedRect(bounds, bounds.Height / 2))
        using (var fill = new SolidBrush(Color.FromArgb(24, 24, 27)))
        using (var border = new Pen(Color.FromArgb(70, 70, 76), 1))
        {
            g.FillPath(fill, path);
            g.DrawPath(border, path);
        }

        var x = 14 * scale;
        var centerY = Height / 2f;
        using var text = new SolidBrush(Color.White);
        using var dim = new SolidBrush(Color.FromArgb(170, 170, 178));

        switch (_state)
        {
            case OverlayState.Initializing:
                DrawDots(g, Width / 2f, centerY, scale, Color.FromArgb(200, 200, 205));
                break;
            case OverlayState.Transcribing:
                DrawDots(g, Width / 2f, centerY, scale, Color.FromArgb(120, 170, 255));
                break;
            case OverlayState.Error:
            {
                using var dotBrush = new SolidBrush(_isNotice ? Color.FromArgb(10, 132, 255) : Color.FromArgb(255, 95, 87));
                g.FillEllipse(dotBrush, x, centerY - (5 * scale), 10 * scale, 10 * scale);
                var rect = new RectangleF(x + (18 * scale), 6 * scale, Width - x - (32 * scale), Height - (12 * scale));
                using var format = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisWord };
                g.DrawString(_message, Font, text, rect, format);
                break;
            }
            case OverlayState.Recording:
            {
                using var red = new SolidBrush(Color.FromArgb(255, 69, 58));
                var pulse = 0.75f + (0.25f * (float)Math.Sin(_tick / 6.0));
                var dot = 9 * scale * pulse;
                g.FillEllipse(red, x + ((9 * scale) - dot) / 2, centerY - (dot / 2), dot, dot);
                x += 18 * scale;
                x = DrawBadge(g, _mode.BadgeTitle(), x, centerY, scale, Color.FromArgb(58, 58, 64));
                if (_isCommandMode) x = DrawBadge(g, "Edit", x, centerY, scale, Color.FromArgb(88, 64, 160));
                var right = Width - (14 * scale);
                if (_mode == RecordingTriggerMode.Toggle)
                {
                    var size = 20 * scale;
                    _stopButton = Rectangle.Round(new RectangleF(right - size, centerY - (size / 2), size, size));
                    using var stopFill = new SolidBrush(Color.FromArgb(64, 64, 70));
                    g.FillEllipse(stopFill, _stopButton);
                    var square = 7 * scale;
                    g.FillRectangle(text, _stopButton.X + ((size - square) / 2), _stopButton.Y + ((size - square) / 2), square, square);
                    right -= size + (8 * scale);
                }

                if (_showTimer)
                {
                    var elapsed = DateTime.UtcNow - _startedAt;
                    var label = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
                    var measured = g.MeasureString(label, Font);
                    g.DrawString(label, Font, dim, right - measured.Width, centerY - (measured.Height / 2));
                    right -= measured.Width + (6 * scale);
                }

                DrawLevels(g, x + (4 * scale), right, centerY, scale);
                break;
            }
        }
    }

    private float DrawBadge(Graphics g, string label, float x, float centerY, float scale, Color color)
    {
        using var font = new Font(Font.FontFamily, 7.5f, FontStyle.Bold);
        var size = g.MeasureString(label, font);
        var rect = new RectangleF(x, centerY - (9 * scale), size.Width + (8 * scale), 18 * scale);
        using (var path = RoundedRect(rect, 9 * scale))
        using (var brush = new SolidBrush(color))
        {
            g.FillPath(brush, path);
        }

        using var text = new SolidBrush(Color.White);
        g.DrawString(label, font, text, x + (4 * scale), centerY - (size.Height / 2));
        return rect.Right + (6 * scale);
    }

    private void DrawLevels(Graphics g, float left, float right, float centerY, float scale)
    {
        var width = right - left;
        if (width <= 0) return;
        var step = width / LevelCount;
        using var brush = new SolidBrush(Color.FromArgb(235, 235, 240));
        for (var i = 0; i < LevelCount; i++)
        {
            var h = Math.Max(2 * scale, _levels[i] * 22 * scale);
            g.FillRectangle(brush, left + (i * step) + (step * 0.2f), centerY - (h / 2), Math.Max(1, step * 0.6f), h);
        }
    }

    private void DrawDots(Graphics g, float cx, float cy, float scale, Color color)
    {
        using var brush = new SolidBrush(color);
        for (var i = 0; i < 3; i++)
        {
            var phase = ((_tick / 4) + 3 - i) % 3;
            var r = (phase == 0 ? 4.5f : 3f) * scale;
            g.FillEllipse(brush, cx + ((i - 1) * 14 * scale) - r, cy - r, r * 2, r * 2);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animation.Dispose();
            _errorDismiss.Dispose();
        }

        base.Dispose(disposing);
    }
}
