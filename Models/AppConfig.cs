namespace MoneroMining.Models;

/// <summary>
/// Persisted application configuration for the Monero miner.
/// Stored as JSON in the user's local application data folder.
/// </summary>
public class AppConfig
{
    public bool SoloMining { get; set; }
    public string WalletAddress { get; set; } = "";
    public string PoolAddress { get; set; } = "pool.supportxmr.com";
    public int PoolPort { get; set; } = 3333;
    public string WorkerName { get; set; } = "Worker1";
    public string PoolPassword { get; set; } = "x";
    public string DaemonUrl { get; set; } = "http://127.0.0.1:18081";
    public bool AutoStartDaemon { get; set; }
    public string DaemonPath { get; set; } = "";
    public string DataDirectory { get; set; } = "";
    public int ThreadCount { get; set; }
    public int CpuLimit { get; set; } = 80;
    public bool GpuEnabled { get; set; }
    public int GpuDeviceIndex { get; set; }
    public int GpuIntensity { get; set; } = 80;
    public bool EnableTempProtection { get; set; } = true;
    public int MaxCpuTemp { get; set; } = 85;
    public int MaxGpuTemp { get; set; } = 80;
}