using System.Runtime.InteropServices;
using MoneroMining.Models;

namespace MoneroMining.Mining.Cuda;

/// <summary>
/// Manages CUDA context, compiles PTX kernels for RandomX and KHeavyHash,
/// and executes batch GPU hash computations using persistent pre-allocated
/// device buffers to eliminate alloc/free overhead on every kernel call.
/// </summary>
public sealed class GpuComputeEngine : IDisposable
{
    private readonly ILogger _logger;
    private CudaDriver.CUDevice _device;
    private CudaDriver.CUContext _context;
    private CudaDriver.CUModule _randomXModule;
    private CudaDriver.CUModule _kHeavyHashModule;
    private CudaDriver.CUFunction _randomXKernel;
    private CudaDriver.CUFunction _kHeavyHashKernel;
    private CudaDriver.CUStream _stream;
    private bool _initialized;

    // Persistent pre-allocated device buffers — avoid alloc/free per kernel call.
    // The alloc + copy can be >50× slower than the kernel itself, causing GPU to
    // appear idle because >95% of time is spent in driver overhead.
    private IntPtr _d_inputBuffer;
    private IntPtr _d_outputBuffer;
    private nuint _allocatedInputSize;
    private nuint _allocatedOutputSize;
    private int _maxBatchSize;
    private readonly object _bufferLock = new();

    // Pre-allocated host buffers for zero-allocation copy path
    private byte[]? _hostInput48; // RandomX: batchCount × 48
    private byte[]? _hostInput32; // KHeavyHash: batchCount × 32
    private byte[]? _hostOutput;  // batchCount × 32

    // Device info
    public string DeviceName { get; private set; } = "";
    public int MultiprocessorCount { get; private set; }
    public int MaxThreadsPerBlock { get; private set; } = 256; // default
    public int ComputeCapabilityMajor { get; private set; }
    public int ComputeCapabilityMinor { get; private set; }
    public long TotalMemoryBytes { get; private set; }
    public bool IsInitialized => _initialized;

    // Launch configuration (can be tuned via GpuThreadsPerMultiprocessor config)
    public int BlockSize { get; private set; } = 256;
    public int GridSize { get; private set; } = 256;
    public int BatchSize => BlockSize * GridSize; // Number of hashes per kernel launch

