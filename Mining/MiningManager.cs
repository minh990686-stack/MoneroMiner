using MoneroMining.Models;

namespace MoneroMining.Mining;

public class MiningManager
{
    private readonly ILogger _logger;
    private readonly List<MiningWorker> _workers = new();
    private IPoolClient? _poolClient;
    private MiningConfig _currentConfig;
    private MiningStats _stats;
    private DateTime _lastStatsUpdate;
    private long _previousHashes;
    private CancellationTokenSource? _statsCts;

    // RandomX engine (shared across all workers)
    private RandomXEngine? _randomXEngine;

    public MiningStats Stats => _stats;
    public bool IsMining => _workers.Any(w => w.IsRunning);

    public MiningManager(ILogger logger)
    {
        _logger = logger;
        _currentConfig = new MiningConfig();
        _stats = new MiningStats { StartTime = DateTime.UtcNow };
        _lastStatsUpdate = DateTime.UtcNow;
    }

    public async Task StartMiningAsync(MiningConfig config)
    {
        if (IsMining)
        {
            _logger.LogWarning("Mining already in progress. Stop it first.");
            return;
        }

        _currentConfig = config;
        _stats = new MiningStats { StartTime = DateTime.UtcNow };
        _stats.ActiveThreads = config.ThreadCount;

        try
        {
            // Create Monero pool client (Monero-only application)
            _poolClient = new MoneroPoolClient(config, _logger);

            // Create the RandomX engine — shared across all workers
            _randomXEngine?.Dispose();
            _randomXEngine = new RandomXEngine(_logger);

            // Create and start workers
            for (int i = 0; i < config.ThreadCount; i++)
            {
                var worker = new MiningWorker(config, _poolClient, _randomXEngine, _logger);
                _workers.Add(worker);
                await worker.StartAsync();
            }

            // Start stats update task (fire-and-forget with error handling)
            _statsCts = new CancellationTokenSource();
            _ = UpdateStatsAsync(_statsCts.Token).ContinueWith(t =>
            {
                if (t.IsFaulted) _logger.LogError($"Stats update failed: {t.Exception?.InnerException?.Message}");
            }, TaskContinuationOptions.OnlyOnFaulted);

            _logger.LogInfo($"Started mining on {(config.IsMonero ? "Monero" : "Kaspa")} with {config.ThreadCount} threads");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to start mining: {ex.Message}");
            await StopMiningAsync();
            throw;
        }
    }

    public async Task StopMiningAsync()
    {
        if (!IsMining)
        {
            _logger.LogWarning("No mining in progress.");
            return;
        }

        try
        {
            _statsCts?.Cancel();

            var stopTasks = _workers.Select(w => w.StopAsync()).ToList();
            await Task.WhenAll(stopTasks);
            _workers.Clear();

            _logger.LogInfo("Mining stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error stopping mining: {ex.Message}");
        }
    }

    public void SwitchCoin(MiningConfig newConfig)
    {
        _logger.LogInfo($"Switching from {(_currentConfig.IsMonero ? "Monero" : "Kaspa")} to {(newConfig.IsMonero ? "Monero" : "Kaspa")}");
        _currentConfig = newConfig;
    }

    private async Task UpdateStatsAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct); // Update every second

                var totalHashes = _workers.Sum(w => w.LocalHashes);
                var hashesThisSecond = totalHashes - _previousHashes;

                _stats.TotalHashes = (ulong)totalHashes;
                _stats.HashRate = hashesThisSecond > 0 ? (ulong)hashesThisSecond : 0; // Hashes per second
                _stats.ActiveThreads = _workers.Count(w => w.IsRunning);
                _stats.LastShareTime = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");

                _previousHashes = totalHashes;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when stopping
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error updating stats: {ex.Message}");
        }
    }
}
