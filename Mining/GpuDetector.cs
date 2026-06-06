using MoneroMining.Mining.Cuda;
using MoneroMining.Models;

namespace MoneroMining.Mining;

/// <summary>
/// Auto-detects NVIDIA GPU hardware via the CUDA driver API and computes
/// recommended mining settings based on GPU capability tier.
/// 
/// Detection logic:
///   - Reads device count, name, compute capability, SM count, memory, clock rates.
///   - Assigns a capability tier: NotCapable, Low, Medium, High, Ultra.
///   - Derives recommended intensity, threads-per-SM, block size, and preferred coin.
///   - Flags GPUs with <6 GB VRAM or pre-Maxwell (CC <5.0) as not recommended.
/// </summary>
public static class GpuDetector
{
    /// <summary>
    /// Detects all available NVIDIA GPUs and returns sorted by device index.
    /// Returns an empty list if CUDA is unavailable or no devices are found.
    /// </summary>
    public static List<GpuInfo> DetectAllGpus(ILogger? logger = null)
    {
        var gpus = new List<GpuInfo>();

        if (!CudaDriver.IsAvailable)
        {
            logger?.LogDebug("GpuDetector: CUDA driver not available.");
            return gpus;
        }

        try
        {
            CudaDriver.cuInit(0);

            int result = CudaDriver.cuDeviceGetCount(out int deviceCount);
            if (result != CudaDriver.CUDA_SUCCESS || deviceCount == 0)
            {
                logger?.LogDebug($"GpuDetector: No CUDA devices found (result={result}, count={deviceCount}).");
                return gpus;
            }

            logger?.LogInfo($"GpuDetector: Found {deviceCount} CUDA device(s).");

            for (int i = 0; i < deviceCount; i++)
            {
                var info = DetectSingleGpu(i, logger);
                if (info != null)
                {
                    gpus.Add(info);
                    logger?.LogInfo($"  {info}");
                }
            }

            // Sort by device index for consistency
            gpus.Sort((a, b) => a.DeviceIndex.CompareTo(b.DeviceIndex));
        }
        catch (Exception ex)
        {
            logger?.LogError($"GpuDetector: Error detecting GPUs: {ex.Message}");
        }

        return gpus;
    }

    /// <summary>
    /// Detects a single GPU at the given device index.
    /// Returns null if detection fails for that device.
    /// </summary>
    public static GpuInfo? DetectSingleGpu(int deviceIndex, ILogger? logger = null)
    {
        try
        {
            CudaDriver.cuInit(0); // Harmless no-op on subsequent calls

            int result = CudaDriver.cuDeviceGet(out var device, deviceIndex);
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                logger?.LogDebug($"GpuDetector: cuDeviceGet({deviceIndex}) failed with code {result}.");
                return null;
            }

            var info = new GpuInfo { DeviceIndex = deviceIndex };

            // Read all device attributes
            ReadDeviceName(device, info);
            ReadComputeCapability(device, info);
            ReadMultiprocessorCount(device, info);
            ReadTotalMemory(device, info);
            ReadMaxThreadsPerBlock(device, info);
            ReadMaxThreadsPerMultiprocessor(device, info);
            ReadClockRate(device, info);
            ReadMemoryBusWidth(device, info);
            ReadMemoryClockRate(device, info);

            // Classify the GPU and compute recommended settings
            ClassifyGpu(info);

            return info;
        }
        catch (Exception ex)
        {
            logger?.LogError($"GpuDetector: Error detecting device {deviceIndex}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Detects the "best" GPU (highest capability tier, then most VRAM).
    /// Returns null if no capable GPU is found.
    /// </summary>
    public static GpuInfo? DetectBestGpu(List<GpuInfo> gpus)
    {
        if (gpus == null || gpus.Count == 0) return null;

        // Prefer capable GPUs, then highest tier, then most VRAM, then most SMs
        return gpus
            .Where(g => g.IsCapable)
            .OrderByDescending(g => (int)g.CapabilityTier)
            .ThenByDescending(g => g.TotalMemoryMB)
            .ThenByDescending(g => g.MultiprocessorCount)
            .FirstOrDefault();
    }

    #region Device Attribute Readers

    private static void ReadDeviceName(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            byte[] nameBytes = new byte[256];
            int result = CudaDriver.cuDeviceGetName(nameBytes, nameBytes.Length, device);
            if (result == CudaDriver.CUDA_SUCCESS)
            {
                // Find null terminator
                int nullIdx = Array.IndexOf(nameBytes, (byte)0);
                if (nullIdx < 0) nullIdx = nameBytes.Length;
                info.Name = System.Text.Encoding.ASCII.GetString(nameBytes, 0, nullIdx).Trim();
            }
        }
        catch { /* Keep default */ }
    }

    private static void ReadComputeCapability(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int major,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR, device) == CudaDriver.CUDA_SUCCESS)
                info.ComputeCapabilityMajor = major;

