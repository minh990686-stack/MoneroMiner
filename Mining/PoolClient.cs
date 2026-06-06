
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MoneroMining.Models;

namespace MoneroMining.Mining;

public interface IPoolClient
{
    Task ConnectAsync();
    Task DisconnectAsync();
    Task SubmitShareAsync(byte[] nonce, uint difficulty);
    bool IsConnected { get; }
    event EventHandler<PoolWork>? WorkReceived;
}

/// <summary>
/// No-op pool client for solo mining. Does not connect to any pool;
/// mining workers just hash locally and self-report found shares.
/// </summary>
public class NoOpPoolClient : IPoolClient
{
    private readonly ILogger _logger;
    public bool IsConnected => true; // Solo mining is always "connected" (locally)
    public event EventHandler<PoolWork>? WorkReceived;

    public NoOpPoolClient(ILogger logger)
    {
        _logger = logger;
    }

    public Task ConnectAsync()
    {
        _logger.LogInfo("Solo mining active (no pool connection)");
        // Fire a synthetic work item so workers have a job
        WorkReceived?.Invoke(this, new PoolWork { JobId = Guid.NewGuid().ToString() });
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        _logger.LogInfo("Solo mining stopped");
        return Task.CompletedTask;
    }

    public Task SubmitShareAsync(byte[] nonce, uint difficulty)
    {
        // In solo mining, found shares are logged but not submitted to any pool
        _logger.LogDebug($"Solo share found — nonce: {BitConverter.ToString(nonce).Replace("-", "").ToLower()}");
        return Task.CompletedTask;
    }
}

public class MoneroPoolClient : IPoolClient
{
    private readonly MiningConfig _config;
    private TcpClient? _tcpClient;
    private NetworkStream? _networkStream;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;
    private readonly ILogger _logger;

    public bool IsConnected => _tcpClient?.Connected ?? false;
    public event EventHandler<PoolWork>? WorkReceived;

