using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using MoneroMining.Models;

namespace MoneroMining.Mining;

/// <summary>
/// Manages the lifecycle of a local Monero (monerod) or Kaspa (kaspad) daemon process.
/// The daemon is started automatically when solo mining begins and terminated when mining stops.
/// </summary>
public class DaemonProcessManager : IDisposable
{
    private readonly DaemonConfig _daemonConfig;
    private readonly string _coinName;
    private readonly ILogger _logger;

    private Process? _daemonProcess;
    private bool _startedByUs;
    private bool _disposed;

    /// <summary>Whether the daemon was started by this manager (not already running).</summary>
    public bool StartedByUs => _startedByUs;

    public DaemonProcessManager(DaemonConfig daemonConfig, string coinName, ILogger logger)
    {
        _daemonConfig = daemonConfig;
        _coinName = coinName;
        _logger = logger;
    }

    /// <summary>
    /// Starts the daemon process if AutoStartDaemon is enabled and a DaemonExecutablePath is configured.
    /// Returns true if the daemon was started (or was already running), false on failure.
    /// </summary>
    public async Task<bool> StartDaemonIfNeededAsync(CancellationToken ct = default)
    {
        // First check if a daemon is already listening on the configured RPC port.
        // This prevents launching a second daemon that would collide with an existing one
        // (e.g., one started manually via the "Launch Daemon" button).
        if (await IsDaemonAlreadyRunningAsync())
        {
            _logger.LogInfo($"[{_coinName}] Daemon is already running on {_daemonConfig.Address}:{_daemonConfig.Port}. Reusing existing instance.");
            _startedByUs = false; // We didn't start it, so we won't stop it
            return true;
        }

        if (!_daemonConfig.AutoStartDaemon || string.IsNullOrWhiteSpace(_daemonConfig.DaemonExecutablePath))
        {
            _logger.LogDebug($"[{_coinName}] Daemon auto-start not configured. Skipping.");
            return true; // Not an error — user chose not to auto-start
        }

        string exePath = _daemonConfig.DaemonExecutablePath.Trim();

        if (!File.Exists(exePath))
        {
            _logger.LogError(
                $"[{_coinName}] Daemon executable not found at: {exePath}\n" +
                "Please verify the path to monerod.exe / kaspad.exe and try again.");
            return false;
        }

        _logger.LogInfo($"[{_coinName}] Starting local daemon: {exePath}");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? ""
            };

            // Pass RPC bind arguments so the daemon listens on the configured address and port
            psi.ArgumentList.Add("--rpc-bind-ip");
            psi.ArgumentList.Add(_daemonConfig.Address);
            psi.ArgumentList.Add("--rpc-bind-port");
            psi.ArgumentList.Add(_daemonConfig.Port.ToString());

            // Explicit P2P port to avoid conflicts and the fatal "set to required" crash
            psi.ArgumentList.Add("--p2p-bind-ip");
            psi.ArgumentList.Add("0.0.0.0");
            psi.ArgumentList.Add("--p2p-bind-port");
            psi.ArgumentList.Add(_daemonConfig.P2pPort.ToString());

            // Prevent fatal crash when binding fails (e.g., port already in use)
            psi.ArgumentList.Add("--confirm-external-bind");

            // If RPC login is configured, pass it along
            if (!string.IsNullOrWhiteSpace(_daemonConfig.RpcUsername))
            {
                psi.ArgumentList.Add("--rpc-login");
                psi.ArgumentList.Add($"{_daemonConfig.RpcUsername}:{_daemonConfig.RpcPassword ?? ""}");
            }

            // If a blockchain data directory is configured, point the daemon at it
            if (!string.IsNullOrWhiteSpace(_daemonConfig.DataDirectory))
            {
                var dataDir = _daemonConfig.DataDirectory.Trim();
                if (Directory.Exists(dataDir))
                {
                    psi.ArgumentList.Add("--data-dir");
                    psi.ArgumentList.Add(dataDir);
                    _logger.LogInfo($"[{_coinName}] Using blockchain data directory: {dataDir}");
                }
                else
                {
                    _logger.LogWarning(
                        $"[{_coinName}] Configured data directory does not exist: {dataDir}. " +
                        "The daemon will use its default data location.");
                }
            }

            // Suppress interactive prompts
            psi.ArgumentList.Add("--non-interactive");

