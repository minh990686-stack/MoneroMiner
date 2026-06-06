using System.Runtime.InteropServices;

namespace MoneroMining.Mining.Cuda;

/// <summary>
/// Low-level P/Invoke bindings for CUDA Driver API (nvcuda.dll).
/// Dynamically loaded so the app works without NVIDIA GPUs.
/// </summary>
internal static class CudaDriver
{
    private const string DllName = "nvcuda.dll";
    private static IntPtr _library;

    public static bool IsAvailable { get; private set; }

    static CudaDriver()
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

    public static void EnsureAvailable()
    {
        if (!IsAvailable)
            throw new InvalidOperationException("CUDA driver (nvcuda.dll) is not available. Ensure NVIDIA GPU drivers are installed.");
    }

    // === Error codes ===
    public const int CUDA_SUCCESS = 0;
    public const int CUDA_ERROR_INVALID_VALUE = 1;
    public const int CUDA_ERROR_OUT_OF_MEMORY = 2;
    public const int CUDA_ERROR_NOT_INITIALIZED = 3;
    public const int CUDA_ERROR_DEINITIALIZED = 4;
    public const int CUDA_ERROR_NO_DEVICE = 100;
    public const int CUDA_ERROR_INVALID_DEVICE = 101;
    public const int CUDA_ERROR_INVALID_IMAGE = 200;
    public const int CUDA_ERROR_INVALID_CONTEXT = 201;
    public const int CUDA_ERROR_CONTEXT_ALREADY_CURRENT = 202;
    public const int CUDA_ERROR_MAP_FAILED = 205;
    public const int CUDA_ERROR_UNMAP_FAILED = 206;
    public const int CUDA_ERROR_ARRAY_IS_MAPPED = 207;
    public const int CUDA_ERROR_ALREADY_MAPPED = 208;
    public const int CUDA_ERROR_NO_BINARY_FOR_GPU = 209;
    public const int CUDA_ERROR_ALREADY_ACQUIRED = 210;
    public const int CUDA_ERROR_NOT_MAPPED = 211;
    public const int CUDA_ERROR_NOT_MAPPED_AS_ARRAY = 212;
    public const int CUDA_ERROR_NOT_MAPPED_AS_POINTER = 213;
    public const int CUDA_ERROR_ECC_UNCORRECTABLE = 214;
    public const int CUDA_ERROR_UNSUPPORTED_LIMIT = 215;
    public const int CUDA_ERROR_CONTEXT_ALREADY_IN_USE = 216;
    public const int CUDA_ERROR_PEER_ACCESS_UNSUPPORTED = 217;
    public const int CUDA_ERROR_INVALID_PTX = 218;
    public const int CUDA_ERROR_INVALID_GRAPHICS_CONTEXT = 219;
    public const int CUDA_ERROR_NVLINK_UNCORRECTABLE = 220;
    public const int CUDA_ERROR_JIT_COMPILER_NOT_FOUND = 221;
    public const int CUDA_ERROR_INVALID_SOURCE = 300;
    public const int CUDA_ERROR_FILE_NOT_FOUND = 301;
    public const int CUDA_ERROR_SHARED_OBJECT_SYMBOL_NOT_FOUND = 302;
    public const int CUDA_ERROR_SHARED_OBJECT_INIT_FAILED = 303;
    public const int CUDA_ERROR_OPERATING_SYSTEM = 304;
    public const int CUDA_ERROR_INVALID_HANDLE = 400;
    public const int CUDA_ERROR_ILLEGAL_STATE = 401;
    public const int CUDA_ERROR_NOT_FOUND = 500;
    public const int CUDA_ERROR_NOT_READY = 600;
    public const int CUDA_ERROR_ILLEGAL_ADDRESS = 700;
    public const int CUDA_ERROR_LAUNCH_OUT_OF_RESOURCES = 701;
    public const int CUDA_ERROR_LAUNCH_TIMEOUT = 702;
    public const int CUDA_ERROR_LAUNCH_INCOMPATIBLE_TEXTURING = 703;
    public const int CUDA_ERROR_PRIMARY_CONTEXT_ACTIVE = 708;
    public const int CUDA_ERROR_CONTEXT_IS_DESTROYED = 709;
    public const int CUDA_ERROR_ASSERT = 710;
    public const int CUDA_ERROR_TOO_MANY_PEERS = 711;
    public const int CUDA_ERROR_HOST_MEMORY_ALREADY_REGISTERED = 712;
    public const int CUDA_ERROR_HOST_MEMORY_NOT_REGISTERED = 713;
    public const int CUDA_ERROR_HARDWARE_STACK_ERROR = 714;
    public const int CUDA_ERROR_ILLEGAL_INSTRUCTION = 715;
    public const int CUDA_ERROR_MISALIGNED_ADDRESS = 716;
    public const int CUDA_ERROR_INVALID_ADDRESS_SPACE = 717;
    public const int CUDA_ERROR_INVALID_PC = 718;
    public const int CUDA_ERROR_LAUNCH_FAILED = 719;
    public const int CUDA_ERROR_COOPERATIVE_LAUNCH_TOO_LARGE = 720;
    public const int CUDA_ERROR_NOT_PERMITTED = 800;
    public const int CUDA_ERROR_NOT_SUPPORTED = 801;
    public const int CUDA_ERROR_SYSTEM_NOT_READY = 802;
    public const int CUDA_ERROR_SYSTEM_DRIVER_MISMATCH = 803;
    public const int CUDA_ERROR_COMPAT_NOT_SUPPORTED_ON_DEVICE = 804;
    public const int CUDA_ERROR_MPS_CONNECTION_FAILED = 805;
    public const int CUDA_ERROR_MPS_RPC_FAILURE = 806;
    public const int CUDA_ERROR_MPS_SERVER_NOT_READY = 807;
    public const int CUDA_ERROR_MPS_MAX_CLIENTS_REACHED = 808;
    public const int CUDA_ERROR_MPS_MAX_CONNECTIONS_REACHED = 809;
    public const int CUDA_ERROR_MPS_CLIENT_TERMINATED = 810;
    public const int CUDA_ERROR_STREAM_CAPTURE_UNSUPPORTED = 900;
    public const int CUDA_ERROR_STREAM_CAPTURE_INVALIDATED = 901;
    public const int CUDA_ERROR_STREAM_CAPTURE_MERGE = 902;
    public const int CUDA_ERROR_STREAM_CAPTURE_UNMATCHED = 903;
    public const int CUDA_ERROR_STREAM_CAPTURE_UNJOINED = 904;
    public const int CUDA_ERROR_STREAM_CAPTURE_ISOLATION = 905;
    public const int CUDA_ERROR_STREAM_CAPTURE_IMPLICIT = 906;
    public const int CUDA_ERROR_CAPTURED_EVENT = 907;
    public const int CUDA_ERROR_STREAM_CAPTURE_WRONG_THREAD = 908;
    public const int CUDA_ERROR_TIMEOUT = 909;
    public const int CUDA_ERROR_GRAPH_EXEC_UPDATE_FAILURE = 910;
    public const int CUDA_ERROR_EXTERNAL_DEVICE = 911;
    public const int CUDA_ERROR_INVALID_CLUSTER_SIZE = 912;
    public const int CUDA_ERROR_UNKNOWN = 999;

