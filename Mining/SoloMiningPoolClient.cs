using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MoneroMining.Models;

namespace MoneroMining.Mining;

/// <summary>
/// Pool client for solo mining that connects to a Monero daemon (monerod) via JSON-RPC.
/// Fetches real block templates via get_block_template and submits found blocks via submit_block.
/// This replaces NoOpPoolClient for actual solo mining.
/// </summary>
public class SoloMiningPoolClient : IPoolClient
{
    private readonly DaemonConfig _daemonConfig;
    private readonly MiningConfig _miningConfig;
    private readonly ILogger _logger;
    private readonly HttpClient _httpClient;
    private readonly DateTime _startTime = DateTime.UtcNow;
    private readonly SemaphoreSlim _submitSemaphore = new(4, 4);
    // Track consecutive "Core is busy" errors for exponential backoff
    private int _consecutiveBusyCount;
    private DateTime _lastBusyTime = DateTime.MinValue;

    private CancellationTokenSource? _cts;
    private PoolWork? _currentWork;
    private long _sharesSubmitted;
    private long _blocksFound;
    private string? _lastBlockHash;
    private readonly object _workLock = new();

    // Rate-limit the "no block template" debug message to avoid log flooding
    private DateTime _lastNoBlockTemplateLogTime = DateTime.MinValue;
    private static readonly TimeSpan NoBlockTemplateLogInterval = TimeSpan.FromSeconds(5);

    // Rate-limit the "daemon connection saturated" message
    private DateTime _lastSaturatedLogTime = DateTime.MinValue;
    private static readonly TimeSpan SaturatedLogInterval = TimeSpan.FromSeconds(5);

    // When disconnecting, immediately reject all new share submissions
    private volatile bool _isDisconnecting;

    public bool IsConnected { get; private set; }
    public event EventHandler<PoolWork>? WorkReceived;

    /// <summary>Number of shares that met the target difficulty.</summary>
    public long SharesSubmitted => Interlocked.Read(ref _sharesSubmitted);

    /// <summary>Number of actual blocks successfully found and submitted.</summary>
    public long BlocksFound => Interlocked.Read(ref _blocksFound);

    /// <summary>The time mining started.</summary>
    public DateTime StartTime => _startTime;

    /// <summary>The daemon configuration being used.</summary>
    public DaemonConfig DaemonConfig => _daemonConfig;

    /// <summary>Last block hash returned by the daemon (for status display).</summary>
    public string? LastBlockHash => _lastBlockHash;

    public SoloMiningPoolClient(DaemonConfig daemonConfig, MiningConfig miningConfig, ILogger logger)
    {
        _daemonConfig = daemonConfig;
        _miningConfig = miningConfig;
        _logger = logger;

        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(_daemonConfig.TimeoutSeconds),
            BaseAddress = new Uri(_daemonConfig.JsonRpcUrl)
        };
        _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");

