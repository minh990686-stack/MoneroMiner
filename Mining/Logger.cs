using System.Collections.Concurrent;
using System.Collections.ObjectModel;

namespace MoneroMining.Mining;

public interface ILogger
{
    void LogInfo(string message);
    void LogWarning(string message);
    void LogError(string message);
    void LogDebug(string message);
}

public class LogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Level { get; set; } = "INFO";
    public string Message { get; set; } = "";
    public string Display => $"[{Timestamp:HH:mm:ss}] [{Level}] {Message}";
}

public class Logger : ILogger
{
    private readonly ObservableCollection<LogEntry> _entries = new();
    private readonly ConcurrentQueue<LogEntry> _pendingEntries = new();
    private readonly object _batchLock = new();
    private int _maxEntries = 2000;

    public ObservableCollection<LogEntry> Entries => _entries;

    public event Action<LogEntry>? OnEntryAdded;

    public void LogInfo(string message) => Log("INFO", message);
    public void LogWarning(string message) => Log("WARN", message);
    public void LogError(string message) => Log("ERROR", message);
    public void LogDebug(string message) => Log("DEBUG", message);

    private void Log(string level, string message)
    {
        var entry = new LogEntry { Level = level, Message = message, Timestamp = DateTime.Now };
        _pendingEntries.Enqueue(entry);

        // Batch flush on UI thread
        System.Windows.Application.Current?.Dispatcher?.BeginInvoke(() =>
        {
            lock (_batchLock)
            {
                while (_pendingEntries.TryDequeue(out var e))
                {
                    if (_entries.Count >= _maxEntries)
                        _entries.RemoveAt(0);

                    _entries.Add(e);
                    OnEntryAdded?.Invoke(e);
                }
            }
        });
    }

    public void Clear()
    {
        System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
        {
            _entries.Clear();
        });
    }
}