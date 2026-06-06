using System.Runtime.InteropServices;

namespace MoneroMining.Mining.Cuda;

/// <summary>
/// Low-level P/Invoke bindings for NVIDIA Management Library (nvml.dll).
/// Provides GPU temperature, utilization, and power monitoring without requiring the CUDA toolkit.
/// Dynamically loaded so the app works without NVIDIA GPUs.
/// </summary>
internal static class NvmlDriver
{
    private const string DllName = "nvml.dll";
    private static IntPtr _library;
    private static bool _initialized;
    private static int _gpuCount;

    // NVML temperature sensors
    private const int NVML_TEMPERATURE_GPU = 0;       // GPU core temperature (die temperature)

    public static bool IsAvailable { get; private set; }

    static NvmlDriver()
    {
        try
        {
            _library = NativeLibrary.Load(DllName);
            IsAvailable = true;
        }
        catch
        {
            IsAvailable = false;
        }
    }

    private static bool EnsureInitialized()
    {
        if (_initialized) return true;
        if (!IsAvailable) return false;

        int result = nvmlInit_v2();
        if (result != 0 /* NVML_SUCCESS */)
            return false;

        result = nvmlDeviceGetCount_v2(out _gpuCount);
        if (result != 0 || _gpuCount == 0)
        {
            nvmlShutdown();
            return false;
        }

        _initialized = true;
        return true;
    }

    /// <summary>
    /// Returns GPU core temperature (die temperature) in Celsius for the first NVIDIA GPU.
    /// Returns 0 if unavailable.
    /// </summary>
    public static float GetGpuTemperature(int deviceIndex = 0)
    {
        if (!EnsureInitialized()) return 0;
        if (deviceIndex >= _gpuCount) return 0;

        IntPtr device = IntPtr.Zero;
        // We use index-based access; nvmlDeviceGetHandleByIndex_v2 expects a uint index and an IntPtr* for device handle
        int result = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, ref device);
        if (result != 0) return 0;

        // param 0 = NVML_TEMPERATURE_GPU (die temperature)
        uint temp = 0;
        result = nvmlDeviceGetTemperature(device, NVML_TEMPERATURE_GPU, ref temp);
        if (result != 0) return 0;

        return temp; // NVML returns temperature in Celsius
    }

    /// <summary>
    /// Returns GPU utilization percentage (0-100) for the first NVIDIA GPU.
    /// Returns 0 if unavailable.
    /// </summary>
    public static float GetGpuUtilization(int deviceIndex = 0)
    {
        if (!EnsureInitialized()) return 0;
        if (deviceIndex >= _gpuCount) return 0;

        IntPtr device = IntPtr.Zero;
        int result = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, ref device);
        if (result != 0) return 0;

        NvmlUtilization util = default;
        result = nvmlDeviceGetUtilizationRates(device, ref util);
        if (result != 0) return 0;

        return util.gpu; // GPU core utilization 0-100
    }

    /// <summary>
    /// Cleanup NVML on app shutdown.
    /// </summary>
    public static void Shutdown()
    {
        if (_initialized)
        {
            nvmlShutdown();
            _initialized = false;
        }
    }

    // === NVML structs ===

    /// <summary>
    /// Returns GPU power consumption in watts for the first NVIDIA GPU.
    /// Returns 0 if unavailable.
    /// NVML reports power in milliwatts; converted to watts here.
    /// </summary>
    public static float GetGpuPowerUsage(int deviceIndex = 0)
    {
        if (!EnsureInitialized()) return 0;
        if (deviceIndex >= _gpuCount) return 0;

        IntPtr device = IntPtr.Zero;
        int result = nvmlDeviceGetHandleByIndex_v2((uint)deviceIndex, ref device);
        if (result != 0) return 0;

        uint powerMw = 0;
        result = nvmlDeviceGetPowerUsage(device, ref powerMw);
        if (result != 0) return 0;

        return powerMw / 1000f; // Convert mW → W
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;    // GPU utilization percentage
        public uint memory; // Memory utilization percentage
    }

    // === NVML P/Invoke declarations ===

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetCount_v2(out int deviceCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, ref IntPtr device);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, ref uint temperature);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, ref NvmlUtilization utilization);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr device, ref uint power);
}
