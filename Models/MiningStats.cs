namespace MoneroMining.Models;

/// <summary>
/// Contains real-time mining statistics displayed in the UI.
/// Updated periodically by the mining manager.
/// </summary>
public class MiningStats
{
    /// <summary>When mining started.</summary>
    public DateTime StartTime { get; set; } = DateTime.UtcNow;

    /// <summary>Total hashes computed since mining started.</summary>
    public ulong TotalHashes { get; set; }

    /// <summary>Current hashrate in hashes per second (ulong for compat).</summary>
    public ulong HashRate { get; set; }

    /// <summary>Current hashrate in hashes per second (double).</summary>
    public double HashRateHps { get; set; }

    /// <summary>Timestamp of last share submission.</summary>
    public string LastShareTime { get; set; } = "";

    /// <summary>Accepted shares (pool mining only).</summary>
    public ulong AcceptedShares { get; set; }

    /// <summary>Rejected shares (pool mining only).</summary>
    public ulong RejectedShares { get; set; }

    /// <summary>Total shares submitted (accepted + rejected).</summary>
    public ulong TotalShares => AcceptedShares + RejectedShares;

    /// <summary>Number of blocks found (solo mining) or accepted shares (pool mining).</summary>
    public ulong BlocksFound { get; set; }

    /// <summary>Average time between blocks (seconds).</summary>
    public double AverageBlockTime { get; set; }

    /// <summary>Current difficulty target.</summary>
    public ulong CurrentDifficulty { get; set; }

    /// <summary>Current block height being mined.</summary>
    public ulong BlockHeight { get; set; }

    /// <summary>Mining uptime.</summary>
    public TimeSpan Uptime { get; set; }

    /// <summary>Whether mining is currently active.</summary>
    public bool IsMining { get; set; }

    /// <summary>Current mining mode name.</summary>
    public string MiningMode { get; set; } = "Idle";

    /// <summary>GPU hashrate (if GPU mining is enabled).</summary>
    public double GpuHashRateHps { get; set; }

    /// <summary>CPU hashrate (always has a value if mining).</summary>
    public double CpuHashRateHps { get; set; }

    /// <summary>Connection status to pool or daemon.</summary>
    public string ConnectionStatus { get; set; } = "Disconnected";

    /// <summary>Number of active mining threads.</summary>
    public int ActiveThreads { get; set; }

    /// <summary>Network hashrate estimate (if available from pool).</summary>
    public double NetworkHashRateHps { get; set; }
}