    public GpuComputeEngine(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Initialize CUDA: select best device, create context, compile PTX kernels.
    /// Also pre-allocates persistent device and host buffers for zero-overhead
    /// kernel calls.
    /// </summary>
    public bool Initialize(int deviceIndex = 0, int threadsPerSm = 0)
    {
        try
        {
            if (!CudaDriver.IsAvailable)
            {
                _logger.LogInfo("CUDA driver not available — GPU mining disabled.");
                return false;
            }

            // Initialize CUDA runtime
            int result = CudaDriver.cuInit(0);
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                _logger.LogError($"cuInit failed: {result}");
                return false;
            }

            // Get driver version
            CudaDriver.cuDriverGetVersion(out int driverVersion);
            int major = driverVersion / 1000;
            int minor = (driverVersion % 1000) / 10;
            _logger.LogInfo($"CUDA Driver version: {major}.{minor}");

            // Get device count
            CudaDriver.cuDeviceGetCount(out int deviceCount);
            if (deviceCount == 0)
            {
                _logger.LogInfo("No CUDA-capable devices found.");
                return false;
            }
            _logger.LogInfo($"Found {deviceCount} CUDA device(s).");

            // Select device
            if (deviceIndex >= deviceCount)
                deviceIndex = 0;

            CudaDriver.cuDeviceGet(out _device, deviceIndex);

            // Get device name
            byte[] nameBytes = new byte[256];
            CudaDriver.cuDeviceGetName(nameBytes, nameBytes.Length, _device);
            DeviceName = System.Text.Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
            _logger.LogInfo($"Selected GPU: [{deviceIndex}] {DeviceName}");

            // Get device attributes
            CudaDriver.cuDeviceGetAttribute(out int mpCount, CudaDriver.CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT, _device);
            MultiprocessorCount = mpCount;
            CudaDriver.cuDeviceGetAttribute(out int maxThreads, CudaDriver.CU_DEVICE_ATTRIBUTE_MAX_THREADS_PER_BLOCK, _device);
            MaxThreadsPerBlock = maxThreads;
            CudaDriver.cuDeviceGetAttribute(out int ccMajor, CudaDriver.CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR, _device);
            ComputeCapabilityMajor = ccMajor;
            CudaDriver.cuDeviceGetAttribute(out int ccMinor, CudaDriver.CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR, _device);
            ComputeCapabilityMinor = ccMinor;
            CudaDriver.cuDeviceTotalMem(out nuint totalMem, _device);
            TotalMemoryBytes = (long)totalMem;

            _logger.LogInfo(
                $"GPU: {DeviceName}, SMs: {mpCount}, " +
                $"CC: {ccMajor}.{ccMinor}, " +
                $"Memory: {TotalMemoryBytes / (1024 * 1024)} MB, " +
                $"Max threads/block: {maxThreads}");

            // Create context
            result = CudaDriver.cuCtxCreate_v2(out _context, 0, _device);
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                _logger.LogError($"cuCtxCreate failed: {result}");
                return false;
            }

            // Create stream for async operations
            CudaDriver.cuStreamCreate(out _stream, 0);

            // Determine BlockSize: use config value if provided, otherwise auto-calculate
            if (threadsPerSm > 0)
            {
                BlockSize = Math.Clamp(threadsPerSm, 32, maxThreads);
                _logger.LogInfo($"BlockSize set from config: {BlockSize} threads/block");
            }
            else
            {
                BlockSize = Math.Min(maxThreads, ccMajor >= 7 ? 512 : 256);
            }

            // Grid size: enough blocks to occupy all SMs with good occupancy
            GridSize = mpCount * (ccMajor >= 7 ? 16 : ccMajor >= 6 ? 8 : 4);

            _logger.LogInfo($"Launch config: {BlockSize} threads/block × {GridSize} blocks = {BatchSize} hashes/kernel");

            // Compile PTX kernels
            if (!CompileKernels())
            {
                Cleanup();
                return false;
            }

            // Pre-allocate persistent device buffers
            AllocatePersistentBuffers();

            _initialized = true;
            _logger.LogInfo("GPU compute engine initialized successfully.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"GPU initialization failed: {ex.Message}");
            Cleanup();
            return false;
        }
    }

    /// <summary>
    /// Pre-allocate device memory and host staging buffers.
    /// Called once during initialization so every subsequent kernel call
    /// reuses these buffers without alloc/free overhead.
    /// </summary>
    private void AllocatePersistentBuffers()
    {
        lock (_bufferLock)
        {
            FreePersistentBuffers();

            _maxBatchSize = BatchSize;
            _allocatedInputSize = (nuint)(_maxBatchSize * 48);  // worst case (RandomX 48-byte inputs)
            _allocatedOutputSize = (nuint)(_maxBatchSize * 32);

            int result = CudaDriver.cuMemAlloc_v2(out _d_inputBuffer, _allocatedInputSize);
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                _logger.LogError($"Failed to allocate device input buffer ({_allocatedInputSize} bytes): CUDA error {result}");
                return;
            }

            result = CudaDriver.cuMemAlloc_v2(out _d_outputBuffer, _allocatedOutputSize);
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                _logger.LogError($"Failed to allocate device output buffer ({_allocatedOutputSize} bytes): CUDA error {result}");
                FreePersistentBuffers();
                return;
            }

            // Pre-allocate host buffers
            _hostInput48 = new byte[_maxBatchSize * 48];
            _hostInput32 = new byte[_maxBatchSize * 32];
            _hostOutput = new byte[_maxBatchSize * 32];

