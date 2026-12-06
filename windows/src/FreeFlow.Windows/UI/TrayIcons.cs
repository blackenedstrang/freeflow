using System.Drawing;
using System.Drawing.Drawing2D;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.UI;

/// <summary>The app icon plus tray variants with a status dot (red = recording, blue = transcribing).</summary>
internal static class TrayIcons
{
    private static Icon? _app;
    private static Icon? _idle;
    private static Icon? _recording;
    private static Icon? _transcribing;

    public static Icon AppIcon => _app ??= LoadAppIcon();

    public static Icon Idle => _idle ??= new Icon(AppIcon, SystemInformation.SmallIconSize);

    public static Icon Recording => _recording ??= WithDot(Color.FromArgb(255, 59, 48));

    public static Icon Transcribing => _transcribing ??= WithDot(Color.FromArgb(10, 132, 255));

    private static Icon LoadAppIcon()
    {
        using var stream = typeof(TrayIcons).Assembly.GetManifestResourceStream("FreeFlow.ico");
        return stream is null ? (Icon)SystemIcons.Application.Clone() : new Icon(stream);
    }

    private static Icon WithDot(Color color)
    {
        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawIcon(Idle, new Rectangle(Point.Empty, size));
            var d = size.Width * 0.55f;
            var rect = new RectangleF(size.Width - d, size.Height - d, d - 0.5f, d - 0.5f);
            using var outline = new SolidBrush(Color.White);
            g.FillEllipse(outline, RectangleF.Inflate(rect, 1, 1));
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, rect);
        }

        var handle = bitmap.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(handle).Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }
}