            _daemonProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };

            _daemonProcess.Exited += (s, e) =>
            {
                _logger.LogWarning($"[{_coinName}] Daemon process exited unexpectedly (code: {_daemonProcess?.ExitCode}).");
            };

            if (!_daemonProcess.Start())
            {
                _logger.LogError($"[{_coinName}] Failed to start daemon process at {exePath}.");
                return false;
            }

            _startedByUs = true;
            _logger.LogInfo($"[{_coinName}] Daemon process started (PID: {_daemonProcess.Id}). Waiting for RPC to be ready...");

            // Wait up to 120 seconds for the daemon to be ready to accept RPC calls
            const int MaxWaitMs = 120_000;
            const int PollIntervalMs = 2000;
            var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(MaxWaitMs);

            using var timeoutCts = new CancellationTokenSource(MaxWaitMs);
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                while (!linkedCts.Token.IsCancellationRequested)
                {
                    // Check if the process died
                    if (_daemonProcess.HasExited)
                    {
                        _logger.LogError(
                            $"[{_coinName}] Daemon process exited prematurely (code: {_daemonProcess.ExitCode}). " +
                            "Check daemon logs for errors.");
                        return false;
                    }

                    // Try a quick TCP connection to see if RPC is listening
                    try
                    {
                        using var client = new System.Net.Sockets.TcpClient();
                        var connectTask = client.ConnectAsync(_daemonConfig.Address, _daemonConfig.Port);
                        if (await Task.WhenAny(connectTask, Task.Delay(PollIntervalMs, linkedCts.Token)) == connectTask)
                        {
#pragma warning disable CA1416
                            if (client.Connected)
#pragma warning restore CA1416
                            {
                                _logger.LogInfo($"[{_coinName}] Daemon RPC is ready on {_daemonConfig.Address}:{_daemonConfig.Port}.");
                                return true;
                            }
                        }
                    }
                    catch
                    {
                        // RPC not ready yet — wait and retry
                    }

                    int remainingMs = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remainingMs <= 0)
                        break;

                    await Task.Delay(PollIntervalMs, linkedCts.Token);
                }

                _logger.LogError(
                    $"[{_coinName}] Timed out waiting for daemon RPC on {_daemonConfig.Address}:{_daemonConfig.Port}. " +
                    "The daemon may still be syncing or failed to bind. Check daemon output.");
                return false;
            }
            catch (OperationCanceledException)
            {
                _logger.LogError($"[{_coinName}] Timed out waiting for daemon to start.");
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"[{_coinName}] Error starting daemon: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Stops the daemon process if it was started by this manager.
    /// Does nothing if the daemon was already running before mining started.
    /// </summary>
    public void StopDaemonIfNeeded()
    {
        if (!_startedByUs || _daemonProcess == null)
            return;

        try
        {
            if (!_daemonProcess.HasExited)
            {
                _logger.LogInfo($"[{_coinName}] Stopping daemon process (PID: {_daemonProcess.Id})...");
                // Gracefully ask the daemon to exit (monerod saves state on SIGTERM / close)
                if (!_daemonProcess.CloseMainWindow())
                {
                    // If it doesn't have a window (likely, with CreateNoWindow), send graceful exit
                    // On Windows, Close() sends Ctrl+C; Kill() is forceful
                }

                // Give the daemon a few seconds to shut down gracefully
                if (!_daemonProcess.WaitForExit(15000))
                {
                    _logger.LogWarning($"[{_coinName}] Daemon did not exit gracefully. Terminating.");
                    _daemonProcess.Kill(entireProcessTree: true);
                    _daemonProcess.WaitForExit(5000);
                }

                _logger.LogInfo($"[{_coinName}] Daemon process stopped (exit code: {_daemonProcess.ExitCode}).");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[{_coinName}] Error stopping daemon: {ex.Message}");
        }
        finally
        {
            _daemonProcess?.Dispose();
            _daemonProcess = null;
            _startedByUs = false;
        }
    }

    /// <summary>
    /// Returns true if a daemon is already listening on the configured RPC port,
    /// indicating that a daemon (possibly started manually or kept from a previous session)
    /// is already running and can be reused.
    /// </summary>
    private async Task<bool> IsDaemonAlreadyRunningAsync()
    {
        try
        {
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(_daemonConfig.Address, _daemonConfig.Port);
            // Wait up to 500ms — a running daemon accepts immediately; a dead port times out fast.
            if (await Task.WhenAny(connectTask, Task.Delay(500)) == connectTask)
            {
                return client.Connected;
            }
        }
        catch
        {
            // Not listening — daemon is not running
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopDaemonIfNeeded();
    }
}
