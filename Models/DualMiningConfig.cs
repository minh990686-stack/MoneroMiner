using MoneroMining.Models;

namespace MoneroMining.Models;

/// <summary>
/// Configuration container for dual-coin or single-coin mining operations.
/// Controls which coins are enabled, GPU assignments, and resource limits.
/// For Monero-only mode, set MoneroEnabled=true and KaspaEnabled=false.
/// </summary>
public class DualMiningConfig
{
    public bool MoneroEnabled { get; set; } = true;
    public bool KaspaEnabled { get; set; } = false;

    public MiningConfig MoneroConfig { get; set; } = new();

    // GPU settings
    public bool GpuEnabled { get; set; } = true;
    public bool GpuForMonero { get; set; } = true;
    public int GpuDeviceIndex { get; set; } = 0;
    public int GpuThreadsPerMultiprocessor { get; set; } = 64;
    public string GpuCoin { get; set; } = "Monero";

    public ResourceLimits ResourceLimits { get; set; } = new();
}