    /// <summary>
    /// Returns a human-readable description for a CUDA error code.
    /// Useful for debugging initialization / kernel launch failures.
    /// </summary>
    public static string GetErrorName(int errorCode)
    {
        return errorCode switch
        {
            CUDA_SUCCESS => "CUDA_SUCCESS (0) — The API call succeeded.",
            CUDA_ERROR_INVALID_VALUE => "CUDA_ERROR_INVALID_VALUE (1) — Invalid parameter.",
            CUDA_ERROR_OUT_OF_MEMORY => "CUDA_ERROR_OUT_OF_MEMORY (2) — Out of device memory.",
            CUDA_ERROR_NOT_INITIALIZED => "CUDA_ERROR_NOT_INITIALIZED (3) — CUDA driver not initialized.",
            CUDA_ERROR_NO_DEVICE => "CUDA_ERROR_NO_DEVICE (100) — No CUDA-capable device found.",
            CUDA_ERROR_INVALID_DEVICE => "CUDA_ERROR_INVALID_DEVICE (101) — Invalid device ordinal.",
            CUDA_ERROR_INVALID_IMAGE => "CUDA_ERROR_INVALID_IMAGE (200) — Invalid kernel image (e.g., bad cubin).",
            CUDA_ERROR_INVALID_CONTEXT => "CUDA_ERROR_INVALID_CONTEXT (201) — Invalid CUDA context.",
            CUDA_ERROR_NO_BINARY_FOR_GPU => "CUDA_ERROR_NO_BINARY_FOR_GPU (209) — No binary suitable for device.",
            CUDA_ERROR_INVALID_PTX => "CUDA_ERROR_INVALID_PTX (218) — PTX JIT compilation failed. May be caused by a PTX version (e.g., 7.0) or instruction (e.g., shf.r.wrap.b32 / funnel shift) unsupported by the installed GPU driver. Ensure PTX targets sm_30+ and avoids ISA 3.5+ instructions for maximum compatibility.",
            CUDA_ERROR_FILE_NOT_FOUND => "CUDA_ERROR_FILE_NOT_FOUND (301) — File not found.",
            CUDA_ERROR_INVALID_HANDLE => "CUDA_ERROR_INVALID_HANDLE (400) — Invalid resource handle.",
            CUDA_ERROR_NOT_FOUND => "CUDA_ERROR_NOT_FOUND (500) — Symbol not found.",
            CUDA_ERROR_NOT_READY => "CUDA_ERROR_NOT_READY (600) — Operation not ready.",
            CUDA_ERROR_LAUNCH_OUT_OF_RESOURCES => "CUDA_ERROR_LAUNCH_OUT_OF_RESOURCES (701) — Too many resources requested.",
            CUDA_ERROR_LAUNCH_TIMEOUT => "CUDA_ERROR_LAUNCH_TIMEOUT (702) — Kernel exceeded time limit.",
            CUDA_ERROR_LAUNCH_FAILED => "CUDA_ERROR_LAUNCH_FAILED (719) — Kernel launch failed.",
            CUDA_ERROR_NOT_SUPPORTED => "CUDA_ERROR_NOT_SUPPORTED (801) — Operation not supported.",
            CUDA_ERROR_UNKNOWN => "CUDA_ERROR_UNKNOWN (999) — Unknown error.",
            _ => $"CUDA error code {errorCode} (unknown).",
        };
    }

