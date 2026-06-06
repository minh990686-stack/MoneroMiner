#pragma warning disable CA1416 // PerformanceCounter is only supported on Windows

using System.Diagnostics;
using System.Management;
using MoneroMining.Models;
using MoneroMining.Mining.Cuda;

namespace MoneroMining.Mining;

public class ResourceMonitor : IDisposable
{
    private readonly ILogger _logger;
    private PerformanceCounter? _cpuCounter;
    private float _currentCpuUsage;
    private DateTime _lastCpuCheck;
    private readonly Process _currentProcess;
    private TimeSpan _lastProcessTotalTime;
    private bool _useFallbackCpu;

    // Temperature fields
    private float _currentCpuTemp;
    private float _currentGpuTemp;
    private DateTime _lastTempCheck;
    private bool _wmiAccessDeniedLogged; // Prevent repeated "Access denied" log spam

    // GPU usage field (read from NVML via UpdateTemperatures)
    private float _currentGpuUsage;

    // GPU power consumption in watts (read from NVML)
    private float _currentGpuPower;

    /// <summary>
    /// Estimated CPU package power in watts. Most consumer CPUs don't expose
    /// real-time power telemetry through standard Windows APIs. We use a model:
    /// CPU usage % × estimated TDP, with a base idle offset.
    /// The estimated TDP is auto-detected or defaults to 65 W.
    /// </summary>
    private float _estimatedCpuTdp = 65f;

    public float CurrentCpuUsage => _currentCpuUsage;
    public float CurrentCpuTemperature => _currentCpuTemp;
    public float CurrentGpuTemperature => _currentGpuTemp;
    public float CurrentGpuUsage => _currentGpuUsage;
    public float CurrentGpuPower => _currentGpuPower;

    /// <summary>
    /// Estimated CPU power consumption in watts, derived from usage % and TDP.
    /// </summary>
    public float EstimatedCpuPower
    {
        get
        {
            // Idle baseline (10-15 W for modern CPUs) + usage-proportional component
            const float idlePower = 12f;
            float activePower = (_currentCpuUsage / 100f) * (_estimatedCpuTdp - idlePower);
            return idlePower + activePower;
        }
    }

    /// <summary>
    /// Combined estimated power draw: CPU (estimated) + GPU (NVML-measured, if available).
    /// </summary>
    public float CombinedPower => EstimatedCpuPower + Math.Max(0, _currentGpuPower);

    public float ProcessMemoryMB => _currentProcess.WorkingSet64 / (1024f * 1024f);
    public int ProcessThreadCount => _currentProcess.Threads.Count;

    public ResourceMonitor(ILogger logger)
    {
        _logger = logger;
        _currentProcess = Process.GetCurrentProcess();
        InitializePerformanceCounter();

        // Pre-seed fallback values in case performance counter fails
        _lastProcessTotalTime = _currentProcess.TotalProcessorTime;

        // Log NVML availability once
        if (NvmlDriver.IsAvailable)
            _logger.LogInfo("NVML (NVIDIA Management Library) detected — GPU temp/utilization monitoring available.");
    }

    private void InitializePerformanceCounter()
    {
        try
        {
            _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
            _cpuCounter.NextValue(); // Warm up
            _lastCpuCheck = DateTime.UtcNow;
        }
        catch
        {
            // Performance counters are broken on this system; use fallback method
            _cpuCounter = null;
            _useFallbackCpu = true;
            _logger.LogWarning(
                "Windows Performance Counters are unavailable — CPU usage will show process-only estimates. " +
                "Run 'lodctr /R' as Administrator to repair counters if desired.");
        }
    }

    public void UpdateMetrics()
    {
        try
        {
            var now = DateTime.UtcNow;

            if (_cpuCounter != null)
            {
                if ((now - _lastCpuCheck).TotalSeconds >= 1)
                {
                    _currentCpuUsage = _cpuCounter.NextValue();
                    _lastCpuCheck = now;
                }
            }
            else if (_useFallbackCpu)
            {
                // Fallback: measure this process's CPU time change over elapsed wall-clock time
                if ((now - _lastCpuCheck).TotalSeconds >= 1)
                {
                    var elapsed = now - _lastCpuCheck;
                    var procTime = _currentProcess.TotalProcessorTime - _lastProcessTotalTime;
                    _lastProcessTotalTime = _currentProcess.TotalProcessorTime;
                    _lastCpuCheck = now;

                    // procTime / elapsed gives fraction of one core; normalize across all cores
                    // to match PerformanceCounter's system-wide 0-100% scale.
                    double coreFraction = procTime.TotalMilliseconds / elapsed.TotalMilliseconds;
                    _currentCpuUsage = (float)Math.Min(100.0, (coreFraction * 100.0) / Environment.ProcessorCount);
                }
            }
        }
        catch
        {
            // Silently ignore transient measurement errors
        }
    }

