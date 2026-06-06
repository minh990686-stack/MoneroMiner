using MoneroMining.Models;
using MoneroMining.Mining.Cuda;

namespace MoneroMining.Mining;

public class DualMiningManager : IDisposable
{
    private readonly ILogger _logger;
    private readonly ResourceMonitor _resourceMonitor;

    private readonly List<MiningWorker> _moneroWorkers = new();

    // GPU workers
    private GpuComputeEngine? _gpuEngine;
    private GpuMiningWorker? _gpuMoneroWorker;

    private IPoolClient? _moneroPoolClient;

    // RandomX engine (shared across all CPU workers + GPU worker)
    private RandomXEngine? _randomXEngine;

    // Daemon process manager for auto-starting/stopping local daemons
    private DaemonProcessManager? _moneroDaemonManager;

    private MiningStats _moneroStats;



    private DualMiningConfig _dualConfig;
    private volatile bool _isRunning;
    private readonly object _statsLock = new();
    private readonly object _workersLock = new();

    public void UpdateCpuLimit(double limit)
    {
        _dualConfig.ResourceLimits.CpuUsageLimit = limit;
        int totalWorkers;
        lock (_workersLock) { totalWorkers = _moneroWorkers.Count; }
        lock (_workersLock)
        {
            foreach (var w in _moneroWorkers) w.SetCpuLimit(limit, totalWorkers);
        }
    }

    public void UpdateGpuLimit(double limit)
    {
        _dualConfig.ResourceLimits.GpuUsageLimit = limit;
        _gpuMoneroWorker?.SetGpuLimit(limit);
    }

    public void UpdateGpuIntensity(int intensity)
    {
        _dualConfig.ResourceLimits.GpuIntensity = intensity;
        _gpuMoneroWorker?.SetIntensity(intensity);
    }

    public bool IsMining => _isRunning;
    public bool IsMoneroMining { get { lock (_workersLock) return _moneroWorkers.Any(w => w.IsRunning); } }
    public bool IsGpuMoneroMining => _gpuMoneroWorker?.IsRunning ?? false;
    public bool IsGpuAvailable => _gpuEngine?.IsInitialized ?? false;
    public string GpuDeviceName => _gpuEngine?.DeviceName ?? "N/A";
    public MiningStats CombinedStats { get { lock (_statsLock) return CloneStats(_moneroStats); } }
    public MiningStats MoneroStats { get { lock (_statsLock) return CloneStats(_moneroStats); } }
    public ResourceMonitor ResourceMonitor => _resourceMonitor;
    public DualMiningConfig CurrentConfig => _dualConfig;

    public DualMiningManager(ILogger logger)
    {
        _logger = logger;
        _resourceMonitor = new ResourceMonitor(logger);
        _dualConfig = new DualMiningConfig();
        _moneroStats = new MiningStats { StartTime = DateTime.UtcNow };
    }