    // === Device attribute enum ===
    public const int CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT = 16;
    public const int CU_DEVICE_ATTRIBUTE_MAX_THREADS_PER_BLOCK = 1;
    public const int CU_DEVICE_ATTRIBUTE_MAX_BLOCK_DIM_X = 2;
    public const int CU_DEVICE_ATTRIBUTE_MAX_BLOCK_DIM_Y = 3;
    public const int CU_DEVICE_ATTRIBUTE_MAX_BLOCK_DIM_Z = 4;
    public const int CU_DEVICE_ATTRIBUTE_MAX_GRID_DIM_X = 5;
    public const int CU_DEVICE_ATTRIBUTE_MAX_GRID_DIM_Y = 6;
    public const int CU_DEVICE_ATTRIBUTE_MAX_GRID_DIM_Z = 7;
    public const int CU_DEVICE_ATTRIBUTE_MAX_SHARED_MEMORY_PER_BLOCK = 8;
    public const int CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR = 75;
    public const int CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR = 76;
    public const int CU_DEVICE_ATTRIBUTE_CLOCK_RATE = 13;
    public const int CU_DEVICE_ATTRIBUTE_TOTAL_CONSTANT_MEMORY = 9;
    public const int CU_DEVICE_ATTRIBUTE_WARP_SIZE = 10;
    public const int CU_DEVICE_ATTRIBUTE_MAX_THREADS_PER_MULTIPROCESSOR = 39;
    public const int CU_DEVICE_ATTRIBUTE_GLOBAL_MEMORY_BUS_WIDTH = 37;
    public const int CU_DEVICE_ATTRIBUTE_MEMORY_CLOCK_RATE = 36;

    // === Function attributes ===
    public const int CU_FUNC_ATTRIBUTE_MAX_THREADS_PER_BLOCK = 0;
    public const int CU_FUNC_ATTRIBUTE_SHARED_SIZE_BYTES = 1;
    public const int CU_FUNC_ATTRIBUTE_CONST_SIZE_BYTES = 2;
    public const int CU_FUNC_ATTRIBUTE_LOCAL_SIZE_BYTES = 3;
    public const int CU_FUNC_ATTRIBUTE_NUM_REGS = 4;