    /// <summary>
    /// Reads CPU and GPU temperatures via WMI and NVML.
    /// Also reads GPU utilization via NVML.
    /// Falls back to 0 if unavailable.
    /// </summary>
    public void UpdateTemperatures()
    {
        try
        {
            var now = DateTime.UtcNow;
            if ((now - _lastTempCheck).TotalSeconds < 2) return; // Limit to every 2 seconds
            _lastTempCheck = now;

            float cpuTemp = ReadCpuTemperature();
            float gpuTemp = ReadGpuTemperature();
            float gpuUsage = ReadGpuUsage();
            float gpuPower = ReadGpuPower();

            if (cpuTemp > 0) _currentCpuTemp = cpuTemp;
            if (gpuTemp > 0) _currentGpuTemp = gpuTemp;
            if (gpuUsage >= 0) _currentGpuUsage = gpuUsage; // NVML returns 0-100, WMI may return 0
            if (gpuPower >= 0) _currentGpuPower = gpuPower;
        }
        catch (Exception ex)
        {
            _logger.LogDebug($"Error reading temperatures: {ex.Message}");
        }
    }

    private float ReadCpuTemperature()
    {
        // Primary method: MSAcpi_ThermalZoneTemperature via root\WMI
        // NOTE: root\WMI requires administrator privileges on most Windows systems.
        // This is the standard ACPI thermal zone used on laptops and some desktops.
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI",
                "SELECT * FROM MSAcpi_ThermalZoneTemperature");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    // Temperature is in tenths of Kelvin, convert to Celsius
                    if (obj["CurrentTemperature"] == null) continue;
                    double temp = Convert.ToDouble(obj["CurrentTemperature"]);
                    float celsius = (float)((temp / 10.0) - 273.15);
                    if (celsius is > 0 and < 150) // Sanity check
                        return celsius;
                }
                catch
                {
                    // Silently skip malformed WMI entries
                }
            }
        }
        catch (Exception ex)
        {
            // Only log "Access denied" once to avoid repeated spam (every ~2 seconds)
            bool isAccessDenied = ex.Message.Contains("Access denied", StringComparison.OrdinalIgnoreCase);
            if (!isAccessDenied || !_wmiAccessDeniedLogged)
            {
                _logger.LogDebug($"WMI CPU temperature read failed: {ex.Message}");
                if (isAccessDenied)
                {
                    _logger.LogInfo(
                        "WMI temperature monitoring requires Administrator privileges. " +
                        "Run the miner as Administrator to enable CPU/GPU temperature readings.");
                    _wmiAccessDeniedLogged = true;
                }
            }
        }

        // Fallback 1: Try Win32_TemperatureProbe from root\CIMV2
        // Some desktop motherboards expose CPU temp through this provider.
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                "SELECT * FROM Win32_TemperatureProbe");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    if (obj["CurrentReading"] != null)
                    {
                        double temp = Convert.ToDouble(obj["CurrentReading"]);
                        // Value may be in tenths of Kelvin (>2000), tenths of Celsius (>200 but <2000),
                        // or plain Celsius (0-150).
                        if (temp > 2000)
                            temp = (temp / 10.0) - 273.15;
                        else if (temp > 200)
                            temp = temp / 10.0;
                        if (temp is > 0 and < 150)
                            return (float)temp;
                    }
                }
                catch
                {
                    // Silently skip malformed WMI entries
                }
            }
        }
        catch
        {
            // Silently ignore fallback failures
        }

        // Fallback 2: Try Win32_PerfFormattedData_Counters_ThermalZoneInformation
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                "SELECT * FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    if (obj["Temperature"] != null)
                    {
                        double temp = Convert.ToDouble(obj["Temperature"]);
                        if (temp is > 0 and < 150)
                            return (float)temp;
                    }
                }
                catch
                {
                    // Silently skip malformed WMI entries
                }
            }
        }
        catch
        {
            // Silently ignore fallback failures
        }

        // Fallback 3: Broad query across all root\WMI thermal providers.
        // Many desktop boards use vendor-specific WMI classes like
        // "ThermalZoneInformation", "AcpiThermalZone", etc. that are not in
        // the standard MSAcpi namespace.
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI",
                "SELECT * FROM ThermalZoneInformation");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    if (obj["Temperature"] != null)
                    {
                        double temp = Convert.ToDouble(obj["Temperature"]);
                        // Often reported as tenths of Kelvin
                        if (temp > 2000)
                            temp = (temp / 10.0) - 273.15;
                        if (temp is > 0 and < 150)
                            return (float)temp;
                    }
                }
                catch
                {
                    // Silently skip malformed WMI entries
                }
            }
        }
        catch
        {
            // Silently ignore
        }

        return 0; // Unable to read
    }

    private float ReadGpuTemperature()
    {
        // Primary method: NVML (nvml.dll) — most reliable for NVIDIA GPUs
        float nvmlTemp = NvmlDriver.GetGpuTemperature();
        if (nvmlTemp > 0) return nvmlTemp;

        // Fallback: WMI Win32_VideoController (rarely exposes temperature)
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                "SELECT * FROM Win32_VideoController WHERE Name LIKE '%NVIDIA%'");

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    if (obj["CurrentTemperature"] != null)
                    {
                        double temp = Convert.ToDouble(obj["CurrentTemperature"]);
                        if (temp > 0 && temp < 150)
                            return (float)temp;
                    }
                }
                catch
                {
                    // Silently skip malformed WMI entries
                }
            }
        }
        catch
        {
            // Silently ignore
        }

        return 0; // Unable to read
    }

    /// <summary>
    /// Reads GPU utilization via NVML. Returns 0 if unavailable.
    /// </summary>
    private float ReadGpuUsage()
    {
        // NVML provides real GPU core utilization (0-100%)
        float nvmlUsage = NvmlDriver.GetGpuUtilization();
        if (nvmlUsage >= 0) return nvmlUsage;

        return 0;
    }

    /// <summary>
    /// Reads GPU power consumption in watts via NVML. Returns 0 if unavailable.
    /// </summary>
    private float ReadGpuPower()
    {
        return NvmlDriver.GetGpuPowerUsage();
    }

    public bool IsCpuOverheating(double maxTempC) =>
        _currentCpuTemp > 0 && _currentCpuTemp > maxTempC;

    public bool IsGpuOverheating(double maxTempC) =>
        _currentGpuTemp > 0 && _currentGpuTemp > maxTempC;

    /// <summary>
    /// 10% tolerance band added to user-set limits for overload detection.
    /// Usage must not exceed the set limit by more than 10 percentage points
    /// (capped at MaxCapacityLimit). For example, if limit is 50%, overload
    /// triggers at 60%.
    /// </summary>
    private const double OverloadTolerancePercent = 10.0;

    public bool IsCpuOverloaded(double limitPercent)
    {
        double effectiveLimit = Math.Min(limitPercent + OverloadTolerancePercent, ResourceLimits.MaxCapacityLimit);
        return _currentCpuUsage > effectiveLimit;
    }

    /// <summary>
    /// Updates GPU usage from an external source (e.g. GpuMiningWorker or DualMiningManager).
    /// Only used as fallback when NVML is not available.
    /// </summary>
    public void SetGpuUsage(float usagePercent)
    {
        // Only accept externally-set usage if NVML isn't providing real data
        if (NvmlDriver.IsAvailable) return; // NVML data takes precedence
        _currentGpuUsage = Math.Clamp(usagePercent, 0, 100);
    }

    public bool IsGpuOverloaded(double limitPercent)
    {
        double effectiveLimit = Math.Min(limitPercent + OverloadTolerancePercent, ResourceLimits.MaxCapacityLimit);
        return _currentGpuUsage > effectiveLimit;
    }

    public void Dispose()
    {
        _cpuCounter?.Dispose();
        NvmlDriver.Shutdown();
    }
}