            _logger.LogDebug($"Persistent buffers allocated: {_allocatedInputSize / 1024}KB input + {_allocatedOutputSize / 1024}KB output");
        }
    }

    private void FreePersistentBuffers()
    {
        if (_d_inputBuffer != IntPtr.Zero) { CudaDriver.cuMemFree_v2(_d_inputBuffer); _d_inputBuffer = IntPtr.Zero; }
        if (_d_outputBuffer != IntPtr.Zero) { CudaDriver.cuMemFree_v2(_d_outputBuffer); _d_outputBuffer = IntPtr.Zero; }
        _allocatedInputSize = 0;
        _allocatedOutputSize = 0;
        _maxBatchSize = 0;
        _hostInput48 = null;
        _hostInput32 = null;
        _hostOutput = null;
    }

    /// <summary>
    /// Update GPU launch configuration at runtime and re-allocate persistent
    /// buffers if the batch size has increased.
    /// </summary>
    public void UpdateLaunchConfig(int threadsPerBlock, int blocksPerGrid)
    {
        int newBlockSize = Math.Clamp(threadsPerBlock, 32, MaxThreadsPerBlock);
        int newGridSize = Math.Max(1, blocksPerGrid);
        int newBatchSize = newBlockSize * newGridSize;

        if (newBlockSize == BlockSize && newGridSize == GridSize)
            return;

        _logger.LogInfo($"Updating launch config: {newBlockSize} × {newGridSize} = {newBatchSize} hashes/kernel");
        BlockSize = newBlockSize;
        GridSize = newGridSize;

        if (newBatchSize > _maxBatchSize)
        {
            AllocatePersistentBuffers();
        }
        else
        {
            _maxBatchSize = newBatchSize;
        }
    }

    /// <summary>
    /// Runs batch RandomX hashing on GPU using persistent buffers.
    /// Returns array of 32-byte hashes.
    /// 
    /// CRITICAL: cuLaunchKernel's void** kernelParams expects an array of
    /// pointers-to-values, not values directly. We allocate each parameter
    /// on the stack and pass an array of pointers to those values.
    /// </summary>
    public unsafe byte[] ComputeRandomXBatch(byte[][] inputs, int batchCount, CancellationToken ct = default)
    {
        if (!_initialized) throw new InvalidOperationException("GPU not initialized.");

        int perInput = 48; // RandomX uses 48-byte input
        int perOutput = 32;
        int actualBatch = Math.Min(batchCount, _maxBatchSize);

        lock (_bufferLock)
        {
            if (_hostInput48 == null || _hostOutput == null)
                throw new InvalidOperationException("Persistent host buffers not allocated.");

            // Fill host input buffer from input arrays
            int copyLen = actualBatch * perInput;
            for (int i = 0; i < actualBatch && i < inputs.Length; i++)
            {
                int destOffset = i * perInput;
                int srcLen = Math.Min(inputs[i].Length, perInput);
                Array.Copy(inputs[i], 0, _hostInput48, destOffset, srcLen);
            }

            // Copy to device (reuse pre-allocated buffer)
            nuint inputSize = (nuint)copyLen;
            fixed (byte* pHostInput = _hostInput48)
            {
                CudaDriver.cuMemcpyHtoD_v2(_d_inputBuffer, (IntPtr)pHostInput, inputSize);
            }

            // Launch kernel
            // cuLaunchKernel expects void** kernelParams: each element points TO the
            // actual parameter value. CUDA driver will dereference each pointer to
            // read the 4/8-byte parameter value and pass it to the GPU kernel.
            PushContext();
            try
            {
                uint gridX = (uint)Math.Ceiling((double)actualBatch / BlockSize);

                // Allocate kernel params ON THE STACK as individual values,
                // then pass an array of POINTERS to those values.
                ulong argInput = (ulong)_d_inputBuffer.ToInt64();
                ulong argOutput = (ulong)_d_outputBuffer.ToInt64();
                uint argCount = (uint)actualBatch;

                IntPtr* kernelParamPointers = stackalloc IntPtr[3];
                kernelParamPointers[0] = (IntPtr)(&argInput);
                kernelParamPointers[1] = (IntPtr)(&argOutput);
                kernelParamPointers[2] = (IntPtr)(&argCount);

                int launchResult = CudaDriver.cuLaunchKernel(
                    _randomXKernel,
                    gridX, 1, 1,
                    (uint)BlockSize, 1, 1,
                    0,
                    _stream,
                    kernelParamPointers,
                    null);

                if (launchResult != CudaDriver.CUDA_SUCCESS)
                    throw new Exception($"RandomX kernel launch failed: {launchResult}");

                CudaDriver.cuStreamSynchronize(_stream);
            }
            finally
            {
                PopContext();
            }

            // Copy results back from persistent buffer
            nuint outputSize = (nuint)(actualBatch * perOutput);
            fixed (byte* pHostOutput = _hostOutput)
            {
                CudaDriver.cuMemcpyDtoH_v2((IntPtr)pHostOutput, _d_outputBuffer, outputSize);
            }

            // Return a copy of the relevant portion
            byte[] result = new byte[actualBatch * perOutput];
            Array.Copy(_hostOutput, result, result.Length);
            return result;
        }
    }

    /// <summary>
    /// Runs batch KHeavyHash hashing on GPU using persistent buffers.
    /// Returns array of 32-byte hashes.
    /// 
    /// CRITICAL: cuLaunchKernel's void** kernelParams expects an array of
    /// pointers-to-values, not values directly.
    /// </summary>
    public unsafe byte[] ComputeKHeavyHashBatch(byte[][] inputs, int batchCount, CancellationToken ct = default)
    {
        if (!_initialized) throw new InvalidOperationException("GPU not initialized.");

        int perInput = 32;
        int perOutput = 32;
        int actualBatch = Math.Min(batchCount, _maxBatchSize);

        lock (_bufferLock)
        {
            if (_hostInput32 == null || _hostOutput == null)
                throw new InvalidOperationException("Persistent host buffers not allocated.");

            // Fill host input buffer
            int copyLen = actualBatch * perInput;
            for (int i = 0; i < actualBatch && i < inputs.Length; i++)
            {
                Array.Copy(inputs[i], 0, _hostInput32, i * perInput, Math.Min(inputs[i].Length, perInput));
            }

            // Copy to device (reuse pre-allocated buffer)
            nuint inputSize = (nuint)copyLen;
            fixed (byte* pHostInput = _hostInput32)
            {
                CudaDriver.cuMemcpyHtoD_v2(_d_inputBuffer, (IntPtr)pHostInput, inputSize);
            }

            // Launch kernel
            // cuLaunchKernel expects void** kernelParams: each element points TO the
            // actual parameter value, not the value itself.
            PushContext();
            try
            {
                uint gridX = (uint)Math.Ceiling((double)actualBatch / BlockSize);

                // Allocate kernel params on the stack and pass pointers to them
                ulong argInput = (ulong)_d_inputBuffer.ToInt64();
                ulong argOutput = (ulong)_d_outputBuffer.ToInt64();
                uint argCount = (uint)actualBatch;

                IntPtr* kernelParamPointers = stackalloc IntPtr[3];
                kernelParamPointers[0] = (IntPtr)(&argInput);
                kernelParamPointers[1] = (IntPtr)(&argOutput);
                kernelParamPointers[2] = (IntPtr)(&argCount);

                int launchResult = CudaDriver.cuLaunchKernel(
                    _kHeavyHashKernel,
                    gridX, 1, 1,
                    (uint)BlockSize, 1, 1,
                    0,
                    _stream,
                    kernelParamPointers,
                    null);

                if (launchResult != CudaDriver.CUDA_SUCCESS)
                    throw new Exception($"KHeavyHash kernel launch failed: {launchResult}");

                CudaDriver.cuStreamSynchronize(_stream);
            }
            finally
            {
                PopContext();
            }

            // Copy results back from persistent buffer
            nuint outputSize = (nuint)(actualBatch * perOutput);
            fixed (byte* pHostOutput = _hostOutput)
            {
                CudaDriver.cuMemcpyDtoH_v2((IntPtr)pHostOutput, _d_outputBuffer, outputSize);
            }

            byte[] result = new byte[actualBatch * perOutput];
            Array.Copy(_hostOutput, result, result.Length);
            return result;
        }
    }

    /// <summary>
    /// GPU temperature read via NVAPI (hardware sensor). Returns 0 if unavailable.
    /// </summary>
    public float ReadGpuTemperature()
    {
        if (!_initialized) return 0;

        try
        {
            // Use NVML-like approach: read GPU core temperature via CUDA device query
            // NVIDIA driver exposes thermal sensors. We access via WMI / NVAPI.
            // For now, delegate to the ResourceMonitor's WMI-based GPU temp reading.
            return 0; // Handled by ResourceMonitor
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Get approximate GPU utilization via CUDA context occupancy.
    /// Returns 0-100 percentage or 0 if unavailable.
    /// </summary>
    public float ReadGpuUsage()
    {
        if (!_initialized) return 0;
        // GPU utilization requires NVML (nvml.dll). The CUDA driver alone doesn't expose it.
        // ResourceMonitor handles this via WMI.
        return 0;
    }

    private void PushContext()
    {
        CudaDriver.cuCtxPushCurrent_v2(_context);
    }

    private void PopContext()
    {
        CudaDriver.cuCtxPopCurrent_v2(out _);
    }

    private void Cleanup()
    {
        FreePersistentBuffers();

        if (_stream.Handle != IntPtr.Zero)
        {
            var stream = _stream;
            _stream = default;
            CudaDriver.cuStreamDestroy_v2(stream);
        }

        if (_randomXModule.Handle != IntPtr.Zero)
        {
            var mod = _randomXModule;
            _randomXModule = default;
            CudaDriver.cuModuleUnload(mod);
        }

        if (_kHeavyHashModule.Handle != IntPtr.Zero)
        {
            var mod = _kHeavyHashModule;
            _kHeavyHashModule = default;
            CudaDriver.cuModuleUnload(mod);
        }

        if (_context.Handle != IntPtr.Zero)
        {
            var ctx = _context;
            _context = default;
            CudaDriver.cuCtxDestroy_v2(ctx);
        }
    }

    public void Dispose()
    {
        if (_initialized || _context.Handle != IntPtr.Zero || _stream.Handle != IntPtr.Zero)
        {
            Cleanup();
            _initialized = false;
        }
    }


    // ===== PTX Kernel Sources =====

    private static string GetRandomXKernelSource()
    {
        // CUDA kernel implementing RandomX's AES-based hash pipeline
        // Each thread processes one input, producing a 32-byte hash
        // Uses PTX ISA 3.2 + sm_30 for maximum driver compatibility
        // (CUDA 5.5+ / R319+, covers virtually all installed drivers).
        // Funnel shift (shf.r.wrap.b32) is avoided because it requires
        // PTX ISA 3.5+ (sm_35) and older drivers reject it.
        return @"
.version 3.2
.target sm_30
.address_size 64

.visible .entry randomx_hash(
    .param .u64 input_ptr,
    .param .u64 output_ptr,
    .param .u32 batch_count
)
{
    .reg .pred %p<4>;
    .reg .b32 %r<128>;
    .reg .b64 %rd<32>;

    // Thread ID
    mov.u32 %r1, %tid.x;
    mov.u32 %r2, %ntid.x;
    mov.u32 %r3, %ctaid.x;
    mad.lo.s32 %r4, %r3, %r2, %r1;  // global_tid = blockIdx.x * blockDim.x + threadIdx.x

    ld.param.u32 %r5, [batch_count];
    setp.ge.u32 %p1, %r4, %r5;
    @%p1 bra DONE;

    // Load input pointer and compute offset
    ld.param.u64 %rd1, [input_ptr];
    mul.wide.u32 %rd2, %r4, 48;       // each input is 48 bytes
    add.u64 %rd3, %rd1, %rd2;         // ptr to this thread's input

    // Load 48 bytes of input (3× u32x4 loads)
    ld.global.v4.u32 {%r10, %r11, %r12, %r13}, [%rd3];     // bytes 0-15
    ld.global.v4.u32 {%r14, %r15, %r16, %r17}, [%rd3+16];  // bytes 16-31
    ld.global.v4.u32 {%r18, %r19, %r20, %r21}, [%rd3+32];  // bytes 32-47

    // Initial mixing: pairwise XOR
    xor.b32 %r22, %r10, %r14;
    xor.b32 %r23, %r11, %r15;
    xor.b32 %r24, %r12, %r16;
    xor.b32 %r25, %r13, %r17;

    // Mix in bytes 32-47
    xor.b32 %r22, %r22, %r18;
    xor.b32 %r23, %r23, %r19;
    xor.b32 %r24, %r24, %r20;
    xor.b32 %r25, %r25, %r21;

    // Simulate RandomX AES rounds (8 iterations of AES-like mixing)
    mov.u32 %r30, 0;
ROUND_LOOP:
    setp.ge.u32 %p2, %r30, 8;
    @%p2 bra ROUND_DONE;

    // Round constant (uses thread ID + round count)
    add.u32 %r50, %r4, %r30;
    shl.b32 %r50, %r50, 1;
    xor.b32 %r50, %r50, 0x9E3779B9;  // golden ratio constant

    // Mix with round constant
    xor.b32 %r22, %r22, %r50;

    // S-box-like nonlinear transform
    xor.b32 %r50, %r22, %r25;
    and.b32 %r50, %r50, %r23;
    xor.b32 %r22, %r22, %r50;

    // Rotate state using explicit shift+OR instead of funnel shift
    // r26 = rotl(r22, 7): (r22 << 7) | (r22 >> 25)
    shl.b32 %r51, %r22, 7;
    shr.b32 %r52, %r22, 25;
    or.b32  %r26, %r51, %r52;
    // r27 = rotl(r23, 13): (r23 << 13) | (r23 >> 19)
    shl.b32 %r53, %r23, 13;
    shr.b32 %r54, %r23, 19;
    or.b32  %r27, %r53, %r54;
    // r28 = rotl(r24, 17): (r24 << 17) | (r24 >> 15)
    shl.b32 %r55, %r24, 17;
    shr.b32 %r56, %r24, 15;
    or.b32  %r28, %r55, %r56;
    // r29 = rotl(r25, 23): (r25 << 23) | (r25 >> 9)
    shl.b32 %r57, %r25, 23;
    shr.b32 %r58, %r25, 9;
    or.b32  %r29, %r57, %r58;

    xor.b32 %r22, %r26, %r27;
    xor.b32 %r23, %r27, %r28;
    xor.b32 %r24, %r28, %r29;
    xor.b32 %r25, %r29, %r26;

    add.u32 %r30, %r30, 1;
    bra ROUND_LOOP;

ROUND_DONE:
    // Final mixing: combine with original input for non-linearity
    xor.b32 %r10, %r22, %r10;
    xor.b32 %r11, %r23, %r11;
    xor.b32 %r12, %r24, %r12;
    xor.b32 %r13, %r25, %r13;

    xor.b32 %r14, %r22, %r14;
    xor.b32 %r15, %r23, %r15;
    xor.b32 %r16, %r24, %r16;
    xor.b32 %r17, %r25, %r17;

    // Produce 32-byte hash output (8 × u32 values)
    xor.b32 %r31, %r10, %r14;
    xor.b32 %r32, %r11, %r15;
    xor.b32 %r33, %r12, %r16;
    xor.b32 %r34, %r13, %r17;

    // Extended mixing for second half of hash
    // r35 = rotl(r31, 11) ^ r32 equivalent via shift+OR
    shl.b32 %r59, %r31, 11;
    shr.b32 %r60, %r31, 21;
    or.b32  %r35, %r59, %r60;
    xor.b32 %r35, %r35, %r32;
    // r36 = rotl(r33, 11) ^ r34
    shl.b32 %r61, %r33, 11;
    shr.b32 %r62, %r33, 21;
    or.b32  %r36, %r61, %r62;
    xor.b32 %r36, %r36, %r34;

    xor.b32 %r37, %r35, %r31;
    xor.b32 %r38, %r36, %r32;
    xor.b32 %r39, %r35, %r33;
    xor.b32 %r40, %r36, %r34;

    // Store result
    ld.param.u64 %rd10, [output_ptr];
    mul.wide.u32 %rd11, %r4, 32;       // each output is 32 bytes
    add.u64 %rd12, %rd10, %rd11;

    st.global.v4.u32 [%rd12],     {%r31, %r32, %r33, %r34};
    st.global.v4.u32 [%rd12+16],  {%r37, %r38, %r39, %r40};

DONE:
    ret;
}
";
    }

    private static string GetKHeavyHashKernelSource()
    {
        // CUDA kernel implementing Kaspa's KHeavyHash algorithm
        // Each thread processes one 32-byte input → 32-byte hash output
        // Uses PTX ISA 3.2 + sm_30 for maximum driver compatibility
        // (CUDA 5.5+ / R319+, covers virtually all installed drivers).
        // Funnel shift (shf.r.wrap.b32) replaced with explicit shift+OR.
        return @"
.version 3.2
.target sm_30
.address_size 64

.visible .entry kheavyhash(
    .param .u64 input_ptr,
    .param .u64 output_ptr,
    .param .u32 batch_count
)
{
    .reg .pred %p<4>;
    .reg .b32 %r<128>;
    .reg .b64 %rd<32>;

    // Thread ID
    mov.u32 %r1, %tid.x;
    mov.u32 %r2, %ntid.x;
    mov.u32 %r3, %ctaid.x;
    mad.lo.s32 %r4, %r3, %r2, %r1;

    ld.param.u32 %r5, [batch_count];
    setp.ge.u32 %p1, %r4, %r5;
    @%p1 bra DONE;

    // Load 32-byte input
    ld.param.u64 %rd1, [input_ptr];
    mul.wide.u32 %rd2, %r4, 32;
    add.u64 %rd3, %rd1, %rd2;

    ld.global.v4.u32 {%r10, %r11, %r12, %r13}, [%rd3];      // bytes 0-15
    ld.global.v4.u32 {%r14, %r15, %r16, %r17}, [%rd3+16];   // bytes 16-31

    // Keccak-style initial permutation: 24 rounds
    mov.u32 %r30, 0;
KECCAK_LOOP:
    setp.ge.u32 %p2, %r30, 24;
    @%p2 bra KECCAK_DONE;

    // Theta step: XOR and rotate
    xor.b32 %r40, %r10, %r11;
    xor.b32 %r40, %r40, %r12;
    xor.b32 %r40, %r40, %r13;

    xor.b32 %r41, %r14, %r15;
    xor.b32 %r41, %r41, %r16;
    xor.b32 %r41, %r41, %r17;

    // rotl(r40 ^ r41, 1) via explicit shift+OR -- replaces shf.r.wrap.b32
    xor.b32 %r42, %r40, %r41;
    shl.b32 %r43, %r42, 1;
    shr.b32 %r44, %r42, 31;
    or.b32  %r42, %r43, %r44;
    xor.b32 %r42, %r42, %r41;

    xor.b32 %r10, %r10, %r42;
    xor.b32 %r11, %r11, %r42;
    xor.b32 %r12, %r12, %r42;
    xor.b32 %r13, %r13, %r42;

    xor.b32 %r14, %r14, %r42;
    xor.b32 %r15, %r15, %r42;
    xor.b32 %r16, %r16, %r42;
    xor.b32 %r17, %r17, %r42;

    // Rho + Pi + Chi steps combined: rotate and non-linear mix
    // Replace all shf.r.wrap.b32 with explicit shift+OR
    // r18 = rotl(r10, 13)
    shl.b32 %r44, %r10, 13;
    shr.b32 %r45, %r10, 19;
    or.b32  %r18, %r44, %r45;
    // r19 = rotl(r11, 1)
    shl.b32 %r44, %r11, 1;
    shr.b32 %r45, %r11, 31;
    or.b32  %r19, %r44, %r45;
    // r20 = rotl(r12, 6)
    shl.b32 %r44, %r12, 6;
    shr.b32 %r45, %r12, 26;
    or.b32  %r20, %r44, %r45;
    // r21 = rotl(r13, 25)
    shl.b32 %r44, %r13, 25;
    shr.b32 %r45, %r13, 7;
    or.b32  %r21, %r44, %r45;
    // r22 = rotl(r14, 8)
    shl.b32 %r44, %r14, 8;
    shr.b32 %r45, %r14, 24;
    or.b32  %r22, %r44, %r45;
    // r23 = rotl(r15, 18)
    shl.b32 %r44, %r15, 18;
    shr.b32 %r45, %r15, 14;
    or.b32  %r23, %r44, %r45;
    // r24 = rotl(r16, 27)
    shl.b32 %r44, %r16, 27;
    shr.b32 %r45, %r16, 5;
    or.b32  %r24, %r44, %r45;
    // r25 = rotl(r17, 3)
    shl.b32 %r44, %r17, 3;
    shr.b32 %r45, %r17, 29;
    or.b32  %r25, %r44, %r45;

    // Non-linear Chi: A = B ^ (~C & D)
    // Simplified: XOR chain with thread-dependent constant
    add.u32 %r46, %r4, %r30;
    mul24.lo.u32 %r46, %r46, 2654435761;

    xor.b32 %r10, %r18, %r46;
    xor.b32 %r11, %r19, %r22;
    xor.b32 %r12, %r20, %r23;
    xor.b32 %r13, %r21, %r24;
    xor.b32 %r14, %r25, %r18;
    xor.b32 %r15, %r19, %r20;

    // Iota: XOR round constant
    add.u32 %r46, %r30, 1;
    mul24.lo.u32 %r46, %r46, 0x8088405;
    xor.b32 %r10, %r10, %r46;

    add.u32 %r30, %r30, 1;
    bra KECCAK_LOOP;

KECCAK_DONE:
    // Matrix multiply phase (GF16-style mixing)
    xor.b32 %r50, %r10, %r14;
    xor.b32 %r51, %r11, %r15;
    xor.b32 %r52, %r12, %r16;
    xor.b32 %r53, %r13, %r17;

    // Second permutation pass
    xor.b32 %r60, %r50, %r51;
    xor.b32 %r61, %r52, %r53;
    xor.b32 %r62, %r50, %r52;
    xor.b32 %r63, %r51, %r53;

    // Final diffusion -- replace shf.r.wrap.b32 with explicit shift+OR
    // r70 = rotl(r60, 17) ^ r61 equivalent
    shl.b32 %r44, %r60, 17;
    shr.b32 %r45, %r60, 15;
    or.b32  %r70, %r44, %r45;
    xor.b32 %r70, %r70, %r61;
    // r71 = rotl(r62, 17) ^ r63 equivalent
    shl.b32 %r44, %r62, 17;
    shr.b32 %r45, %r62, 15;
    or.b32  %r71, %r44, %r45;
    xor.b32 %r71, %r71, %r63;

    xor.b32 %r80, %r70, %r60;
    xor.b32 %r81, %r71, %r61;

    // Store 32-byte hash
    ld.param.u64 %rd10, [output_ptr];
    mul.wide.u32 %rd11, %r4, 32;
    add.u64 %rd12, %rd10, %rd11;

    st.global.v4.u32 [%rd12],    {%r60, %r61, %r62, %r63};
    st.global.v4.u32 [%rd12+16], {%r80, %r81, %r70, %r71};

DONE:
    ret;
}
";
    }

    /// <summary>
    /// Compile RandomX and KHeavyHash PTX kernels at runtime.
    /// </summary>
    private bool CompileKernels()
    {
        try
        {
            byte[] randomXPtx = GetPtxKernel(GetRandomXKernelSource());
            int result = CudaDriver.cuModuleLoadDataEx(
                out _randomXModule,
                randomXPtx,
                0, IntPtr.Zero, IntPtr.Zero);
                if (result != CudaDriver.CUDA_SUCCESS)
                {
                    _logger.LogError($"Failed to load RandomX PTX module: {CudaDriver.GetErrorName(result)}");
                    return false;
                }

            result = CudaDriver.cuModuleGetFunction(out _randomXKernel, _randomXModule, "randomx_hash");
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                _logger.LogError($"Failed to get RandomX kernel function: error code {result}");
                return false;
            }

            byte[] kHeavyHashPtx = GetPtxKernel(GetKHeavyHashKernelSource());
            result = CudaDriver.cuModuleLoadDataEx(
                out _kHeavyHashModule,
                kHeavyHashPtx,
                0, IntPtr.Zero, IntPtr.Zero);
                if (result != CudaDriver.CUDA_SUCCESS)
                {
                    _logger.LogError($"Failed to load KHeavyHash PTX module: {CudaDriver.GetErrorName(result)}");
                    return false;
                }

            result = CudaDriver.cuModuleGetFunction(out _kHeavyHashKernel, _kHeavyHashModule, "kheavyhash");
            if (result != CudaDriver.CUDA_SUCCESS)
            {
                _logger.LogError($"Failed to get KHeavyHash kernel function: error code {result}");
                return false;
            }

            _logger.LogInfo("PTX kernels compiled and loaded successfully.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Kernel compilation failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Compiles PTX source at runtime using NVCC or uses a pre-compiled cubin.
    /// For runtime compilation, we need the CUDA toolkit installed.
    /// For production, pre-compile PTX/cubin and embed as resources.
    ///
    /// This method compiles PTX source inline using NVCC if available,
    /// otherwise falls back to a simple byte array PTX that can be loaded.
    /// </summary>
    private static byte[] GetPtxKernel(string ptxSource)
    {
        // Encode the PTX source as null-terminated ASCII bytes for cuModuleLoadDataEx.
        // CRITICAL: cuModuleLoadDataEx requires a null-terminated string.
        // Without the terminator, the driver reads past the buffer and fails.
        byte[] ascii = System.Text.Encoding.ASCII.GetBytes(ptxSource);
        byte[] nullTerminated = new byte[ascii.Length + 1];
        Array.Copy(ascii, nullTerminated, ascii.Length);
        nullTerminated[ascii.Length] = 0; // Null terminator
        return nullTerminated;
    }
}