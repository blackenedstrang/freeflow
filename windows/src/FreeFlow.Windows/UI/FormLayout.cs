using System.Drawing;

namespace FreeFlow.Windows.UI;

/// <summary>Small helpers for building forms in code (no designer files).</summary>
internal static class FormLayout
{
    public static TableLayoutPanel Grid()
    {
        var grid = new TableLayoutPanel
        {
            ColumnCount = 2,
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(12),
            AutoSize = false,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return grid;
    }

    public static T Row<T>(TableLayoutPanel grid, string label, T control, string? help = null)
        where T : Control
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 12, 3) }, 0, row);
        control.Margin = new Padding(3, 3, 3, 3);
        if (control is TextBox or ComboBox && control.Dock == DockStyle.None) control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        grid.Controls.Add(control, 1, row);
        if (help is not null) Note(grid, help);
        return control;
    }

    public static CheckBox Check(TableLayoutPanel grid, string text, bool value, string? help = null)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var box = new CheckBox { Text = text, Checked = value, AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
        grid.Controls.Add(box, 0, row);
        grid.SetColumnSpan(box, 2);
        if (help is not null) Note(grid, help);
        return box;
    }

    public static void Note(TableLayoutPanel grid, string text)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(22, 0, 3, 6),
            MaximumSize = new Size(560, 0),
        };
        grid.Controls.Add(label, 0, row);
        grid.SetColumnSpan(label, 2);
    }

    public static void Header(TableLayoutPanel grid, string text)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            Font = new Font(grid.Font.FontFamily, grid.Font.Size + 1.5f, FontStyle.Bold),
            Margin = new Padding(0, row == 0 ? 0 : 14, 3, 4),
        };
        grid.Controls.Add(label, 0, row);
        grid.SetColumnSpan(label, 2);
    }

    public static ComboBox Choice<T>(IEnumerable<(T Value, string Title)> options, T selected)
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        foreach (var (value, title) in options) combo.Items.Add(new Option<T>(value, title));
        combo.SelectedItem = combo.Items.Cast<Option<T>>().FirstOrDefault(o => EqualityComparer<T>.Default.Equals(o.Value, selected)) ?? (combo.Items.Count > 0 ? combo.Items[0] : null);
        return combo;
    }

    public static T Selected<T>(ComboBox combo, T fallback) => combo.SelectedItem is Option<T> option ? option.Value : fallback;

    public static ComboBox EditableModel(string value, IEnumerable<string> suggestions)
    {
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 320 };
        foreach (var s in suggestions.Distinct(StringComparer.Ordinal)) combo.Items.Add(s);
        combo.Text = value;
        return combo;
    }

    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}

internal sealed record Option<T>(T Value, string Title)
{
    public override string ToString() => Title;
}