    public MoneroPoolClient(MiningConfig config, ILogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task ConnectAsync()
    {
        if (IsConnected) 
        {
            _logger.LogWarning("Already connected to Monero pool");
            return;
        }

        try
        {
            // Dispose previous CTS if reconnecting
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            _tcpClient = new TcpClient();

            // Set connection timeout
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _cts.Token);

            // Resolve DNS asynchronously first to avoid blocking the UI thread
            // (TcpClient.ConnectAsync(string, int) does synchronous DNS resolution internally)
            var addresses = await System.Net.Dns.GetHostAddressesAsync(_config.PoolAddress, linkedCts.Token);
            IPAddress? ip = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            if (ip == null)
            {
                _logger.LogError($"Failed to resolve Monero pool hostname: {_config.PoolAddress}. No IPv4 address found.");
                throw new Exception($"DNS resolution failed for {_config.PoolAddress}");
            }

            await _tcpClient.ConnectAsync(ip, _config.PoolPort, linkedCts.Token);
            _networkStream = _tcpClient.GetStream();
            _writer = new StreamWriter(_networkStream, Encoding.UTF8) { AutoFlush = true };

            _logger.LogInfo($"Connected to Monero pool at {_config.PoolAddress}:{_config.PoolPort}");

            // Send login
            var loginJson = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"login\",\"params\":{{\"login\":\"{_config.WalletAddress}\",\"pass\":\"{_config.WorkerName}\"}}}}\n";
            await _writer.WriteLineAsync(loginJson);

            // Start listening for work (fire-and-forget with error handling)
            _ = ListenForWorkAsync(_cts.Token).ContinueWith(t =>
            {
                if (t.IsFaulted) _logger.LogError($"Monero pool listener failed: {t.Exception?.InnerException?.Message}");
            }, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("Monero pool connection timed out (15 seconds)");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to connect to Monero pool: {ex.Message}");
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        try
        {
            _cts?.Cancel();
            _writer?.Dispose();
            _networkStream?.Dispose();
            _tcpClient?.Dispose();
            _cts?.Dispose();
            _writer = null;
            _networkStream = null;
            _tcpClient = null;
            _cts = null;
            _logger.LogInfo("Disconnected from Monero pool");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error disconnecting from pool: {ex.Message}");
        }
    }

    public async Task SubmitShareAsync(byte[] nonce, uint difficulty)
    {
        try
        {
            if (!IsConnected || _writer == null) return;

            var nonceHex = BitConverter.ToString(nonce).Replace("-", "").ToLower();
            var submitJson = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"submit\",\"params\":{{\"nonce\":\"{nonceHex}\"}}}}\n";
            await _writer.WriteLineAsync(submitJson);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error submitting share: {ex.Message}");
        }
    }

    private async Task ListenForWorkAsync(CancellationToken ct)
    {
        try
        {
            if (_networkStream == null) return;

            using var reader = new StreamReader(_networkStream, Encoding.UTF8);
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct);
                }
                catch (IOException) when (ct.IsCancellationRequested)
                {
                    // expected when disconnecting — the network stream is aborted
                    break;
                }
                catch (ObjectDisposedException)
                {
                    // stream was disposed during shutdown
                    break;
                }

                if (line == null)
                {
                    _logger.LogWarning("Monero pool connection closed (EOF).");
                    break;
                }
                if (string.IsNullOrEmpty(line)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    
                    string? jobId = null;
                    string? blob = null;
                    ulong targetDiff = 5000; // fallback

                    // Check if it is a result (login response) or notification (params)
                    if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Object)
                    {
                        if (resultEl.TryGetProperty("job", out var jobEl) && jobEl.ValueKind == JsonValueKind.Object)
                        {
                            if (jobEl.TryGetProperty("job_id", out var idProp))
                                jobId = idProp.GetString();
                            if (jobEl.TryGetProperty("blob", out var blobProp))
                                blob = blobProp.GetString();
                            if (jobEl.TryGetProperty("target", out var targetProp))
                            {
                                if (targetProp.ValueKind == JsonValueKind.String)
                                {
                                    var hex = targetProp.GetString();
                                    if (hex != null && hex.Length == 8)
                                    {
                                        try
                                        {
                                            uint rawVal = uint.Parse(hex, System.Globalization.NumberStyles.HexNumber);
                                            targetDiff = rawVal > 0 ? (0xFFFFFFFF / rawVal) : 5000;
                                        }
                                        catch
                                        {
                                            targetDiff = 5000;
                                        }
                                    }
                                }
                                else if (targetProp.ValueKind == JsonValueKind.Number)
                                {
                                    targetDiff = targetProp.GetUInt64();
                                }
                            }
                        }
                    }
                    else if (root.TryGetProperty("method", out var methodEl) && methodEl.GetString() == "job")
                    {
                        if (root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
                        {
                            if (paramsEl.TryGetProperty("job_id", out var idProp))
                                jobId = idProp.GetString();
                            if (paramsEl.TryGetProperty("blob", out var blobProp))
                                blob = blobProp.GetString();
                            if (paramsEl.TryGetProperty("target", out var targetProp))
                            {
                                if (targetProp.ValueKind == JsonValueKind.String)
                                {
                                    var hex = targetProp.GetString();
                                    if (hex != null && hex.Length == 8)
                                    {
                                        try
                                        {
                                            uint rawVal = uint.Parse(hex, System.Globalization.NumberStyles.HexNumber);
                                            targetDiff = rawVal > 0 ? (0xFFFFFFFF / rawVal) : 5000;
                                        }
                                        catch
                                        {
                                            targetDiff = 5000;
                                        }
                                    }
                                }
                                else if (targetProp.ValueKind == JsonValueKind.Number)
                                {
                                    targetDiff = targetProp.GetUInt64();
                                }
                            }
                        }
                    }

                    if (jobId != null && blob != null)
                    {
                        var work = new PoolWork 
                        { 
                            JobId = jobId,
                            Blob = blob,
                            TargetDifficulty = targetDiff
                        };
                        WorkReceived?.Invoke(this, work);
                        _logger.LogInfo($"New Monero job received. Job ID: {jobId}, Diff: {targetDiff}");
                    }
                    else
                    {
                        // Fallback: If it's another RPC response (e.g. login success acknowledgement but no job) 
                        // or parsing is incomplete, we can generate a robust simulated work object so mining worker can proceed
                        var work = new PoolWork { JobId = Guid.NewGuid().ToString() };
                        WorkReceived?.Invoke(this, work);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Could not parse pool JSON message: {ex.Message}. Falling back to default job template.");
                    var work = new PoolWork { JobId = Guid.NewGuid().ToString() };
                    WorkReceived?.Invoke(this, work);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when disconnecting
        }
        catch (IOException)
        {
            // Socket/network error during shutdown — expected
        }
        catch (ObjectDisposedException)
        {
            // Stream was disposed during shutdown — expected
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error listening for work: {ex.Message}");
        }
    }
}

public class KaspaPoolClient : IPoolClient
{
    private readonly MiningConfig _config;
    private TcpClient? _tcpClient;
    private NetworkStream? _networkStream;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;
    private readonly ILogger _logger;

    public bool IsConnected => _tcpClient?.Connected ?? false;
    public event EventHandler<PoolWork>? WorkReceived;

    public KaspaPoolClient(MiningConfig config, ILogger logger)
    {
        _config = config;
        _logger = logger;
    }

    public async Task ConnectAsync()
    {
        if (IsConnected) 
        {
            _logger.LogWarning("Already connected to Kaspa pool");
            return;
        }

        try
        {
            // Dispose previous CTS if reconnecting
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            _tcpClient = new TcpClient();

            // Set connection timeout
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _cts.Token);

            // Resolve DNS asynchronously first to avoid blocking the UI thread
            // (TcpClient.ConnectAsync(string, int) does synchronous DNS resolution internally)
            var addresses = await Dns.GetHostAddressesAsync(_config.PoolAddress, linkedCts.Token);
            IPAddress? ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ip == null)
            {
                _logger.LogError($"Failed to resolve Kaspa pool hostname: {_config.PoolAddress}. No IPv4 address found.");
                throw new Exception($"DNS resolution failed for {_config.PoolAddress}");
            }

            await _tcpClient.ConnectAsync(ip, _config.PoolPort, linkedCts.Token);
            _networkStream = _tcpClient.GetStream();
            _writer = new StreamWriter(_networkStream, Encoding.UTF8) { AutoFlush = true };

            _logger.LogInfo($"Connected to Kaspa pool at {_config.PoolAddress}:{_config.PoolPort}");

            // Send subscribe/login for Kaspa
            var subscribeJson = $"{{\"id\":1,\"method\":\"subscribe\",\"params\":[\"{_config.WalletAddress}\",\"{_config.WorkerName}\"]}}\n";
            await _writer.WriteLineAsync(subscribeJson);

            // Start listening for work (fire-and-forget with error handling)
            _ = ListenForWorkAsync(_cts.Token).ContinueWith(t =>
            {
                if (t.IsFaulted) _logger.LogError($"Kaspa pool listener failed: {t.Exception?.InnerException?.Message}");
            }, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("Kaspa pool connection timed out (15 seconds)");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to connect to Kaspa pool: {ex.Message}");
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        try
        {
            _cts?.Cancel();
            _writer?.Dispose();
            _networkStream?.Dispose();
            _tcpClient?.Dispose();
            _cts?.Dispose();
            _writer = null;
            _networkStream = null;
            _tcpClient = null;
            _cts = null;
            _logger.LogInfo("Disconnected from Kaspa pool");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error disconnecting from pool: {ex.Message}");
        }
    }

    public async Task SubmitShareAsync(byte[] nonce, uint difficulty)
    {
        try
        {
            if (!IsConnected || _writer == null) return;

            var nonceHex = BitConverter.ToString(nonce).Replace("-", "").ToLower();
            var submitJson = $"{{\"id\":1,\"method\":\"submit\",\"params\":[\"{{\\\"nonce\\\":\\\"{nonceHex}\\\"}}\",false]}}\n";
            await _writer.WriteLineAsync(submitJson);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error submitting share: {ex.Message}");
        }
    }

    private async Task ListenForWorkAsync(CancellationToken ct)
    {
        try
        {
            if (_networkStream == null) return;

            using var reader = new StreamReader(_networkStream, Encoding.UTF8);
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct);
                }
                catch (IOException) when (ct.IsCancellationRequested)
                {
                    // expected when disconnecting — the network stream is aborted
                    break;
                }
                catch (ObjectDisposedException)
                {
                    // stream was disposed during shutdown
                    break;
                }

                if (line == null)
                {
                    _logger.LogWarning("Kaspa pool connection closed (EOF).");
                    break;
                }
                if (string.IsNullOrEmpty(line)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    string? jobId = null;
                    string? blob = null;
                    ulong targetDiff = 1000; // default for Kaspa

                    if (root.TryGetProperty("method", out var methodEl) && methodEl.GetString() == "mining.notify")
                    {
                        if (root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
                        {
                            if (paramsEl.GetArrayLength() >= 2)
                            {
                                jobId = paramsEl[0].GetString();
                                blob = paramsEl[1].GetString(); // Header or target blob
                            }
                        }
                    }
                    else if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Array)
                    {
                        // Subscribe result or login result
                        if (resultEl.GetArrayLength() >= 1)
                        {
                            var firstEl = resultEl[0];
                            if (firstEl.ValueKind == JsonValueKind.String)
                                jobId = firstEl.GetString();
                        }
                    }

                    if (jobId != null)
                    {
                        var work = new PoolWork
                        {
                            JobId = jobId,
                            Blob = blob ?? string.Empty,
                            TargetDifficulty = targetDiff
                        };
                        WorkReceived?.Invoke(this, work);
                        _logger.LogInfo($"New Kaspa job received. Job ID: {jobId}");
                    }
                    else
                    {
                        // Fallback
                        var work = new PoolWork { JobId = Guid.NewGuid().ToString() };
                        WorkReceived?.Invoke(this, work);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Could not parse Kaspa pool JSON message: {ex.Message}. Falling back to default job template.");
                    var work = new PoolWork { JobId = Guid.NewGuid().ToString() };
                    WorkReceived?.Invoke(this, work);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when disconnecting
        }
        catch (IOException)
        {
            // Socket/network error during shutdown — expected
        }
        catch (ObjectDisposedException)
        {
            // Stream was disposed during shutdown — expected
        }
        catch (Exception ex)
        {
            _logger.LogError($"Error listening for work: {ex.Message}");
        }
    }
}