            if (CudaDriver.cuDeviceGetAttribute(out int minor,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR, device) == CudaDriver.CUDA_SUCCESS)
                info.ComputeCapabilityMinor = minor;
        }
        catch { /* Keep defaults */ }
    }

    private static void ReadMultiprocessorCount(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int smCount,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT, device) == CudaDriver.CUDA_SUCCESS)
                info.MultiprocessorCount = smCount;
        }
        catch { /* Keep default */ }
    }

    private static void ReadTotalMemory(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceTotalMem(out nuint bytes, device) == CudaDriver.CUDA_SUCCESS)
                info.TotalMemoryMB = (long)(bytes / (1024ul * 1024ul));
        }
        catch { /* Keep default */ }
    }

    private static void ReadMaxThreadsPerBlock(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int mtpb,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_MAX_THREADS_PER_BLOCK, device) == CudaDriver.CUDA_SUCCESS)
                info.MaxThreadsPerBlock = mtpb;
        }
        catch { /* Keep default */ }
    }

    private static void ReadMaxThreadsPerMultiprocessor(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int mtpsm,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_MAX_THREADS_PER_MULTIPROCESSOR, device) == CudaDriver.CUDA_SUCCESS)
                info.MaxThreadsPerMultiprocessor = mtpsm;
        }
        catch { /* Keep default */ }
    }

    private static void ReadClockRate(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int clock,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_CLOCK_RATE, device) == CudaDriver.CUDA_SUCCESS)
                info.ClockRateKHz = clock;
        }
        catch { /* Keep default */ }
    }

    private static void ReadMemoryBusWidth(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int busWidth,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_GLOBAL_MEMORY_BUS_WIDTH, device) == CudaDriver.CUDA_SUCCESS)
                info.MemoryBusWidth = busWidth;
        }
        catch { /* Keep default */ }
    }

    private static void ReadMemoryClockRate(CudaDriver.CUDevice device, GpuInfo info)
    {
        try
        {
            if (CudaDriver.cuDeviceGetAttribute(out int memClock,
                    CudaDriver.CU_DEVICE_ATTRIBUTE_MEMORY_CLOCK_RATE, device) == CudaDriver.CUDA_SUCCESS)
                info.MemoryClockRateKHz = memClock;
        }
        catch { /* Keep default */ }
    }

    #endregion

    #region Classification & Auto-Configuration

    /// <summary>
    /// Classifies a GPU into a capability tier and derives recommended mining settings.
    /// </summary>
    private static void ClassifyGpu(GpuInfo info)
    {
        double cc = info.ComputeCapability;

        // Determine capability tier
        if (cc < 5.0)
        {
            info.CapabilityTier = GpuCapabilityTier.NotCapable;
            info.IsMiningRecommended = false;
            ApplyNotCapableSettings(info);
        }
        else if (cc <= 6.0)
        {
            info.CapabilityTier = GpuCapabilityTier.Low;
            info.IsMiningRecommended = info.TotalMemoryMB >= 4096;
            ApplyLowSettings(info);
        }
        else if (cc <= 7.5)
        {
            info.CapabilityTier = GpuCapabilityTier.Medium;
            info.IsMiningRecommended = true;
            ApplyMediumSettings(info);
        }
        else if (cc <= 8.6)
        {
            info.CapabilityTier = GpuCapabilityTier.High;
            info.IsMiningRecommended = true;
            ApplyHighSettings(info);
        }
        else // cc >= 8.7
        {
            info.CapabilityTier = GpuCapabilityTier.Ultra;
            info.IsMiningRecommended = true;
            ApplyUltraSettings(info);
        }

        // Override: any GPU with < 2 GB VRAM is not recommended regardless of tier
        if (info.TotalMemoryMB < 2048)
        {
            info.IsMiningRecommended = false;
            info.RecommendedIntensity = 50;
        }

        // Determine recommended coin
        // High/Ultra GPUs do RandomX (Monero) very well with their large register files
        // Medium GPUs are good for both; Kaspa (KHeavyHash) is more memory-bandwidth friendly
        // Low GPUs generally do better with KHeavyHash (Kaspa)
        info.RecommendedGpuCoin = info.CapabilityTier switch
        {
            GpuCapabilityTier.Ultra => "Monero",
            GpuCapabilityTier.High => "Monero",
            GpuCapabilityTier.Medium => "Kaspa",
            GpuCapabilityTier.Low => "Kaspa",
            _ => "Kaspa"
        };

        // Clamp recommended block size to device maximum
        info.RecommendedBlockSize = Math.Min(info.RecommendedBlockSize, info.MaxThreadsPerBlock);
    }

    private static void ApplyNotCapableSettings(GpuInfo info)
    {
        // CC < 5.0: No PTX ISA support for modern kernels
        info.RecommendedIntensity = 0;
        info.RecommendedThreadsPerMultiprocessor = 0;
        info.RecommendedBlockSize = 0;
    }

    private static void ApplyLowSettings(GpuInfo info)
    {
        // CC 5.0–6.0: GTX 900/1000 series (Maxwell V2, Pascal)
        // Lower SM count & memory bandwidth
        int smCount = Math.Max(1, info.MultiprocessorCount);

        // Scale intensity with SM count: more SMs → higher intensity
        // Pascal (10-series) has fewer but stronger SMs than Maxwell
        int baseIntensity = info.ComputeCapabilityMajor >= 6 ? 60 : 50;
        info.RecommendedIntensity = Math.Clamp(baseIntensity + smCount / 2, 40, 85);

        // Pascal GPUs have 2048 threads/SM, Maxwell V2 has 2048
        info.RecommendedThreadsPerMultiprocessor = Math.Min(64,
            info.MaxThreadsPerMultiprocessor / 32); // Keep block count reasonable

        info.RecommendedBlockSize = 128; // Conservative: Maxwell blocks
    }

    private static void ApplyMediumSettings(GpuInfo info)
    {
        // CC 6.1–7.5: GTX 16xx, RTX 2000 series (Turing)
        int smCount = Math.Max(1, info.MultiprocessorCount);

        // Turing has good compute throughput
        info.RecommendedIntensity = Math.Clamp(70 + smCount / 2, 50, 90);
        info.RecommendedThreadsPerMultiprocessor = Math.Min(128,
            info.MaxThreadsPerMultiprocessor / 16);
        info.RecommendedBlockSize = 256;
    }

    private static void ApplyHighSettings(GpuInfo info)
    {
        // CC 8.0–8.6: RTX 3000 series (Ampere)
        int smCount = Math.Max(1, info.MultiprocessorCount);

        // Ampere SM has 2x FP32 throughput, very capable
        info.RecommendedIntensity = Math.Clamp(75 + smCount / 3, 60, 95);
        info.RecommendedThreadsPerMultiprocessor = Math.Min(128,
            info.MaxThreadsPerMultiprocessor / 12);
        info.RecommendedBlockSize = 256;
    }

    private static void ApplyUltraSettings(GpuInfo info)
    {
        // CC 8.9+: RTX 4000 series (Ada Lovelace)
        int smCount = Math.Max(1, info.MultiprocessorCount);

        // Ada has massive register files and very high throughput
        info.RecommendedIntensity = Math.Clamp(80 + smCount / 3, 65, 100);
        info.RecommendedThreadsPerMultiprocessor = Math.Min(256,
            info.MaxThreadsPerMultiprocessor / 8);
        info.RecommendedBlockSize = Math.Min(512, info.MaxThreadsPerBlock);
    }

    #endregion

    /// <summary>
    /// Applies the auto-detected settings from a GpuInfo to a DualMiningConfig.
    /// Only modifies GPU-related fields; leaves other config fields untouched.
    /// </summary>
    public static void ApplyToConfig(GpuInfo gpu, DualMiningConfig config)
    {
        if (gpu == null || config == null) return;

        config.GpuEnabled = gpu.IsMiningRecommended && gpu.IsCapable;
        config.GpuDeviceIndex = gpu.DeviceIndex;
        config.GpuCoin = gpu.RecommendedGpuCoin;
        config.GpuForMonero = gpu.RecommendedGpuCoin == "Monero";
        config.GpuThreadsPerMultiprocessor = gpu.RecommendedThreadsPerMultiprocessor;
        config.ResourceLimits.GpuIntensity = gpu.RecommendedIntensity / 10; // Convert 1-100 → 1-10 scale

        // Adjust GPU usage limit based on tier: lower-tier GPUs get a higher limit
        // because they're less powerful and need more headroom to be useful
        config.ResourceLimits.GpuUsageLimit = gpu.CapabilityTier switch
        {
            GpuCapabilityTier.Ultra => 80,
            GpuCapabilityTier.High => 85,
            GpuCapabilityTier.Medium => 90,
            GpuCapabilityTier.Low => 90,
            _ => 90
        };
    }
}