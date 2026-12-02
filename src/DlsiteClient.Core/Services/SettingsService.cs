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
    private readonly AppSettings _current;
    private Task _pendingWrite = Task.CompletedTask;

    public SettingsService(LibraryDatabase db, IPathConfig paths)
    {
        _db = db;
        _paths = paths;
        _current = Load();
    }

    public AppSettings Current => _current;
    public event Action? Changed;

    /// <summary>Applies a change and waits for it to reach SQLite.</summary>
    public void Update(Action<AppSettings> mutate) =>
        QueueUpdate(mutate).GetAwaiter().GetResult();

    /// <summary>Applies a change immediately and returns its pending SQLite write.</summary>
    public Task QueueUpdate(Action<AppSettings> mutate)
    {
        Task write;
        lock (_stateGate)
        {
            mutate(_current);
            var json = JsonSerializer.Serialize(_current, AppJsonContext.Default.AppSettings);
            // Append under the same lock that orders snapshots. Always attempt the next
            // full snapshot, even if its predecessor failed.
            write = _pendingWrite = _pendingWrite.ContinueWith(
                _ => _db.SetSetting("app", json),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        Changed?.Invoke();
        return write;
    }

    /// <summary>Waits for the latest snapshot queued at the time of this call.</summary>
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
