using System.Drawing;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;

namespace FreeFlow.Windows.UI;

/// <summary>
/// Settings tab for backup providers: an ordered list plus an editor for the selected entry.
/// Keys are kept here until Save and then stored encrypted by the controller.
/// </summary>
internal sealed class BackupProvidersPanel : UserControl
{
    // Starting points only: model names change, so users are told to check them.
    private static readonly (string Title, BackupProvider Template)[] Templates =
    [
        ("Mistral", new BackupProvider { Name = "Mistral", TranscriptionBaseUrl = "https://api.mistral.ai/v1", TranscriptionModel = "voxtral-mini-latest", ChatBaseUrl = "https://api.mistral.ai/v1", ChatModel = "mistral-small-latest" }),
        ("OpenAI", new BackupProvider { Name = "OpenAI", TranscriptionBaseUrl = "https://api.openai.com/v1", TranscriptionModel = "gpt-4o-mini-transcribe", ChatBaseUrl = "https://api.openai.com/v1", ChatModel = "gpt-4o-mini" }),
        ("Together AI (transcription)", new BackupProvider { Name = "Together AI", TranscriptionBaseUrl = "https://api.together.ai/v1", TranscriptionModel = "openai/whisper-large-v3" }),
        ("DeepInfra (transcription)", new BackupProvider { Name = "DeepInfra", TranscriptionBaseUrl = "https://api.deepinfra.com/v1/openai", TranscriptionModel = "openai/whisper-large-v3" }),
        ("Local server (Speaches)", new BackupProvider { Name = "Local Speaches", TranscriptionBaseUrl = "http://localhost:8000/v1", TranscriptionModel = "Systran/faster-whisper-large-v3" }),
    ];

    private readonly List<BackupProvider> _backups;
    private readonly Dictionary<Guid, string> _keys = [];
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly TextBox _name = new();
    private readonly CheckBox _enabled = new() { Text = "Enabled", AutoSize = true };
    private readonly TextBox _transcriptionUrl = new() { PlaceholderText = "Empty = not used for transcription" };
    private readonly TextBox _transcriptionModel = new();
    private readonly TextBox _chatUrl = new() { PlaceholderText = "Empty = not used for cleanup / context" };
    private readonly TextBox _chatModel = new();
    private readonly TextBox _key = new() { UseSystemPasswordChar = true };
    private readonly Label _testResult = new() { AutoSize = true, Margin = new Padding(3, 9, 3, 3) };
    private readonly TableLayoutPanel _editor;
    private BackupProvider? _current;
    private bool _loading;
    private bool _labelDirty;

    public BackupProvidersPanel(IEnumerable<BackupProvider> backups, Func<Guid, string> storedKey)
    {
        Dock = DockStyle.Fill;
        _backups = backups.Select(Copy).ToList();
        foreach (var backup in _backups) _keys[backup.Id] = storedKey(backup.Id);

        var intro = new Label
        {
            Dock = DockStyle.Top,
            Height = 92,
            Padding = new Padding(8, 8, 8, 0),
            Text = "When your main provider is rate limited (HTTP 429 / quota exceeded), FreeFlow tries these providers in order, "
                + "then returns to the main provider when its limit resets.\r\n"
                + "Privacy: when a backup is used, it receives the same data as the main provider (audio, transcript, and app context "
                + "if context capture is on). Each provider's own terms and data policy apply.\r\n"
                + "Each backup must be a different service. Several accounts or keys of the same provider are refused: that breaks "
                + "most providers' terms (Groq's Acceptable Use Policy forbids it).",
        };

        var addMenu = new ContextMenuStrip();
        addMenu.Items.Add("Empty entry", null, (_, _) => Add(new BackupProvider()));
        addMenu.Items.Add(new ToolStripSeparator());
        foreach (var (title, template) in Templates) addMenu.Items.Add(title, null, (_, _) => Add(Copy(template, newId: true)));
        var add = new Button { Text = "Add ▾", AutoSize = true };
        add.Click += (_, _) => addMenu.Show(add, new Point(0, add.Height));
        var remove = new Button { Text = "Remove", AutoSize = true };
        remove.Click += (_, _) => Remove();
        var up = new Button { Text = "Up", AutoSize = true };
        up.Click += (_, _) => MoveSelected(-1);
        var down = new Button { Text = "Down", AutoSize = true };
        down.Click += (_, _) => MoveSelected(1);
        var listButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36 };
        listButtons.Controls.AddRange([add, remove, up, down]);
        var left = new Panel { Dock = DockStyle.Left, Width = 230, Padding = new Padding(8) };
        left.Controls.Add(_list);
        left.Controls.Add(listButtons);

