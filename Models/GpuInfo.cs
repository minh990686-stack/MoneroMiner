namespace MoneroMining.Models;

/// <summary>
/// Represents a detected NVIDIA GPU device with its capabilities and recommended mining settings.
/// </summary>
public enum GpuCapabilityTier
{
    NotCapable,
    Low,
    Medium,
    High,
    Ultra
}

public class GpuInfo
{
    public int DeviceIndex { get; set; }
    public string Name { get; set; } = "Unknown GPU";
    public int ComputeCapabilityMajor { get; set; }
    public int ComputeCapabilityMinor { get; set; }
    public double ComputeCapability => ComputeCapabilityMajor + ComputeCapabilityMinor / 10.0;
    public int MultiprocessorCount { get; set; }
    public long TotalMemoryMB { get; set; }
    public int MaxThreadsPerBlock { get; set; } = 1024;
    public int MaxThreadsPerMultiprocessor { get; set; } = 2048;
    public int ClockRateKHz { get; set; }
    public int MemoryBusWidth { get; set; }
    public int MemoryClockRateKHz { get; set; }

    public GpuCapabilityTier CapabilityTier { get; set; } = GpuCapabilityTier.NotCapable;
    public bool IsCapable => CapabilityTier != GpuCapabilityTier.NotCapable && TotalMemoryMB >= 2048;
    public bool IsMiningRecommended { get; set; }
    public int RecommendedIntensity { get; set; } = 50;
    public int RecommendedThreadsPerMultiprocessor { get; set; } = 64;
    public int RecommendedBlockSize { get; set; } = 256;
    public string RecommendedGpuCoin { get; set; } = "Monero";

    /// <summary>Estimated hashrate in H/s based on capability tier.</summary>
    public double EstimatedHashRateHps => CapabilityTier switch
    {
        GpuCapabilityTier.Ultra => MultiprocessorCount * 1_200.0,
        GpuCapabilityTier.High => MultiprocessorCount * 800.0,
        GpuCapabilityTier.Medium => MultiprocessorCount * 400.0,
        GpuCapabilityTier.Low => MultiprocessorCount * 150.0,
        _ => 0
    };

    public override string ToString()
        => $"[GPU {DeviceIndex}] {Name} (CC {ComputeCapability:F1}, {MultiprocessorCount} SMs, {TotalMemoryMB}MB)" +
           $" — Tier: {CapabilityTier}, Recommended: {RecommendedGpuCoin} @ {EstimatedHashRateHps / 1000:F0} KH/s";
}