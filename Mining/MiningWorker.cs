using System;
using System.Threading;
using System.Threading.Tasks;
using MoneroMining.Models;

namespace MoneroMining.Mining;

public class MiningWorker : IDisposable
{
    private readonly MiningConfig _config;
    private readonly IPoolClient _poolClient;
    private readonly RandomXEngine _randomX;
    private readonly ILogger _logger;
    private volatile bool _isRunning;
    private volatile bool _isPaused;
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private long _localHashes;
    private double _cpuLimit = ResourceLimits.MaxCapacityLimit; // 0-95%, default to max capacity limit

    /// <summary>Latest block template from the pool/daemon. Used for solo mining with real block data.</summary>
    private PoolWork? _currentWork;
    private readonly object _workLock = new();



    /// <summary>Set target CPU usage percentage (0-100).</summary>
    public void SetCpuLimit(double percent, int totalWorkerCount = 1)
    {
        int logicalProcessors = Environment.ProcessorCount;
        double scaled = percent * logicalProcessors / (100.0 * Math.Max(1, totalWorkerCount));
        _cpuLimit = Math.Clamp(scaled, 1.0, 100.0);
    }

    public long LocalHashes => _localHashes;
    public bool IsRunning => _isRunning;
    public bool IsPaused => _isPaused;

    public MiningWorker(MiningConfig config, IPoolClient poolClient, RandomXEngine randomX, ILogger logger)
    {
        _config = config;
        _poolClient = poolClient;
        _randomX = randomX;
        _logger = logger;
    }

