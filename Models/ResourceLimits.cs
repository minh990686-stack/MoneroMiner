namespace MoneroMining.Models;

public class ResourceLimits
{
    /// <summary>
    /// Absolute maximum capacity limit for CPU/GPU to prevent overclock or system freeze.
    /// Users cannot set usage targets above this value.
    /// </summary>
    public const double MaxCapacityLimit = 95.0;

    // CPU limits
    public double CpuUsageLimit { get; set; } = MaxCapacityLimit; // 0-95%, target CPU usage
    public int MaxCpuThreads { get; set; }
    public bool EnableCpuThrottling { get; set; } = true;
    public int ThrottleIntervalMs { get; set; } = 100; // Milliseconds between work bursts

    // GPU limits
    public double GpuUsageLimit { get; set; } = MaxCapacityLimit; // 0-95%, target GPU usage
    public int GpuIntensity { get; set; } = 100; // 1-100, controls GPU batch size / occupancy

    // Temperature safety - prevents overclocking / overheating
    public bool EnableTemperatureProtection { get; set; } = true;
    public double MaxCpuTemperatureC { get; set; } = 80.0; // Pause mining if CPU exceeds this
    public double MaxGpuTemperatureC { get; set; } = 85.0; // Pause mining if GPU exceeds this
    public int TemperatureCheckIntervalSec { get; set; } = 5; // How often to check temperature

    // Safety pause settings
    public bool EnableSafetyPause { get; set; } = true; // Auto-pause when limits exceeded
    public int SafetyPauseDurationSec { get; set; } = 30; // How long to pause before attempting resume
    public int MaxSafetyPauses { get; set; } = 5; // Max consecutive auto-pauses before requiring manual restart
}