        _editor = FormLayout.Grid();
        FormLayout.Row(_editor, "Name", _name);
        FormLayout.Row(_editor, "", _enabled);
        FormLayout.Header(_editor, "Transcription");
        FormLayout.Row(_editor, "Base URL", _transcriptionUrl);
        FormLayout.Row(_editor, "Model", _transcriptionModel);
        FormLayout.Header(_editor, "Cleanup and context (chat)");
        FormLayout.Row(_editor, "Base URL", _chatUrl);
        FormLayout.Row(_editor, "Model", _chatModel);
        FormLayout.Header(_editor, "Key");
        FormLayout.Row(_editor, "API key", _key, "Stored encrypted for your Windows account, like the main key.");
        var test = new Button { Text = "Test connection", AutoSize = true };
        test.Click += async (_, _) => await TestAsync();
        var testRow = new FlowLayoutPanel { AutoSize = true };
        testRow.Controls.AddRange([test, _testResult]);
        FormLayout.Row(_editor, "", testRow);
        FormLayout.Note(_editor, "Templates are starting points: check the model names on the provider's site.");

        Controls.Add(_editor);
        Controls.Add(left);
        Controls.Add(intro);

        _list.SelectedIndexChanged += (_, _) => ShowEntry(_list.SelectedIndex);
        _list.Enter += (_, _) => RefreshSelectedLabel();
        foreach (var box in new Control[] { _name, _transcriptionUrl, _transcriptionModel, _chatUrl, _chatModel, _key }) box.TextChanged += (_, _) => Commit();
        _enabled.CheckedChanged += (_, _) =>
        {
            Commit();
            RefreshSelectedLabel();
        };
        _name.Leave += (_, _) => RefreshSelectedLabel();
        RefreshList(_backups.Count > 0 ? 0 : -1);
    }

    /// <summary>The edited list, in order (copies).</summary>
    public List<BackupProvider> Backups => _backups.Select(b => Copy(b)).ToList();

    /// <summary>The API key typed or loaded for each listed backup.</summary>
    public IReadOnlyDictionary<Guid, string> Keys => _backups.ToDictionary(b => b.Id, b => _keys.GetValueOrDefault(b.Id) ?? "");

    /// <summary>A problem a backup has that validation can't see (a missing key), or null.</summary>
    public string? MissingKeyProblem()
    {
        for (var i = 0; i < _backups.Count; i++)
        {
            if (_backups[i].Enabled && (_keys.GetValueOrDefault(_backups[i].Id) ?? "").Trim().Length == 0
                && !ProviderRoster.IsLocalOnly(_backups[i]))
            {
                return $"{ProviderRoster.DisplayName(_backups[i], i)}: enter its API key, or disable the entry.";
            }
        }

        return null;
    }

    private static BackupProvider Copy(BackupProvider source) => Copy(source, newId: false);

    private static BackupProvider Copy(BackupProvider source, bool newId) => new()
    {
        Id = newId ? Guid.NewGuid() : source.Id,
        Name = source.Name,
        Enabled = source.Enabled,
        TranscriptionBaseUrl = source.TranscriptionBaseUrl,
        TranscriptionModel = source.TranscriptionModel,
        ChatBaseUrl = source.ChatBaseUrl,
        ChatModel = source.ChatModel,
    };

    private void Add(BackupProvider backup)
    {
        _backups.Add(backup);
        _keys[backup.Id] = "";
        RefreshList(_backups.Count - 1);
        _name.Focus();
    }

    private void Remove()
    {
        if (_current is null) return;
        var index = _backups.IndexOf(_current);
        _backups.Remove(_current);
        _keys.Remove(_current.Id);
        _current = null;
        RefreshList(Math.Min(index, _backups.Count - 1));
    }

    private void MoveSelected(int delta)
    {
        if (_current is null) return;
        var index = _backups.IndexOf(_current);
        var target = index + delta;
        if (target < 0 || target >= _backups.Count) return;
        (_backups[index], _backups[target]) = (_backups[target], _backups[index]);
        RefreshList(target);
    }

    private void RefreshList(int select)
    {
        _loading = true;
        _list.Items.Clear();
        for (var i = 0; i < _backups.Count; i++)
        {
            var b = _backups[i];
            _list.Items.Add($"{i + 1}. {ProviderRoster.DisplayName(b, i)}{(b.Enabled ? "" : " (off)")}");
        }

        _loading = false;
        _list.SelectedIndex = select;
        ShowEntry(select);
    }

    private void ShowEntry(int index)
    {
        if (_loading) return;
        _current = index >= 0 && index < _backups.Count ? _backups[index] : null;
        _loading = true;
        _editor.Enabled = _current is not null;
        _name.Text = _current?.Name ?? "";
        _enabled.Checked = _current?.Enabled ?? false;
        _transcriptionUrl.Text = _current?.TranscriptionBaseUrl ?? "";
        _transcriptionModel.Text = _current?.TranscriptionModel ?? "";
        _chatUrl.Text = _current?.ChatBaseUrl ?? "";
        _chatModel.Text = _current?.ChatModel ?? "";
        _key.Text = _current is null ? "" : _keys.GetValueOrDefault(_current.Id) ?? "";
        _testResult.Text = "";
        _loading = false;
    }

    private void Commit()
    {
        if (_loading || _current is null) return;
        var nameChanged = _current.Name != _name.Text.Trim() || _current.Enabled != _enabled.Checked;
        _current.Name = _name.Text.Trim();
        _current.Enabled = _enabled.Checked;
        _current.TranscriptionBaseUrl = _transcriptionUrl.Text.Trim();
        _current.TranscriptionModel = _transcriptionModel.Text.Trim();
        _current.ChatBaseUrl = _chatUrl.Text.Trim();
        _current.ChatModel = _chatModel.Text.Trim();
        _keys[_current.Id] = _key.Text.Trim();
        if (nameChanged) _labelDirty = true;
    }

    /// <summary>
    /// Updates the selected entry's list label. Called when the Name box loses focus or Enabled changes,
    /// not on every keystroke: replacing a ListBox item resets its selection.
    /// </summary>
    private void RefreshSelectedLabel()
    {
        if (!_labelDirty || _current is null) return;
        _labelDirty = false;
        var index = _backups.IndexOf(_current);
        _loading = true;
        _list.Items[index] = $"{index + 1}. {ProviderRoster.DisplayName(_current, index)}{(_current.Enabled ? "" : " (off)")}";
        _list.SelectedIndex = index;
        _loading = false;
    }

    /// <summary>Checks the key against the provider's models endpoint (chat URL first, else transcription URL).</summary>
    private async Task TestAsync()
    {
        if (_current is null) return;
        var url = _current.HandlesChat ? _current.ChatBaseUrl : _current.TranscriptionBaseUrl;
        if (url.Length == 0)
        {
            _testResult.Text = "Enter a URL first.";
            return;
        }

        _testResult.Text = "Testing…";
        bool ok;
        try
        {
            ok = await TranscriptionService.ValidateApiKeyAsync(_keys.GetValueOrDefault(_current.Id) ?? "", url).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ok = false;
        }

        if (!IsDisposed) _testResult.Text = ok ? "✓ Connected" : "✗ Could not connect with this URL and key";
    }
}