        // Set up daemon RPC authentication if configured
        if (!string.IsNullOrWhiteSpace(daemonConfig.RpcUsername))
        {
            var byteArray = Encoding.ASCII.GetBytes(
                $"{daemonConfig.RpcUsername}:{daemonConfig.RpcPassword ?? ""}");
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(byteArray));
        }
    }

    public async Task ConnectAsync()
    {
        if (IsConnected)
        {
            _logger.LogWarning("Already connected to daemon for solo mining.");
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        // Verify daemon is reachable
        try
        {
            var infoResult = await CallDaemonRpcAsync("get_info", new { }, _cts.Token);

            if (!infoResult.HasValue)
            {
                throw new Exception("Failed to communicate with daemon. Check that monerod is running with --rpc-bind-port.");
            }

            string? daemonVersion = null;
            int netHeight = 0;

            var info = infoResult.Value;
            if (info.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Object)
            {
                if (resultEl.TryGetProperty("version", out var verEl))
                    daemonVersion = verEl.GetString();
                if (resultEl.TryGetProperty("height", out var heightEl) && heightEl.TryGetInt32(out var h))
                    netHeight = h;
                if (resultEl.TryGetProperty("offline", out var offlineEl) && offlineEl.GetBoolean())
                    _logger.LogWarning("WARNING: Daemon reports it is OFFLINE (not synced). Mining will not produce valid blocks until synced.");
                if (resultEl.TryGetProperty("mainnet", out var mainnetEl) && !mainnetEl.GetBoolean())
                    _logger.LogWarning("WARNING: Daemon is NOT on mainnet. This is a testnet/stagenet node.");
            }

            IsConnected = true;
            _logger.LogInfo(
                $"Connected to Monero daemon at {_daemonConfig.BaseUrl}" +
                (daemonVersion != null ? $" (v{daemonVersion})" : "") +
                (netHeight > 0 ? $", network height: {netHeight:N0}" : ""));

            // Start the work refresh loop (fire-and-forget with error handling)
            _ = RefreshWorkLoopAsync(_cts.Token).ContinueWith(t =>
            {
                if (t.IsFaulted) _logger.LogError($"Block template refresh loop failed: {t.Exception?.InnerException?.Message}");
            }, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(
                $"Failed to connect to daemon at {_daemonConfig.BaseUrl}: {ex.Message}\n" +
                $"Make sure monerod is running with: --rpc-bind-port {_daemonConfig.Port} --rpc-bind-ip 127.0.0.1");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to connect to daemon: {ex.Message}");
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        _isDisconnecting = true;
        _cts?.Cancel();
        IsConnected = false;
        _httpClient.Dispose();
        _cts?.Dispose();
        _cts = null;
        _logger.LogInfo($"Solo mining stopped. Shares: {SharesSubmitted:N0}, Blocks found: {BlocksFound}");
    }

    public async Task SubmitShareAsync(byte[] nonce, uint difficulty)
    {
        // Immediately bail if we're shutting down — don't touch a disposed HttpClient
        if (_isDisconnecting)
            return;

        PoolWork? work;
        lock (_workLock)
        {
            work = _currentWork;
        }

        if (work == null || string.IsNullOrEmpty(work.Blob))
        {
            // Rate-limit this log message: workers can produce thousands of "shares" per second
            // when mining random data with no block template, flooding the log output.
            var now = DateTime.UtcNow;
            if (now - _lastNoBlockTemplateLogTime >= NoBlockTemplateLogInterval)
            {
                _lastNoBlockTemplateLogTime = now;
                _logger.LogDebug($"Share found but no block template available — nonce: {Convert.ToHexString(nonce).ToLower()} (suppressing repeats for {NoBlockTemplateLogInterval.TotalSeconds:F0}s)");
            }
            return;
        }

        // Convert the found nonce (4 bytes) into hex for the daemon submit_block call
        string nonceHex = Convert.ToHexString(nonce).ToLower();

        // The nonce is embedded at NonceOffset (39) in the block header blob.
        // We need to reconstruct the modified blob with our nonce.
        try
        {
            byte[] blobBytes = Convert.FromHexString(work.Blob);
            if (nonce.Length >= 4)
            {
                // Copy the 4-byte nonce into the blob at the nonce offset
                Array.Copy(nonce, 0, blobBytes, work.NonceOffset, 4);
            }

            string finalBlobHex = Convert.ToHexString(blobBytes).ToLower();

            // Throttle daemon RPC calls to prevent socket/port exhaustion.
            // If all 4 semaphore slots are taken, skip this submission — the share is
            // already stale by the time we could queue it.
            if (!await _submitSemaphore.WaitAsync(0))
            {
                var now = DateTime.UtcNow;
                if (now - _lastSaturatedLogTime >= SaturatedLogInterval)
                {
                    _lastSaturatedLogTime = now;
                    _logger.LogDebug($"Daemon connection saturated — shares being skipped. Nonce sample: {nonceHex} (suppressing repeats for {SaturatedLogInterval.TotalSeconds:F0}s)");
                }
                return;
            }
            try
            {
                Interlocked.Increment(ref _sharesSubmitted);
                var result = await CallDaemonRpcAsync("submit_block", new[] { finalBlobHex }, _cts?.Token ?? CancellationToken.None);

                if (!result.HasValue)
                {
                    _logger.LogDebug($"Submit share (block) failed — daemon unreachable — nonce: {nonceHex}");
                    return;
                }

                var el = result.Value;
                if (el.TryGetProperty("result", out var submitResultEl))
                {
                    if (submitResultEl.TryGetProperty("status", out var statusEl))
                    {
                        string status = statusEl.GetString() ?? "UNKNOWN";
                        if (status == "OK")
                        {
                            Interlocked.Increment(ref _blocksFound);
                            _logger.LogInfo(
                                $"🎉 BLOCK FOUND! Submitted successfully. Nonce: {nonceHex}, " +
                                $"Height: {work.BlockHeight}, Tx count: {work.Extra ?? "N/A"}. " +
                                $"Total blocks found: {BlocksFound}");
                        }
                        else
                        {
                            _logger.LogDebug(
                                $"Block rejected by daemon (status: {status}). " +
                                $"Nonce: {nonceHex}, Height: {work.BlockHeight}");
                        }
                    }
                    else
                    {
                        _logger.LogDebug(
                            $"Block submitted, no explicit status — Nonce: {nonceHex}, Height: {work.BlockHeight}");
                    }
                }
                else if (el.TryGetProperty("error", out var errorEl))
                {
                    string errMsg = errorEl.TryGetProperty("message", out var msgEl)
                        ? msgEl.GetString() ?? "unknown error"
                        : "unknown error";
                    _logger.LogDebug(
                        $"Daemon rejected block submission: {errMsg}. Nonce: {nonceHex}, Height: {work.BlockHeight}");
                }
            }
            finally
            {
                _submitSemaphore.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error submitting block to daemon: {ex.Message}");
        }
    }

    /// <summary>
    /// Background loop that periodically refreshes the block template from the daemon.
    /// Normally runs every 5 seconds, but applies exponential backoff when the
    /// daemon reports "Core is busy" (syncing).
    /// </summary>
    private async Task RefreshWorkLoopAsync(CancellationToken ct)
    {
        const int RefreshIntervalMs = 5000;

        try
        {
            while (!ct.IsCancellationRequested && IsConnected)
            {
                try
                {
                    await RefreshBlockTemplateAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Failed to refresh block template: {ex.Message}");
                }

                // Determine delay: if we recently got "Core is busy", apply backoff
                int busyCount = _consecutiveBusyCount;
                int delayMs = RefreshIntervalMs;
                if (busyCount > 0 && (DateTime.UtcNow - _lastBusyTime).TotalSeconds < 10)
                {
                    double backoffSec = Math.Min(Math.Pow(2, Math.Min(busyCount, 6)), 120);
                    delayMs = (int)(backoffSec * 1000);
                }

                try
                {
                    await Task.Delay(delayMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    /// <summary>
    /// Calls monerod's get_block_template to fetch the current block to mine.
    /// This is the standard Monero daemon RPC method for solo miners.
    /// </summary>
    private async Task RefreshBlockTemplateAsync(CancellationToken ct)
    {
        string walletAddr = _miningConfig.WalletAddress?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(walletAddr))
        {
            walletAddr = "44AFFq5kSiGBoZ4NMDwYtD18pQJvQHG1uGYTh2bRxLGbkQXWAEJkGZKEJ56sXWSRJ8fzJATBfXR1Bh2q7QfUkMbpGC5M48x";
            _logger.LogWarning("No wallet address configured for solo mining. Using a placeholder. No rewards will be received.");
        }

        var request = new
        {
            wallet_address = walletAddr,
            reserve_size = 17u
        };

        var result = await CallDaemonRpcAsync("get_block_template", request, ct);

        if (!result.HasValue)
        {
            _logger.LogWarning("Daemon returned null response for get_block_template.");
            return;
        }

        var templateResponse = result.Value;
        if (templateResponse.TryGetProperty("error", out var errorEl))
        {
            string errMsg = errorEl.TryGetProperty("message", out var msgEl)
                ? msgEl.GetString() ?? "unknown error"
                : "unknown error";

            // "Core is busy" means the daemon is still syncing. Use exponential backoff
            // so we don't hammer the daemon every 5 seconds while it syncs.
            if (errMsg.Contains("Core is busy", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _consecutiveBusyCount);
                _lastBusyTime = DateTime.UtcNow;
                int busyCount = _consecutiveBusyCount;
                double delaySec = Math.Min(Math.Pow(2, Math.Min(busyCount, 6)), 120);
                // Only log the first occurrence and every 4th thereafter to avoid log spam
                if (busyCount == 1 || busyCount % 4 == 0)
                {
                    _logger.LogWarning(
                        $"Daemon is syncing (\"Core is busy\" ×{busyCount}). " +
                        $"Backing off {delaySec:F0}s before next block template request.");
                }
                return;
            }
            else
            {
                // Not "Core is busy" — reset the consecutive counter
                Interlocked.Exchange(ref _consecutiveBusyCount, 0);
                _logger.LogWarning($"Daemon get_block_template error: {errMsg}");
            }
            return;
        }

        // Successful response — reset busy counter
        Interlocked.Exchange(ref _consecutiveBusyCount, 0);

        if (!templateResponse.TryGetProperty("result", out var templateEl) || templateEl.ValueKind != JsonValueKind.Object)
        {
            _logger.LogWarning("Daemon get_block_template: no 'result' object in response.");
            return;
        }

        // Parse the block template response
        string? blobHex = null;
        string? seedHash = null;
        ulong difficulty = 1;
        ulong height = 0;
        string? prevHash = null;
        int txCount = 0;

        if (templateEl.TryGetProperty("blocktemplate_blob", out var blobEl) ||
            templateEl.TryGetProperty("blockhashing_blob", out blobEl))
        {
            blobHex = blobEl.GetString();
        }

        if (templateEl.TryGetProperty("seed_hash", out var seedEl))
        {
            seedHash = seedEl.GetString();
        }
        else if (templateEl.TryGetProperty("seed_height", out var _))
        {
            _logger.LogDebug("Daemon used seed_height instead of seed_hash. Seed hash may be needed for RandomX.");
        }

        if (templateEl.TryGetProperty("difficulty", out var diffEl))
        {
            if (diffEl.ValueKind == JsonValueKind.Number)
                difficulty = diffEl.GetUInt64();
            else if (diffEl.ValueKind == JsonValueKind.String)
                ulong.TryParse(diffEl.GetString(), out difficulty);
        }
        else if (templateEl.TryGetProperty("target_difficulty", out var tdiffEl))
        {
            if (tdiffEl.ValueKind == JsonValueKind.Number)
                difficulty = tdiffEl.GetUInt64();
        }

        if (templateEl.TryGetProperty("height", out var heightEl))
        {
            if (heightEl.ValueKind == JsonValueKind.Number)
                height = heightEl.GetUInt64();
            else if (heightEl.ValueKind == JsonValueKind.String)
                ulong.TryParse(heightEl.GetString(), out height);
        }

        if (templateEl.TryGetProperty("prev_hash", out var prevHashEl))
            prevHash = prevHashEl.GetString();

        if (templateEl.TryGetProperty("num_txes", out var txCountEl) ||
            templateEl.TryGetProperty("transaction_count", out txCountEl))
        {
            txCount = txCountEl.ValueKind == JsonValueKind.Number ? txCountEl.GetInt32() : 0;
        }

        if (string.IsNullOrWhiteSpace(blobHex))
        {
            _logger.LogWarning("Daemon returned block template without a valid blob.");
            return;
        }

        _lastBlockHash = prevHash;

        var work = new PoolWork
        {
            JobId = $"{height}-{Guid.NewGuid():N}"[..16],
            Blob = blobHex,
            TargetDifficulty = difficulty,
            BlockHeight = height,
            SeedHash = seedHash,
            NonceOffset = 39,
            Extra = txCount.ToString()
        };

        lock (_workLock)
        {
            _currentWork = work;
        }

        WorkReceived?.Invoke(this, work);

        _logger.LogInfo(
            $"New block template: height={height:N0}, diff={difficulty:N0}, " +
            $"txs={txCount}, prev_hash={(prevHash?.Length > 16 ? prevHash[..16] : prevHash ?? "N/A")}...");
    }

    /// <summary>
    /// Makes a JSON-RPC 2.0 call to the Monero daemon.
    /// </summary>
    private async Task<JsonElement?> CallDaemonRpcAsync(
        string method, object parameters, CancellationToken ct)
    {
        try
        {
            var rpcPayload = new
            {
                jsonrpc = "2.0",
                id = "1",
                method = method,
                @params = parameters
            };

            var json = JsonSerializer.Serialize(rpcPayload);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = await _httpClient.PostAsync("", content, ct);
            response.EnsureSuccessStatusCode();

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(responseBody);
            return doc.RootElement.Clone();
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning($"Daemon RPC call '{method}' timed out.");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning($"Daemon RPC call '{method}' failed (HTTP): {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Daemon RPC '{method}' error: {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _submitSemaphore.Dispose();
        _httpClient.Dispose();
        _cts?.Dispose();
        _cts = null;
        IsConnected = false;
    }
}