    public bool TryInitializeGpu(int deviceIndex, int threadsPerSm = 0)
    {
        try
        {
            _gpuEngine?.Dispose();
            _gpuEngine = null;

            if (!CudaDriver.IsAvailable)
            {
                _logger.LogWarning("CUDA driver (nvcuda.dll) not available. GPU mining disabled.");
                return false;
            }

            CudaDriver.cuInit(0);

            int result = CudaDriver.cuDeviceGetCount(out int deviceCount);
            if (result != CudaDriver.CUDA_SUCCESS || deviceCount == 0)
            {
                _logger.LogWarning("No CUDA-capable devices found. GPU mining disabled.");
                return false;
            }

            if (deviceIndex < 0 || deviceIndex >= deviceCount)
            {
                _logger.LogWarning($"Device index {deviceIndex} out of range (available: 0-{deviceCount - 1}). Using device 0.");
                deviceIndex = 0;
            }

            _gpuEngine = new GpuComputeEngine(_logger);
            if (!_gpuEngine.Initialize(deviceIndex, threadsPerSm))
            {
                _logger.LogWarning($"Failed to initialize CUDA device {deviceIndex}. GPU mining disabled.");
                _gpuEngine.Dispose();
                _gpuEngine = null;
                return false;
            }

            _logger.LogInfo($"GPU initialized: {_gpuEngine.DeviceName} (CUDA device {deviceIndex})" +
                (threadsPerSm > 0 ? $", threads/SM: {threadsPerSm}" : ""));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"GPU initialization failed: {ex.Message}");
            _gpuEngine?.Dispose();
            _gpuEngine = null;
            return false;
        }
    }

    public async Task StartMiningAsync(DualMiningConfig config)
    {
        if (_isRunning)
        {
            _logger.LogWarning("Mining already in progress. Stop it first.");
            return;
        }

        if (!config.MoneroEnabled)
        {
            _logger.LogError("Monero mining must be enabled.");
            return;
        }

        _dualConfig = config;
        _isRunning = true;

        try
        {
            // Offload GPU init to background — cuInit+CUDA context can take 2-5s and blocks UI
            if (config.GpuEnabled && _gpuEngine == null)
                await Task.Run(() => TryInitializeGpu(config.GpuDeviceIndex, config.GpuThreadsPerMultiprocessor));

            bool moneroStarted = await StartMoneroAsync(config);

            if (!moneroStarted)
            {
                _logger.LogError("Monero mining failed to start. Check previous log messages for details.");
                _isRunning = false;
                return;
            }

            // Verify workers were actually created
            int workerCount;
            lock (_workersLock) { workerCount = _moneroWorkers.Count; }
            if (workerCount == 0 && (_gpuMoneroWorker == null || !_gpuMoneroWorker.IsRunning))
            {
                _logger.LogError("No mining workers were created. Solo daemon may not be available.");
                _isRunning = false;
                return;
            }

            UpdateCpuLimit(config.ResourceLimits.CpuUsageLimit);

            // Simple: no stats/throttle/temperature tasks — let workers run naturally
            // Users can monitor in the UI

            _logger.LogInfo("Monero mining started successfully" +
                (config.GpuEnabled && _gpuEngine != null ? $" (GPU: {_gpuEngine.DeviceName})" : " (CPU only)"));
        }
        catch (Exception ex)
        {
            CrashLogger.LogCrashAuto(ex);
            _logger.LogError($"Failed to start mining: {ex.Message}");
            try { await StopMiningAsync(); } catch { /* ignore cleanup errors */ }
        }
    }

    private async Task<bool> StartMoneroAsync(DualMiningConfig config)
    {
        try
        {
            bool moneroAutoStart = config.MoneroConfig.SoloMining
                && config.MoneroConfig.Daemon?.AutoStartDaemon == true
                && !string.IsNullOrWhiteSpace(config.MoneroConfig.Daemon.DaemonExecutablePath);
            if (moneroAutoStart)
            {
                _logger.LogInfo($"Auto-starting Monero daemon: {config.MoneroConfig.Daemon!.DaemonExecutablePath}");
                _moneroDaemonManager?.Dispose();
                _moneroDaemonManager = new DaemonProcessManager(
                    config.MoneroConfig.Daemon,
                    "Monero", _logger);
                var started = await _moneroDaemonManager.StartDaemonIfNeededAsync();
                if (!started)
                {
                    _logger.LogError("Failed to auto-start Monero daemon. Solo mining cannot proceed.");
                    _moneroDaemonManager.Dispose();
                    _moneroDaemonManager = null;
                    return false;
                }
            }

            if (config.MoneroConfig.SoloMining && config.MoneroConfig.Daemon != null)
                _moneroPoolClient = new SoloMiningPoolClient(config.MoneroConfig.Daemon, config.MoneroConfig, _logger);
            else if (config.MoneroConfig.SoloMining)
                _moneroPoolClient = new NoOpPoolClient(_logger);
            else
                _moneroPoolClient = new MoneroPoolClient(config.MoneroConfig, _logger);

            try
            {
                await _moneroPoolClient.ConnectAsync();
            }
            catch (Exception connEx)
            {
                if (config.MoneroConfig.SoloMining)
                {
                    _logger.LogError(
                        $"Cannot connect to Monero daemon for solo mining: {connEx.Message}\n" +
                        "Solo mining requires a running monerod daemon.\n" +
                        (moneroAutoStart
                            ? $"Auto-start was attempted but the daemon may still be syncing. Check logs and try again.\n"
                            : $"Start monerod with: monerod --rpc-bind-port {config.MoneroConfig.Daemon?.Port ?? 18081} --rpc-bind-ip 127.0.0.1\n") +
                        "Or disable solo mining to use pool mining instead.");
                }
                else
                {
                    _logger.LogError($"Cannot connect to Monero pool: {connEx.Message}");
                }
                try { await _moneroPoolClient.DisconnectAsync(); } catch { /* ignore */ }
                _moneroPoolClient = null;
                if (moneroAutoStart && _moneroDaemonManager != null)
                {
                    _logger.LogInfo("Stopping auto-started Monero daemon (connection failed)...");
                    // Offload daemon disposal — WaitForExit(15s) blocks the calling thread
                    var dmToDispose = _moneroDaemonManager;
                    _moneroDaemonManager = null;
                    await Task.Run(() =>
                    {
                        dmToDispose.StopDaemonIfNeeded();
                        dmToDispose.Dispose();
                    });
                }
                return false;
            }

            int threadCount = Math.Max(1, config.MoneroConfig.ThreadCount);

            lock (_statsLock) { _moneroStats.ActiveThreads = threadCount; }

            // Create the RandomX engine — shared across all workers
            _randomXEngine?.Dispose();
            _randomXEngine = new RandomXEngine(_logger);

            for (int i = 0; i < threadCount; i++)
            {
                var worker = new MiningWorker(config.MoneroConfig, _moneroPoolClient, _randomXEngine, _logger);
                lock (_workersLock) { _moneroWorkers.Add(worker); }
                await worker.StartAsync();
            }

            if (config.GpuEnabled && config.GpuForMonero && _gpuEngine?.IsInitialized == true)
            {
                _gpuMoneroWorker = new GpuMiningWorker(_gpuEngine, config.MoneroConfig, _moneroPoolClient, _logger);
                _gpuMoneroWorker.SetGpuLimit(config.ResourceLimits.GpuUsageLimit);
                _gpuMoneroWorker.SetIntensity(config.ResourceLimits.GpuIntensity);
                await _gpuMoneroWorker.StartAsync();
                _logger.LogInfo($"GPU mining started for Monero on {_gpuEngine.DeviceName}");
            }

            _logger.LogInfo($"Started Monero mining with {threadCount} CPU threads" +
                (config.GpuEnabled && config.GpuForMonero && _gpuEngine != null ? " + GPU" : ""));

            return true;
        }
        catch (Exception ex)
        {
            CrashLogger.LogCrashAuto(ex);
            _logger.LogError($"Failed to start Monero mining: {ex.Message}");
            return false;
        }
    }

    public async Task StopMiningAsync()
    {
        if (!_isRunning) return;

        _isRunning = false;

        try
        {
            Task? gpuMoneroStop = _gpuMoneroWorker?.StopAsync();
            if (gpuMoneroStop != null) await gpuMoneroStop;

            _gpuMoneroWorker?.Dispose();
            _gpuMoneroWorker = null;

            Task[] moneroStopTasks;
            lock (_workersLock)
                moneroStopTasks = _moneroWorkers.Select(w => w.StopAsync()).ToArray();
            await Task.WhenAll(moneroStopTasks);
            lock (_workersLock) _moneroWorkers.Clear();

            if (_moneroPoolClient != null)
            {
                await _moneroPoolClient.DisconnectAsync();
                _moneroPoolClient = null;
            }

            // Offload daemon disposal to background — StopDaemonIfNeeded()
            // can block for up to 15 s while waiting for the process to exit.
            var dm = _moneroDaemonManager;
            _moneroDaemonManager = null;
            if (dm != null)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (dm.StartedByUs)
                            dm.StopDaemonIfNeeded();
                        dm.Dispose();
                    }
                    catch { /* best-effort */ }
                }).ContinueWith(t =>
                {
                    if (t.IsFaulted) _logger.LogDebug($"Daemon disposal cleanup failed: {t.Exception?.InnerException?.Message}");
                }, TaskContinuationOptions.OnlyOnFaulted);
            }

            _logger.LogInfo("Monero mining stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error stopping mining: {ex.Message}");
        }
    }


    private static MiningStats CloneStats(MiningStats source)
    {
        return new MiningStats
        {
            StartTime = source.StartTime,
            TotalHashes = source.TotalHashes,
            AcceptedShares = source.AcceptedShares,
            RejectedShares = source.RejectedShares,
            HashRate = source.HashRate,
            HashRateHps = source.HashRateHps,
            CurrentDifficulty = source.CurrentDifficulty,
            BlockHeight = source.BlockHeight,
            LastShareTime = source.LastShareTime,
            ActiveThreads = source.ActiveThreads,
            BlocksFound = source.BlocksFound,
            AverageBlockTime = source.AverageBlockTime,
            MiningMode = source.MiningMode,
            IsMining = source.IsMining,
            GpuHashRateHps = source.GpuHashRateHps,
            CpuHashRateHps = source.CpuHashRateHps,
            ConnectionStatus = source.ConnectionStatus,
            NetworkHashRateHps = source.NetworkHashRateHps
        };
    }

    public void Dispose()
    {
        // Stop mining workers synchronously (we're shutting down, no async possible).
        _isRunning = false;

        _gpuMoneroWorker?.Dispose();
        _gpuMoneroWorker = null;

        lock (_workersLock)
        {
            foreach (var w in _moneroWorkers)
            {
                try { w.Dispose(); } catch { /* best-effort */ }
            }
            _moneroWorkers.Clear();
        }

        _gpuEngine?.Dispose();
        _gpuEngine = null;

        // Disposing RandomX engine AFTER all workers are stopped —
        // workers hold references to the engine's native VMs.
        _randomXEngine?.Dispose();
        _randomXEngine = null;

        _resourceMonitor?.Dispose();
        _moneroPoolClient = null;
        _moneroDaemonManager?.Dispose();
        _moneroDaemonManager = null;
    }
}