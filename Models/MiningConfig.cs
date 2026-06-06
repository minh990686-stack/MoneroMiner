namespace MoneroMining.Models;

public class MiningConfig
{
    public string MiningAlgorithm { get; set; } = "RandomX";
    public string PoolAddress { get; set; } = "";
    public int PoolPort { get; set; }
    public string WalletAddress { get; set; } = "";
    public string WorkerName { get; set; } = "Worker1";
    public int ThreadCount { get; set; } = Environment.ProcessorCount;
    public int TargetDifficulty { get; set; } = 256;
    public bool SoloMining { get; set; }
    public bool PoolMining { get; set; } = true; // Default to pool mining

    /// <summary>Daemon configuration for solo mining (only used when SoloMining is true).</summary>
    public DaemonConfig? Daemon { get; set; }

    // Convenience computed properties for coin identification
    public bool IsMonero => true;  // This app is Monero-only
    public bool IsKaspa => false;  // Kaspa support removed

    // GPU mining settings
    public bool GpuEnabled { get; set; } = true;
    public int GpuDeviceIndex { get; set; } = 0;
    public int GpuIntensity { get; set; } = 100; // 1-100, controls batch size / GPU occupancy

    /// <summary>
    /// Validates the config has minimum required fields to start mining.
    /// </summary>
    public (bool Valid, string Error) Validate()
    {
        // Solo mining: uses daemon — wallet is still required for coinbase rewards
        if (SoloMining)
        {
            if (string.IsNullOrWhiteSpace(WalletAddress))
                return (false, "Wallet address is required for solo mining (coinbase rewards).");

            if (!WalletAddress.StartsWith('4') && !WalletAddress.StartsWith('8'))
                return (false, "Monero wallet addresses start with '4' or '8'.");

            if (Daemon == null)
                return (false, "Daemon configuration is required for solo mining.");

            var (daemonValid, daemonError) = Daemon.Validate();
            if (!daemonValid)
                return (false, daemonError);

            return (true, string.Empty);
        }

        // Pool mining validation
        if (string.IsNullOrWhiteSpace(WalletAddress))
            return (false, "Wallet address is required.");

        if (!WalletAddress.StartsWith('4') && !WalletAddress.StartsWith('8'))
            return (false, "Monero wallet addresses start with '4' or '8'.");

        if (string.IsNullOrWhiteSpace(PoolAddress))
            return (false, "Pool address is required.");

        if (PoolPort <= 0 || PoolPort > 65535)
            return (false, "Pool port must be between 1 and 65535.");

        if (ThreadCount < 1)
            return (false, "Thread count must be at least 1.");

        if (ThreadCount > Environment.ProcessorCount * 2)
            return (false, $"Thread count should not exceed {Environment.ProcessorCount * 2}.");

        return (true, string.Empty);
    }

    public string MiningModeName => SoloMining ? "Solo Mining" : "Pool Mining";
}