    public async Task StartAsync()
    {
        if (_isRunning) return;

        _isRunning = true;
        _isPaused = false;
        _cts = new CancellationTokenSource();
        _localHashes = 0;

        try
        {
            _poolClient.WorkReceived += OnWorkReceived;
            // Connection is managed by the DualMiningManager — do not call ConnectAsync here.
            // Workers that call ConnectAsync in parallel cause "Already connected" log spam
            // and race conditions on the IsConnected flag.
            _workerTask = Task.Run(() =>
            {
                try { MineAsync(_cts.Token).GetAwaiter().GetResult(); }
                catch (Exception ex)
                {
                    _logger.LogError($"Mining worker task crashed: {ex.GetType().Name} - {ex.Message}");
                }
            });
            _logger.LogInfo("Mining worker started");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to start mining worker: {ex.Message}");
            _isRunning = false;
            _poolClient.WorkReceived -= OnWorkReceived;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void OnWorkReceived(object? sender, PoolWork work)
    {
        lock (_workLock)
        {
            _currentWork = work;
        }

        // Re-initialise RandomX asynchronously if seed hash changed
        if (!string.IsNullOrWhiteSpace(work.SeedHash) && _randomX.IsNativeAvailable)
        {
            _ = _randomX.InitialiseAsync(work.SeedHash).ContinueWith(t =>
            {
                if (t.IsFaulted)
                    _logger.LogError($"RandomX init failed: {t.Exception?.GetBaseException().Message}");
            });
        }
    }

    public async Task StopAsync()
    {
        if (!_isRunning) return;

        _isRunning = false;
        _isPaused = false;
        _poolClient.WorkReceived -= OnWorkReceived;
        _cts?.Cancel();

        try
        {
            if (_workerTask != null)
                await _workerTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError($"Error stopping mining worker: {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _logger.LogInfo("Mining worker stopped");
        }
    }

    /// <summary>
    /// Synchronous cleanup for app shutdown. Cancels the worker and disposes
    /// the cancellation token source. The worker task is fire-and-forget on a
    /// thread-pool thread, so it will exit on its own when cancellation is
    /// observed (or when the process terminates).
    /// </summary>
    public void Dispose()
    {
        _isRunning = false;
        _isPaused = false;
        _poolClient.WorkReceived -= OnWorkReceived;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    public async Task PauseAsync()
    {
        if (!_isRunning || _isPaused) return;

        _isPaused = true;
        _cts?.Cancel();

        try
        {
            if (_workerTask != null)
                await _workerTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError($"Error during pause: {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }

        _logger.LogInfo("Mining worker paused");
    }

    public async Task ResumeAsync()
    {
        if (!_isPaused) return;

        _isPaused = false;
        _cts = new CancellationTokenSource();

        try
        {
            _workerTask = Task.Run(() =>
            {
                try { MineAsync(_cts.Token).GetAwaiter().GetResult(); }
                catch (Exception ex)
                {
                    _logger.LogError($"Mining worker task crashed: {ex.GetType().Name} - {ex.Message}");
                }
            });
            _logger.LogInfo("Mining worker resumed");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to resume mining worker: {ex.Message}");
            _isRunning = false;
            _isPaused = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task MineAsync(CancellationToken ct)
    {
        var sw = new System.Diagnostics.Stopwatch();
        const int WorkSliceMs = 15;
            uint nonce = 0;

        while (!ct.IsCancellationRequested && _isRunning)
        {
            try
            {
                // --- Work phase: hash continuously for WorkSliceMs ---
                sw.Restart();
                while (!ct.IsCancellationRequested && _isRunning && sw.ElapsedMilliseconds < WorkSliceMs)
                {
                    try
                    {
                        PoolWork? work;
                        lock (_workLock) { work = _currentWork; }

                        if (work != null && !string.IsNullOrEmpty(work.Blob))
                        {
                            byte[] blobBytes = Convert.FromHexString(work.Blob);
                            byte[] nonceBytes = BitConverter.GetBytes(nonce);

                            if (BitConverter.IsLittleEndian)
                                Array.Reverse(nonceBytes); // nonce is big-endian on Monero

                            Array.Copy(nonceBytes, 0, blobBytes, work.NonceOffset, 4);

                            // Use the real RandomX engine (native, or fallback SHA-256)
                            var hash = _randomX.CalculateHash(blobBytes);
                            _localHashes++;

                            if (RandomXEngine.MeetsDifficulty(hash, work.TargetDifficulty))
                            {
                                byte[] foundNonce = new byte[4];
                                Array.Copy(blobBytes, work.NonceOffset, foundNonce, 0, 4);
                                _ = _poolClient.SubmitShareAsync(foundNonce, (uint)work.TargetDifficulty);
                            }

                            // Simple nonce increment
                            nonce++;
                        }
                        else
                        {
                            // No block template yet — spin lightly without submissions.
                            // This keeps the worker alive but doesn't flood logs or daemon.
                            Thread.SpinWait(1000);
                            break; // Exit inner loop; will re-check on next work slice
                        }
                    }
                    catch (Exception ex)
                    {
                        // Single hash failure must not kill the process.
                        // This catches AccessViolation from native code, FormatException
                        // from bad hex data, etc. Worker continues with next nonce.
                        _logger.LogDebug($"Worker hash error: {ex.GetType().Name} — {ex.Message}");
                        nonce++;
                    }
                }
                sw.Stop();
                double workMs = sw.Elapsed.TotalMilliseconds;

                // --- Sleep phase: proportional to CPU limit ---
                double cpuLimit = Math.Max(1.0, _cpuLimit);
                double sleepMs = workMs * ((100.0 - cpuLimit) / cpuLimit);

                if (sleepMs > 0.5)
                {
                    if (sleepMs < 15)
                    {
                        long spinUntil = System.Diagnostics.Stopwatch.GetTimestamp() +
                            (long)(sleepMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
                        var spinWait = new SpinWait();
                        while (System.Diagnostics.Stopwatch.GetTimestamp() < spinUntil && !ct.IsCancellationRequested)
                            spinWait.SpinOnce();
                    }
                    else
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(sleepMs), ct);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error during mining: {ex.Message}");
            }
        }
    }
}