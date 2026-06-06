using System;
using System.Threading;
using System.Threading.Tasks;
using MoneroMining.Models;

namespace MoneroMining.Mining.Cuda;

/// <summary>
/// GPU mining worker that batches hash computations and sends them to 
/// the CUDA engine. Integrates with DualMiningManager alongside CPU workers.
/// </summary>
public class GpuMiningWorker : IDisposable
{
    private readonly GpuComputeEngine _engine;
    private readonly MiningConfig _config;
    private readonly IPoolClient _poolClient;
    private readonly ILogger _logger;
    private volatile bool _isRunning;
    private volatile bool _isPaused;
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private long _localHashes;
    private readonly object _hashLock = new();

    // GPU-specific limits
    private double _gpuLimit = ResourceLimits.MaxCapacityLimit; // 0-95%, default to max capacity limit
    private int _intensity = 100; // 1-100, controls batch size
    private int _batchCount;

    /// <summary>Latest block template for solo mining with real block data.</summary>
    private PoolWork? _currentWork;
    private readonly object _workLock = new();

    public long LocalHashes
    {
        get { lock (_hashLock) return _localHashes; }
        set { lock (_hashLock) _localHashes = value; }
    }
    public bool IsRunning => _isRunning;
    public bool IsPaused => _isPaused;
    public GpuComputeEngine Engine => _engine;

    /// <summary>
    /// Set the target GPU usage percentage (0-100). Workers will self-throttle.
    /// </summary>
    public void SetGpuLimit(double percent) => _gpuLimit = Math.Clamp(percent, 1.0, ResourceLimits.MaxCapacityLimit);

    /// <summary>
    /// Set mining intensity (1-100). Higher = larger batch sizes = more GPU load.
    /// </summary>
    public void SetIntensity(int intensity)
    {
        _intensity = Math.Clamp(intensity, 1, 100);
        _batchCount = (int)(_engine.BatchSize * _intensity / 100.0);
        if (_batchCount < 64) _batchCount = 64;
    }

    public GpuMiningWorker(GpuComputeEngine engine, MiningConfig config, IPoolClient poolClient, ILogger logger)
    {
        _engine = engine;
        _config = config;
        _poolClient = poolClient;
        _logger = logger;
        _batchCount = engine.BatchSize;
    }

    public async Task StartAsync()
    {
        if (_isRunning) return;
        if (!_engine.IsInitialized)
        {
            _logger.LogError("GPU engine not initialized — cannot start GPU mining.");
            return;
        }

        _isRunning = true;
        _isPaused = false;
        _cts = new CancellationTokenSource();
        LocalHashes = 0;

        try
        {
            _poolClient.WorkReceived += OnWorkReceived;
            // Connection is managed by the DualMiningManager — do not call ConnectAsync here.
            // Workers that call ConnectAsync in parallel cause "Already connected" log spam
            // and race conditions on the IsConnected flag.
            // Run on ThreadPool to avoid blocking WPF dispatcher
            _workerTask = Task.Run(() => MineGpuAsync(_cts.Token));
            _logger.LogInfo($"GPU mining worker started on {_engine.DeviceName}");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to start GPU mining worker: {ex.Message}");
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
            _logger.LogError($"Error stopping GPU mining: {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _logger.LogInfo("GPU mining worker stopped");
        }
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
            _logger.LogError($"Error pausing GPU mining: {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    public async Task ResumeAsync()
    {
        if (!_isPaused) return;

        _isPaused = false;
        _cts = new CancellationTokenSource();

        try
        {
            _workerTask = Task.Run(() => MineGpuAsync(_cts.Token));
            _logger.LogInfo("GPU mining worker resumed");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to resume GPU mining: {ex.Message}");
            _isRunning = false;
            _isPaused = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void MineGpuAsync(CancellationToken ct)
    {
        var random = new Random();
        var sw = new System.Diagnostics.Stopwatch();
        // Fixed-duration work slice so the GPU stays busy for a predictable window
        // then sleeps proportionally to the GPU usage limit — same model as CPU worker.
        const int WorkSliceMs = 30;

        while (!ct.IsCancellationRequested && _isRunning)
        {
            try
            {
                // --- Burst phase: submit kernel calls continuously for WorkSliceMs ---
                sw.Restart();
                long gpuHashesThisBurst = 0;
                while (!ct.IsCancellationRequested && _isRunning && sw.ElapsedMilliseconds < WorkSliceMs)
                {
                    PoolWork? work;
                    lock (_workLock) { work = _currentWork; }

                    int batch = _batchCount;

                    if (work != null && !string.IsNullOrEmpty(work.Blob))
                    {
                        // Solo mining: use real block template, generate per-input nonce variants
                        byte[] originalBlob = Convert.FromHexString(work.Blob);
                        byte[][] inputs = new byte[batch][];
                        byte[] baseNonce = new byte[4];
                        Array.Copy(originalBlob, work.NonceOffset, baseNonce, 0, 4);

                        for (int i = 0; i < batch; i++)
                        {
                            byte[] blobCopy = new byte[originalBlob.Length];
                            Array.Copy(originalBlob, blobCopy, originalBlob.Length);

                            // Increment nonce for each batch entry
                            byte[] nonceBytes = new byte[4];
                            nonceBytes[0] = baseNonce[0];
                            nonceBytes[1] = baseNonce[1];
                            nonceBytes[2] = baseNonce[2];
                            nonceBytes[3] = (byte)(baseNonce[3] + i);
                            Array.Copy(nonceBytes, 0, blobCopy, work.NonceOffset, 4);

                            inputs[i] = blobCopy;
                        }

                        // Run GPU hash batch (blocking call, keeps GPU busy)
                        byte[] hashBatch = _engine.ComputeRandomXBatch(inputs, batch, ct);

                        gpuHashesThisBurst += batch;

                        // Check each hash against network difficulty
                        int perHash = 32;
                        for (int i = 0; i < batch; i++)
                        {
                            byte[] hash = new byte[perHash];
                            Array.Copy(hashBatch, i * perHash, hash, 0, perHash);
                            if (RandomXEngine.MeetsDifficulty(hash, work.TargetDifficulty))
                            {
                                byte[] foundNonce = new byte[4];
                                Array.Copy(inputs[i], work.NonceOffset, foundNonce, 0, 4);
                                _ = _poolClient.SubmitShareAsync(foundNonce, (uint)work.TargetDifficulty);
                            }
                        }
                    }
                    else
                    {
                        // No block template yet — just burn GPU for hash rate (no submissions)
                        byte[][] inputs = new byte[batch][];
                        int inputSize = _config.IsMonero ? 48 : 32;
                        for (int i = 0; i < batch; i++)
                        {
                            inputs[i] = new byte[inputSize];
                            random.NextBytes(inputs[i]);
                        }

                        if (_config.IsMonero)
                        {
                            _ = _engine.ComputeRandomXBatch(inputs, batch, ct);
                        }
                        else
                        {
                            _ = _engine.ComputeKHeavyHashBatch(inputs, batch, ct);
                        }

                        gpuHashesThisBurst += batch;
                    }
                }
                sw.Stop();
                double workMs = sw.Elapsed.TotalMilliseconds;
                LocalHashes += gpuHashesThisBurst;

                // --- Sleep phase: proportional to GPU limit ---
                double gpuLimit = Math.Max(1.0, _gpuLimit);
                double sleepMs = workMs * ((100.0 - gpuLimit) / gpuLimit);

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
                            Task.Delay(TimeSpan.FromMilliseconds(sleepMs), ct).GetAwaiter().GetResult();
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
                _logger.LogError($"GPU mining error: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}