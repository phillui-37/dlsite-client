using System.Text.Json;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Serialization;
using DlsiteClient.Core.Storage;
using DlsiteClient.Platform;

namespace DlsiteClient.Core.Services;

public sealed class SettingsService
{
    private readonly LibraryDatabase _db;
    private readonly IPathConfig _paths;
    private readonly object _stateGate = new();
    private AppSettings _current;
    private string _committedJson;
    private readonly List<(long Id, Action<AppSettings> Mutate)> _pending = [];
    private long _nextId;
    private Task _pendingWrite = Task.CompletedTask;

    public SettingsService(LibraryDatabase db, IPathConfig paths)
    {
        _db = db;
        _paths = paths;
        _current = Load();
        _committedJson = Serialize(_current);
    }

    internal IPathConfig Paths => _paths;
    public AppSettings Current => Volatile.Read(ref _current);
    public event Action? Changed;

    /// <summary>Applies a change and waits for it to reach SQLite.</summary>
    public void Update(Action<AppSettings> mutate) =>
        QueueUpdate(mutate).GetAwaiter().GetResult();

    /// <summary>Applies a replayable settings mutation immediately and returns its pending SQLite write.</summary>
    public Task QueueUpdate(Action<AppSettings> mutate)
    {
        lock (_stateGate)
        {
            var id = ++_nextId;
            _pending.Add((id, mutate));
            try
            {
                RebuildCurrent();
            }
            catch
            {
                _pending.RemoveAt(_pending.Count - 1);
                throw;
            }
            return _pendingWrite = _pendingWrite.ContinueWith(
                _ => Persist(id, mutate),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void RebuildCurrent()
    {
        var draft = Deserialize(_committedJson);
        foreach (var (_, mutate) in _pending)
            mutate(draft);
        Volatile.Write(ref _current, draft);
    }

    private void Persist(long id, Action<AppSettings> mutate)
    {
        string json;
        try
        {
            lock (_stateGate)
            {
                var candidate = Deserialize(_committedJson);
                mutate(candidate);
                json = Serialize(candidate);
            }
            _db.SetSetting("app", json);
        }
        catch
        {
            lock (_stateGate)
            {
                _pending.RemoveAll(edit => edit.Id == id);
                RebuildCurrent();
            }
            Changed?.Invoke();
            throw;
        }

        lock (_stateGate)
        {
            _committedJson = json;
            _pending.RemoveAll(edit => edit.Id == id);
            RebuildCurrent();
        }
        Changed?.Invoke();
    }

    private static string Serialize(AppSettings settings) =>
        JsonSerializer.Serialize(settings, AppJsonContext.Default.AppSettings);

    private static AppSettings Deserialize(string json) =>
        JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings) ?? new AppSettings();

    /// <summary>Waits for the latest mutation queued at the time of this call.</summary>
    public Task FlushAsync()
    {
        lock (_stateGate)
            return _pendingWrite;
    }

    private AppSettings Load()
    {
        var json = _db.GetSetting("app");
        AppSettings s;
        if (string.IsNullOrEmpty(json))
        {
            s = new AppSettings();
        }
        else
        {
            s = JsonSerializer.Deserialize(json, AppJsonContext.Default.AppSettings) ?? new AppSettings();
        }
        if (string.IsNullOrWhiteSpace(s.LibraryDirectory))
            s.LibraryDirectory = _paths.DefaultLibraryDirectory;
        if (string.IsNullOrWhiteSpace(s.CacheDirectory))
            s.CacheDirectory = _paths.DefaultCacheDirectory;
        if (string.IsNullOrWhiteSpace(s.LogDirectory))
            s.LogDirectory = _paths.DefaultLogDirectory;
        Directory.CreateDirectory(s.LibraryDirectory);
        Directory.CreateDirectory(s.CacheDirectory);
        Directory.CreateDirectory(s.LogDirectory);
        return s;
    }
}