    // === Types ===
    [StructLayout(LayoutKind.Sequential)]
    public struct CUDevice { internal int Handle; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CUContext { internal IntPtr Handle; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CUModule { internal IntPtr Handle; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CUFunction { internal IntPtr Handle; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CUStream { internal IntPtr Handle; }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct CUDeviceProp
    {
        public fixed byte name[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CUDA_MEMCPY2D
    {
        public uint srcXInBytes;
        public uint srcY;
        public uint srcMemoryType;
        public IntPtr srcHost;
        public IntPtr srcDevice;
        public IntPtr srcArray;
        public uint srcPitch;
        public uint dstXInBytes;
        public uint dstY;
        public uint dstMemoryType;
        public IntPtr dstHost;
        public IntPtr dstDevice;
        public IntPtr dstArray;
        public uint dstPitch;
        public uint WidthInBytes;
        public uint Height;
    }

    [DllImport(DllName)]
    public static extern int cuInit(uint flags);

    [DllImport(DllName)]
    public static extern int cuDriverGetVersion(out int version);

    [DllImport(DllName)]
    public static extern int cuDeviceGetCount(out int count);

    [DllImport(DllName)]
    public static extern int cuDeviceGet(out CUDevice device, int ordinal);

    [DllImport(DllName)]
    public static extern int cuDeviceGetName([Out] byte[] name, int len, CUDevice dev);

    [DllImport(DllName)]
    public static extern int cuDeviceGetAttribute(out int pi, int attrib, CUDevice dev);

    [DllImport(DllName)]
    public static extern int cuDeviceTotalMem(out nuint bytes, CUDevice dev);

    [DllImport(DllName)]
    public static extern int cuCtxCreate_v2(out CUContext ctx, uint flags, CUDevice dev);

    [DllImport(DllName)]
    public static extern int cuCtxDestroy_v2(CUContext ctx);

    [DllImport(DllName)]
    public static extern int cuCtxPushCurrent_v2(CUContext ctx);

    [DllImport(DllName)]
    public static extern int cuCtxPopCurrent_v2(out CUContext ctx);

    [DllImport(DllName)]
    public static extern int cuCtxSynchronize();

    [DllImport(DllName)]
    public static extern int cuModuleLoadDataEx(out CUModule module, byte[] image, uint numOptions, IntPtr options, IntPtr optionValues);

    [DllImport(DllName)]
    public static extern int cuModuleUnload(CUModule module);

    [DllImport(DllName)]
    public static extern int cuModuleGetFunction(out CUFunction func, CUModule module, [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport(DllName)]
    public static extern int cuFuncGetAttribute(out int pi, int attrib, CUFunction func);

    [DllImport(DllName)]
    public static extern int cuMemAlloc_v2(out IntPtr dptr, nuint bytesize);

    [DllImport(DllName)]
    public static extern int cuMemFree_v2(IntPtr dptr);

    [DllImport(DllName)]
    public static extern int cuMemcpyHtoD_v2(IntPtr dstDevice, IntPtr srcHost, nuint ByteCount);

    [DllImport(DllName)]
    public static extern int cuMemcpyDtoH_v2(IntPtr dstHost, IntPtr srcDevice, nuint ByteCount);

    [DllImport(DllName)]
    public static extern int cuMemsetD8_v2(IntPtr dstDevice, byte uc, nuint N);

    [DllImport(DllName)]
    public static extern unsafe int cuLaunchKernel(
        CUFunction f,
        uint gridDimX, uint gridDimY, uint gridDimZ,
        uint blockDimX, uint blockDimY, uint blockDimZ,
        uint sharedMemBytes,
        CUStream hStream,
        IntPtr* kernelParams,
        IntPtr* extra);

    [DllImport(DllName)]
    public static extern int cuStreamCreate(out CUStream stream, uint flags);

    [DllImport(DllName)]
    public static extern int cuStreamDestroy_v2(CUStream stream);

    [DllImport(DllName)]
    public static extern int cuStreamSynchronize(CUStream stream);
}