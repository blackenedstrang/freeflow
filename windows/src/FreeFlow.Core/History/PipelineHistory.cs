using System.Text.Json;
using FreeFlow.Core.Settings;

namespace FreeFlow.Core.History;

public enum PipelineHistoryItemIntent
{
    Dictation,
    CommandAutomatic,
    CommandManual,
}

/// <summary>One local Run Log entry. Port of Sources/PipelineHistoryItem.swift.</summary>
public sealed record PipelineHistoryItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public PipelineHistoryItemIntent Intent { get; init; } = PipelineHistoryItemIntent.Dictation;
    public string? SelectedText { get; init; }
    public string? CapturedSelection { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public string RawTranscript { get; init; } = "";
    public string PostProcessedTranscript { get; init; } = "";
    public string? PostProcessingPrompt { get; init; }
    public string? SystemPrompt { get; init; }
    public string ContextSummary { get; init; } = "";
    public string? ContextSystemPrompt { get; init; }
    public string? ContextPrompt { get; init; }
    public string? ContextScreenshotDataUrl { get; init; }
    public string ContextScreenshotStatus { get; init; } = "";
    public string PostProcessingStatus { get; init; } = "";
    public string DebugStatus { get; init; } = "";
    public string CustomVocabulary { get; init; } = "";
    public string? AudioFileName { get; init; }
    public string? ContextAppName { get; init; }
    public string? ContextProcessName { get; init; }
    public string? ContextWindowTitle { get; init; }
}

/// <summary>
/// Local, encrypted-at-rest Run Log (most recent first). Port of Sources/PipelineHistoryStore.swift,
/// using a protected JSON file instead of Core Data. Audio files live next to it, also encrypted.
/// </summary>
public sealed class PipelineHistoryStore
{
    private readonly string _historyPath;
    private readonly string _audioDirectory;
    private readonly ISecretProtector _protector;
    private readonly Lock _lock = new();
    private List<PipelineHistoryItem>? _items;

    public PipelineHistoryStore(string directory, ISecretProtector protector)
    {
        _historyPath = Path.Combine(directory, "history.dat");
        _audioDirectory = Path.Combine(directory, "audio");
        _protector = protector;
        Directory.CreateDirectory(_audioDirectory);
    }

    public IReadOnlyList<PipelineHistoryItem> LoadAll()
    {
        lock (_lock) return LoadLocked().ToList();
    }

    /// <summary>Appends an entry, trims to maxCount, and returns audio file names that were dropped.</summary>
    public IReadOnlyList<string> Append(PipelineHistoryItem item, int maxCount)
    {
        lock (_lock)
        {
            var items = LoadLocked();
            items.Insert(0, item);
            var removed = TrimLocked(items, maxCount);
            SaveLocked(items);
            foreach (var name in removed) DeleteAudioFile(name);
            return removed;
        }
    }

    public IReadOnlyList<string> Trim(int maxCount)
    {
        lock (_lock)
        {
            var items = LoadLocked();
            var removed = TrimLocked(items, maxCount);
            if (removed.Count != 0 || items.Count > maxCount) SaveLocked(items);
            foreach (var name in removed) DeleteAudioFile(name);
            DeleteOrphanedAudio(items);
            return removed;
        }
    }

    /// <summary>Replaces an existing entry (matched by Id). Returns false when it no longer exists.</summary>
    public bool Update(PipelineHistoryItem item)
    {
        lock (_lock)
        {
            var items = LoadLocked();
            var index = items.FindIndex(i => i.Id == item.Id);
            if (index < 0) return false;
            items[index] = item;
            SaveLocked(items);
            return true;
        }
    }

    public void Delete(Guid id)
    {
        lock (_lock)
        {
            var items = LoadLocked();
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            items.Remove(item);
            SaveLocked(items);
            if (item.AudioFileName is { } audio) DeleteAudioFile(audio);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            var items = LoadLocked();
            foreach (var audio in items.Select(i => i.AudioFileName).OfType<string>()) DeleteAudioFile(audio);
            items.Clear();
            SaveLocked(items);
            DeleteOrphanedAudio(items);
        }
    }

    /// <summary>Stores recorded audio encrypted on disk and returns its file name.</summary>
    public string SaveAudio(byte[] wavData)
    {
        var name = Guid.NewGuid().ToString("N") + ".wav.dat";
        AtomicFile.WriteAllBytes(Path.Combine(_audioDirectory, name), _protector.Protect(wavData));
        return name;
    }

    public byte[]? LoadAudio(string fileName)
    {
        var path = AudioPath(fileName);
        if (path is null || !File.Exists(path)) return null;
        try
        {
            return _protector.Unprotect(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    public void DeleteAudioFile(string fileName)
    {
        var path = AudioPath(fileName);
        try
        {
            if (path is not null && File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string? AudioPath(string fileName)
    {
        // Only plain generated names; never allow path traversal from a tampered history file.
        if (fileName.Length == 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.Contains("..", StringComparison.Ordinal)) return null;
        return Path.Combine(_audioDirectory, fileName);
    }

    private void DeleteOrphanedAudio(List<PipelineHistoryItem> items)
    {
        try
        {
            var referenced = items.Select(i => i.AudioFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(_audioDirectory))
            {
                var name = Path.GetFileName(file);
                if (!referenced.Contains(name)) DeleteAudioFile(name);
            }
        }
        catch (IOException)
        {
        }
    }

    private static List<string> TrimLocked(List<PipelineHistoryItem> items, int maxCount)
    {
        var removed = new List<string>();
        while (items.Count > Math.Max(0, maxCount))
        {
            var last = items[^1];
            items.RemoveAt(items.Count - 1);
            if (last.AudioFileName is { } audio) removed.Add(audio);
        }

        return removed;
    }

    private List<PipelineHistoryItem> LoadLocked()
    {
        if (_items is not null) return _items;
        _items = [];
        if (!File.Exists(_historyPath)) return _items;
        try
        {
            var plaintext = _protector.Unprotect(File.ReadAllBytes(_historyPath));
            _items = JsonSerializer.Deserialize<List<PipelineHistoryItem>>(plaintext, SettingsStore.JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Mirror the macOS recovery path: drop an unreadable store and start fresh.
            try
            {
                File.Delete(_historyPath);
            }
            catch (IOException)
            {
            }
        }

        return _items;
    }

    private void SaveLocked(List<PipelineHistoryItem> items)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(items, SettingsStore.JsonOptions);
        AtomicFile.WriteAllBytes(_historyPath, _protector.Protect(plaintext));
    }
}
