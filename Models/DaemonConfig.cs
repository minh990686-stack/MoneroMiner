namespace MoneroMining.Models;

/// <summary>
/// Configuration for connecting to a Monero daemon (monerod) for solo mining.
/// The daemon provides block templates and accepts submitted blocks.
/// </summary>
public class DaemonConfig
{
    /// <summary>Daemon hostname or IP address (default: 127.0.0.1 for local monerod).</summary>
    public string Address { get; set; } = "127.0.0.1";

    /// <summary>Daemon RPC port (default: 18081 for mainnet, 28081 for stagenet, 38081 for testnet).</summary>
    public int Port { get; set; } = 18081;

    /// <summary>Daemon P2P port for peer connections (default: 18080 for mainnet).</summary>
    public int P2pPort { get; set; } = 18080;

    /// <summary>HTTP or HTTPS.</summary>
    public bool UseHttps { get; set; } = false;

    /// <summary>Optional username for daemon RPC login (if --rpc-login is set on monerod).</summary>
    public string? RpcUsername { get; set; }

    /// <summary>Optional password for daemon RPC login.</summary>
    public string? RpcPassword { get; set; }

    /// <summary>Path to the monerod executable. When set, the miner will auto-start the daemon before connecting.</summary>
    public string? DaemonExecutablePath { get; set; }

    /// <summary>Optional path to the blockchain data directory (e.g., containing lmdb folder). When set, the daemon will be started with --data-dir.</summary>
    public string? DataDirectory { get; set; }

    /// <summary>Whether the miner should auto-start the daemon process when mining begins.</summary>
    public bool AutoStartDaemon { get; set; } = true;

    /// <summary>Timeout in seconds for daemon RPC calls.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    public string BaseUrl => $"{(UseHttps ? "https" : "http")}://{Address}:{Port}";

    /// <summary>Full JSON-RPC endpoint URL.</summary>
    public string JsonRpcUrl => $"{BaseUrl}/json_rpc";

    public (bool Valid, string Error) Validate()
    {
        if (string.IsNullOrWhiteSpace(Address))
            return (false, "Daemon address is required for solo mining.");

        if (Port <= 0 || Port > 65535)
            return (false, "Daemon port must be between 1 and 65535.");

        if (TimeoutSeconds < 1 || TimeoutSeconds > 120)
            return (false, "Timeout must be between 1 and 120 seconds.");

        return (true, string.Empty);
    }
}